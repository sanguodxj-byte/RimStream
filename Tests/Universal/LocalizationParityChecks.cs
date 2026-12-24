using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimCoop.UniversalTests;

internal static class LocalizationParityChecks
{
    private static readonly string[] RequiredKeyedLanguages =
    [
        "English",
        "ChineseSimplified",
        "ChineseTraditional"
    ];

    private static readonly string[] RequiredDefInjectedLanguages =
    [
        "English",
        "ChineseSimplified",
        "ChineseTraditional"
    ];

    private static readonly Regex PlaceholderRegex = new(
        @"(?<!\{)(?:\{\{)*\{(\d+)\}(?!\})",
        RegexOptions.Compiled);

    private static readonly Regex KeyReferenceRegex = new(
        @"""(RimCoop_[A-Za-z0-9_]+)""\s*\.\s*(?:Translate|CanTranslate)\b|" +
        @"\b(?:SafeTranslateFormat|DrawPolicyCheckbox|Loc|LocFmt)\s*\(\s*""(RimCoop_[A-Za-z0-9_]+)""",
        RegexOptions.Compiled);

    // Raw CJK Unified Ideographs in Source/UI code (allowing fullwidth coordinate delimiters in chat parser).
    private static readonly Regex CjkIdeographRegex = new(
        @"[\u3400-\u4DBF\u4E00-\u9FFF]",
        RegexOptions.Compiled);

    internal static void Run(Action<string, Action> run)
    {
        run("Localization_KeyedXmlParity_3Languages_322Keys", VerifyKeyedXmlAndPlaceholderParity);
        run("Localization_SourceKeyReferencesAndDefInjected_100PercentCovered", VerifySourceReferencesAndDefInjected);
        run("Localization_UiSource_ZeroRawCjkLiterals", VerifyZeroRawCjkInUiSource);
    }

    private static void VerifyKeyedXmlAndPlaceholderParity()
    {
        string repoRoot = LocateRepoRoot();
        var errors = new List<string>();
        var maps = LoadKeyedMaps(repoRoot, errors);

        if (maps.TryGetValue("English", out var en) && en.Count < 322)
            errors.Add($"Expected at least 322 keyed entries in English, found {en.Count}.");

        CheckPlaceholderParity(maps, errors);
        ThrowIfErrors(errors);
    }

    private static void VerifySourceReferencesAndDefInjected()
    {
        string repoRoot = LocateRepoRoot();
        var errors = new List<string>();
        var maps = LoadKeyedMaps(repoRoot, errors);
        CheckSourceKeyReferences(repoRoot, maps, errors);
        CheckDefInjectedParity(repoRoot, errors);
        ThrowIfErrors(errors);
    }

    private static void VerifyZeroRawCjkInUiSource()
    {
        string repoRoot = LocateRepoRoot();
        var errors = new List<string>();
        string uiDir = Path.Combine(repoRoot, "Source", "UI");
        if (!Directory.Exists(uiDir))
        {
            errors.Add($"Missing Source/UI directory: {uiDir}");
            ThrowIfErrors(errors);
            return;
        }

        foreach (string file in Directory.EnumerateFiles(uiDir, "*.cs", SearchOption.AllDirectories))
        {
            string stripped = StripComments(File.ReadAllText(file, Encoding.UTF8));
            string[] lines = stripped.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (CjkIdeographRegex.IsMatch(lines[i]))
                {
                    errors.Add($"Raw unlocalized CJK literal in {Path.GetRelativePath(repoRoot, file)}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        ThrowIfErrors(errors);
    }

    private static void ThrowIfErrors(List<string> errors)
    {
        if (errors.Count == 0)
            return;
        var sb = new StringBuilder();
        sb.AppendLine($"LocalizationParityChecks failed with {errors.Count} issue(s):");
        for (int i = 0; i < errors.Count; i++)
            sb.AppendLine($"  {i + 1}. {errors[i]}");
        throw new InvalidOperationException(sb.ToString());
    }

    private static string LocateRepoRoot()
    {
        string[] starts = [Directory.GetCurrentDirectory(), AppContext.BaseDirectory];
        foreach (string start in starts)
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "About", "About.xml")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "Languages", "English", "Keyed")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate RimCoop repository root.");
    }

    private static Dictionary<string, Dictionary<string, string>> LoadKeyedMaps(string repoRoot, List<string> errors)
    {
        var maps = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (string lang in RequiredKeyedLanguages)
        {
            string path = Path.Combine(repoRoot, "Languages", lang, "Keyed", "RimCoop.xml");
            if (!File.Exists(path))
            {
                errors.Add($"Missing keyed XML file: {path}");
                continue;
            }

            XDocument doc;
            try
            {
                string text = File.ReadAllText(path, new UTF8Encoding(false, true));
                doc = XDocument.Parse(text, LoadOptions.SetLineInfo);
            }
            catch (Exception ex)
            {
                errors.Add($"Invalid UTF-8/XML in {path}: {ex.Message}");
                continue;
            }

            if (doc.Root == null || doc.Root.Name.LocalName != "LanguageData")
            {
                errors.Add($"Expected <LanguageData> root in {path}");
                continue;
            }

            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var elem in doc.Root.Elements())
            {
                string key = elem.Name.LocalName;
                if (!dict.TryAdd(key, elem.Value))
                    errors.Add($"Duplicate keyed tag <{key}> in {path}");
            }
            maps[lang] = dict;
        }

        if (maps.TryGetValue("English", out var en))
        {
            foreach (string lang in RequiredKeyedLanguages)
            {
                if (lang == "English" || !maps.TryGetValue(lang, out var other)) continue;
                foreach (string missing in en.Keys.Except(other.Keys, StringComparer.Ordinal))
                    errors.Add($"Key <{missing}> present in English but missing in {lang}.");
                foreach (string extra in other.Keys.Except(en.Keys, StringComparer.Ordinal))
                    errors.Add($"Key <{extra}> present in {lang} but missing in English.");
            }
        }

        return maps;
    }

