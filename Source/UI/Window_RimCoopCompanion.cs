using System.Text.Json.Nodes;
using RimCoop.Agent;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.UI;

/// <summary>
/// In-game AI Companion Console &amp; Colonist Delegation panel.
/// Exposes live <see cref="RimCoopAgentServer"/> status, mode switching, all 12 <see cref="AgentPolicy"/>
/// permission categories, and per-colonist <c>allowedPawnIds</c> delegation checkboxes.
/// </summary>
public sealed class Window_RimCoopCompanion : Window
{
    private string _portBuffer;
    private string _tokenBuffer;
    private string _portError = string.Empty;
    private Vector2 _policyScroll;
    private Vector2 _pawnScroll;
    private readonly HashSet<int> _selectedPawnIds = new();
    private bool _restrictToSelectedPawns;

    public override Vector2 InitialSize => new(690f, 560f);

    public static void Open()
    {
        if (Find.WindowStack == null) return;
        if (!Find.WindowStack.IsOpen<Window_RimCoopCompanion>())
            Find.WindowStack.Add(new Window_RimCoopCompanion());
    }

    public Window_RimCoopCompanion()
    {
        draggable = true;
        doCloseX = true;
        forcePause = false;
        absorbInputAroundWindow = false;
        preventCameraMotion = false;
        closeOnCancel = true;
        closeOnAccept = false;
        closeOnClickedOutside = false;

        var s = RimCoopMod.Settings;
        _portBuffer = s.AgentPort.ToString();
        _tokenBuffer = s.AgentAuthToken ?? string.Empty;

        var snap = RimCoopAgentServer.Policy.CaptureSnapshot();
        _restrictToSelectedPawns = snap.AllowedPawnIds.Length > 0;
        for (int i = 0; i < snap.AllowedPawnIds.Length; i++)
            _selectedPawnIds.Add(snap.AllowedPawnIds[i]);
    }

    public override void DoWindowContents(Rect inRect)
    {
        var s = RimCoopMod.Settings;
        Color prevColor = GUI.color;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        bool prevWordWrap = Text.WordWrap;

        try
        {
            Text.Font = GameFont.Medium;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width - 36f, 30f), "RimCoop_CompanionConsoleTitle".Translate());

            // 1. Service Status & Connection Strip
            var topBox = new Rect(inRect.x, inRect.y + 34f, inRect.width, 94f);
            Widgets.DrawBoxSolidWithOutline(topBox, new Color(0.08f, 0.10f, 0.14f, 0.72f), new Color(0.36f, 0.54f, 0.78f, 0.65f), 1);
            DrawServiceHeader(topBox.ContractedBy(8f), s);

            // 2. Two-Column Body: Left = 12 AgentPolicy Category Toggles, Right = Colonist Delegation
            float bodyY = topBox.yMax + 8f;
            float footerH = 74f;
            float bodyH = Mathf.Max(180f, inRect.height - (bodyY - inRect.y) - footerH - 8f);
            float colGap = 10f;
            float leftW = (inRect.width - colGap) * 0.48f;
            float rightW = inRect.width - colGap - leftW;

            var leftBox = new Rect(inRect.x, bodyY, leftW, bodyH);
            var rightBox = new Rect(leftBox.xMax + colGap, bodyY, rightW, bodyH);

            Widgets.DrawBoxSolidWithOutline(leftBox, new Color(0.07f, 0.09f, 0.12f, 0.65f), new Color(0.32f, 0.42f, 0.56f, 0.55f), 1);
            Widgets.DrawBoxSolidWithOutline(rightBox, new Color(0.07f, 0.09f, 0.12f, 0.65f), new Color(0.32f, 0.42f, 0.56f, 0.55f), 1);

            DrawPolicyCategoriesPane(leftBox.ContractedBy(8f), s);
            DrawPawnDelegationPane(rightBox.ContractedBy(8f));

