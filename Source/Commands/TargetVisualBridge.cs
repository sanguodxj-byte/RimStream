using System.Reflection;
using System.Text;
using Verse;

namespace RimCoop.Commands;

// Only a local provider can create draw callbacks. The prompt carries data, never a delegate.
internal static class TargetVisualBridge
{
    internal sealed record Preview(Action<LocalTargetInfo> Highlight, Action<LocalTargetInfo> Update,
        Action<LocalTargetInfo> Label);

    internal abstract class Provider(ushort channel, Assembly assembly)
    {
        internal ushort Channel { get; } = channel;
        internal Assembly Assembly { get; } = assembly;
        internal abstract TargetVisualHint? Capture(Delegate action, Pawn caster);
        internal abstract Preview? Resolve(TargetVisualHint hint, Pawn caster, Map map);
    }

    private static readonly Dictionary<ushort, Provider> Channels = new();
    private static readonly Dictionary<Assembly, Provider> Providers = new();

    internal static bool Register(Provider provider)
    {
        if (provider.Channel == 0 || Channels.ContainsKey(provider.Channel) ||
            Providers.ContainsKey(provider.Assembly)) return false;
        Channels.Add(provider.Channel, provider);
        Providers.Add(provider.Assembly, provider);
        return true;
    }

    internal static TargetVisualHint? Capture(Delegate? action, Pawn? caster)
    {
        if (caster == null || action?.Method.DeclaringType is not { } owner ||
            !Providers.TryGetValue(owner.Assembly, out var provider)) return null;
        try
        {
            var hint = provider.Capture(action, caster);
            if (hint == null || hint.Channel != provider.Channel || string.IsNullOrEmpty(hint.Definition) ||
                Encoding.UTF8.GetByteCount(hint.Definition) > 128 || hint.StartX < -1 || hint.StartZ < -1 ||
                (hint.StartX == -1) != (hint.StartZ == -1)) return null;
            return hint;
        }
        catch (Exception ex) { Warn(provider.Channel, ex); return null; }
    }

    internal static Preview? Resolve(TargetVisualHint? hint, Pawn? caster, Map map)
    {
        if (hint == null || caster == null || !caster.Spawned || caster.Map != map ||
            !Channels.TryGetValue(hint.Channel, out var provider)) return null;
        try { return provider.Resolve(hint, caster, map); }
        catch (Exception ex) { Warn(provider.Channel, ex); return null; }
    }

    internal static void Warn(ushort channel, Exception ex) =>
        Log.WarningOnce($"[RimCoop.ModCompat] Skipping target preview {channel}: {ex.GetBaseException().Message}",
            HashCode.Combine(typeof(TargetVisualBridge), channel));
}
