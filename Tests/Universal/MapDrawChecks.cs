using System.Runtime.CompilerServices;
using HarmonyLib;
using RimCoop.Sync;
using UnityEngine;
using Verse;

internal static class MapDrawChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run(Action<string, Action> run)
    {
        run("MapDraw_Real17HooksAndNativePassthrough", Hooks);
        run("MapDraw_AffineAtlasAndProperties", Atlas);
        run("MapDraw_AdapterFailureReleasesOwnership", Fallback);
        run("MapDraw_KeyDeltaLossAndStop", Loss);
        run("MapDraw_ValidationAndAtomicity", Bounds);
        run("MapDraw_MapPhaseAndLocalMultiplicity", Ownership);
    }

    private sealed class RenamedEffect(Map map) : MapComponent(map)
    {
        public int Updates, Draws;
        public override void MapComponentUpdate() => Updates++;
        public override void MapComponentDraw() => Draws++;
    }

    private sealed class RenamedGameEffect : GameComponent
    {
        public int Updates;
        public override void GameComponentUpdate() => Updates++;
    }

    private static Map Bare() => (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
    private static MapDraw Example(float x = 9) => new(MapDrawRelay.Owner(typeof(RenamedEffect)),
        MapDrawResources.Token("mod", "FX/Puff"), 1, 2, 3000,
        Matrix4x4.TRS(new(x, 1, 6), Quaternion.AngleAxis(90, Vector3.up), new(-2, 1, 4)),
        new(1.2f, 0.5f, 0, 0.9f), new(0.25f, 0.5f, 0.5f, 0));
    private static MapVisualFrame Frame(byte[] body, long seq = 1) =>
        new(7, 3, 50, seq, MapDrawFrame.Update, MapDrawFrame.Version, body);

    private static int observed;
    private static void CountSubmission() => observed++;

    private static void Hooks()
    {
        var harmony = new Harmony("rimcoop.tests.mapdraw");
        try
        {
            MapDrawRelay.Install(harmony);
            foreach (var name in new[] { "MapComponentUpdate", "MapComponentOnDraw" })
                Check(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(MapComponentUtility), name))?
                    .Transpilers.Any(p => p.owner == harmony.Id) == true, "Missing scope " + name);
            Check(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(GameComponentUtility), "GameComponentUpdate"))?
                .Transpilers.Any(p => p.owner == harmony.Id) == true, "Missing scope GameComponentUpdate");
            var drawMeshCore = AccessTools.DeclaredMethod(typeof(Graphics), "DrawMeshCore");
            var observeMethod = AccessTools.DeclaredMethod(typeof(MapDrawRelay), "Observe");
            bool HasRelayPrefix() => Harmony.GetPatchInfo(drawMeshCore)?
                .Prefixes.Any(p => p.owner == harmony.Id && p.PatchMethod == observeMethod) == true;
            Check(!HasRelayPrefix(), "Idle install should not hook DrawMeshCore");
            var ensurePatched = AccessTools.DeclaredMethod(typeof(MapDrawRelay), "EnsureDrawPatched", [typeof(long)]);
            var unpatchIfIdle = AccessTools.DeclaredMethod(typeof(MapDrawRelay), "UnpatchDrawIfIdle", [typeof(long)]);
            Check(ensurePatched != null && unpatchIfIdle != null, "Missing lazy-patch helpers");
            long now = Environment.TickCount64;
            ensurePatched!.Invoke(null, [now]);
            Check(HasRelayPrefix(), "Active lazy-patch missing submission hook");
            harmony.Patch(drawMeshCore,
                prefix: new HarmonyMethod(typeof(MapDrawChecks), nameof(CountSubmission)));
            observed = 0;
            Graphics.DrawMesh(null!, Matrix4x4.identity, (Material)null!, 0);
            Graphics.DrawMesh(null!, Matrix4x4.identity, (Material)null!, 0, null, 0, new MaterialPropertyBlock());
            Check(observed == 2, "Standard or MPB draw missed the hook");
            unpatchIfIdle!.Invoke(null, [now + 1000]);
            Check(HasRelayPrefix(), "Lazy-patch unpatched before idle timeout");
            unpatchIfIdle.Invoke(null, [now + 2500]);
            Check(!HasRelayPrefix(), "Idle unpatch did not remove submission hook");
            ensurePatched.Invoke(null, [now + 3000]);
            Check(HasRelayPrefix(), "Re-patch after idle unpatch failed");
            MapDrawRelay.ResetResources();
            if (UnityData.IsInMainThread)
                Check(!HasRelayPrefix(), "ResetResources did not remove submission hook");
            var map = Bare();
            var component = new RenamedEffect(map);
            map.components = [component];
            MapComponentUtility.MapComponentUpdate(map);
            MapComponentUtility.MapComponentOnDraw(map);
            Check(component.Updates == 1 && component.Draws == 1, "Native callbacks not preserved");
            var prevGame = Current.Game;
            try
            {
                var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
                var gameComp = new RenamedGameEffect();
                game.components = [gameComp];
                Current.Game = game;
                GameComponentUtility.GameComponentUpdate();
                Check(gameComp.Updates == 1, "Native GameComponentUpdate callback not preserved");
            }
            finally { Current.Game = prevGame; }
            Check(MapDrawRelay.Owner(typeof(MapComponent)) == 0 && MapDrawRelay.Owner(component.GetType()) != 0,
                "Core/type guard");
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    private sealed class ChangedRenderer(Map map) : MapComponent(map)
    {
        public List<int> effects = [1];
    }

    private sealed class Fragile() : MapVisualAdapter(58900, 1, typeof(ChangedRenderer), "effects")
    {
        protected override bool Write(BinaryWriter writer, object item)
        {
            if ((int)item < 0) throw new InvalidOperationException("Updated effect schema");
            writer.Write((int)item);
            return true;
        }
        internal override MapVisualPlayback Create(Map map, MapComponent component) => throw new NotSupportedException();
    }

    private static void Fallback()
    {
        var component = new ChangedRenderer(Bare());
        var adapter = new Fragile();
        MapVisualRegistry.Register(adapter);
        var publisher = new MapVisualPublisher();
        Check(publisher.Owns(component.GetType()) && publisher.Sample(adapter, component, 7, 3, 40, 10) != null, "No owner");
        component.effects[0] = -1;
        var stop = publisher.Sample(adapter, component, 7, 3, 45, 70);
        Check(!publisher.Owns(component.GetType()) && stop != null && MapVisualFrame.TryRead(stop, 7, out var frame) &&
            frame.Body.Length == 2, "Old state not retired on failure");
        publisher.Reset(true);
        Check(publisher.Owns(component.GetType()), "Failure leaked across sessions");
    }

    private static void Atlas()
    {
        var original = Example().Transform;
        var matrix = original;
        var st = new Vector4(2, 1, 0.5f, 0);
        Check(MapDrawResources.FlattenQuad(
            [new(0, 0, 1), new(0, 0, 3), new(1, 0, 3), new(1, 0, 1)],
            [new(0.5f, 0), new(0.5f, 0.5f), new(0.25f, 0.5f), new(0.25f, 0)],
            [0, 1, 2, 0, 2, 3], ref matrix, ref st), "Rejected atlas cell");
        Check((matrix.MultiplyPoint3x4(new(-0.5f, 0, -0.5f)) -
            original.MultiplyPoint3x4(new(0, 0, 1))).magnitude < 0.001f &&
            (matrix.MultiplyPoint3x4(new(0.5f, 0, 0.5f)) -
            original.MultiplyPoint3x4(new(1, 0, 3))).magnitude < 0.001f, "Basis or translation lost");
        Check(st.x == -0.5f && st.y == 0.5f && st.z == 1.5f, "UV flip lost");
        var block = new MaterialPropertyBlock();
        block.SetColor("_Color", new Color(1, 0, 0, 0.3f));
        block.SetVector("_MainTex_ST", new(1, 1, 0, 0));
        var color = Color.white;
        Texture texture = null!;
        Check(MapDrawResources.ReadProperties(block, ref color, ref st, ref texture) &&
            color.a == 0.3f && st.x == 1, "Property override dropped");
        block.SetFloat("_Unknown", 1);
        Check(!MapDrawResources.ReadProperties(block, ref color, ref st, ref texture), "Unsupported property accepted");
    }

    private static void Loss()
    {
        var sender = new MapDrawSender();
        long sequence = 0;
        MapVisualFrame Send(long time)
        {
            var data = sender.Sample(7, 3, 50, MapDrawFrame.Update, ref sequence, time);
            if (data == null || !MapVisualFrame.TryRead(data, 7, out var frame)) throw new Exception("No frame");
            return frame;
        }
        sender.Commands.Add(Example());
        var player = new MapDrawPlayer();
        var first = Send(0);
        Check(player.Apply(first, 0), "First frame");
        for (int j = 0; j < MapDraw.Floats; j++)
            Check(player.Commands[0].Value(j) == Example().Value(j), "Lost transform or UV");
        sender.Commands[0] = Example(11);
        var lost = Send(50);
        sender.Commands[0] = Example(12);
        var delta = Send(100);
        Check(delta.Body.Length < first.Body.Length && player.Apply(delta, 100) &&
            player.Commands[0].Transform.m03 == 12 && !player.Apply(lost, 110), "Loss or stale delta");
        var late = new MapDrawPlayer();
        Check(!late.Apply(delta, 100), "Delta applied without keyframe");
        var key = Send(500);
        Check(late.Apply(key, 500), "Keyframe recovery");
        sender.Commands[0] = Example(13);
        var next = Send(550);
        Check(!player.Apply(next, 550) && late.Apply(next, 550), "Wrong baseline accepted");
        sender.Force = true;
        Check(player.Apply(Send(600), 600), "Snapshot recovery");
        sender.Commands.Clear();
        var lostStop = Send(650);
        Check(player.Apply(Send(1150), 1150) && !player.Apply(lostStop, 1200) &&
            player.Commands.Length == 0, "Stop retry");
        Send(1650);
        Check(sender.Sample(7, 3, 50, MapDrawFrame.Update, ref sequence, 2300) == null, "Idle traffic");
    }

    private static void Bounds()
    {
        var body = MapDrawFrame.Encode([Example(), Example(6)], 0, []);
        var player = new MapDrawPlayer();
        Check(player.Apply(Frame(body), 10), "Valid frame rejected");
        for (int i = 0; i < body.Length; i++)
            Check(!player.Apply(Frame(body[..i], 2), 20), "Truncation accepted");
        Check(!player.Apply(Frame([.. body, 0], 2), 20), "Trailing bytes");
        var invalid = body.ToArray();
        BitConverter.GetBytes(float.NaN).CopyTo(invalid, invalid.Length - 4);
        Check(!player.Apply(Frame(invalid, 2), 20) && player.LastSeen == 10 &&
            player.Commands[1].Transform.m03 == 6, "Partial frame leaked");
        Check(!player.Apply(Frame([MapDrawFrame.Limit + 1, 0], 2), 20), "Oversize accepted");
        Check(!(Example() with { Shader = 255 }).Valid() && !(Example() with { Queue = 99999 }).Valid(), "Resource bounds");
        var delta = MapDrawFrame.Encode([Example(), Example(6)], 1, player.Commands);
        delta[13] = 255;
        Check(!player.Apply(Frame(delta, 2), 20), "Reserved mask bits");
        Check(new MapVisualReceiver().Receive((Frame(body) with { Version = 99 }).Encode(), 7, 10), "Future version");
    }

    private static void Ownership()
    {
        var receiver = new MapDrawReceiver();
        var map = Bare();
        var frame = Frame(MapDrawFrame.Encode([Example(), Example()], 0, []));
        Check(receiver.Receive(map, frame, 10), "Receive");
        var player = receiver.Active(map, MapDrawFrame.Update, 11)!;
        Check(receiver.Active(Bare(), MapDrawFrame.Update, 11) == null &&
            receiver.Active(map, MapDrawFrame.Draw, 11) == null, "Cross-map or phase leak");
        ulong matched = player.Match(Example(), 0);
        Check(matched == 1 && player.Match(Example(), matched) == 3 &&
            player.Match(Example(20), matched) == matched &&
            player.Match(Example() with { Owner = 123 }, matched) == matched, "Native match multiplicity");
        Check(receiver.Active(map, MapDrawFrame.Update, 1260) == null, "Stale frame replayed");
        receiver.Reset();
        Check(receiver.Active(map, MapDrawFrame.Update, 11) == null, "Session leak");
    }
}
