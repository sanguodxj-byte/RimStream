using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimCoop.Sync;

// The scope is restricted to third-party map callbacks. Never intercept pawn,
// terrain, fleck, GUI or world rendering outside those callbacks.
internal static class MapDrawRelay
{
    private struct Scope
    {
        internal ulong Owner, Matched;
        internal MapDrawSender? Sender;
        internal MapDrawPlayer? Player;
    }

    private const long DrawPatchIdleUnpatchMs = 2000;

    [ThreadStatic] private static Scope current;
    private static readonly Dictionary<Type, ulong> Owners = new();
    private static MapDrawResources? resources;
    private static Harmony? _harmony;
    private static MethodInfo? _drawMeshCore;
    private static MethodInfo? _observeMethod;
    private static HarmonyMethod? _observePrefix;
    private static bool _drawPatched;
    private static long _lastDrawNeededMs;
    private static bool enabled;

    internal static void ResetResources()
    {
        resources = null;
        if (_drawPatched && current.Owner == 0 && UnityData.IsInMainThread)
            UnpatchDraw();
    }

    internal static void Install(Harmony harmony)
    {
        try
        {
            var draw = AccessTools.DeclaredMethod(typeof(Graphics), "DrawMeshCore",
                [typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(int),
                 typeof(MaterialPropertyBlock), typeof(int)]);
            if (draw == null) throw new MissingMethodException("Graphics.DrawMeshCore");
            var scope = new HarmonyMethod(typeof(MapDrawRelay), nameof(Wrap));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentUpdate)),
                transpiler: scope);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentOnDraw)),
                transpiler: scope);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentUpdate)),
                transpiler: scope);
            _harmony = harmony;
            _drawMeshCore = draw;
            _observeMethod = AccessTools.DeclaredMethod(typeof(MapDrawRelay), nameof(Observe));
            _observePrefix = new HarmonyMethod(_observeMethod);
            _drawPatched = false;
            _lastDrawNeededMs = 0;
            enabled = true;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.ModCompat] Map draw fallback disabled: {ex.GetBaseException().Message}");
        }
    }

    private static void EnsureDrawPatched(long nowMs)
    {
        _lastDrawNeededMs = nowMs;
        if (_drawPatched || _harmony == null || _drawMeshCore == null || _observePrefix == null)
            return;
        try
        {
            _harmony.Patch(_drawMeshCore, prefix: _observePrefix);
            _drawPatched = true;
        }
        catch (Exception ex)
        {
            Warn(ex);
        }
    }

    private static void UnpatchDrawIfIdle(long nowMs)
    {
        if (!_drawPatched || current.Owner != 0 || nowMs - _lastDrawNeededMs < DrawPatchIdleUnpatchMs)
            return;
        UnpatchDraw();
    }

    private static void UnpatchDraw()
    {
        if (!_drawPatched || _harmony == null || _drawMeshCore == null || _observeMethod == null)
            return;
        try
        {
            _harmony.Unpatch(_drawMeshCore, _observeMethod);
            _drawPatched = false;
        }
        catch (Exception ex)
        {
            Warn(ex);
        }
    }

    // Retain Verse's component iteration, exception handling and other patches.
    private static IEnumerable<CodeInstruction> Wrap(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        bool isGameUpdate = original.Name == nameof(GameComponentUtility.GameComponentUpdate);
        bool update = original.Name == nameof(MapComponentUtility.MapComponentUpdate);
        var target = isGameUpdate
            ? AccessTools.DeclaredMethod(typeof(GameComponent), nameof(GameComponent.GameComponentUpdate))
            : AccessTools.DeclaredMethod(typeof(MapComponent),
                update ? nameof(MapComponent.MapComponentUpdate) : nameof(MapComponent.MapComponentDraw));
        var replacement = AccessTools.DeclaredMethod(
            typeof(MapDrawRelay),
            isGameUpdate ? nameof(GameUpdate) : (update ? nameof(Update) : nameof(Draw)));
        var code = instructions.ToList();
        var calls = code.Where(c => c.Calls(target)).ToList();
        if (calls.Count != 1)
        {
            Log.WarningOnce($"[RimCoop.ModCompat] Skipped map draw scope for changed {original.Name}", isGameUpdate ? 7841025 : (update ? 7841023 : 7841024));
            return code;
        }
        calls[0].opcode = OpCodes.Call;
        calls[0].operand = replacement;
        return code;
    }

    internal static void Update(MapComponent component) => Invoke(component, MapDrawFrame.Update);
    private static void Draw(MapComponent component) => Invoke(component, MapDrawFrame.Draw);

    internal static void GameUpdate(GameComponent component)
    {
        var outer = current;
        try
        {
            try { current = BeginForType(Find.CurrentMap, component.GetType(), MapDrawFrame.GameUpdate); }
            catch (Exception ex)
            {
                current = default;
                Warn(ex);
            }
            component.GameComponentUpdate();
            ReplayUnmatchedDraws();
        }
        finally { current = outer; }
    }

    internal static ulong Owner(Type type)
    {
        if (Owners.TryGetValue(type, out var id)) return id;
        return Owners[type] = type.Assembly != typeof(MapDrawRelay).Assembly && ThingScribeSerializer.IsNonCoreModType(type)
            ? MapDrawResources.Token(type.Assembly.GetName().Name ?? "", type.FullName ?? type.Name) : 0;
    }

    private static Scope Begin(MapComponent component, ushort channel) =>
        BeginForType(component.map, component.GetType(), channel);

    private static Scope BeginForType(Map? map, Type compType, ushort channel)
    {
        if (!enabled || (!RimCoopSession.IsHost && !RimCoopSession.IsMirrorClient) || !UnityData.IsInMainThread)
            return default;
        long now = Environment.TickCount64;
        if (map == null || map.Disposed || map != Find.CurrentMap || !WorldRendererUtility.DrawingMap)
        {
            UnpatchDrawIfIdle(now);
            return default;
        }
        Scope scope = default;
        if (RimCoopSession.IsHost)
        {
            if (RimCoopSession.AuthenticatedPeerCount == 0 || MirrorSyncRuntime.IsApplyingRemote)
            {
                UnpatchDrawIfIdle(now);
                return default;
            }
            var publisher = MirrorSyncRuntime.HostPublisher.MapVisuals;
            scope.Sender = publisher.Draws.Begin(map, channel, RealTime.frameCount, now);
            if (scope.Sender == null || publisher.Owns(compType))
            {
                UnpatchDrawIfIdle(now);
                return default;
            }
        }
        else
        {
            if (!MirrorWorldBootstrap.IsMirrorWorldReady)
            {
                UnpatchDrawIfIdle(now);
                return default;
            }
            scope.Player = MirrorSyncRuntime.ClientApplier.MapVisuals.Draws.Active(map, channel, now);
            if (scope.Player == null)
            {
                UnpatchDrawIfIdle(now);
                return default;
            }
        }
        scope.Owner = Owner(compType);
        if (scope.Owner == 0 || (scope.Player != null && !scope.Player.HasOwner(scope.Owner)))
        {
            UnpatchDrawIfIdle(now);
            return default;
        }
        EnsureDrawPatched(now);
        return scope;
    }

    private static void Invoke(MapComponent component, ushort channel)
    {
        var outer = current;
        try
        {
            try { current = Begin(component, channel); }
            catch (Exception ex)
            {
                current = default;
                Warn(ex);
            }
            if (channel == MapDrawFrame.Update) component.MapComponentUpdate();
            else component.MapComponentDraw();
            ReplayUnmatchedDraws();
        }
        finally { current = outer; }
    }

    private static void ReplayUnmatchedDraws()
    {
        if (current.Player is not { } player)
            return;

        var scope = current;
        current = default;
        var draws = player.Commands;
        for (int i = 0; i < draws.Length; i++)
        {
            if (draws[i].Owner != scope.Owner || (scope.Matched & (1UL << i)) != 0) continue;
            try
            {
                if (!(resources ??= new()).Replay(draws[i]))
                    Log.WarningOnce("[RimCoop.ModCompat] Map draw skipped an unavailable local resource", 7841022);
            }
            catch (Exception ex) { Warn(ex); }
        }
    }

    // This is observational only. A failed lookup never cancels native drawing.
    private static void Observe(Mesh __0, Matrix4x4 __1, Material __2, int __3, int __4,
        MaterialPropertyBlock? __5, int __6)
    {
        if (current.Owner == 0 || __3 != 0 || __4 != 0 || __0 == null || __2 == null) return;
        try
        {
            if (current.Sender?.Commands.Count >= MapDrawFrame.Limit) return;
            if (!(resources ??= new()).Capture(current.Owner, __0, __1, __2, __5, __6, out var draw)) return;
            if (current.Sender is { } sender) sender.Commands.Add(draw);
            else if (current.Player is { } player) current.Matched = player.Match(draw, current.Matched);
        }
        catch (Exception ex) { Warn(ex); }
    }

    private static void Warn(Exception ex) =>
        Log.WarningOnce($"[RimCoop.ModCompat] Map draw fallback: {ex.GetBaseException().Message}", 7841021);
}
