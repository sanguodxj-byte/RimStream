using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using RimCoop.Sync;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Operation identity is derived independently on both ends. Only host-created
/// delegates are ever called. A zero key means the display label must be unique.
/// </summary>
internal static class IntentIdentity
{
    private static readonly Dictionary<Type, FieldInfo[]> ClosureFields = new();
    internal static long Language => LanguageKey(
        LanguageDatabase.activeLanguage?.folderName,
        IsDevPseudoTranslationActive());

    internal static bool IsDevPseudoTranslationActive() =>
        Prefs.DevMode &&
        LanguageDatabase.activeLanguage != null &&
        LanguageDatabase.defaultLanguage != null &&
        !ReferenceEquals(LanguageDatabase.activeLanguage, LanguageDatabase.defaultLanguage);

    internal static long LanguageKey(string? name, bool devPseudoTranslation = false) =>
        string.IsNullOrEmpty(name)
            ? 0
            : unchecked((long)SyncPerfTuning.ComputeFnv1a64(devPseudoTranslation ? $"{name}#devpseudo" : name));

    internal static bool Translated(long source, long local) => source != 0 && local != 0 && source != local;

    private static readonly Dictionary<Type, FieldInfo?> DirectDefinitions = new();

    internal static long CommandKey(Command cmd) => cmd switch
    {
        Command_Action c => CallbackKey(c.action, null, false),
        Command_Toggle c => CallbackKey(c.toggleAction, null, false),
        Command_Target c => CallbackKey(c.action, null, false),
        _ => DirectDefinitionKey(cmd)
    };

    // Custom Command subclasses may implement ProcessInput directly, without a delegate.
    // A single Def slot is stable across translations, unlike the localized button label.
    private static long DirectDefinitionKey(Command cmd)
    {
        var type = cmd.GetType();
        if (!ThingScribeSerializer.IsNonCoreModType(type)) return 0;
        if (!DirectDefinitions.TryGetValue(type, out var slot))
        {
            var slots = type.GetFields(BindingFlags.Instance | BindingFlags.Public)
                .Where(f => f.DeclaringType?.Assembly != typeof(Command).Assembly &&
                    typeof(Def).IsAssignableFrom(f.FieldType)).Take(2).ToArray();
            DirectDefinitions[type] = slot = slots.Length == 1 ? slots[0] : null;
        }
        if (slot?.GetValue(cmd) is not Def { defName: { Length: > 0 } } def) return 0;
        return unchecked((long)SyncPerfTuning.ComputeFnv1a64(
            $"{type.FullName}|{slot.Name}|{def.GetType().FullName}|{def.defName}"));
    }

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

    internal static FloatMenuOption? MatchOption(
        IEnumerable<FloatMenuOption> options,
        string label,
        long key,
        long language,
        int optionIndex = -1)
    {
        FloatMenuOption? exact = null, keyed = null, exactAtIndex = null;
        int exactCount = 0, keyCount = 0, idx = 0;
        foreach (var opt in options)
        {
            int curIdx = idx++;
            if (opt == null || (key != 0 && OptionKey(opt) != key)) continue;
            keyed = opt;
            keyCount++;
            if (!string.Equals(opt.Label, label, StringComparison.Ordinal)) continue;
            exact = opt;
            exactCount++;
            if (curIdx == optionIndex)
                exactAtIndex = opt;
        }
        if (exactCount != 0)
            return exactCount == 1 ? exact : exactAtIndex;
        return key != 0 && keyCount == 1 && Translated(language, Language) ? keyed : null;
    }
}
