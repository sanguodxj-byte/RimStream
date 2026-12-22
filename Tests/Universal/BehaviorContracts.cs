using Link = OfflineMirrorLink;
using static OfflineSession;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Sync;
using RimCoop.UI;
using Verse;

// Synthetic mod behavior. No package IDs, player saves, fixed entity IDs or UI labels.
internal static class BehaviorContracts
{
    private const long Start = 10_000;
    private const long Due = Start + 60_000;
    private enum Layout { Flat, Nested, Shared }
    private enum Scenario { Clean, Idle, OtherField, SameField, Forced }

    internal static void Run(Action<string, Action> run)
    {
        PawnRelayChecks.Run(run);
        WorldRelayChecks.Run(run);
        RelayIdentityChecks.Run(run);
        foreach (var layout in Enum.GetValues<Layout>())
        foreach (var scenario in Enum.GetValues<Scenario>())
            run($"Contract.Component.{layout}.{scenario}", () => WithLink(link => Convergence(link, layout, scenario)));
        run("Contract.Component.AutomaticNoDuplicateLoad", () => WithLink(Automatic));
        run("Contract.Component.NoDuplicateDeltaLoad", () => WithLink(NoDuplicateDeltaLoad));
        run("Contract.Component.RepeatedType", () => WithLink(RepeatedType));
        run("Contract.Component.AmbiguousSource", () => WithLink(AmbiguousSource));
        run("Contract.Component.AmbiguousDestination", () => WithLink(AmbiguousDestination));
        run("Contract.Component.WindowTargetsStableId", () => WithLink(WindowTargetsStableId));
        run("Contract.Component.OpenWindowKeepsUnsentEdit", () => WithLink(link => WindowDelta(link, false)));
        run("Contract.Component.OpenWindowAcknowledgesEcho", () => WithLink(link => WindowDelta(link, true)));
        run("Contract.Component.WindowReceivesCommand", () => WithLink(link => WindowDelta(link, false, true)));
        run("Contract.Component.WindowAcknowledgesCommand", () => WithLink(link => WindowDelta(link, true, true)));
        run("Contract.Component.NestedWindowBaselines", () => WithLink(NestedWindowBaselines));
        run("Contract.Component.GizmoTargetsStableId", () => WithLink(GizmoTargetsStableId));
        run("Contract.Settings.FirstLaunch", FirstLaunch);
        run("Contract.Settings.RoundTrip", SettingsRoundTrip);
        run("Contract.Settings.JoinAddress", Endpoints);
        run("Contract.Coop.CliHostDisclosureAndChatImeGuard", CoopCliAndChatIme);
        run("Contract.Ui.PingCompassAndEdgeIndicators", PingCompassAndEdgeIndicators);
        run("Contract.Ui.StatusHudBannersAndChatCoords", StatusHudBannersAndChatCoords);
        run("Contract.Component.FailedEnqueueRetry", () => WithLink(Retry));
        run("Contract.Component.OversizeKeepsDeltas", () => WithLink(Large));
        run("Contract.Component.WrongEpoch", () => WithLink(WrongEpoch));
        run("Contract.Component.MixedLifecycle", () => WithLink(Lifecycle));
        run("Contract.Component.ScopeResetAndBudget", ScopeReset);
        run("Contract.Component.FullBundlePrefersRealEdits", FullBundle);
        run("Contract.Group.RejectDistinctGroups", () => GroupOrder(true));
        run("Contract.Group.StableSortMergeAndDispatch", () => GroupOrder(false));
        foreach (bool activate in new[] { true, false })
        foreach (string states in new[] { "01", "10", "00", "11", "010", "101", "x01", "1x0", "xx" })
            run($"Contract.Toggle.{activate}.{states}", () => Toggle(activate, states));
    }

    private static void WithLink(Action<Link> exercise)
    {
        OfflineSession.WithHost(f => { using var link = new Link(f); exercise(link); });
    }