            // 3. Footer: Recent AI Companion Event Feed
            var footerBox = new Rect(inRect.x, bodyY + bodyH + 8f, inRect.width, footerH);
            Widgets.DrawBoxSolidWithOutline(footerBox, new Color(0.06f, 0.08f, 0.11f, 0.68f), new Color(0.30f, 0.40f, 0.54f, 0.55f), 1);
            DrawRecentEventsFooter(footerBox.ContractedBy(6f));
        }
        finally
        {
            GUI.color = prevColor;
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            Text.WordWrap = prevWordWrap;
        }
    }

    private void DrawServiceHeader(Rect rect, RimCoopSettings s)
    {
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;

        bool prevEnabled = s.EnableAgentApi;
        bool prevVirtual = s.ShowVirtualCursor;
        var row1 = new Rect(rect.x, rect.y, rect.width, 24f);
        float half = (row1.width - 12f) * 0.5f;

        Widgets.CheckboxLabeled(new Rect(row1.x, row1.y, half, 24f), "RimCoop_EnableCompanionApi".Translate(), ref s.EnableAgentApi);
        Widgets.CheckboxLabeled(new Rect(row1.x + half + 12f, row1.y, half, 24f), "RimCoop_ToggleVirtualCursor".Translate(), ref s.ShowVirtualCursor);

        // Status label + Mode toggle
        var row2 = new Rect(rect.x, rect.y + 28f, rect.width, 24f);
        bool running = RimCoopAgentServer.IsRunning;
        GUI.color = running ? new Color(0.42f, 0.92f, 0.56f, 1f) : new Color(0.68f, 0.72f, 0.78f, 1f);
        string liveState = running
            ? "RimCoop_CompanionStatusRunning".Translate(RimCoopAgentServer.BoundPort)
            : "RimCoop_CompanionStatusStopped".Translate();
        Widgets.Label(new Rect(row2.x, row2.y, half, 24f), liveState);
        GUI.color = Color.white;

        bool advisor = string.Equals(s.AgentCompanionMode, "spectator_advisor", StringComparison.OrdinalIgnoreCase);
        string modeBtnText = "RimCoop_CompanionMode".Translate() + ": " +
                             (advisor ? "RimCoop_CompanionModeAdvisor".Translate() : "RimCoop_CompanionModeCoop".Translate());
        if (Widgets.ButtonText(new Rect(row2.x + half + 12f, row2.y, half, 24f), modeBtnText))
        {
            s.AgentCompanionMode = advisor ? "coop_player" : "spectator_advisor";
            RimCoopMod.SyncPolicyFromSettings(s);
            s.Write();
        }

        // Port + Optional Token + Apply button
        var row3 = new Rect(rect.x, rect.y + 54f, rect.width, 24f);
        Text.Font = GameFont.Tiny;
        Widgets.Label(new Rect(row3.x, row3.y, 68f, 24f), "RimCoop_CompanionPort".Translate());
        _portBuffer = Widgets.TextField(new Rect(row3.x + 70f, row3.y, 76f, 24f), _portBuffer, 5);

        Widgets.Label(new Rect(row3.x + 158f, row3.y, 68f, 24f), "RimCoop_CompanionTokenLabel".Translate());
        _tokenBuffer = Widgets.TextField(new Rect(row3.x + 228f, row3.y, rect.width - 332f, 24f), _tokenBuffer, 128);

        bool applyClicked = Widgets.ButtonText(new Rect(rect.xMax - 96f, row3.y, 96f, 24f), "RimCoop_CompanionApplyBtn".Translate());
        if (applyClicked || prevEnabled != s.EnableAgentApi)
        {
            bool validPort = int.TryParse(_portBuffer.Trim(), out int parsedPort) && parsedPort is >= 1024 and <= 65535;
            if (validPort)
            {
                s.AgentPort = parsedPort;
                _portError = string.Empty;
            }
            else if (applyClicked)
            {
                _portError = "RimCoop_InvalidPort".Translate();
                Sync.MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                    Messages.Message(_portError, MessageTypeDefOf.RejectInput, historical: false));
                Text.Font = GameFont.Small;
                return;
            }
            else
            {
                _portError = "RimCoop_InvalidPort".Translate();
            }

            s.AgentAuthToken = _tokenBuffer.Trim();
            RimCoopMod.ApplyUiSettings(s);
            RimCoopMod.SyncPolicyFromSettings(s);
            RimCoopAgentServer.ApplySettings();
            s.Write();
        }
        else if (prevVirtual != s.ShowVirtualCursor)
        {
            RimCoopMod.ApplyUiSettings(s);
            s.Write();
        }
        if (!string.IsNullOrEmpty(_portError))
        {
            GUI.color = new Color(1f, 0.55f, 0.5f, 1f);
            TooltipHandler.TipRegion(new Rect(row3.x + 70f, row3.y, 76f, 24f), _portError);
            GUI.color = Color.white;
        }
        Text.Font = GameFont.Small;
    }

    private void DrawPolicyCategoriesPane(Rect rect, RimCoopSettings s)
    {
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        Widgets.Label(new Rect(rect.x, rect.y, rect.width, 22f), "RimCoop_CompanionPermissionsHeader".Translate());

        // Quick preset buttons
        var presetRow = new Rect(rect.x, rect.y + 24f, rect.width, 22f);
        float pw = (presetRow.width - 8f) / 3f;
        Text.Font = GameFont.Tiny;
        bool changed = false;
        if (Widgets.ButtonText(new Rect(presetRow.x, presetRow.y, pw, 22f), "RimCoop_PolicyPresetFull".Translate()))
        {
            s.AgentCompanionMode = "coop_player";
            s.AgentAllowBuild = s.AgentAllowDeconstruct = s.AgentAllowWorkAndPolicy = s.AgentAllowBills =
                s.AgentAllowGizmos = s.AgentAllowResearch = s.AgentAllowMedicalAndCare = s.AgentAllowQuests =
                s.AgentAllowTrade = s.AgentAllowCaravan = true;
            s.AgentAllowTimeControl = false;
            changed = true;
        }
        if (Widgets.ButtonText(new Rect(presetRow.x + pw + 4f, presetRow.y, pw, 22f), "RimCoop_PolicyPresetLogistics".Translate()))
        {
            s.AgentCompanionMode = "coop_player";
            s.AgentAllowBuild = s.AgentAllowWorkAndPolicy = s.AgentAllowBills = s.AgentAllowResearch = s.AgentAllowMedicalAndCare = true;
            s.AgentAllowDeconstruct = s.AgentAllowGizmos = s.AgentAllowQuests = s.AgentAllowTrade = s.AgentAllowCaravan = s.AgentAllowTimeControl = false;
            changed = true;
        }
        if (Widgets.ButtonText(new Rect(presetRow.x + (pw + 4f) * 2f, presetRow.y, pw, 22f), "RimCoop_CompanionModeAdvisor".Translate()))
        {
            s.AgentCompanionMode = "spectator_advisor";
            changed = true;
        }

        var outRect = new Rect(rect.x, presetRow.yMax + 6f, rect.width, rect.height - 54f);
        var viewRect = new Rect(0f, 0f, outRect.width - 18f, 12 * 25f + 8f);
        Widgets.BeginScrollView(outRect, ref _policyScroll, viewRect);

        Text.Font = GameFont.Small;
        float curY = 2f;
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyBuild", ref s.AgentAllowBuild);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyDeconstruct", ref s.AgentAllowDeconstruct);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyWork", ref s.AgentAllowWorkAndPolicy);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyBills", ref s.AgentAllowBills);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyGizmos", ref s.AgentAllowGizmos);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyResearch", ref s.AgentAllowResearch);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyMedical", ref s.AgentAllowMedicalAndCare);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyQuests", ref s.AgentAllowQuests);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyTrade", ref s.AgentAllowTrade);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyCaravan", ref s.AgentAllowCaravan);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicyTime", ref s.AgentAllowTimeControl);
        changed |= DrawPolicyCheckbox(ref curY, viewRect.width, "RimCoop_PolicySession", ref s.AgentAllowSessionControl);

        Widgets.EndScrollView();

        if (changed)
        {
            RimCoopMod.SyncPolicyFromSettings(s);
            s.Write();
        }
    }

    private static bool DrawPolicyCheckbox(ref float curY, float width, string key, ref bool flag)
    {
        bool before = flag;
        Widgets.CheckboxLabeled(new Rect(0f, curY, width, 23f), key.Translate(), ref flag);
        curY += 25f;
        return before != flag;
    }

    private void DrawPawnDelegationPane(Rect rect)
    {
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleLeft;
        Widgets.Label(new Rect(rect.x, rect.y, rect.width, 22f), "RimCoop_CompanionPawnsHeader".Translate());

        bool prevRestrict = _restrictToSelectedPawns;
        Widgets.CheckboxLabeled(
            new Rect(rect.x, rect.y + 24f, rect.width, 22f),
            "RimCoop_CompanionRestrictPawns".Translate(),
            ref _restrictToSelectedPawns);

        if (prevRestrict != _restrictToSelectedPawns)
            PushAllowedPawnsToPolicy();

        var listOut = new Rect(rect.x, rect.y + 50f, rect.width, rect.height - 52f);
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Color.gray;
            Widgets.Label(listOut, "RimCoop_CompanionEnterGameForPawns".Translate());
            GUI.color = Color.white;
            return;
        }

        var colonists = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists;
        if (colonists == null || colonists.Count == 0)
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Color.gray;
            Widgets.Label(listOut, "RimCoop_CompanionNoColonists".Translate());
            GUI.color = Color.white;
            return;
        }

        float rowH = 30f;
        var viewRect = new Rect(0f, 0f, listOut.width - 18f, colonists.Count * rowH + 4f);
        Widgets.BeginScrollView(listOut, ref _pawnScroll, viewRect);

        bool selectionMutated = false;
        for (int i = 0; i < colonists.Count; i++)
        {
            Pawn p = colonists[i];
            if (p == null) continue;

            var rowRect = new Rect(0f, i * rowH, viewRect.width, rowH - 2f);
            if (i % 2 == 1)
                Widgets.DrawBoxSolid(rowRect, new Color(1f, 1f, 1f, 0.04f));

            Widgets.ThingIcon(new Rect(rowRect.x + 2f, rowRect.y + 2f, 24f, 24f), p);

            string mapTag = p.Map?.Parent?.LabelCap ?? string.Empty;
            string pawnLabel = string.IsNullOrEmpty(mapTag)
                ? p.LabelShortCap
                : $"{p.LabelShortCap}  <color=#8FA3B8>[{mapTag}]</color>";

            if (!_restrictToSelectedPawns)
            {
                GUI.color = new Color(0.75f, 0.86f, 0.78f, 0.9f);
                Widgets.Label(new Rect(rowRect.x + 32f, rowRect.y, rowRect.width - 36f, rowRect.height), pawnLabel);
                GUI.color = Color.white;
            }
            else
            {
                bool checkedNow = _selectedPawnIds.Contains(p.thingIDNumber);
                bool before = checkedNow;
                Widgets.CheckboxLabeled(new Rect(rowRect.x + 32f, rowRect.y, rowRect.width - 36f, rowRect.height), pawnLabel, ref checkedNow);
                if (checkedNow != before)
                {
                    if (checkedNow) _selectedPawnIds.Add(p.thingIDNumber);
                    else _selectedPawnIds.Remove(p.thingIDNumber);
                    selectionMutated = true;
                }
            }
        }

        Widgets.EndScrollView();

        if (selectionMutated)
            PushAllowedPawnsToPolicy();
    }

    private void PushAllowedPawnsToPolicy()
    {
        var arr = new JsonArray();
        if (_restrictToSelectedPawns)
        {
            foreach (int id in _selectedPawnIds.OrderBy(static x => x))
            {
                if (id > 0) arr.Add(id);
            }
        }
        RimCoopAgentServer.Policy.TryUpdate(new JsonObject { ["allowedPawnIds"] = arr }, out _);
    }

    private static void DrawRecentEventsFooter(Rect rect)
    {
        Text.Font = GameFont.Tiny;
        Text.Anchor = TextAnchor.UpperLeft;
        Text.WordWrap = false;

        GUI.color = new Color(0.74f, 0.84f, 0.96f, 1f);
        Widgets.Label(new Rect(rect.x, rect.y, rect.width, 16f), "RimCoop_CompanionRecentEvents".Translate());

        long latest = RimCoopAgentServer.Events.LatestSequence;
        long since = Math.Max(0, latest - 3);
        var polled = RimCoopAgentServer.Events.Poll(sinceSeq: since, limit: 3);
        var arr = polled["events"] as JsonArray;

        if (arr == null || arr.Count == 0)
        {
            GUI.color = Color.gray;
            Widgets.Label(new Rect(rect.x, rect.y + 18f, rect.width, 18f), "RimCoop_CompanionNoEvents".Translate());
            return;
        }

        GUI.color = new Color(0.86f, 0.90f, 0.95f, 0.95f);
        float y = rect.y + 17f;
        for (int i = Math.Max(0, arr.Count - 2); i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject item) continue;
            Widgets.Label(new Rect(rect.x, y, rect.width, 18f), FormatCompanionEventLine(item));
            y += 18f;
        }
    }

    internal static string FormatCompanionEventLine(JsonObject item)
    {
        string type = item["type"]?.GetValue<string>() ?? string.Empty;
        string rawSummary = item["summary"]?.GetValue<string>() ?? string.Empty;
        var data = item["data"] as JsonObject;
        bool hasLang = LanguageDatabase.activeLanguage != null;

        string typeLabel = type switch
        {
            "chat" => hasLang ? (string)"RimCoop_EventTypeChat".Translate() : "Chat",
            "ping" => hasLang ? (string)"RimCoop_EventTypePing".Translate() : "Ping",
            "peer_joined" => hasLang ? (string)"RimCoop_EventTypePeerJoined".Translate() : "Joined",
            "peer_left" => hasLang ? (string)"RimCoop_EventTypePeerLeft".Translate() : "Left",
            "connected" => hasLang ? (string)"RimCoop_EventTypeConnected".Translate() : "Connected",
            "disconnected" => hasLang ? (string)"RimCoop_EventTypeDisconnected".Translate() : "Disconnected",
            "world_ready" => hasLang ? (string)"RimCoop_EventTypeWorldReady".Translate() : "World Ready",
            "letter" => hasLang ? (string)"RimCoop_EventTypeLetter".Translate() : "Letter",
            "pawn_dead" => hasLang ? (string)"RimCoop_EventTypePawnDead".Translate() : "Died",
            "pawn_downed" => hasLang ? (string)"RimCoop_EventTypePawnDowned".Translate() : "Downed",
            "pawn_recovered" => hasLang ? (string)"RimCoop_EventTypePawnRecovered".Translate() : "Recovered",
            _ => hasLang ? (string)"RimCoop_EventTypeOther".Translate() : "Event"
        };

        string summary = FormatCompanionEventSummary(type, data, rawSummary, hasLang);
        return $"· [{typeLabel}] {summary}";
    }

    private static string FormatCompanionEventSummary(string type, JsonObject? data, string rawSummary, bool hasLang)
    {
        int peerId = data?["peerId"]?.GetValue<int>() ?? 0;
        string? name = data?["name"]?.GetValue<string>();
        string playerDisplay = RimCoopChatOverlay.ResolvePlayerDisplayName(peerId, name);
        string colonistName = string.IsNullOrWhiteSpace(name) ? rawSummary : name!;

        return type switch
        {
            "peer_joined" => hasLang
                ? (string)"RimCoop_EventSummaryPeerJoined".Translate(playerDisplay)
                : $"{playerDisplay} joined the room.",
            "peer_left" => hasLang
                ? (string)"RimCoop_EventSummaryPeerLeft".Translate(playerDisplay)
                : $"{playerDisplay} left the room.",
            "connected" => hasLang
                ? (string)"RimCoop_EventSummaryConnected".Translate()
                : "Connected to host.",
            "disconnected" => hasLang
                ? (string)"RimCoop_EventSummaryDisconnected".Translate()
                : "Disconnected from host.",
            "world_ready" => hasLang
                ? (string)"RimCoop_EventSummaryWorldReady".Translate()
                : "Colony world is loaded and ready.",
            "pawn_dead" => hasLang
                ? (string)"RimCoop_EventSummaryPawnDead".Translate(colonistName)
                : $"{colonistName} died.",
            "pawn_downed" => hasLang
                ? (string)"RimCoop_EventSummaryPawnDowned".Translate(colonistName)
                : $"{colonistName} is downed.",
            "pawn_recovered" => hasLang
                ? (string)"RimCoop_EventSummaryPawnRecovered".Translate(colonistName)
                : $"{colonistName} recovered.",
            _ => rawSummary
        };
    }
}
