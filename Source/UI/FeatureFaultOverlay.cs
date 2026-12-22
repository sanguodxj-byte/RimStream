using RimCoop.Core;
using UnityEngine;
using Verse;

namespace RimCoop.UI;

/// <summary>Bounded, read-only summary of feature-scoped isolation and recovery.</summary>
public static class FeatureFaultOverlay
{
    private const long RecentRecoveryDisplayMs = 8_000;
    private static IReadOnlyList<FeatureFaultSnapshot>? _cached;
    private static long _observedVersion = -1;

    public static void DrawActiveOnGUI(FeatureFaultRegistry registry)
    {
        if (!(RimCoopMod.Settings?.EnableFeatureFaultIsolation ?? true) ||
            Current.ProgramState != ProgramState.Playing ||
            Event.current?.type != EventType.Repaint ||
            registry.Count == 0)
            return;

        long nowMs = Environment.TickCount64;
        if (_cached == null || _observedVersion != registry.ChangeVersion)
        {
            _cached = registry.Snapshot();
            _observedVersion = registry.ChangeVersion;
        }
        if (_cached.Count == 0) return;

        var visible = new List<FeatureFaultSnapshot>(4);
        for (int i = 0; i < _cached.Count; i++)
        {
            var f = _cached[i];
            bool activelyIsolated = f.BackoffUntilMs > nowMs || f.ProbeInFlight > 0;
            bool recentlyRecovered = f.LastRecoveryMs > 0 && nowMs >= f.LastRecoveryMs && nowMs - f.LastRecoveryMs <= RecentRecoveryDisplayMs;
            if (activelyIsolated || recentlyRecovered)
                visible.Add(f);
        }
        if (visible.Count == 0) return;

        int count = Math.Min(4, visible.Count);
        Rect panel = new(12, 244, 396, 26 + count * 39);
        Color color = GUI.color;
        try
        {
            string title = LanguageDatabase.activeLanguage != null && "RimCoop_FaultOverlayTitle".CanTranslate()
                ? "RimCoop_FaultOverlayTitle".Translate(visible.Count).ToString()
                : $"RimCoop · isolated features ({visible.Count})";
            GUI.Box(panel, title);
            for (int i = 0; i < count; i++)
            {
                var fault = visible[i];
                Rect row = new(panel.x + 8, panel.y + 24 + i * 39, panel.width - 16, 36);
                GUI.Label(row, $"{fault.Identity.SourcePackageId} / {fault.Identity.RuntimeTypeName} · {fault.Identity.Capability}");
                string state;
                if (fault.ProbeInFlight > 0)
                {
                    state = LanguageDatabase.activeLanguage != null && "RimCoop_FaultStateProbing".CanTranslate()
                        ? "RimCoop_FaultStateProbing".Translate().ToString()
                        : "Read-only recovery probe";
                }
                else if (fault.BackoffUntilMs > nowMs)
                {
                    string remSec = Math.Max(0.1, (fault.BackoffUntilMs - nowMs) / 1000.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
                    state = LanguageDatabase.activeLanguage != null && "RimCoop_FaultStatePaused".CanTranslate()
                        ? "RimCoop_FaultStatePaused".Translate(remSec).ToString()
                        : $"Paused ({remSec}s cooldown)";
                }
                else
                {
                    string agoSec = Math.Max(0.0, (nowMs - fault.LastRecoveryMs) / 1000.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
                    state = LanguageDatabase.activeLanguage != null && "RimCoop_FaultStateRecovered".CanTranslate()
                        ? "RimCoop_FaultStateRecovered".Translate(agoSec).ToString()
                        : $"Recovered {agoSec}s ago";
                }
                string reason = string.IsNullOrEmpty(fault.LastReason)
                    ? string.Empty
                    : "; " + (fault.LastReason.Length <= 80 ? fault.LastReason : fault.LastReason[..80]);
                GUI.Label(new Rect(row.x, row.y + 17, row.width, 20),
                    $"{state}{reason} ({fault.ConsecutiveFailures}/{fault.TotalFailures})");
            }
        }
        finally { GUI.color = color; }
    }

    internal static void Clear()
    {
        _cached = null;
        _observedVersion = -1;
    }
}