    private class Meter(Map map, Layout layout) : MapComponent(map)
    {
        private SyntheticStats stats = new();
        private int revision = 1;
        public int Energy { get => stats.Energy; set => stats.Energy = value; }
        public int Revision
        {
            get => layout == Layout.Shared ? stats.Revision : revision;
            set { if (layout == Layout.Shared) stats.Revision = value; else revision = value; }
        }
        public int Loads;
        public string? Padding = new string('x', 512);
        public override void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars) Loads++;
            if (layout == Layout.Flat) Scribe_Values.Look(ref stats.Energy, "energy");
            else
            {
                SyntheticStats? nested = stats;
                Scribe_Deep.Look(ref nested, "stats");
                stats = nested ?? throw new InvalidOperationException("missing stats");
            }
            if (layout != Layout.Shared) Scribe_Values.Look(ref revision, "revision");
            Scribe_Values.Look(ref Padding, "padding");
        }
    }

    private sealed class SecondMeter(Map map) : Meter(map, Layout.Flat);
    private sealed class NamedMeter(Map map, string id) : Meter(map, Layout.Flat), ILoadReferenceable
    {
        public string GetUniqueLoadID() => id;
    }

    private sealed class MeterGizmo : Gizmo
    {
        public MapComponent? Owner;
        public override float GetWidth(float maxWidth) => 70f;
        public override GizmoResult GizmoOnGUI(UnityEngine.Vector2 topLeft, float maxWidth, GizmoRenderParms parms) =>
            new(GizmoState.Clear);
    }

    private static void GizmoTargetsStableId(Link link)
    {
        link.Add(m => new NamedMeter(m, "left"));
        var (right, _) = link.Add(m => new NamedMeter(m, "right"));
        var gizmo = new MeterGizmo { Owner = right };
        var sent = new List<string>();
        var previous = UniversalConfigDialogRelay.TestEmitOverride;
        try
        {
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, _, _, _, xml) =>
            {
                if (kind == ColonyStateActionKind.ModGlobalComponentScribe) sent.Add(xml);
            };
            bool emitted = UniversalGizmoInteractionObserver.RunObservedInteractionForTest(
                [gizmo], UnityEngine.EventType.MouseDown, () => right.Energy = 31);
            Require(emitted && sent.Count == 1 &&
                GenericITabCompSync.TryDecodeThingCompXmlPayload(sent[0], out var key, out var patch) &&
                key == ComponentIdentity.Key(right) && patch.Contains("<energy>31</energy>"),
                "gizmo omitted its stable component ID");
        }
        finally { UniversalConfigDialogRelay.TestEmitOverride = previous; }
    }

    private static void NestedWindowBaselines(Link link)
    {
        var (host, mirror) = link.Add(m => new NamedMeter(m, "nested"));
        link.Step(Start, "full");
        var parent = Bare<OtherDummyWindow>();
        var child = Bare<OtherDummyWindow>();
        var previous = UniversalConfigDialogRelay.TestEmitOverride;
        int emitted = 0;
        try
        {
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, _, _, _, _, _) => emitted++;
            link.WithMirror(() =>
            {
                Current.Game.currentMapIndex = 0;
                UniversalConfigDialogRelay.SnapshotGlobalPanelForTest(parent);
                UniversalConfigDialogRelay.SnapshotGlobalPanelForTest(child);
            });
            host.Revision = 7;
            link.Step(Start + 2000, "delta");
            link.WithMirror(() =>
            {
                UniversalConfigDialogRelay.FlushTrackedWindowDiffs(child, false);
                UniversalConfigDialogRelay.FlushTrackedWindowDiffs(parent, false);
            });
            Require(mirror.Revision == 7 && emitted == 0, "a second window re-emitted the host's change");
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = previous;
            foreach (var window in new[] { child, parent })
                typeof(UniversalConfigDialogRelay).GetMethod("UntrackActiveWindow", All)!.Invoke(null, [window]);
        }
    }

    private static void NoDuplicateDeltaLoad(Link link)
    {
        var (host, mirror) = link.Add(m => new Meter(m, Layout.Flat));
        link.Step(Start, "full");
        int before = mirror.Loads;
        mirror.Revision = host.Revision = 2;
        link.Step(Start + 2000, "delta");
        Require(mirror.Loads == before, "delta echo reran load hooks");
        host.Revision++;
        link.Step(Start + 4000, "delta");
        Require(mirror.Loads == before + 1 && mirror.Revision == 3, "real delta skipped");
    }

    private static void RepeatedType(Link link)
    {
        var (a, first) = link.Add(m => new NamedMeter(m, "left"));
        var (b, second) = link.Add(m => new NamedMeter(m, "right"));
        first.map.components.Reverse();
        a.Energy = 76;
        b.Energy = 43;
        link.Step(Start, "full,full", true);
        Require(first.Energy == 76 && second.Energy == 43, "same-type components shared a destination");
        b.Energy++;
        link.Step(Start + 2000, "delta");
        Require(first.Energy == 76 && second.Energy == 44, "same-type components shared a baseline");
    }

    private static void AmbiguousSource(Link link)
    {
        var (host, mirror) = link.Add(m => new Meter(m, Layout.Flat));
        host.Energy = 72;
        host.map.components.Add(new Meter(host.map, Layout.Flat));
        link.Step(Start, "none", true);
        Require(mirror.Loads == 0, "a non-unique source was published");
    }

    private static void AmbiguousDestination(Link link)
    {
        var (host, mirror) = link.Add(m => new NamedMeter(m, "duplicate"));
        host.Energy = 83;
        var other = new NamedMeter(mirror.map, "duplicate");
        mirror.map.components.Add(other);
        link.Step(Start, "full");
        Require(mirror.Loads == 0 && other.Loads == 0, "duplicate ID picked the first component");
    }

    private static void WindowTargetsStableId(Link link)
    {
        var (left, _) = link.Add(m => new NamedMeter(m, "left"));
        var (right, edit) = link.Add(m => new NamedMeter(m, "right"));
        Require(ThingScribeSerializer.TrySerializeExposable(edit, out string before), "snapshot failed");
        edit.Energy = 69;
        Require(ThingScribeSerializer.TrySerializeExposable(edit, out string after), "edit snapshot failed");
        Require(ThingScribeSerializer.TryBuildExposableTopLevelDiff(before, after, out var diff), "edit diff failed");
        var act = new ColonyStateActionPayload(708, right.map.uniqueID, 1,
            ColonyStateActionKind.ModGlobalComponentScribe, 0, 2, "",
            GenericITabCompSync.EncodeThingCompXmlPayload(ComponentIdentity.Key(edit), diff));
        Require(UniversalConfigDialogRelay.TryApplyAction(act, true) &&
            left.Energy == 100 && right.Energy == 69, "window edit lost its component identity");
        right.map.components.Remove(right);
        Require(!UniversalConfigDialogRelay.TryApplyAction(act, true) && left.Energy == 100,
            "stale window edit targeted the remaining component");
    }

    private static void WindowDelta(Link link, bool echo, bool direct = false)
    {
        var (host, mirror) = link.Add(m => new NamedMeter(m, "options"));
        link.Step(Start, "full");
        var window = Bare<OtherDummyWindow>();
        var sent = new List<string>();
        var previous = UniversalConfigDialogRelay.TestEmitOverride;
        try
        {
            UniversalConfigDialogRelay.TestEmitOverride = (_, _, kind, _, _, _, xml) =>
            {
                if (kind == ColonyStateActionKind.ModGlobalComponentScribe) sent.Add(xml);
            };
            link.WithMirror(() =>
            {
                Current.Game.currentMapIndex = 0;
                UniversalConfigDialogRelay.SnapshotGlobalPanelForTest(window);
            });
            int loads = mirror.Loads;
            mirror.Energy = 68;
            Require(ThingScribeSerializer.TrySerializeExposable(host, out var before), "missing host baseline");
            if (echo) host.Energy = mirror.Energy;
            else host.Revision = 2;
            if (direct)
            {
                Require(ThingScribeSerializer.TrySerializeExposable(host, out var after), "missing host result");
                Require(ThingScribeSerializer.TryBuildExposableTopLevelDiff(before, after, out var delta), "missing host edit");
                var act = new ColonyStateActionPayload(708, host.map.uniqueID, 2,
                    ColonyStateActionKind.ModGlobalComponentScribe, 0, 2, "",
                    GenericITabCompSync.EncodeThingCompXmlPayload(ComponentIdentity.Key(host), delta));
                link.WithMirror(() => Require(UniversalConfigDialogRelay.TryApplyAction(act, false),
                    "authoritative component edit rejected"));
            }
            else link.Step(Start + 2000, "delta");
            Require(mirror.Energy == 68 && mirror.Revision == host.Revision, "open dialog lost a change");
            link.WithMirror(() => UniversalConfigDialogRelay.FlushTrackedWindowDiffs(window, advanceBaseline: true));
            if (echo)
            {
                Require(sent.Count == 0, "acknowledged edit resent");
                Require(mirror.Loads == loads, "acknowledged edit repeated load hooks");
            }
            else
            {
                Require(sent.Count == 1 &&
                    GenericITabCompSync.TryDecodeThingCompXmlPayload(sent[0], out var key, out var patch) &&
                    key == ComponentIdentity.Key(host) && patch.Contains("<energy>68</energy>") &&
                    !patch.Contains("revision", StringComparison.Ordinal),
                    "open dialog misreported local edit or echoed the host's delta");
                link.WithMirror(() => UniversalConfigDialogRelay.FlushTrackedWindowDiffs(window, advanceBaseline: false));
                Require(sent.Count == 1, "unchanged dialog resent a prior edit");
            }
        }
        finally
        {
            UniversalConfigDialogRelay.TestEmitOverride = previous;
            typeof(UniversalConfigDialogRelay).GetMethod("UntrackActiveWindow", All)!.Invoke(null, [window]);
        }
    }

    private static void Convergence(Link link, Layout layout, Scenario scenario)
    {
        var (host, mirror) = link.Add(m => new Meter(m, layout));
        mirror.Energy = -1;
        link.Step(Start, "full");
        Require(mirror.Energy == 100, "initial sync missing");
        if (scenario != Scenario.Clean) mirror.Energy = 80;
        if (scenario is Scenario.Clean or Scenario.OtherField) host.Revision++;
        if (scenario == Scenario.SameField) host.Energy++;
        var mode = scenario switch { Scenario.Idle => "none", Scenario.Forced => "full", _ => "delta" };
        link.Step(Start+2000, mode, scenario == Scenario.Forced);
        bool drift = scenario == Scenario.Idle || scenario == Scenario.OtherField && layout != Layout.Shared;
        Require(mirror.Revision == host.Revision && mirror.Energy == (drift ? 80 : host.Energy), "unexpected immediate projection");
        if (drift)
        {
            link.Step(Due-2000, "none");
            link.Step(Due, "full");
            link.Step(Due+2000, "none");
        }
        Require(mirror.Energy == host.Energy && mirror.Revision == host.Revision &&
            host.Padding == mirror.Padding, $"host={host.Energy}/{host.Revision} mirror={mirror.Energy}/{mirror.Revision}");
    }

    private static void Automatic(Link link)
    {
        var (host, mirror) = link.Add(m => new Meter(m, Layout.Flat));
        mirror.Energy = 70;
        link.Step(Start, "full");
        Require(mirror.Loads == 1 && mirror.Energy == 100, "initial full not applied");
        link.Step(Due, "full");
        Require(mirror.Loads == 1, "identical refresh reran load hooks");
        host.Revision++;
        link.Step(Due+2000, "delta");
        Require(mirror.Loads == 2 && mirror.Revision == 2, "normal delta skipped");
    }

    private static void FirstLaunch()
    {
        var settings = new RimCoopSettings();
        Require(settings.Port == 27480 && settings.HostAddress == "127.0.0.1" &&
            !settings.LoopbackOnly && settings.AutoApproveJoin && !settings.ShowOverlay &&
            settings.ShowStatusHud && settings.ShowAlertBanners && settings.ShowPlayerListPanel &&
            !settings.RoomPanelMiniMode &&
            settings.EnableChatOverlay && settings.AutoPopChatOnMessage && settings.EnableMapPing &&
            settings.ShowRemoteCursors && settings.ShowRemoteSelections && settings.ShowVirtualCursor &&
            settings.ShowPlaySettingsToggle && settings.ShowConflictToast && settings.ShowCompanionConsoleButton &&
            settings.StatusHudOffsetX < 0f && settings.StatusHudOffsetY < 0f &&
            settings.AgentAllowBuild && !settings.AgentAllowTimeControl,
            "unexpected first-launch defaults");
    }

    private static void SettingsRoundTrip()
    {
        var original = new RimCoopSettings
        {
            Port = 28792, HostAddress = "game.test", LoopbackOnly = true,
            AutoApproveJoin = false, ShowOverlay = true,
            ShowStatusHud = false, StatusHudOffsetX = 320f, StatusHudOffsetY = 24f,
            ShowAlertBanners = false, ShowPlayerListPanel = false, RoomPanelMiniMode = true,
            EnableChatOverlay = false, AutoPopChatOnMessage = false,
            EnableMapPing = false, ShowRemoteCursors = false, ShowRemoteSelections = false,
            ShowVirtualCursor = false, ShowPlaySettingsToggle = false,
            ShowConflictToast = false, ShowCompanionConsoleButton = false,
            AgentCompanionMode = "spectator_advisor",
            AgentAllowBuild = false, AgentAllowDeconstruct = false, AgentAllowTimeControl = true
        };
        var loaded = new RimCoopSettings();
        Require(ThingScribeSerializer.TrySerializeExposable(original, out var xml) &&
            ThingScribeSerializer.TryRefreshExposableInPlace(loaded, xml, null) &&
            loaded.Port == original.Port && loaded.HostAddress == original.HostAddress &&
            loaded.LoopbackOnly == original.LoopbackOnly && loaded.AutoApproveJoin == original.AutoApproveJoin &&
            loaded.ShowOverlay == original.ShowOverlay &&
            !loaded.ShowStatusHud && loaded.StatusHudOffsetX == 320f && loaded.StatusHudOffsetY == 24f &&
            !loaded.ShowAlertBanners && !loaded.ShowPlayerListPanel && loaded.RoomPanelMiniMode &&
            !loaded.EnableChatOverlay && !loaded.AutoPopChatOnMessage &&
            !loaded.EnableMapPing && !loaded.ShowRemoteCursors && !loaded.ShowRemoteSelections &&
            !loaded.ShowVirtualCursor && !loaded.ShowPlaySettingsToggle &&
            !loaded.ShowConflictToast && !loaded.ShowCompanionConsoleButton &&
            loaded.AgentCompanionMode == "spectator_advisor" &&
            !loaded.AgentAllowBuild && !loaded.AgentAllowDeconstruct && loaded.AgentAllowTimeControl,
            "settings did not round-trip");

        bool prevCursors = CoopPresenceManager.ShowRemoteCursors;
        bool prevSel = CoopPresenceManager.ShowRemotePresenceHighlights;
        bool prevVirt = CoopPresenceManager.ShowLocalVirtualCursor;
        try
        {
            RimCoopMod.ApplyUiSettings(loaded);
            Require(!CoopPresenceManager.ShowRemoteCursors &&
                    !CoopPresenceManager.ShowRemotePresenceHighlights &&
                    !CoopPresenceManager.ShowLocalVirtualCursor,
                "ApplyUiSettings did not sync CoopPresenceManager flags");

            loaded.ResetUiTogglesToDefault();
            RimCoopMod.ApplyUiSettings(loaded);
            Require(loaded.ShowStatusHud && loaded.EnableMapPing && loaded.AutoPopChatOnMessage &&
                    !loaded.RoomPanelMiniMode && loaded.StatusHudOffsetX < 0f &&
                    CoopPresenceManager.ShowRemoteCursors &&
                    CoopPresenceManager.ShowRemotePresenceHighlights &&
                    CoopPresenceManager.ShowLocalVirtualCursor,
                "ResetUiTogglesToDefault did not restore UI defaults");
        }
        finally
        {
            CoopPresenceManager.ShowRemoteCursors = prevCursors;
            CoopPresenceManager.ShowRemotePresenceHighlights = prevSel;
            CoopPresenceManager.ShowLocalVirtualCursor = prevVirt;
        }

        var policy = new RimCoop.Agent.AgentPolicy();
        Require(policy.TryUpdate(original.BuildAgentPolicyPatch(), out string policyErr) && string.IsNullOrEmpty(policyErr),
            "BuildAgentPolicyPatch rejected by AgentPolicy");
        var snap = policy.CaptureSnapshot();
        Require(snap.Mode == "spectator_advisor" && !snap.AllowBuild && !snap.AllowDeconstruct && snap.AllowTimeControl,
            "AgentPolicy snapshot did not reflect settings patch");
    }
    private static void Endpoints()
    {
        foreach (var (input, expectedHost, expectedPort) in new[] {
            (" game.test ", "game.test", 27480), ("127.0.0.1:28000", "127.0.0.1", 28000),
            ("game.test:1024", "game.test", 1024), ("[::1]:65535", "::1", 65535),
            ("2001:db8::1234", "2001:db8::1234", 27480), ("[::1]", "::1", 27480) })
            Require(Dialog_Multiplayer.ParseEndpoint(input, "27480", out var host, out int port) == null &&
                host == expectedHost && port == expectedPort, $"invalid parse {input}");
        foreach (var input in new[] { "", ":1234", "host:", "host:1023", "host:65536", "a b", "host:abc",
            "[::1]oops", "name:1234:5678", "https://game.test" })
            Require(Dialog_Multiplayer.ParseEndpoint(input, "27480", out _, out _) != null, $"accepted {input}");
    }

    private static void CoopCliAndChatIme()
    {
        bool prevDisclosure = RimCoop.Mirror.MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure;
        try
        {
            RimCoopMod.ApplyHostDisclosureFromSettings(new RimCoopSettings { AutoApproveJoin = true });
            Require(RimCoop.Mirror.MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure,
                "CLI host start must enable automatic snapshot disclosure when AutoApproveJoin is true");
            RimCoopMod.ApplyHostDisclosureFromSettings(new RimCoopSettings { AutoApproveJoin = false });
            Require(!RimCoop.Mirror.MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure,
                "CLI host start must disable automatic snapshot disclosure when AutoApproveJoin is false");
        }
        finally
        {
            RimCoop.Mirror.MirrorWorldBootstrap.AllowAutomaticSnapshotDisclosure = prevDisclosure;
        }

        var enterDown = new UnityEngine.Event { type = UnityEngine.EventType.KeyDown, keyCode = UnityEngine.KeyCode.Return };
        var kpEnterDown = new UnityEngine.Event { type = UnityEngine.EventType.KeyDown, keyCode = UnityEngine.KeyCode.KeypadEnter };
        var shiftEnter = new UnityEngine.Event { type = UnityEngine.EventType.KeyDown, keyCode = UnityEngine.KeyCode.Return, shift = true };
        Require(RimCoopChatOverlay.ShouldSubmitChatOnKeyDown(enterDown, ""),
            "Return with empty IME composition must submit chat");
        Require(RimCoopChatOverlay.ShouldSubmitChatOnKeyDown(kpEnterDown, null),
            "KeypadEnter with null IME composition must submit chat");
        Require(!RimCoopChatOverlay.ShouldSubmitChatOnKeyDown(enterDown, "bangwo"),
            "Return during active CJK IME composition must NOT submit/close chat prematurely");
        Require(!RimCoopChatOverlay.ShouldSubmitChatOnKeyDown(shiftEnter, ""),
            "Modified Return must not submit chat");
    }

    private static void PingCompassAndEdgeIndicators()
    {
        var origin = new UnityEngine.Vector2(500f, 400f);
        Require(RimCoopPingOverlay.ResolveCompassSector(origin, new UnityEngine.Vector2(510f, 408f)) == PingCompassSector.Center,
            "deadzone must stay Center");
        Require(RimCoopPingOverlay.ResolveCompassSector(origin, new UnityEngine.Vector2(500f, 340f)) == PingCompassSector.NorthRally,
            "upward drag must select NorthRally");
        Require(RimCoopPingOverlay.ResolveCompassSector(origin, new UnityEngine.Vector2(570f, 405f)) == PingCompassSector.EastLook,
            "rightward drag must select EastLook");
        Require(RimCoopPingOverlay.ResolveCompassSector(origin, new UnityEngine.Vector2(495f, 470f)) == PingCompassSector.SouthBuild,
            "downward drag must select SouthBuild");
        Require(RimCoopPingOverlay.ResolveCompassSector(origin, new UnityEngine.Vector2(420f, 398f)) == PingCompassSector.WestDanger,
            "leftward drag must select WestDanger");

        Require(!RimCoopPingOverlay.ShouldOpenCompass(80, origin, new UnityEngine.Vector2(505f, 403f)),
            "short stationary tap must emit immediate ping instead of opening compass");
        Require(RimCoopPingOverlay.ShouldOpenCompass(180, origin, origin),
            "holding past threshold must open compass");
        Require(RimCoopPingOverlay.ShouldOpenCompass(40, origin, new UnityEngine.Vector2(530f, 400f)),
            "dragging past threshold must open compass immediately");

        var bounds = new UnityEngine.Rect(80f, 90f, 1120f, 540f);
        var eastEdge = RimCoopPingOverlay.ComputeOffScreenIndicatorPosition(new UnityEngine.Vector2(2400f, 360f), bounds, out string eastArrow);
        Require(eastArrow == "►" && UnityEngine.Mathf.Approximately(eastEdge.x, bounds.xMax),
            $"unexpected east edge clamp ({eastEdge}, {eastArrow})");
        var northEdge = RimCoopPingOverlay.ComputeOffScreenIndicatorPosition(new UnityEngine.Vector2(640f, -300f), bounds, out string northArrow);
        Require(northArrow == "▲" && UnityEngine.Mathf.Approximately(northEdge.y, bounds.yMin),
            $"unexpected north edge clamp ({northEdge}, {northArrow})");
    }

    private static void StatusHudBannersAndChatCoords()
    {
        Require(RimCoopStatusHud.EvaluateHudBannerState(
                RimCoopRole.Client, true, true, true, true, false, false, false, 0.636f, out int pct) == HudBannerKind.SyncingSnapshot && pct == 64,
            "SyncingSnapshot banner state or progress rounding mismatch");
        Require(RimCoopStatusHud.EvaluateHudBannerState(
                RimCoopRole.Client, true, true, true, false, true, false, false, 1f, out _) == HudBannerKind.LoadingMirrorWorld,
            "LoadingMirrorWorld banner mismatch");
        Require(RimCoopStatusHud.EvaluateHudBannerState(
                RimCoopRole.Client, true, false, false, false, false, false, false, 0f, out _) == HudBannerKind.ClientDisconnected,
            "ClientDisconnected banner mismatch");
        Require(RimCoopStatusHud.EvaluateHudBannerState(
                RimCoopRole.Client, true, true, true, false, false, true, true, 0f, out _) == HudBannerKind.SpectatorMode,
            "SpectatorMode banner mismatch");
        Require(RimCoopStatusHud.EvaluateHudBannerState(
                RimCoopRole.Client, true, true, true, false, false, true, false, 0f, out _) == HudBannerKind.None,
            "Healthy connected controller client should have None alert banner");

        var chatWin = new Window_RimCoopChat();
        Require(chatWin.forceCatchAcceptAndCancelEventEvenIfUnfocused && !chatWin.closeOnAccept && !chatWin.absorbInputAroundWindow,
            "Window_RimCoopChat must catch Accept events ahead of lower HUD windows without closing via vanilla closeOnAccept");

        Require(RimCoopChatOverlay.TryExtractMapCoordinate("木屋盖在 (128, 106) 旁边", out int cx, out int cz) && cx == 128 && cz == 106,
            "ASCII coordinate extraction failed");
        Require(RimCoopChatOverlay.TryExtractMapCoordinate("集合点（95，214）速来", out cx, out cz) && cx == 95 && cz == 214,
            "Full-width Chinese coordinate extraction failed");
        Require(!RimCoopChatOverlay.TryExtractMapCoordinate("范围 (124..134, 106..114)", out _, out _),
            "Range notation must not be misparsed as single coordinate");

        string stripped = RimCoopChatOverlay.StripColorTagsForShadow("<color=#A3B4C6>[12:00]</color> <color=#FFD647><b>Host</b></color>: 你好");
        Require(stripped == "[12:00] <b>Host</b>: 你好", $"StripColorTagsForShadow unexpected output: {stripped}");

        var mini2 = Window_RimCoopRoomPanel.ComputePanelSize(miniMode: true, playerCount: 2, isHost: false, pendingCount: 0);
        var mini12 = Window_RimCoopRoomPanel.ComputePanelSize(miniMode: true, playerCount: 12, isHost: true, pendingCount: 2);
        var expanded2 = Window_RimCoopRoomPanel.ComputePanelSize(miniMode: false, playerCount: 2, isHost: false, pendingCount: 0);
        Require(UnityEngine.Mathf.Approximately(mini2.x, Window_RimCoopRoomPanel.MiniWidth) &&
                UnityEngine.Mathf.Approximately(mini2.y, 108f) &&
                UnityEngine.Mathf.Approximately(mini12.y, 276f) &&
                mini2.x < expanded2.x && mini2.y < expanded2.y,
            $"Mini room panel sizing mismatch: mini2={mini2}, mini12={mini12}, expanded2={expanded2}");

        Require(RimCoopStatusHud.ResolveStatusPillLayer(hasAbsorbingModal: false) == WindowLayer.SubSuper &&
                RimCoopStatusHud.ResolveStatusPillLayer(hasAbsorbingModal: true) == WindowLayer.GameUI,
            "Status pill ImmediateWindow layer resolution mismatch");
        var defaultPill = RimCoopStatusHud.ComputePillScreenRect(160f, 26f, -1f, -1f, 1920f, 1080f);
        var clampedPill = RimCoopStatusHud.ComputePillScreenRect(160f, 26f, 5000f, 5000f, 1920f, 1080f);
        Require(UnityEngine.Mathf.Approximately(defaultPill.x, 1746f) &&
                UnityEngine.Mathf.Approximately(defaultPill.y, 8f) &&
                UnityEngine.Mathf.Approximately(clampedPill.x, 1756f) &&
                UnityEngine.Mathf.Approximately(clampedPill.y, 1050f),
            $"ComputePillScreenRect mismatch: default={defaultPill}, clamped={clampedPill}");
    }

    private static void Fairness(Link link)
    {
        var (a, b) = link.Add(m => new Meter(m, Layout.Flat));
        var (_, c) = link.Add(m => new SecondMeter(m));
        link.Step(Start, "full,full");
        b.Energy = c.Energy = -1;
        a.Revision++;
        link.Step(Due, "full");
        Require(b.Energy == 100 && c.Energy == -1 && b.Revision == 2, "first refresh failed or exceeded budget");
        link.Step(Due+2000, "full");
        Require(c.Energy == 100, "starved second meter");
        link.Step(Due+4000, "none");
    }

    private static void Retry(Link link)
    {
        link.Add(m => new Meter(m, Layout.Flat));
        link.Step(Start, "full");
        Require(link.Host.Peers.TryRemove(1, out var peer), "missing peer");
        link.Step(Due, "none");
        link.Host.Peers[1] = peer!;
        link.Step(Due+500, "full");
        link.Step(Due+2000, "none");
    }

    private static void Large(Link link)
    {
        var (a, b) = link.Add(m => new Meter(m, Layout.Flat) { Padding = new string('界', 30_000) });
        link.Step(Start, "full");
        link.Step(Due, "none");
        a.Revision++;
        link.Step(Due+2000, "delta");
        Require(b.Revision == 2, "large record lost ordinary update");
    }

    private static void WrongEpoch(Link link)
    {
        var (_, mirror) = link.Add(m => new Meter(m, Layout.Flat));
        mirror.Energy = 70;
        link.Send(Start);
        Require(link.Receive(stale: true) == "full" && mirror.Energy == 70, "old epoch mutated mirror");
    }

    private sealed class AnimatedMeter(Map map) : Meter(map, Layout.Flat)
    {
        public int Frames;
        public override void MapComponentUpdate()
        {
            Frames++;
            if (MirrorClientPatches.IsRunningMirrorModComponentUpdate) Energy -= 20;
        }
    }

    private static void Lifecycle(Link link)
    {
        var (a, b) = link.Add(m => new AnimatedMeter(m));
        link.Step(Start, "full");
        Require(MirrorClientPatches.RunMirrorModComponentUpdateSafely(b.GetType(), b.MapComponentUpdate) &&
            b.Energy == 80 && a.Energy == 100 && !MirrorClientPatches.IsRunningMirrorModComponentUpdate,
            "mixed update must run once in its own scope");
        link.Step(Due, "full");
        Require(b.Energy == 100 && b.Frames == 1 && a.Frames == 0, "refresh changed unsaved visual state");
    }

    private static void ScopeReset()
    {
        var store = new ModComponentBaselines();
        int Publish(int mapId, long now)
        {
            var batch = new ModComponentBaselines.Batch(store, mapId, now, false);
            foreach (byte scope in mapId == -1 ? new byte[] { 0, 1 } : new byte[] { 2 })
                batch.Add(scope, "Shared", "<root><value>10</value></root>");
            batch.Finish();
            batch.Commit();
            return batch.Entries.Count;
        }
        Require(Publish(-1, Start) == 2 && Publish(5, Start) == 1 && Publish(6, Start) == 1, "scope collision");
        Require(Publish(-1, Due) == 1 && Publish(-1, Due+500) == 0 && Publish(5, Due) == 1 &&
            Publish(6, Due) == 1 && Publish(-1, Due+1500) == 1, "scope budget or cadence");
        store.Clear();
        Require(Publish(-1, Due+1600) == 2, "reset leaked a baseline");
    }

    private static void FullBundle()
    {
        var store = new ModComponentBaselines();
        const string xml = "<root><x>1</x></root>";
        var seed = new ModComponentBaselines.Batch(store, 2, Start, false);
        seed.Add(2, "idle", xml);
        seed.Finish();
        seed.Commit();
        var full = new ModComponentBaselines.Batch(store, 2, Due, false);
        full.Add(2, "idle", xml);
        for (int i = 0; i < SyncWireCodec.MaxModComponentsPerBundle; i++) full.Add(2, $"new{i}", xml);
        full.Finish();
        full.Commit();
        Require(full.Entries.Count == SyncWireCodec.MaxModComponentsPerBundle &&
            full.Entries.All(e => e.TypeFullName != "idle"), "ordinary entry displaced by repair");
        var next = new ModComponentBaselines.Batch(store, 2, Due+500, false);
        next.Add(2, "idle", xml);
        next.Finish();
        Require(next.Entries.Count == 1, "deferred refresh incorrectly committed");
    }

    private sealed class OrderProbe(int index, List<string> trace) : Command
    {
        public override void MergeWith(Gizmo other) => trace.Add($"merge={((OrderProbe)other).Index}");
        private int Index => index;
        public override void ProcessInput(UnityEngine.Event input) => trace.Add(index.ToString());
        public override void ProcessGroupInput(UnityEngine.Event input, List<Gizmo> group) => trace.Add($"group={index}");
    }

    private static void GroupOrder(bool distinct)
    {
        var trace = new List<string>();
        List<Command> group = [
            new OrderProbe(0, trace) { Order = 2, defaultLabel = "Test" },
            new OrderProbe(1, trace) { Order = 1, defaultLabel = "Test" },
            new OrderProbe(2, trace) { Order = 1, defaultLabel = "Test", groupable = !distinct }
        ];
        bool executed = NativeUniversalExecutors.ReplayGroup(group, new UnityEngine.Event());
        Require(distinct ? !executed && trace.Count == 0 :
            executed && trace.SequenceEqual(["merge=2", "merge=0", "2", "0", "1", "group=1"]),
            $"unexpected group result {executed} [{string.Join(',', trace)}]");
    }

    private sealed class ToggleProbe : Command_Toggle
    {
        public required int Index;
        public required List<string> Trace;
        public override void ProcessInput(UnityEngine.Event ev) { Trace.Add(Index.ToString()); toggleAction(); }
        public override void ProcessGroupInput(UnityEngine.Event ev, List<Gizmo> group) => Trace.Add($"group={Index}/{group.Count}");
    }

    private static void Toggle(bool activate, string pattern)
    {
        var trace = new List<string>();
        var state = pattern.ToCharArray();
        var enabled = Enumerable.Range(0, state.Length).Where(i => state[i] != 'x').ToArray();
        var commands = Enumerable.Range(0, state.Length).Select(i => (Command)new ToggleProbe
        {
            Index = i, Trace = trace, Disabled = state[i] == 'x', activateIfAmbiguous = activate,
            defaultLabel = "Synthetic", isActive = () => state[i] == '1',
            toggleAction = () => state[i] = state[i] == '1' ? '0' : '1'
        }).ToList();
        // Independent truth table for the 1.7 mixed toggle rule. Disabled members stay in the group.
        string expected = pattern;
        var order = new List<string>();
        if (enabled.Length > 0)
        {
            char desired = enabled.All(i => state[i] == state[enabled[0]])
                ? (state[enabled[0]] == '1' ? '0' : '1') : activate ? '1' : '0';
            var changed = enabled.Where(i => state[i] != desired).ToArray();
            order.AddRange(changed.Skip(1).Append(changed[0]).Select(i => i.ToString()));
            order.Add($"group={changed[0]}/{state.Length}");
            expected = new string(state.Select(x => x == 'x' ? x : desired).ToArray());
        }
        NativeUniversalExecutors.ReplayGroup(commands, new UnityEngine.Event());
        Require(expected == new string(state) && trace.SequenceEqual(order),
            $"expected {expected} [{string.Join(',',order)}], got {new string(state)} [{string.Join(',',trace)}]");
    }
}

public sealed class SyntheticStats : IExposable
{
    public int Energy = 100, Revision = 1;
    public void ExposeData()
    {
        Scribe_Values.Look(ref Energy, "energy");
        Scribe_Values.Look(ref Revision, "innerRevision");
    }
}
