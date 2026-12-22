using LudeonTK;
using RimCoop.Core;
using UnityEngine;
using Verse;

namespace RimCoop.UI;

internal sealed class Dialog_ModCapabilities : Window
{
    private readonly ModCapabilityScanner scanner = new();
    private readonly ModContentPack[] packs = LoadedModManager.RunningModsListForReading.ToArray();
    private readonly List<ModCapabilities> reports = new();
    private readonly List<(string Text, bool Header)> rows = new();
    private readonly string[] labels = ["RimCoop_CapRegistered".Translate(), "RimCoop_CapCandidate".Translate(),
        "RimCoop_CapReview".Translate()];
    private string filter = "";
    private bool reviewOnly;
    private Vector2 scroll;
    private const float Line = 26;

    [DebugAction("RimCoop", "Inspect mod capabilities", allowedGameStates = AllowedGameStates.Invalid)]
    private static void Open()
    {
        if (!Find.WindowStack.IsOpen<Dialog_ModCapabilities>()) Find.WindowStack.Add(new Dialog_ModCapabilities());
    }

    private Dialog_ModCapabilities()
    {
        doCloseX = true;
        forcePause = false;
        absorbInputAroundWindow = true;
        closeOnAccept = false;
    }

    public override Vector2 InitialSize => new(960, 680);

    public override void WindowUpdate()
    {
        base.WindowUpdate();
        // Scan only while open. Bound work between packages on large mod lists.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (reports.Count < packs.Length)
        {
            var pack = packs[reports.Count];
            var report = scanner.Scan(pack.PackageId, pack.Name, pack.assemblies?.loadedAssemblies?.AsEnumerable() ?? []);
            reports.Add(report);
            Append(report);
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 4) break;
        }
    }

    private void Append(ModCapabilities report)
    {
        string title = $"{report.Name}   [{report.Package}]   ·   " +
            "RimCoop_CapCounts".Translate(report.Assemblies, report.Types);
        bool include = title.Contains(filter, StringComparison.OrdinalIgnoreCase);
        bool header = false;
        foreach (var item in report.Findings)
        {
            if (reviewOnly && item.Evidence != CapabilityEvidence.Review) continue;
            string row = $"{labels[(int)item.Evidence]}    {item.Feature}    {item.Owner}";
            if (!include && !row.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            if (!header) rows.Add((title, true));
            header = true;
            rows.Add((row, false));
        }
        if (include && !reviewOnly && report.Findings.Length == 0)
            rows.Add((title + "   ·   " + "RimCoop_CapEmpty".Translate(), true));
    }

    public override void DoWindowContents(Rect rect)
    {
        Widgets.Label(new Rect(0, 0, rect.width - 40, 26), "RimCoop_CapTitle".Translate(reports.Count, packs.Length));
        Widgets.Label(new Rect(0, 28, rect.width, 44), "RimCoop_CapNote".Translate());
        const float controls = 80;
        Widgets.Label(new Rect(0, controls, 246, 32), "RimCoop_CapSearch".Translate());
        var query = Widgets.TextField(new Rect(248, controls, rect.width - 566, 30), filter, 128);
        bool old = reviewOnly;
        Widgets.CheckboxLabeled(new Rect(rect.width - 304, controls, 126, 28),
            "RimCoop_CapReviewOnly".Translate(), ref reviewOnly);
        if (query != filter || old != reviewOnly)
        {
            filter = query;
            scroll = Vector2.zero;
            rows.Clear();
            foreach (var report in reports) Append(report);
        }
        if (Widgets.ButtonText(new Rect(rect.width - 164, controls, 164, 30), "RimCoop_CapCopy".Translate()))
            GUIUtility.systemCopyBuffer = string.Join(Environment.NewLine, rows.Select(r => r.Text));
        var area = new Rect(0, 122, rect.width, rect.height - 122);
        var view = new Rect(0, 0, area.width - 20, Math.Max(area.height, Line * rows.Count));
        Widgets.BeginScrollView(area, ref scroll, view);
        try
        {
            int first = Math.Max(0, (int)(scroll.y / Line));
            int end = Math.Min(rows.Count, first + (int)(area.height / Line) + 2);
            for (int i = first; i < end; i++)
            {
                var (text, header) = rows[i];
                var row = new Rect(0, i * Line, view.width, Line);
                if (header) Widgets.DrawHighlight(row);
                row.xMin += header ? 6 : 22;
                Widgets.Label(row, text.Truncate(row.width - 4));
                TooltipHandler.TipRegion(row, text);
            }
        }
        finally { Widgets.EndScrollView(); }
    }
}
