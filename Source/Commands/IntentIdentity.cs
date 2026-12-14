using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using RimStream.Sync;
using Verse;

namespace RimStream.Commands;

/// <summary>
/// Operation identity is derived independently on both ends. Only host-created
/// delegates are ever called. A zero key means the display label must be unique.
/// </summary>
internal static class IntentIdentity
{
    private static readonly Dictionary<Type, FieldInfo[]> ClosureFields = new();
    internal static long Language => LanguageKey(LanguageDatabase.activeLanguage?.folderName);
    internal static long LanguageKey(string? name) =>
        string.IsNullOrEmpty(name) ? 0 : unchecked((long)SyncPerfTuning.ComputeFnv1a64(name));
    internal static bool Translated(long source, long local) => source != 0 && local != 0 && source != local;

    internal static long CommandKey(Command cmd) => CallbackKey(cmd switch
    {
        Command_Action c => c.action,
        Command_Toggle c => c.toggleAction,
        Command_Target c => c.action,
        _ => null
    }, null, false);

    internal static long OptionKey(FloatMenuOption opt) => CallbackKey(opt.action, opt.revalidateClickTarget, true);

    private static long CallbackKey(Delegate? callback, Thing? target, bool includeEntity)
    {
        if (callback == null) return 0;
        try
        {
            MethodInfo method = callback.Method;
            if (method.DeclaringType == null || callback.GetInvocationList().Length != 1) return 0;
            var key = new StringBuilder(method.DeclaringType.Assembly.GetName().Name)
                .Append('|').Append(UniversalRelayCodec.BuildMethodKey(method));
            if (target != null) key.Append("|target=").Append(target.thingIDNumber);
            var closure = callback.Target;
            if (closure != null && closure.GetType().IsDefined(typeof(CompilerGeneratedAttribute), false))
            {
                var type = closure.GetType();
                if (!ClosureFields.TryGetValue(type, out var fields))
                    ClosureFields[type] = fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
                foreach (var field in fields)
                {
                    // Avoid localized text, transient counters and object hash codes.
                    object? value = field.GetValue(closure);
                    string? discriminator = value switch
                    {
                        Def def => def.GetType().FullName + "/" + def.defName,
                        Designator designator => designator.GetType().FullName,
                        Thing thing when includeEntity => thing.thingIDNumber.ToString(CultureInfo.InvariantCulture),
                        Enum e => e.ToString("D"),
                        int n => n.ToString(CultureInfo.InvariantCulture),
                        _ => null
                    };
                    if (discriminator != null)
                        key.Append('|').Append(field.Name).Append('=').Append(discriminator);
                }
            }
            return unchecked((long)SyncPerfTuning.ComputeFnv1a64(key.ToString()));
        }
        catch { return 0; }
    }

    internal static FloatMenuOption? MatchOption(IEnumerable<FloatMenuOption> options, string label, long key, long language)
    {
        FloatMenuOption? exact = null, keyed = null;
        int exactCount = 0, keyCount = 0;
        foreach (var opt in options)
        {
            if (opt == null || (key != 0 && OptionKey(opt) != key)) continue;
            keyed = opt;
            keyCount++;
            if (!string.Equals(opt.Label, label, StringComparison.Ordinal)) continue;
            exact = opt;
            exactCount++;
        }
        if (exactCount != 0) return exactCount == 1 ? exact : null;
        return key != 0 && keyCount == 1 && Translated(language, Language) ? keyed : null;
    }
}