    private static void CheckPlaceholderParity(
        Dictionary<string, Dictionary<string, string>> maps,
        List<string> errors)
    {
        if (!maps.TryGetValue("English", out var en))
            return;

        foreach (var kvp in en)
        {
            var expected = ExtractPlaceholders(kvp.Value);
            foreach (string lang in RequiredKeyedLanguages)
            {
                if (lang == "English" || !maps.TryGetValue(lang, out var other)) continue;
                if (!other.TryGetValue(kvp.Key, out string? val)) continue;
                var actual = ExtractPlaceholders(val);
                if (!expected.SetEquals(actual))
                {
                    errors.Add(
                        $"Placeholder mismatch on <{kvp.Key}> in {lang}: " +
                        $"English=[{string.Join(",", expected.OrderBy(x => x))}], " +
                        $"{lang}=[{string.Join(",", actual.OrderBy(x => x))}].");
                }
            }
        }
    }

    private static HashSet<int> ExtractPlaceholders(string text)
    {
        var set = new HashSet<int>();
        foreach (Match m in PlaceholderRegex.Matches(text))
        {
            if (int.TryParse(m.Groups[1].Value, out int idx))
                set.Add(idx);
        }
        return set;
    }

    private static void CheckSourceKeyReferences(
        string repoRoot,
        Dictionary<string, Dictionary<string, string>> maps,
        List<string> errors)
    {
        string sourceDir = Path.Combine(repoRoot, "Source");
        var refs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*.cs", SearchOption.AllDirectories))
        {
            string stripped = StripComments(File.ReadAllText(file, Encoding.UTF8));
            foreach (Match m in KeyReferenceRegex.Matches(stripped))
            {
                string key = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                refs.TryAdd(key, Path.GetRelativePath(repoRoot, file));
            }
        }

        foreach (var kvp in refs)
        {
            foreach (string lang in RequiredKeyedLanguages)
            {
                if (maps.TryGetValue(lang, out var langMap) && !langMap.ContainsKey(kvp.Key))
                    errors.Add($"Referenced key <{kvp.Key}> ({kvp.Value}) missing in {lang}/Keyed/RimCoop.xml.");
            }
        }
    }

    private static void CheckDefInjectedParity(string repoRoot, List<string> errors)
    {
        string defsPath = Path.Combine(repoRoot, "Defs", "KeyBindingDefs", "RimCoop_KeyBindings.xml");
        var defsDoc = XDocument.Load(defsPath);
        var expectedTagsByType = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["KeyBindingCategoryDef"] = [],
            ["KeyBindingDef"] = []
        };

        foreach (var defEl in defsDoc.Root!.Elements())
        {
            string defType = defEl.Name.LocalName;
            string? defName = defEl.Element("defName")?.Value;
            if (string.IsNullOrWhiteSpace(defName) || !expectedTagsByType.TryGetValue(defType, out var list))
                continue;
            if (defEl.Element("label") != null)
                list.Add($"{defName}.label");
            if (defEl.Element("description") != null)
                list.Add($"{defName}.description");
        }

        foreach (string lang in RequiredDefInjectedLanguages)
        {
            foreach (var kvp in expectedTagsByType)
            {
                string path = Path.Combine(repoRoot, "Languages", lang, "DefInjected", kvp.Key, "RimCoop_KeyBindings.xml");
                if (!File.Exists(path))
                {
                    errors.Add($"Missing DefInjected file: {path}");
                    continue;
                }
                var doc = XDocument.Parse(File.ReadAllText(path, new UTF8Encoding(false, true)));
                var present = new HashSet<string>(doc.Root!.Elements().Select(e => e.Name.LocalName), StringComparer.Ordinal);
                foreach (string tag in kvp.Value)
                {
                    if (!present.Contains(tag))
                        errors.Add($"Missing <{tag}> in {path}");
                }
            }
        }
    }

    private static string StripComments(string code)
    {
        var sb = new StringBuilder(code.Length);
        bool inString = false;
        bool inVerbatim = false;
        bool inChar = false;
        bool inLineComment = false;
        bool inBlockComment = false;

        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            char next = i + 1 < code.Length ? code[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                    sb.Append('\n');
                }
                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }
                else if (c == '\n')
                {
                    sb.Append('\n');
                }
                continue;
            }

            if (inVerbatim)
            {
                sb.Append(c);
                if (c == '"')
                {
                    if (next == '"')
                    {
                        sb.Append(next);
                        i++;
                    }
                    else
                    {
                        inVerbatim = false;
                    }
                }
                continue;
            }

            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && next != '\0')
                {
                    sb.Append(next);
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (inChar)
            {
                sb.Append(c);
                if (c == '\\' && next != '\0')
                {
                    sb.Append(next);
                    i++;
                }
                else if (c == '\'')
                {
                    inChar = false;
                }
                continue;
            }

            if (c == '/' && next == '/')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (c == '@' && next == '"')
            {
                inVerbatim = true;
                sb.Append(c);
                sb.Append(next);
                i++;
                continue;
            }

            if (c == '$' && next == '@' && i + 2 < code.Length && code[i + 2] == '"')
            {
                inVerbatim = true;
                sb.Append("$@\"");
                i += 2;
                continue;
            }

            if (c == '"')
            {
                inString = true;
                sb.Append(c);
                continue;
            }

            if (c == '\'')
            {
                inChar = true;
                sb.Append(c);
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }
}
