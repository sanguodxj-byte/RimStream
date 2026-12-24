using System.Reflection;
using System.Text;
using Verse;

namespace RimCoop.Commands;

// Only a local provider can create draw callbacks. The prompt carries data, never a delegate.
internal static class TargetVisualBridge
{
    internal sealed record Preview(Action<LocalTargetInfo> Highlight, Action<LocalTargetInfo> Update,
        Action<LocalTargetInfo> Label, Func<LocalTargetInfo, bool>? Validate = null, Action? Stop = null);

    internal abstract class Provider(ushort channel, Assembly assembly)
    {
        internal ushort Channel { get; } = channel;
        internal Assembly Assembly { get; } = assembly;
        internal abstract TargetVisualHint? Capture(Delegate action, Pawn caster);
        internal abstract Preview? Resolve(TargetVisualHint hint, Pawn caster, Map map);
        internal virtual Action<LocalTargetInfo>? HostPreview(Delegate action, TargetVisualHint hint, Pawn caster, Map map) => null;
        internal virtual Action? HostPreviewStop(Delegate action, TargetVisualHint hint, Pawn caster, Map map) => null;
    }

    private static readonly Dictionary<ushort, Provider> Channels = new();
    private static readonly Dictionary<Assembly, List<Provider>> Providers = new();

    internal static bool Register(Provider provider)
    {
        if (provider.Channel == 0 || !Channels.TryAdd(provider.Channel, provider)) return false;
        if (!Providers.TryGetValue(provider.Assembly, out var group))
            Providers[provider.Assembly] = group = new();
        group.Add(provider);
        return true;
    }

    internal static void Unregister(Provider provider)
    {
        if (!Channels.TryGetValue(provider.Channel, out var bound) || !ReferenceEquals(bound, provider)) return;
        Channels.Remove(provider.Channel);
        var group = Providers[provider.Assembly];
        group.Remove(provider);
        if (group.Count == 0) Providers.Remove(provider.Assembly);
    }

    internal static TargetVisualHint? Capture(Delegate? action, Pawn? caster)
    {
        if (caster == null || action?.Method.DeclaringType is not { } owner ||
            !Providers.TryGetValue(owner.Assembly, out var group)) return null;
        TargetVisualHint? match = null;
        foreach (var provider in group)
        {
            try
            {
                var hint = provider.Capture(action, caster);
                if (hint == null || hint.Channel != provider.Channel || string.IsNullOrEmpty(hint.Definition) ||
                    Encoding.UTF8.GetByteCount(hint.Definition) > 128 || hint.StartX < -1 || hint.StartZ < -1 ||
                    (hint.StartX == -1) != (hint.StartZ == -1)) continue;
                if (match != null) return null;
                match = hint;
            }
            catch (Exception ex) { Warn(provider.Channel, ex); }
        }
        return match;
    }

    internal static Preview? Resolve(TargetVisualHint? hint, Pawn? caster, Map map)
    {
        if (hint == null || caster == null || !caster.Spawned || caster.Map != map ||
            !Channels.TryGetValue(hint.Channel, out var provider)) return null;
        try { return provider.Resolve(hint, caster, map); }
        catch (Exception ex) { Warn(provider.Channel, ex); return null; }
    }

    internal static Action<LocalTargetInfo>? BindHostPreview(Delegate? action, TargetVisualHint? hint, Pawn? caster, Map? map)
    {
        if (action == null || hint == null || caster == null || map == null ||
            !Channels.TryGetValue(hint.Channel, out var provider) ||
            action.Method.DeclaringType?.Assembly != provider.Assembly) return null;
        try { return provider.HostPreview(action, hint, caster, map); }
        catch (Exception ex) { Warn(hint.Channel, ex); return null; }
    }

    internal static Action? BindHostPreviewStop(Delegate? action, TargetVisualHint? hint, Pawn? caster, Map? map)
    {
        if (action == null || hint == null || caster == null || map == null ||
            !Channels.TryGetValue(hint.Channel, out var provider) ||
            action.Method.DeclaringType?.Assembly != provider.Assembly) return null;
        try { return provider.HostPreviewStop(action, hint, caster, map); }
        catch (Exception ex) { Warn(hint.Channel, ex); return null; }
    }

    internal static void Warn(ushort channel, Exception ex) =>
        Log.WarningOnce($"[RimCoop.ModCompat] Skipping target preview {channel}: {ex.GetBaseException().Message}",
            HashCode.Combine(typeof(TargetVisualBridge), channel));
}
