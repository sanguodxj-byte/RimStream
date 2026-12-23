using System.Collections;
using System.Reflection;
using System.Text;
using Verse;

namespace RimCoop.Commands;

// The client can propose a draft only. Identity, owner, price and learned
// abilities are resolved by the host, never deserialized from a client graph.
internal sealed class ManaRecipeCodec
{
    private const BindingFlags AllStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static MethodInfo Static(Type type, string name, params Type[] args) =>
        type.GetMethod(name, AllStatic, null, args, null) ?? throw new MissingMethodException(type.FullName, name);

    private readonly Type recipe, link;
    private readonly FieldInfo tier, speed, words, links, affinity, form, look, focus, n, rider, style, values;
    private readonly MethodInfo own, allowed, looks, styles, dial;

    internal ManaRecipeCodec(Type recipe)
    {
        this.recipe = recipe;
        var api = recipe.Assembly.GetType("ManaOdyssey.Forge.Spellforge", true)!;
        link = recipe.Assembly.GetType("ManaOdyssey.Forge.SpellLink", true)!;
        static FieldInfo Field(Type t, string key) => t.GetField(key) ?? throw new MissingFieldException(t.FullName, key);
        tier = Field(recipe, "tier");
        speed = Field(recipe, "speed");
        words = Field(recipe, "words");
        links = Field(recipe, "links");
        affinity = Field(link, "affinity");
        form = Field(link, "form");
        look = Field(link, "look");
        focus = Field(link, "focus");
        n = Field(link, "n");
        rider = Field(link, "rider");
        style = Field(link, "style");
        own = Static(api, "Own", typeof(Pawn));
        allowed = Static(api, "FormAllowed", form.FieldType, typeof(int), typeof(int));
        looks = Static(api, "LooksOf", typeof(string), form.FieldType);
        styles = Static(api, "StyleCount", link, typeof(int));
        dial = Static(api, "DialOf", link, typeof(int));
        values = Field(dial.ReturnType, "values");
    }

    internal byte[] Encode(object draft)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer, Utf8);
        w.Write((int)tier.GetValue(draft)!);
        w.Write((int)speed.GetValue(draft)!);
        if (words.GetValue(draft) is not IList { Count: 3 } names ||
            links.GetValue(draft) is not IList { Count: >= 1 and <= 3 } chain) throw new InvalidDataException();
        foreach (string? word in names) w.Write(word ?? "");
        w.Write((byte)chain.Count);
        foreach (var item in chain)
        {
            w.Write((string?)affinity.GetValue(item) ?? "");
            w.Write(Convert.ToByte(form.GetValue(item)));
            w.Write((string?)look.GetValue(item) ?? "");
            w.Write((int)focus.GetValue(item)!);
            w.Write((int)n.GetValue(item)!);
            w.Write((int)rider.GetValue(item)!);
            w.Write((int)style.GetValue(item)!);
        }
        return buffer.ToArray();
    }

    internal string Fingerprint(object draft) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encode(draft)));

    internal object? Decode(string payload)
    {
        if (payload.Length is 0 or > 4096) return null;
        try
        {
            using var buffer = new MemoryStream(Convert.FromBase64String(payload), false);
            using var r = new BinaryReader(buffer, Utf8);
            int level = r.ReadInt32(), pace = r.ReadInt32();
            if (level is < 0 or > 6 || pace is < -2 or > 2) return null;
            object draft = Activator.CreateInstance(recipe)!;
            tier.SetValue(draft, level);
            speed.SetValue(draft, pace);
            var names = (IList)words.GetValue(draft)!;
            for (int i = 0; i < 3; i++)
            {
                string word = r.ReadString();
                if (word.Length > 128 || word.Any(char.IsControl) || word.Contains('<') || word.Contains('>')) return null;
                names[i] = word.Length == 0 ? null : word;
            }
            var chain = (IList)links.GetValue(draft)!;
            int count = r.ReadByte();
            if (count is < 1 or > 3) return null;
            for (int i = 0; i < count; i++)
            {
                object item = Activator.CreateInstance(link)!;
                string a = r.ReadString();
                object shape = Enum.ToObject(form.FieldType, r.ReadByte());
                string visual = r.ReadString();
                int size = r.ReadInt32(), dialIndex = r.ReadInt32(), extra = r.ReadInt32(), variant = r.ReadInt32();
                if (a.Length is 0 or > 160 || visual.Length is 0 or > 256 || !Enum.IsDefined(form.FieldType, shape) ||
                    size is < -2 or > 2 || dialIndex is < 0 or > 9 || extra is < 0 or > 2 || variant is < 0 or > 3 ||
                    allowed.Invoke(null, [shape, i, count]) is not true) return null;
                affinity.SetValue(item, a);
                form.SetValue(item, shape);
                look.SetValue(item, visual);
                focus.SetValue(item, size);
                n.SetValue(item, dialIndex);
                rider.SetValue(item, extra);
                style.SetValue(item, variant);
                chain.Add(item);
            }
            return buffer.Position == buffer.Length ? draft : null;
        }
        catch (Exception ex) when (ex is IOException or FormatException or DecoderFallbackException) { return null; }
    }

    internal bool Allowed(Pawn pawn, object draft, Func<Def, bool> supported)
    {
        var affinities = (IList)own.Invoke(null, [pawn])!;
        var chain = (IList)links.GetValue(draft)!;
        for (int i = 0; i < chain.Count; i++)
        {
            var item = chain[i]!;
            var a = (string)affinity.GetValue(item)!;
            if (!affinities.Contains(a) ||
                (int)style.GetValue(item)! >= Math.Max(1, (int)styles.Invoke(null, [item, i])!) ||
                (int)n.GetValue(item)! >= ((int[])values.GetValue(dial.Invoke(null, [item, i]))!).Length)
                return false;
            var visual = (string)look.GetValue(item)!;
            if (!((IEnumerable)looks.Invoke(null, [a, form.GetValue(item)])!).Cast<Def>()
                .Any(d => d.defName == visual && supported(d))) return false;
        }
        return true;
    }
}
