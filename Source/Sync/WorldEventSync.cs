using System.Reflection;
using HarmonyLib;
using RimCoop.Commands;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Net;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop.Sync;

/// <summary>
/// Item 10: Synchronizes LetterStack, QuestManager, and Dialog_NodeTree / DiaNode modal dialogs
/// between authoritative Host and Mirror Client with duplicate-submission protection.
/// </summary>
public static class WorldEventSync
{
    private static readonly FieldInfo? DialogCurNodeField =
        typeof(Dialog_NodeTree).GetField("curNode", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogTitleField =
        typeof(Dialog_NodeTree).GetField("title", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogNegotiationNegotiatorField =
        typeof(Dialog_Negotiation).GetField("negotiator", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DialogNegotiationCommTargetField =
        typeof(Dialog_Negotiation).GetField("commTarget", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DiaOptionTextField =
        typeof(DiaOption).GetField("text", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? DiaOptionActivateMethod =
        typeof(DiaOption).GetMethod("Activate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? QuestsWindowSelectedField =
        typeof(MainTabWindow_Quests).GetField("selected", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GiveNameCurNameField =
        typeof(Dialog_GiveName).GetField("curName", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GiveNameUseSecondField =
        typeof(Dialog_GiveName).GetField("useSecondName", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GiveNameCurSecondField =
        typeof(Dialog_GiveName).GetField("curSecondName", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GiveNameGenField =
        typeof(Dialog_GiveName).GetField("nameGenerator", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GiveNameSecondGenField =
        typeof(Dialog_GiveName).GetField("secondNameGenerator", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GiveNameSuggestingPawnField =
        typeof(Dialog_GiveName).GetField("suggestingPawn", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GiveNameMessageKeyField =
        typeof(Dialog_GiveName).GetField("nameMessageKey", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GiveNameSecondMessageKeyField =
        typeof(Dialog_GiveName).GetField("secondNameMessageKey", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? GiveNameIsValidMethod =
        typeof(Dialog_GiveName).GetMethod("IsValidName", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? GiveNameIsValidSecondMethod =
        typeof(Dialog_GiveName).GetMethod("IsValidSecondName", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? GiveNameNamedMethod =
        typeof(Dialog_GiveName).GetMethod("Named", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? GiveNameNamedSecondMethod =
        typeof(Dialog_GiveName).GetMethod("NamedSecond", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? GrowthLetterField =
        typeof(Dialog_GrowthMomentChoices).GetField("letter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? GrowthTextField =
        typeof(Dialog_GrowthMomentChoices).GetField("text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? GrowthChosenPassionsField =
        typeof(Dialog_GrowthMomentChoices).GetField("chosenPassions", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? GrowthChosenTraitField =
        typeof(Dialog_GrowthMomentChoices).GetField("chosenTrait", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? NamePawnTargetField =
        typeof(Dialog_NamePawn).GetField("pawn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? NamePawnNamesField =
        typeof(Dialog_NamePawn).GetField("names", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? NamePawnCurTitleProp =
        typeof(Dialog_NamePawn).GetProperty("CurPawnTitle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo? NamePawnBuildNameMethod =
        typeof(Dialog_NamePawn).GetMethod("BuildName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly FieldInfo? LogEntryLogIdField =
        typeof(LogEntry).GetField("logID", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PlayLogInteractionInitiatorField =
        typeof(PlayLogEntry_Interaction).GetField("initiator", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PlayLogInteractionRecipientField =
        typeof(PlayLogEntry_Interaction).GetField("recipient", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? PlayLogInteractionWithManyRecipientsField =
        typeof(PlayLogEntry_InteractionWithMany).GetField("recipients", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private sealed record PlayLogHook(
        string Key,
        Func<LogEntry, string?>? BeforeHostPublish,
        Action<LogEntry, string, int>? BeforeClientAdd,
        Action<LogEntry, string, int>? AfterClientAdd);

    private static readonly List<PlayLogHook> PlayLogHooks = new();
    private const int MaxPlayLogEntryChars = 64 * 1024;
    private const int MaxPlayLogCompanionChars = 32 * 1024;
    private const string MultiHookCompanionPrefix = "\u001eRCPLM1\u001e";

    private static bool _patched;
    private static int _nextDialogId = 1;
    private static bool _questDirty;
    private static readonly List<WorldEventMessage> PendingQuestLetters = new();
    internal readonly record struct PendingLetterSend(int PeerId, int LetterId, long HostEpoch, byte[] Payload);
    internal const int MaxPendingLetters = 128;
    internal const int MaxPendingLetterBytes = 1024 * 1024;
    internal const int MaxPendingLettersPerFrame = 8;
    internal const int MaxPendingLetterBytesPerFrame = 128 * 1024;
    private static readonly Queue<PendingLetterSend> PendingLetters = new();
    private static int _pendingLetterBytes;
    private static int _pendingLetterOverflowCount;
    internal static Func<int, PacketType, byte[], bool, bool>? TrySendLetterOverrideForTest;
    internal static int PendingLetterCountForTest => PendingLetters.Count;
    internal static int PendingLetterBytesForTest => _pendingLetterBytes;
    internal static int PendingLetterOverflowCountForTest => _pendingLetterOverflowCount;
    private static ulong _lastPolledQuestSig;
    private static bool _hasPolledQuestSig;
    private static long _lastQuestPollMs;
    private static long _lastQuestPushMs;
    private const long QuestThrottleMs = 250;
    private const long HeavyQuestBackgroundThrottleMs = 2_000;
    private const int HeavyQuestPayloadThresholdChars = 256 * 1024;
    private const long QuestPollIntervalMs = 200;
    internal const int VictoryCreditsDialogId = -777;

    // Host tracking (Dialog_NodeTree + custom non-Dialog_NodeTree forcePause Mod modals for PLAY-15)
    private static readonly Dictionary<int, Window> HostDialogsById = new();
    private static readonly Dictionary<Window, int> HostDialogIds = new();
    private static readonly HashSet<int> ConsumedHostDialogIds = new();
    private static readonly Dictionary<int, int> PeerScopedHostDialogOwners = new();

    // Client tracking (Dialog_NodeTree proxies + bound native forcePause Mod modals for PLAY-15)
    private static readonly Dictionary<int, Window> ClientDialogsById = new();
    private static readonly Dictionary<Window, int> ClientDialogIds = new();
    private static readonly Dictionary<int, string> ClientModalTypeById = new();
    private static readonly Dictionary<int, int> ClientLetterQuestIds = new();
    private static readonly HashSet<int> InvokedClientDialogIds = new();

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        // PLAY-17: LetterStack_ReceiveLetter_Prefix blocks client-local rogue ReceiveLetter calls
        // (such as Better GC running in SavedGameLoaderNow.LoadGameFromSaveFileNow Postfix) outside remote apply,
        // and suppresses vanilla Prefs.AutomaticPauseMode auto-pause during active multiplayer without modifying Prefs.
        TryPatch(harmony,
            AccessTools.Method(typeof(LetterStack), nameof(LetterStack.ReceiveLetter),
                new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) }),
            prefix: nameof(LetterStack_ReceiveLetter_Prefix),
            postfix: nameof(LetterStack_ReceiveLetter_Postfix),
            finalizer: nameof(LetterStack_ReceiveLetter_Finalizer));

        TryPatch(harmony,
            AccessTools.DeclaredMethod(typeof(TickManager), nameof(TickManager.Pause)),
            prefix: nameof(TickManager_Pause_Prefix));

        TryPatch(harmony,
            AccessTools.Method(typeof(LetterStack), nameof(LetterStack.RemoveLetter), new[] { typeof(Letter) }),
            prefix: nameof(LetterStack_RemoveLetter_Prefix),
            postfix: nameof(LetterStack_RemoveLetter_Postfix));

        TryPatch(harmony,
            AccessTools.DeclaredMethod(typeof(LetterStack), nameof(LetterStack.LetterStackUpdate)),
            prefix: nameof(LetterStack_LetterStackUpdate_Prefix));

        // QuestManager.Add & Quest.End patches removed in Universal Layer 2 (polled cleanly via ComputeQuestManagerSignature)
        TryPatch(harmony,
            AccessTools.Method(typeof(Quest), nameof(Quest.Accept), new[] { typeof(Pawn) }),
            prefix: nameof(Quest_Accept_Prefix),
            postfix: nameof(Quest_Mutated_Postfix));

        TryPatch(harmony,
            AccessTools.DeclaredMethod(typeof(MainTabWindow_Quests), "DoDismissButton",
                new[] { typeof(UnityEngine.Rect), typeof(float).MakeByRefType() }),
            prefix: nameof(QuestsWindow_DoDismissButton_Prefix),
            postfix: nameof(QuestsWindow_DoDismissButton_Postfix));

        TryPatch(harmony,
            AccessTools.DeclaredMethod(typeof(PlayLog), nameof(PlayLog.Add), new[] { typeof(LogEntry) }),
            prefix: nameof(PlayLog_Add_Prefix),
            postfix: nameof(PlayLog_Add_Postfix));

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPostfix("WorldEventSync.DialogOpen", WindowStack_Add_Postfix);
        WindowLifecycleHub.RegisterRemovePostfix("WorldEventSync.DialogClose", WindowStack_TryRemove_Postfix);
    }

    public static void Reset()
    {
        _questDirty = false;
        _lastQuestPushMs = 0;
        PendingQuestLetters.Clear();
        PendingLetters.Clear();
        _pendingLetterBytes = 0;
        _pendingLetterOverflowCount = 0;
        _lastPolledQuestSig = 0;
        _hasPolledQuestSig = false;
        _lastQuestPollMs = 0;
        HostDialogsById.Clear();
        HostDialogIds.Clear();
        ConsumedHostDialogIds.Clear();
        PeerScopedHostDialogOwners.Clear();
        ClientDialogsById.Clear();
        ClientDialogIds.Clear();
        ClientModalTypeById.Clear();
        ClientLetterQuestIds.Clear();
        InvokedClientDialogIds.Clear();
        RimCoop.Commands.ColonyStateSync.ClearTrackedChoiceLetterWindows();
    }

    internal static ulong ComputeQuestManagerSignature(QuestManager? qm)
    {
        if (qm == null) return 0UL;
        var quests = qm.QuestsListForReading;
        if (quests == null) return 0UL;

        ulong h = SyncHash.OffsetBasis;
        SyncHash.Mix(ref h, (ulong)quests.Count);
        for (int i = 0; i < quests.Count; i++)
        {
            var q = quests[i];
            if (q == null) continue;
            SyncHash.Mix(ref h, (ulong)(uint)q.id);
            SyncHash.Mix(ref h, (ulong)(int)q.State);
            uint flags = 0;
            if (q.Historical) flags |= 1u;
            if (q.dismissed) flags |= 2u;
            if (q.hidden) flags |= 4u;
            if (q.initiallyAccepted) flags |= 8u;
            if (q.hiddenInUI) flags |= 16u;
            SyncHash.Mix(ref h, flags);
        }
        return h;
    }

    public static void FlushTick(long nowMs)
    {
        if (!CanBroadcastFromHost) return;

        FlushPendingLetters();

        var qm = Find.QuestManager;
        if (qm != null && nowMs - _lastQuestPollMs >= QuestPollIntervalMs)
        {
            _lastQuestPollMs = nowMs;
            ulong sig = ComputeQuestManagerSignature(qm);
            if (!_hasPolledQuestSig)
            {
                _hasPolledQuestSig = true;
                _lastPolledQuestSig = sig;
            }
            else if (sig != _lastPolledQuestSig)
            {
                _lastPolledQuestSig = sig;
                _questDirty = true;
            }
        }

        if (!_questDirty) return;
        bool urgentQuestPush = PendingQuestLetters.Count > 0 ||
                               Find.WindowStack?.IsOpen<MainTabWindow_Quests>() == true;
        long effectiveThrottleMs = (!urgentQuestPush && MirrorSyncRuntime.HostPublisher.LastPublishedQuestXmlChars >= HeavyQuestPayloadThresholdChars)
            ? HeavyQuestBackgroundThrottleMs
            : QuestThrottleMs;
        if (nowMs - _lastQuestPushMs < effectiveThrottleMs) return;
        _lastQuestPushMs = nowMs;

        if (qm == null) return;
        _lastPolledQuestSig = ComputeQuestManagerSignature(qm);
        _hasPolledQuestSig = true;
        if (!MirrorSyncRuntime.HostPublisher.PublishQuests(nowMs)) return;
        _questDirty = false;
        foreach (var letter in PendingQuestLetters) Broadcast(letter);
        PendingQuestLetters.Clear();
    }

    internal static void MarkQuestDirty()
    {
        if (CanBroadcastFromHost)
            _questDirty = true;
    }

    internal static void OnPeerDisconnected(int peerId)
    {
        if (peerId <= 0 || PeerScopedHostDialogOwners.Count == 0)
            return;
        List<int>? toRemove = null;
        foreach (var kv in PeerScopedHostDialogOwners)
        {
            if (kv.Value == peerId)
            {
                toRemove ??= new List<int>();
                toRemove.Add(kv.Key);
            }
        }
        if (toRemove == null) return;
        for (int i = 0; i < toRemove.Count; i++)
            RemoveTrackedHostDialog(toRemove[i]);
    }

    internal static bool TryOpenPeerScopedDialogOnHost(Dialog_NodeTree? dialog, int peerId)
    {
        if (dialog == null || peerId <= 0)
            return false;
        if (!TryBuildDialogOpenMessage(dialog, out var msg))
            return false;
        PeerScopedHostDialogOwners[msg.PrimaryId] = peerId;
        SendToPeer(peerId, msg);
        return true;
    }

    internal static bool TryOpenPeerScopedChooseNewWanderersOnHost(Dialog_ChooseNewWanderers? dialog, int peerId)
    {
        if (dialog == null || peerId <= 0)
            return false;
        dialog.PreOpen();
        if (!TryBuildForcePauseModalProxyMessage(dialog, out var msg))
            return false;
        PeerScopedHostDialogOwners[msg.PrimaryId] = peerId;
        SendToPeer(peerId, msg);
        return true;
    }

    internal static bool TryGetPeerScopedDialogOwnerForTest(int dialogId, out int ownerPeerId) =>
        PeerScopedHostDialogOwners.TryGetValue(dialogId, out ownerPeerId);

    private static void RemoveTrackedHostDialog(int dialogId)
    {
        PeerScopedHostDialogOwners.Remove(dialogId);
        ConsumedHostDialogIds.Remove(dialogId);
        if (HostDialogsById.Remove(dialogId, out var win) && win != null)
            HostDialogIds.Remove(win);
    }

    private static void PublishHostDialogState(Dialog_NodeTree dialog, int dialogId)
    {
        if (!TryBuildDialogOpenMessage(dialog, out var msg))
            return;
        if (PeerScopedHostDialogOwners.TryGetValue(dialogId, out int ownerPeerId))
            SendToPeer(ownerPeerId, msg);
        else
            Broadcast(msg);
    }

    internal static bool TryHandleHostDialogNodeTreeAction(
        Dialog_NodeTree dialog,
        int dialogId,
        int optionIdx,
        int peerId = 0,
        int mapId = -1)
    {
        var curNode = DialogCurNodeField?.GetValue(dialog) as DiaNode;
        if (curNode?.options == null || optionIdx < 0 || optionIdx >= curNode.options.Count)
            return false;

        var option = curNode.options[optionIdx];
        if (option == null || option.disabled)
            return false;

        var captureScope = RemotePromptBridge.EnterHostCapture(
            peerId,
            RimCoopSession.HostEpoch,
            mapId,
            Array.Empty<int>());
        try
        {
            option.action?.Invoke();

            if (option.linkLateBind != null)
            {
                var next = option.linkLateBind();
                if (next != null)
                {
                    ConsumedHostDialogIds.Remove(dialogId);
                    dialog.GotoNode(next);
                    PublishHostDialogState(dialog, dialogId);
                    return false;
                }
            }
            else if (option.link != null)
            {
                ConsumedHostDialogIds.Remove(dialogId);
                dialog.GotoNode(option.link);
                PublishHostDialogState(dialog, dialogId);
                return false;
            }

            if (option.resolveTree || (option.link == null && option.linkLateBind == null))
            {
                if (PeerScopedHostDialogOwners.TryGetValue(dialogId, out int ownerPeerId))
                {
                    RemoveTrackedHostDialog(dialogId);
                    SendToPeer(ownerPeerId, new WorldEventMessage(
                        RimCoopSession.HostEpoch,
                        WorldEventKind.DialogClose,
                        dialogId,
                        0, -1, 0, 0, false,
                        string.Empty, string.Empty, string.Empty));
                    return true;
                }
                if (Find.WindowStack != null)
                    dialog.Close(doCloseSound: false);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.WorldEvent] DialogOptionInvoke failed dialogId={dialogId} opt={optionIdx}: {ex.Message}");
            return false;
        }
        finally
        {
            RemotePromptBridge.FinishCaptureScope(captureScope);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    // ---- Network Handlers ----

    public static void HandleOnHost(int peerId, ReadOnlySpan<byte> payload)
    {
        if (!UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return;
        if (!WorldEventProtocol.TryDecode(payload, out var msg)) return;
        if (msg.HostEpoch != RimCoopSession.HostEpoch) return;

        switch (msg.Kind)
        {
            case WorldEventKind.LetterRemove:
            {
                var letters = Find.LetterStack?.LettersListForReading;
                if (letters == null) return;
                Letter? target = null;
                for (int i = 0; i < letters.Count; i++)
                {
                    if (letters[i].ID == msg.PrimaryId)
                    {
                        target = letters[i];
                        break;
                    }
                }
                if (target != null)
                {
                    Find.LetterStack!.RemoveLetter(target);
                }
                break;
            }

            case WorldEventKind.QuestAction:
            {
                var quest = FindQuestById(msg.PrimaryId);
                if (quest == null) return;
                var actionKind = (QuestActionKind)msg.SecondaryId;
                if (actionKind == QuestActionKind.Accept)
                {
                    Pawn? accepter = msg.CellX >= 0 ? FindPawnById(msg.MapId, msg.CellX) : null;
                    ResolvePendingQuestChoicesBeforeAccept(quest, msg.Title);
                    quest.Accept(accepter);
                }
                else if (actionKind == QuestActionKind.Dismiss)
                {
                    if (msg.CellX == 2)
                    {
                        quest.hiddenInUI = true;
                    }
                    else
                    {
                        bool targetDismissed = msg.CellX != 1;
                        quest.dismissed = targetDismissed;
                        foreach (var subquest in quest.GetSubquests())
                            subquest.dismissed = targetDismissed;
                    }
                }
                _questDirty = true;
                _lastQuestPushMs = 0;
                FlushTick(Environment.TickCount64);
                MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                break;
            }

            case WorldEventKind.DialogOptionInvoke:
            {
                int dialogId = msg.PrimaryId;
                int optionIdx = msg.SecondaryId;
                if (PeerScopedHostDialogOwners.TryGetValue(dialogId, out int ownerPeerId) && ownerPeerId != peerId)
                    return;
                if (!ConsumedHostDialogIds.Add(dialogId))
                    return; // Duplicate submission guard

                if (!HostDialogsById.TryGetValue(dialogId, out var hostWin) || hostWin == null)
                    return;

                if (hostWin is Dialog_GiveName giveNameModal)
                {
                    if (!TryHandleHostDialogGiveNameAction(giveNameModal, dialogId, optionIdx))
                        ConsumedHostDialogIds.Remove(dialogId);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    return;
                }

                if (hostWin is Dialog_MessageBox messageBoxModal)
                {
                    if (!TryHandleHostDialogMessageBoxAction(messageBoxModal, dialogId, optionIdx))
                        ConsumedHostDialogIds.Remove(dialogId);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    return;
                }

                if (hostWin is Dialog_GrowthMomentChoices growthModal)
                {
                    if (!TryHandleHostDialogGrowthMomentAction(growthModal, dialogId, optionIdx))
                        ConsumedHostDialogIds.Remove(dialogId);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    return;
                }

                if (hostWin is Dialog_NamePawn namePawnModal)
                {
                    if (!TryHandleHostDialogNamePawnAction(namePawnModal, dialogId, optionIdx))
                        ConsumedHostDialogIds.Remove(dialogId);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    return;
                }

                if (hostWin is Dialog_ChooseNewWanderers wanderersModal)
                {
                    if (!TryHandleHostDialogChooseNewWanderersAction(wanderersModal, dialogId, optionIdx))
                        ConsumedHostDialogIds.Remove(dialogId);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    return;
                }

                if (hostWin is not Dialog_NodeTree dialog)
                {
                    // PLAY-15: Non-Dialog_NodeTree forcePause Mod modal proxy dismissed by Client
                    hostWin.Close(doCloseSound: false);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    return;
                }

                if (!TryHandleHostDialogNodeTreeAction(dialog, dialogId, optionIdx, peerId, msg.MapId))
                    ConsumedHostDialogIds.Remove(dialogId);
                break;
            }

            case WorldEventKind.DialogClose:
            {
                // PLAY-15 & Endgame Victory Credits: Client dismissed a synced modal dialog or Screen_Credits
                int dialogId = msg.PrimaryId;
                if (PeerScopedHostDialogOwners.TryGetValue(dialogId, out int ownerPeerId))
                {
                    if (ownerPeerId != peerId)
                        break;
                    RemoveTrackedHostDialog(dialogId);
                    break;
                }
                if (dialogId == VictoryCreditsDialogId)
                {
                    CloseActiveVictoryCreditsLocally(resumeNormalSpeedOnPlay: true);
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                    break;
                }
                if (HostDialogsById.TryGetValue(dialogId, out var hostWin) && hostWin != null)
                {
                    if (hostWin is Dialog_GiveName giveNameClose)
                    {
                        TryHandleHostDialogGiveNameAction(giveNameClose, dialogId, optionIdx: 0);
                    }
                    else if (hostWin is Dialog_MessageBox messageBoxClose)
                    {
                        if (Find.WindowStack != null && !Find.WindowStack.TryRemove(messageBoxClose, doCloseSound: false))
                            messageBoxClose.Close(doCloseSound: false);
                        messageBoxClose.cancelAction?.Invoke();
                    }
                    else if (hostWin is Dialog_GrowthMomentChoices growthClose)
                    {
                        TryHandleHostDialogGrowthMomentAction(growthClose, dialogId, optionIdx: 0);
                    }
                    else if (hostWin is Dialog_NamePawn namePawnClose)
                    {
                        TryHandleHostDialogNamePawnAction(namePawnClose, dialogId, optionIdx: 0);
                    }
                    else
                    {
                        hostWin.Close(doCloseSound: false);
                    }
                    MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
                }
                break;
            }
        }
    }

    public static void HandleOnClient(long expectedEpoch, ReadOnlySpan<byte> payload) =>
        ApplyClientEvent(expectedEpoch, payload);

    internal static ClientApplyResult ApplyClientEvent(long expectedEpoch, ReadOnlySpan<byte> payload)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return new(ClientApplyOutcome.MissingDependency, Reason: "eventMirrorNotReady");
        if (!WorldEventProtocol.TryDecode(payload, out var msg) || msg.HostEpoch != expectedEpoch)
            return new(ClientApplyOutcome.Failed, Reason: "eventDecodeOrEpoch");

        switch (msg.Kind)
        {
            case WorldEventKind.LetterReceive:
                if (Find.LetterStack == null) return new(ClientApplyOutcome.MissingDependency, Reason: "letterStack");
                ApplyLetterReceiveOnClient(msg);
                break;

            case WorldEventKind.LetterRemove:
                if (Find.LetterStack == null) return new(ClientApplyOutcome.MissingDependency, Reason: "letterStack");
                ApplyLetterRemoveOnClient(msg.PrimaryId);
                break;

            case WorldEventKind.QuestManagerScribe:
                if (!ApplyQuestManagerOnClient(msg.Text))
                    return new(ClientApplyOutcome.Failed, Reason: "questRefresh");
                break;

            case WorldEventKind.DialogOpen:
                if (Find.WindowStack == null) return new(ClientApplyOutcome.MissingDependency, Reason: "windowStack");
                ApplyDialogOpenOnClient(msg);
                break;

            case WorldEventKind.DialogClose:
                ApplyDialogCloseOnClient(msg.PrimaryId);
                break;

            case WorldEventKind.PlayLogEntryAdded:
                if (!ApplyPlayLogEntryAddedOnClient(msg))
                    return ContainsPlayLogEntry(msg.PrimaryId)
                        ? new(ClientApplyOutcome.AlreadyAtTarget)
                        : new(ClientApplyOutcome.Failed, Reason: "playLogEntry");
                break;
            default:
                return new(ClientApplyOutcome.Failed, Reason: "unsupportedClientEvent");
        }
        return new(ClientApplyOutcome.Applied);
    }

    internal static void RegisterPlayLogHooks(
        string key,
        Func<LogEntry, string?>? beforeHostPublish = null,
        Action<LogEntry, string, int>? beforeClientAdd = null,
        Action<LogEntry, string, int>? afterClientAdd = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        for (int i = PlayLogHooks.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PlayLogHooks[i].Key, key, StringComparison.Ordinal))
                PlayLogHooks.RemoveAt(i);
        }
        PlayLogHooks.Add(new PlayLogHook(key, beforeHostPublish, beforeClientAdd, afterClientAdd));
    }

    internal static void UnregisterPlayLogHooks(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        for (int i = PlayLogHooks.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PlayLogHooks[i].Key, key, StringComparison.Ordinal))
                PlayLogHooks.RemoveAt(i);
        }
    }

    // ---- Client Apply Helpers ----

    private static void ApplyLetterReceiveOnClient(WorldEventMessage msg)
    {
        var stack = Find.LetterStack;
        if (stack == null) return;

        // Deduplicate by Letter ID
        var existing = stack.LettersListForReading;
        if (existing != null)
        {
            for (int i = 0; i < existing.Count; i++)
            {
                if (existing[i].ID == msg.PrimaryId) return;
            }
        }

        LetterDef def = DefDatabase<LetterDef>.GetNamedSilentFail(msg.DefName) ?? LetterDefOf.NeutralEvent;
        LookTargets lookTargets = ResolveLookTargets(msg.MapId, msg.SecondaryId, msg.CellX, msg.CellZ, msg.Flag);

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            Letter? letter = null;
            if (!string.IsNullOrEmpty(msg.Text) &&
                msg.Text.StartsWith(ScribedLetterPrefix, StringComparison.Ordinal))
            {
                if (!TryDeserializeScribedLetter(msg.Text, EntityLookup.FindMap(msg.MapId), out letter))
                {
                    Log.Warning($"[RimCoop.WorldEvent] Failed to deserialize scribed letter id={msg.PrimaryId} def={def.defName}; falling back to plain letter.");
                }
            }

            if (letter == null)
            {
                string fallbackText = !string.IsNullOrEmpty(msg.Text) &&
                                      msg.Text.StartsWith(ScribedLetterPrefix, StringComparison.Ordinal)
                    ? string.Empty
                    : (msg.Text ?? string.Empty);
                letter = LetterMaker.MakeLetter(
                    (TaggedString)(msg.Title ?? string.Empty),
                    (TaggedString)fallbackText,
                    def,
                    lookTargets,
                    relatedFaction: null,
                    quest: null);
            }
            else if (letter.def == null)
            {
                letter.def = def;
            }

            letter.ID = msg.PrimaryId;
            if (TryExtractScribedQuestId(msg.Text, out int scribedQuestId))
                ClientLetterQuestIds[msg.PrimaryId] = scribedQuestId;
            RebindLettersToLiveQuests(new[] { letter }, Find.QuestManager?.QuestsListForReading, ClientLetterQuestIds);
            stack.ReceiveLetter(letter, debugInfo: null, delayTicks: 0, playSound: true);
        });
    }

    private static void ApplyLetterRemoveOnClient(int letterId)
    {
        ClientLetterQuestIds.Remove(letterId);
        // PLAY-40: Close any locally-opened ChoiceLetter window on Client even if the letter entry
        // was already pruned by an earlier snapshot or action.
        MirrorSyncRuntime.RunAsRemoteApply(() => RimCoop.Commands.ColonyStateSync.CloseOpenChoiceLetterWindows(letterId));

        var stack = Find.LetterStack;
        var existing = stack?.LettersListForReading;
        if (stack == null || existing == null) return;

        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].ID == letterId)
            {
                var target = existing[i];
                MirrorSyncRuntime.RunAsRemoteApply(() => stack.RemoveLetter(target));
                return;
            }
        }
    }

    internal static bool TryExtractScribedQuestId(string? payloadText, out int questId)
    {
        questId = -1;
        if (string.IsNullOrEmpty(payloadText)) return false;
        const string Marker = "<quest>Quest_";
        int idx = payloadText.IndexOf(Marker, StringComparison.Ordinal);
        if (idx < 0) return false;
        int start = idx + Marker.Length;
        int end = start;
        while (end < payloadText.Length && char.IsDigit(payloadText[end]))
            end++;
        return end > start &&
               int.TryParse(payloadText.AsSpan(start, end - start), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out questId);
    }

    internal static int RebindLettersToLiveQuests(
        IList<Letter>? letters,
        IList<Quest>? quests,
        IDictionary<int, int>? knownLetterQuestIds = null)
    {
        if (letters == null || letters.Count == 0 || quests == null || quests.Count == 0)
            return 0;

        int rebound = 0;
        for (int i = 0; i < letters.Count; i++)
        {
            if (letters[i] is not ChoiceLetter cl) continue;

            int targetQuestId = -1;
            if (cl.quest != null)
            {
                targetQuestId = cl.quest.id;
                if (knownLetterQuestIds != null && cl.ID > 0)
                    knownLetterQuestIds[cl.ID] = targetQuestId;
            }
            else if (knownLetterQuestIds != null && cl.ID > 0 && knownLetterQuestIds.TryGetValue(cl.ID, out int mappedId))
            {
                targetQuestId = mappedId;
            }

            if (targetQuestId < 0) continue;

            for (int q = 0; q < quests.Count; q++)
            {
                var cand = quests[q];
                if (cand != null && cand.id == targetQuestId)
                {
                    if (!ReferenceEquals(cl.quest, cand))
                    {
                        cl.quest = cand;
                        rebound++;
                    }
                    break;
                }
            }
        }
        return rebound;
    }

    internal static bool ApplyQuestManagerOnClient(string xml, bool bundled = false)
    {
        if (string.IsNullOrEmpty(xml) || Find.QuestManager == null) return false;
        bool applied = false;
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            var letters = Find.LetterStack?.LettersListForReading;
            if (letters != null)
            {
                for (int i = 0; i < letters.Count; i++)
                {
                    if (letters[i] is ChoiceLetter { ID: > 0, quest: not null } cl)
                        ClientLetterQuestIds[cl.ID] = cl.quest.id;
                }
            }
            var oldQuests = Find.QuestManager.QuestsListForReading.ToArray();
            IExposable target = bundled ? new ThingScribeSerializer.QuestSnapshot(false) : Find.QuestManager;
            if (!ThingScribeSerializer.TryRefreshExposableInPlace(target, xml, Current.Game?.CurrentMap))
            {
                if (!ShortDisconnectReplayService.Shared.IsClientCatchingUp)
                    RimCoopSession.ClientConnection?.Reconnect();
                return;
            }
            foreach (var old in oldQuests) Find.SignalManager.DeregisterReceiver(old);
            if (bundled) ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            var liveQuests = Find.QuestManager.QuestsListForReading;
            RebindLettersToLiveQuests(letters, liveQuests, ClientLetterQuestIds);
            RebindOpenQuestsWindowSelection(liveQuests);
            applied = true;
        });
        return applied;
    }

    internal static bool RebindOpenQuestsWindowSelection(IList<Quest>? liveQuests)
    {
        if (QuestsWindowSelectedField == null) return false;
        var qWin = Find.WindowStack?.WindowOfType<MainTabWindow_Quests>();
        if (qWin == null) return false;
        if (QuestsWindowSelectedField.GetValue(qWin) is not Quest oldSel)
            return false;

        Quest? replacement = null;
        if (liveQuests != null)
        {
            for (int i = 0; i < liveQuests.Count; i++)
            {
                var q = liveQuests[i];
                if (q != null && q.id == oldSel.id)
                {
                    replacement = q;
                    break;
                }
            }
        }
        QuestsWindowSelectedField.SetValue(qWin, replacement);
        return true;
    }

    private static void ApplyDialogOpenOnClient(WorldEventMessage msg)
    {
        int dialogId = msg.PrimaryId;
        InvokedClientDialogIds.Remove(dialogId);
        if (ClientDialogsById.TryGetValue(dialogId, out var oldDlg) && oldDlg != null)
        {
            ClientDialogIds.Remove(oldDlg);
            ClientDialogsById.Remove(dialogId);
            MirrorSyncRuntime.RunAsRemoteApply(() => oldDlg.Close(doCloseSound: false));
        }

        if (!string.IsNullOrEmpty(msg.DefName))
        {
            ClientModalTypeById[dialogId] = msg.DefName;
            var existingNative = FindUnboundClientModalOfType(Find.WindowStack?.Windows, msg.DefName);
            if (existingNative != null)
            {
                ClientDialogsById[dialogId] = existingNative;
                ClientDialogIds[existingNative] = dialogId;
                return;
            }
        }
        else
        {
            ClientModalTypeById.Remove(dialogId);
        }

        var node = new DiaNode((TaggedString)(msg.Text ?? string.Empty));
        Dialog_NodeTree? createdDialog = null;
        if (msg.Options != null && msg.Options.Count > 0)
        {
            for (int i = 0; i < msg.Options.Count; i++)
            {
                var optInfo = msg.Options[i];
                int capturedIdx = optInfo.Index;
                bool shouldClose = optInfo.ResolveTree;
                var opt = new DiaOption(optInfo.Text)
                {
                    disabled = optInfo.Disabled,
                    disabledReason = optInfo.DisabledReason,
                    // Keep resolveTree=false so DiaOption.Activate doesn't close the dialog BEFORE action()
                    // runs (which would emit DialogClose ahead of DialogOptionInvoke on Host).
                    resolveTree = false,
                    action = () =>
                    {
                        if (!InvokedClientDialogIds.Add(dialogId)) return;
                        SendToHost(new WorldEventMessage(
                            RimCoopSession.HostEpoch,
                            WorldEventKind.DialogOptionInvoke,
                            dialogId,
                            capturedIdx,
                            -1, 0, 0, false,
                            string.Empty, string.Empty, string.Empty));
                        if (shouldClose)
                            createdDialog?.Close(doCloseSound: false);
                    }
                };
                node.options.Add(opt);
            }
        }
        else
        {
            node.options.Add(new DiaOption("OK".Translate()) { resolveTree = true });
        }

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            var dialog = new Dialog_NodeTree(node, delayInteractivity: false, radioMode: false, title: string.IsNullOrEmpty(msg.Title) ? null : msg.Title);
            createdDialog = dialog;
            ClientDialogsById[dialogId] = dialog;
            ClientDialogIds[dialog] = dialogId;
            Find.WindowStack?.Add(dialog);
        });
    }

    private static void ApplyDialogCloseOnClient(int dialogId)
    {
        if (dialogId == VictoryCreditsDialogId)
        {
            MirrorSyncRuntime.RunAsRemoteApply(() => CloseActiveVictoryCreditsLocally(resumeNormalSpeedOnPlay: false));
            return;
        }
        ClientModalTypeById.Remove(dialogId);
        if (!ClientDialogsById.TryGetValue(dialogId, out var dialog)) return;
        ClientDialogsById.Remove(dialogId);
        if (dialog != null)
            ClientDialogIds.Remove(dialog);
        InvokedClientDialogIds.Remove(dialogId);
        if (dialog != null)
        {
            MirrorSyncRuntime.RunAsRemoteApply(() => dialog.Close(doCloseSound: false));
        }
    }

    private static void CloseActiveVictoryCreditsLocally(bool resumeNormalSpeedOnPlay)
    {
        RitualAndLaunchSync.ResetShipCountdownState();
        var windows = Find.WindowStack?.Windows;
        if (windows != null)
        {
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                if (windows[i] is Screen_Credits credits)
                {
                    credits.Close(doCloseSound: false);
                }
            }
        }
        ScreenFader.SetColor(UnityEngine.Color.clear);
        if (resumeNormalSpeedOnPlay && Current.ProgramState == ProgramState.Playing && Find.TickManager != null)
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
        }
    }

    // ---- Harmony Hooks ----

    internal static bool ShouldBlockClientLocalLetterReceive(
        bool isMirrorLoading,
        bool isCurrentGameMirror,
        bool isApplyingRemote)
    {
        return (isMirrorLoading || isCurrentGameMirror) && !isApplyingRemote;
    }

    private static bool PlayLog_Add_Prefix()
    {
        if (Scribe.mode != LoadSaveMode.Inactive) return true;
        return !ShouldBlockClientLocalLetterReceive(
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            MirrorSyncRuntime.IsApplyingRemote);
    }

    private static void PlayLog_Add_Postfix(LogEntry? __0)
    {
        if (__0 == null || Scribe.mode != LoadSaveMode.Inactive || !CanBroadcastFromHost)
            return;
        if (!TryBuildPlayLogEntryMessage(__0, RimCoopSession.HostEpoch, Math.Max(1, GenTicks.TicksGame), out var msg))
            return;
        Broadcast(msg);
    }

    internal static bool TryBuildPlayLogEntryMessage(
        LogEntry? entry,
        long hostEpoch,
        int spokenTick,
        out WorldEventMessage msg)
    {
        msg = default;
        if (entry == null || hostEpoch <= 0) return false;

        List<(string Key, string Value)>? producedEntries = null;
        for (int i = 0; i < PlayLogHooks.Count; i++)
        {
            var hook = PlayLogHooks[i].BeforeHostPublish;
            if (hook == null) continue;
            try
            {
                string? produced = hook(entry);
                if (!string.IsNullOrEmpty(produced))
                {
                    string bounded = produced.Length <= MaxPlayLogCompanionChars
                        ? produced
                        : produced.Substring(0, MaxPlayLogCompanionChars);
                    (producedEntries ??= new()).Add((PlayLogHooks[i].Key, bounded));
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimCoop.WorldEvent] PlayLog publish hook '{PlayLogHooks[i].Key}' failed: {ex.Message}");
            }
        }
        string companionMeta = EncodePlayLogCompanion(producedEntries);

        if (!ThingScribeSerializer.TrySerializeDeepExposable(entry, out string xml) ||
            string.IsNullOrEmpty(xml) ||
            xml.Length > MaxPlayLogEntryChars)
        {
            return false;
        }

        int logId = LogEntryLogIdField?.GetValue(entry) is int id ? id : 0;
        int mapId = -1;
        if (entry is PlayLogEntry_Interaction &&
            PlayLogInteractionInitiatorField?.GetValue(entry) is Pawn initiator &&
            initiator.MapHeld != null)
        {
            mapId = initiator.MapHeld.uniqueID;
        }
        else if (Find.CurrentMap != null)
        {
            mapId = Find.CurrentMap.uniqueID;
        }

        msg = new WorldEventMessage(
            hostEpoch,
            WorldEventKind.PlayLogEntryAdded,
            PrimaryId: logId,
            SecondaryId: Math.Max(1, spokenTick),
            MapId: mapId,
            CellX: 0,
            CellZ: 0,
            Flag: false,
            DefName: entry.GetType().FullName ?? entry.GetType().Name,
            Title: companionMeta,
            Text: xml);
        return true;
    }

    private static bool ContainsPlayLogEntry(int id)
    {
        if (id <= 0 || Find.PlayLog?.AllEntries is not { } existing) return false;
        for (int i = 0; i < existing.Count; i++)
            if (existing[i] != null && LogEntryLogIdField?.GetValue(existing[i]) is int eid && eid == id)
                return true;
        return false;
    }

    internal static bool ApplyPlayLogEntryAddedOnClient(in WorldEventMessage msg)
    {
        var playLog = Find.PlayLog;
        if (playLog == null || string.IsNullOrEmpty(msg.Text) || msg.Text.Length > MaxPlayLogEntryChars)
            return false;

        if (ContainsPlayLogEntry(msg.PrimaryId)) return false;

        var targetMap = (msg.MapId >= 0 ? EntityLookup.FindMap(msg.MapId) : null) ?? Find.CurrentMap;
        bool added = false;
        var message = msg;
        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            if (!ThingScribeSerializer.TryDeserializeDeepExposable<LogEntry>(message.Text, targetMap, out var entry) ||
                entry == null)
            {
                return;
            }

            if (entry is PlayLogEntry_Interaction)
            {
                if (PlayLogInteractionInitiatorField?.GetValue(entry) == null)
                    return;
                if (entry.GetType() == typeof(PlayLogEntry_Interaction) &&
                    PlayLogInteractionRecipientField?.GetValue(entry) == null)
                    return;
            }

            if (entry is PlayLogEntry_InteractionWithMany &&
                PlayLogInteractionWithManyRecipientsField?.GetValue(entry) is not List<Pawn> { Count: > 0 })
            {
                return;
            }

            if (message.PrimaryId > 0 && LogEntryLogIdField != null)
                LogEntryLogIdField.SetValue(entry, message.PrimaryId);

            string companion = message.Title ?? string.Empty;
            var keyedCompanion = DecodePlayLogCompanion(companion);
            int spokenTick = Math.Max(1, message.SecondaryId);
            for (int i = 0; i < PlayLogHooks.Count; i++)
            {
                var before = PlayLogHooks[i].BeforeClientAdd;
                if (before == null) continue;
                string slice = keyedCompanion != null
                    ? (keyedCompanion.TryGetValue(PlayLogHooks[i].Key, out var value) ? value : string.Empty)
                    : companion;
                try { before(entry, slice, spokenTick); }
                catch (Exception ex)
                {
                    Log.Warning($"[RimCoop.WorldEvent] PlayLog pre-add hook '{PlayLogHooks[i].Key}' failed: {ex.Message}");
                }
            }

            playLog.Add(entry);
            added = true;

            for (int i = 0; i < PlayLogHooks.Count; i++)
            {
                var after = PlayLogHooks[i].AfterClientAdd;
                if (after == null) continue;
                string slice = keyedCompanion != null
                    ? (keyedCompanion.TryGetValue(PlayLogHooks[i].Key, out var value) ? value : string.Empty)
                    : companion;
                try { after(entry, slice, spokenTick); }
                catch (Exception ex)
                {
                    Log.Warning($"[RimCoop.WorldEvent] PlayLog post-add hook '{PlayLogHooks[i].Key}' failed: {ex.Message}");
                }
            }
        });
        return added;
    }

    private static string EncodePlayLogCompanion(List<(string Key, string Value)>? entries)
    {
        if (entries == null || entries.Count == 0) return string.Empty;
        if (entries.Count == 1) return entries[0].Value;
        var sb = new System.Text.StringBuilder(MultiHookCompanionPrefix);
        for (int i = 0; i < entries.Count; i++)
        {
            var (key, value) = entries[i];
            string entryText = $"{key.Length}:{key}{value.Length}:{value};";
            if (sb.Length + entryText.Length > MaxPlayLogCompanionChars) break;
            sb.Append(entryText);
        }
        return sb.ToString();
    }

    private static Dictionary<string, string>? DecodePlayLogCompanion(string companion)
    {
        if (!companion.StartsWith(MultiHookCompanionPrefix, StringComparison.Ordinal)) return null;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        int pos = MultiHookCompanionPrefix.Length;
        while (pos < companion.Length)
        {
            if (!TryReadLengthPrefixed(companion, ref pos, out string key) ||
                !TryReadLengthPrefixed(companion, ref pos, out string value) ||
                pos >= companion.Length || companion[pos] != ';')
                return map;
            pos++;
            map[key] = value;
        }
        return map;
    }

    private static bool TryReadLengthPrefixed(string text, ref int pos, out string value)
    {
        value = string.Empty;
        int colon = text.IndexOf(':', pos);
        if (colon <= pos || !int.TryParse(text.AsSpan(pos, colon - pos), out int len) || len < 0)
            return false;
        int start = colon + 1;
        if (start + len > text.Length) return false;
        value = text.Substring(start, len);
        pos = start + len;
        return true;
    }

    [ThreadStatic]
    private static int _suppressLetterAutoPauseDepth;

    internal static bool ShouldSuppressLetterAutoPause(bool? activeMultiplayerOverride = null) =>
        _suppressLetterAutoPauseDepth > 0 &&
        (activeMultiplayerOverride ?? WindowLifecycleHub.IsActiveMultiplayerSession());

    internal static void RunInsideLetterAutoPauseSuppressionForTest(Action action)
    {
        _suppressLetterAutoPauseDepth++;
        try { action(); }
        finally { _suppressLetterAutoPauseDepth--; }
    }

    internal static bool TickManager_Pause_Prefix() => !ShouldSuppressLetterAutoPause();

    private static bool LetterStack_ReceiveLetter_Prefix(out bool __state)
    {
        __state = false;
        if (ShouldBlockClientLocalLetterReceive(
                MirrorWorldBootstrap.IsMirrorWorldLoading,
                MirrorWorldBootstrap.IsCurrentGameMirror,
                MirrorSyncRuntime.IsApplyingRemote))
        {
            return false;
        }
        if (WindowLifecycleHub.IsActiveMultiplayerSession())
        {
            _suppressLetterAutoPauseDepth++;
            __state = true;
        }
        return true;
    }

    private static void LetterStack_ReceiveLetter_Finalizer(bool __state)
    {
        if (__state && _suppressLetterAutoPauseDepth > 0)
            _suppressLetterAutoPauseDepth--;
    }

    private static void LetterStack_ReceiveLetter_Postfix(Letter __0, int __2)
    {
        if (__0 == null || __2 > 0 || !__0.CanShowInLetterStack || !CanBroadcastFromHost) return;

        // Wait for the generation tick to finish before capturing newly created quest dependencies.
        bool waitForQuest = __0 is ChoiceLetter { quest: not null } ||
            (Find.QuestManager != null && (!_hasPolledQuestSig || ComputeQuestManagerSignature(Find.QuestManager) != _lastPolledQuestSig));

        var message = BuildLetterReceiveMessage(__0);
        if (waitForQuest)
        {
            PendingQuestLetters.Add(message);
            _questDirty = true;
            _lastQuestPushMs = 0;
        }
        else Broadcast(message);
    }

    private static WorldEventMessage BuildLetterReceiveMessage(Letter letter)
    {
        string defName = letter.def?.defName ?? "NeutralEvent";
        string label = letter.Label.ToString();
        string text = BuildLetterPayloadText(letter);

        int mapId = -1;
        int targetThingId = -1;
        int cellX = 0;
        int cellZ = 0;
        bool hasCell = false;

        if (letter.lookTargets != null && letter.lookTargets.IsValid())
        {
            var primary = letter.lookTargets.TryGetPrimaryTarget();
            if (primary.IsValid)
            {
                if (primary.Thing != null && primary.Thing.Spawned && primary.Thing.Map != null)
                {
                    mapId = primary.Thing.Map.uniqueID;
                    targetThingId = primary.Thing.thingIDNumber;
                    cellX = primary.Thing.Position.x;
                    cellZ = primary.Thing.Position.z;
                    hasCell = true;
                }
                else if (primary.Map != null && primary.Cell.IsValid)
                {
                    mapId = primary.Map.uniqueID;
                    cellX = primary.Cell.x;
                    cellZ = primary.Cell.z;
                    hasCell = true;
                }
            }
        }

        return new WorldEventMessage(
            RimCoopSession.HostEpoch,
            WorldEventKind.LetterReceive,
            letter.ID,
            targetThingId,
            mapId,
            cellX,
            cellZ,
            hasCell,
            defName,
            label,
            text);
    }

    private static bool LetterStack_LetterStackUpdate_Prefix(LetterStack __instance, ref int ___mouseoverLetterIndex)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return true;
        var letters = __instance?.LettersListForReading;
        if (letters != null && ___mouseoverLetterIndex >= 0 && ___mouseoverLetterIndex < letters.Count)
        {
            try { letters[___mouseoverLetterIndex]?.lookTargets.TryHighlight(); } catch { }
        }
        ___mouseoverLetterIndex = -1;
        return false;
    }

    internal static bool LetterStack_RemoveLetter_Prefix(Letter __0)
    {
        if (__0 == null || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (__0 is ChoiceLetter_GrowthMoment)
                return false;
            if (MirrorWorldBootstrap.IsMirrorWorldReady && RimCoopSession.HostEpoch > 0)
            {
                SendToHost(new WorldEventMessage(
                    RimCoopSession.HostEpoch,
                    WorldEventKind.LetterRemove,
                    __0.ID,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
        }
        return true;
    }

    private static void LetterStack_RemoveLetter_Postfix(Letter __0)
    {
        if (__0 == null) return;
        // PLAY-40: Whenever a letter is removed on Host or Client (resolution, peer ChoiceLetterOption,
        // or expiration), auto-close any open ChoiceLetter dialog for __0.ID so forcePause never locks up.
        RimCoop.Commands.ColonyStateSync.CloseOpenChoiceLetterWindows(__0.ID);
        if (!CanBroadcastFromHost) return;
        PendingQuestLetters.RemoveAll(m => m.PrimaryId == __0.ID);
        Broadcast(new WorldEventMessage(
            RimCoopSession.HostEpoch,
            WorldEventKind.LetterRemove,
            __0.ID,
            0, -1, 0, 0, false,
            string.Empty, string.Empty, string.Empty));
    }

    internal static string CaptureChosenQuestChoiceSignature(Quest? quest)
    {
        var parts = quest?.PartsListForReading;
        if (parts == null) return string.Empty;
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i] is QuestPart_Choice qp && qp.choices is { Count: 1 } && qp.choices[0]?.rewards is { Count: > 0 } rewards)
            {
                return BuildQuestChoiceSignature(rewards);
            }
        }
        return string.Empty;
    }

    internal static int ResolvePendingQuestChoicesBeforeAccept(Quest? quest, string? preferredSignature = null)
    {
        var parts = quest?.PartsListForReading;
        if (parts == null) return 0;
        int resolved = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i] is not QuestPart_Choice qp || qp.choiceUsed || qp.choices == null || qp.choices.Count <= 1)
                continue;
            QuestPart_Choice.Choice picked = qp.choices[0];
            if (!string.IsNullOrEmpty(preferredSignature))
            {
                for (int c = 0; c < qp.choices.Count; c++)
                {
                    var cand = qp.choices[c];
                    if (cand?.rewards != null && string.Equals(BuildQuestChoiceSignature(cand.rewards), preferredSignature, StringComparison.Ordinal))
                    {
                        picked = cand;
                        break;
                    }
                }
            }
            qp.Choose(picked);
            resolved++;
        }
        return resolved;
    }

    private static string BuildQuestChoiceSignature(List<Reward> rewards)
    {
        if (rewards == null || rewards.Count == 0) return string.Empty;
        var sb = new System.Text.StringBuilder(64);
        for (int i = 0; i < rewards.Count; i++)
        {
            var r = rewards[i];
            if (r == null) continue;
            if (sb.Length > 0) sb.Append('|');
            sb.Append(r.GetType().Name).Append(':').Append(r.TotalMarketValue.ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static bool Quest_Accept_Prefix(Quest __instance, Pawn __0)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (__instance == null) return false;
        string choiceSig = CaptureChosenQuestChoiceSignature(__instance);
        SendToHost(new WorldEventMessage(
            RimCoopSession.HostEpoch,
            WorldEventKind.QuestAction,
            __instance.id,
            (int)QuestActionKind.Accept,
            __0?.MapHeld?.uniqueID ?? -1,
            __0?.thingIDNumber ?? -1,
            0, false,
            string.Empty, choiceSig, string.Empty));
        return false;
    }

    private static void Quest_Mutated_Postfix()
    {
        if (CanBroadcastFromHost) _questDirty = true;
    }

    private readonly struct QuestDismissBeforeState(Quest? quest, bool dismissed, bool hiddenInUi)
    {
        public Quest? Quest { get; } = quest;
        public bool Dismissed { get; } = dismissed;
        public bool HiddenInUi { get; } = hiddenInUi;
    }

    private static void QuestsWindow_DoDismissButton_Prefix(MainTabWindow_Quests __instance, out QuestDismissBeforeState __state)
    {
        __state = default;
        if (MirrorSyncRuntime.IsApplyingRemote || __instance == null) return;
        if (QuestsWindowSelectedField?.GetValue(__instance) is Quest selected)
            __state = new QuestDismissBeforeState(selected, selected.dismissed, selected.hiddenInUI);
    }

    private static void QuestsWindow_DoDismissButton_Postfix(QuestDismissBeforeState __state)
    {
        var quest = __state.Quest;
        if (quest == null || MirrorSyncRuntime.IsApplyingRemote) return;
        bool hiddenChanged = quest.hiddenInUI != __state.HiddenInUi;
        bool dismissedChanged = quest.dismissed != __state.Dismissed;
        if (!hiddenChanged && !dismissedChanged) return;

        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            if (CoopPresenceManager.IsLocalSpectator)
            {
                quest.dismissed = __state.Dismissed;
                quest.hiddenInUI = __state.HiddenInUi;
                return;
            }
            int mode = hiddenChanged && quest.hiddenInUI ? 2 : (quest.dismissed ? 0 : 1);
            bool sent = SendToHost(new WorldEventMessage(
                RimCoopSession.HostEpoch,
                WorldEventKind.QuestAction,
                quest.id,
                (int)QuestActionKind.Dismiss,
                -1,
                mode,
                0,
                false,
                string.Empty,
                string.Empty,
                string.Empty));
            if (!sent)
            {
                quest.dismissed = __state.Dismissed;
                quest.hiddenInUI = __state.HiddenInUi;
                if (LanguageDatabase.activeLanguage != null)
                {
                    MirrorSyncRuntime.RunAsLocalOnlyFeedback(() =>
                        Messages.Message("RimCoop_SendFailed".Translate(), MessageTypeDefOf.RejectInput, historical: false));
                }
            }
        }
        else if (CanBroadcastFromHost)
        {
            _questDirty = true;
            _lastQuestPushMs = 0;
            FlushTick(Environment.TickCount64);
        }
    }

    internal static void DismissQuestSynced(Quest? quest, bool dismissed = true)
    {
        if (quest == null) return;
        if (MirrorWorldBootstrap.IsCurrentGameMirror)
        {
            SendToHost(new WorldEventMessage(
                RimCoopSession.HostEpoch,
                WorldEventKind.QuestAction,
                quest.id,
                (int)QuestActionKind.Dismiss,
                -1,
                dismissed ? 0 : 1,
                0,
                false,
                string.Empty,
                string.Empty,
                string.Empty));
            return;
        }

        quest.dismissed = dismissed;
        foreach (var subquest in quest.GetSubquests())
            subquest.dismissed = dismissed;
        if (CanBroadcastFromHost)
        {
            _questDirty = true;
            _lastQuestPushMs = 0;
            FlushTick(Environment.TickCount64);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }
    }

    internal static bool IsHostSystemMenuOpen(IList<Window>? windows = null)
    {
        var openTab = (Find.UIRoot as UIRoot_Play)?.mainButtonsRoot?.tabs?.OpenTab;
        if (openTab != null &&
            string.Equals(openTab.defName, "Menu", StringComparison.Ordinal))
        {
            return true;
        }

        windows ??= Find.WindowStack?.Windows;
        if (windows == null) return false;
        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (w is MainTabWindow_Menu or Dialog_Options or Dialog_FileList or Dialog_ModSettings or Dialog_KeyBindings or Page)
                return true;
        }
        return false;
    }

    private static readonly Dictionary<Type, bool> LocalUiPickerWindowTypeCache = new();

    internal static bool IsLocalPlayerUiPickerOrConfigWindow(Type? winType)
    {
        if (winType == null) return false;
        if (LocalUiPickerWindowTypeCache.TryGetValue(winType, out bool cached))
            return cached;

        bool result = DetectLocalPlayerUiPickerOrConfigWindow(winType);
        LocalUiPickerWindowTypeCache[winType] = result;
        return result;
    }

    private static bool DetectLocalPlayerUiPickerOrConfigWindow(Type winType)
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (Type? cur = winType; cur != null && cur != typeof(Window) && cur != typeof(object); cur = cur.BaseType)
        {
            if (!ThingScribeSerializer.IsNonCoreModType(cur))
                break;

            FieldInfo[] fields;
            try
            {
                fields = cur.GetFields(Flags);
            }
            catch
            {
                continue;
            }

            for (int i = 0; i < fields.Length; i++)
            {
                var ft = fields[i].FieldType;
                if (IsLocalUiPickerTargetType(ft))
                    return true;
                var elem = TryGetCollectionElementType(ft);
                if (elem != null && IsLocalUiPickerTargetType(elem))
                    return true;
            }
        }
        return false;
    }

    private static Type? TryGetCollectionElementType(Type t)
    {
        if (t == typeof(string)) return null;
        if (t.IsArray) return t.GetElementType();
        if (t.IsGenericType)
        {
            var args = t.GetGenericArguments();
            if (args.Length == 1) return args[0];
        }
        try
        {
            var ifaces = t.GetInterfaces();
            for (int i = 0; i < ifaces.Length; i++)
            {
                var iface = ifaces[i];
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    return iface.GetGenericArguments()[0];
            }
        }
        catch
        {
            // Ignore reflection errors on dynamic/broken mod types.
        }
        return null;
    }

    private static bool IsLocalUiPickerTargetType(Type t)
    {
        if (t == typeof(object)) return false;
        return typeof(IPlantToGrowSettable).IsAssignableFrom(t) ||
               typeof(Zone).IsAssignableFrom(t) ||
               typeof(Area).IsAssignableFrom(t) ||
               typeof(IBillGiver).IsAssignableFrom(t) ||
               typeof(BillStack).IsAssignableFrom(t) ||
               typeof(Bill).IsAssignableFrom(t) ||
               typeof(ThingFilter).IsAssignableFrom(t) ||
               typeof(StorageSettings).IsAssignableFrom(t) ||
               typeof(IStoreSettingsParent).IsAssignableFrom(t) ||
               typeof(Policy).IsAssignableFrom(t) ||
               typeof(Designator).IsAssignableFrom(t) ||
               typeof(InspectTabBase).IsAssignableFrom(t) ||
               typeof(MainButtonDef).IsAssignableFrom(t) ||
               typeof(Mod).IsAssignableFrom(t) ||
               typeof(ModSettings).IsAssignableFrom(t);
    }

    /// <summary>
    /// State-only multiplayer dialog policy: Host event/letter/naming/confirmation/mod story dialogs
    /// remain local to Host and are NEVER broadcast as <see cref="WorldEventKind.DialogOpen"/> popups
    /// to other players. Resulting gameplay state syncs cleanly once confirmed.
    /// </summary>
    internal static bool IsSyncableHostForcePauseModal(Window? win) => false;

    internal static Window? FindUnboundClientModalOfType(IList<Window>? windows, string? fullTypeName)
    {
        if (windows == null || string.IsNullOrEmpty(fullTypeName)) return null;
        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (w == null || w is Dialog_NodeTree || ClientDialogIds.ContainsKey(w)) continue;
            if (string.Equals(w.GetType().FullName, fullTypeName, StringComparison.Ordinal))
                return w;
        }
        return null;
    }

    internal static bool TryBindNativeClientModalToPendingProxy(Window? addedWindow, out Window? placeholderToClose)
    {
        placeholderToClose = null;
        if (addedWindow == null || addedWindow is Dialog_NodeTree || ClientDialogIds.ContainsKey(addedWindow))
            return false;

        string? fullTypeName = addedWindow.GetType().FullName;
        if (string.IsNullOrEmpty(fullTypeName)) return false;

        int matchedDialogId = -1;
        foreach (var kvp in ClientModalTypeById)
        {
            if (!string.Equals(kvp.Value, fullTypeName, StringComparison.Ordinal)) continue;
            if (ClientDialogsById.TryGetValue(kvp.Key, out var curWin) && curWin is Dialog_NodeTree)
            {
                matchedDialogId = kvp.Key;
                placeholderToClose = curWin;
                break;
            }
        }

        if (matchedDialogId < 0) return false;

        if (placeholderToClose != null)
            ClientDialogIds.Remove(placeholderToClose);

        ClientDialogsById[matchedDialogId] = addedWindow;
        ClientDialogIds[addedWindow] = matchedDialogId;
        return true;
    }

    internal static void RegisterPendingClientProxyForTest(int dialogId, string modalFullTypeName, Dialog_NodeTree placeholder)
    {
        ClientModalTypeById[dialogId] = modalFullTypeName;
        ClientDialogsById[dialogId] = placeholder;
        ClientDialogIds[placeholder] = dialogId;
    }

    internal static bool IsClientWindowBoundToDialogId(Window win, int expectedDialogId) =>
        ClientDialogIds.TryGetValue(win, out int id) && id == expectedDialogId;

    private static void WindowStack_Add_Postfix(Window __0)
    {
        if (__0 == null) return;

        if (__0 is Screen_Credits)
        {
            if (MirrorWorldBootstrap.IsCurrentGameMirror)
                RitualAndLaunchSync.ResetShipCountdownState();
            return;
        }

        // State-only sync policy: Host event/story/naming/confirmation dialogs stay local to Host
        // and never broadcast DialogOpen popups to Clients.
    }

    internal static void NotifyHostDialogNodeChanged(Dialog_NodeTree? dialog)
    {
        // State-only sync policy: Host Dialog_NodeTree transitions stay local to Host.
    }

    private static void WindowStack_TryRemove_Postfix(Window __0, bool __result)
    {
        if (!__result || __0 == null) return;

        if (__0 is Screen_Credits && !MirrorSyncRuntime.IsApplyingRemote)
        {
            if (MirrorWorldBootstrap.IsCurrentGameMirror &&
                MirrorWorldBootstrap.IsMirrorWorldReady &&
                RimCoopSession.HostEpoch > 0)
            {
                SendToHost(new WorldEventMessage(
                    RimCoopSession.HostEpoch,
                    WorldEventKind.DialogClose,
                    VictoryCreditsDialogId,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
            else if (CanBroadcastFromHost)
            {
                Broadcast(new WorldEventMessage(
                    RimCoopSession.HostEpoch,
                    WorldEventKind.DialogClose,
                    VictoryCreditsDialogId,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
            return;
        }

        if (ClientDialogIds.TryGetValue(__0, out int clientDialogId))
        {
            ClientDialogIds.Remove(__0);
            ClientDialogsById.Remove(clientDialogId);
            ClientModalTypeById.Remove(clientDialogId);
            bool alreadyInvokedOption = InvokedClientDialogIds.Remove(clientDialogId);
            if (!alreadyInvokedOption &&
                !MirrorSyncRuntime.IsApplyingRemote &&
                MirrorWorldBootstrap.IsCurrentGameMirror &&
                MirrorWorldBootstrap.IsMirrorWorldReady &&
                RimCoopSession.HostEpoch > 0)
            {
                SendToHost(new WorldEventMessage(
                    RimCoopSession.HostEpoch,
                    WorldEventKind.DialogClose,
                    clientDialogId,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
        }

        if (CanBroadcastFromHost && __0 is Dialog_GiveName)
        {
            MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
            MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
        }

        if (HostDialogIds.TryGetValue(__0, out int dialogId))
        {
            HostDialogIds.Remove(__0);
            HostDialogsById.Remove(dialogId);
            ConsumedHostDialogIds.Remove(dialogId);
            if (CanBroadcastFromHost)
            {
                Broadcast(new WorldEventMessage(
                    RimCoopSession.HostEpoch,
                    WorldEventKind.DialogClose,
                    dialogId,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
        }
    }

    /// <summary>
    /// State-only sync policy: late-joining Clients never receive Host's locally open event/story modals.
    /// </summary>
    internal static void SendActiveHostDialogsToPeer(int peerId)
    {
    }

    /// <summary>
    /// Replays any unarchived Host letters (withheld from the Scribe snapshot by
    /// <see cref="MirrorWorldBootstrap.TemporarilyWithholdUnarchivedLetters"/> so Scribe does not warn
    /// on mod letters removed from <see cref="Archive"/>, e.g. Better GC) to a newly ready peer.
    /// </summary>
    internal static void SendUnarchivedHostLettersToPeer(int peerId)
    {
        if (!RimCoopSession.IsHost || RimCoopSession.HostEpoch <= 0 || Current.ProgramState != ProgramState.Playing)
            return;

        var stackLetters = Find.LetterStack?.LettersListForReading;
        var archivables = Find.Archive?.ArchivablesListForReading;
        if (stackLetters == null || stackLetters.Count == 0 || archivables == null)
            return;

        HashSet<IArchivable>? archivedSet = null;
        for (int i = 0; i < stackLetters.Count; i++)
        {
            var letter = stackLetters[i];
            if (letter == null) continue;
            archivedSet ??= new HashSet<IArchivable>(archivables);
            if (archivedSet.Contains(letter)) continue;

            var msg = BuildLetterReceiveMessage(letter);
            RimCoopSession.TrySendToPeer(peerId, PacketType.WorldEventSync, WorldEventProtocol.Encode(msg), dropIfFull: false);
        }
    }

    // ---- Internal Helpers ----

    internal const string ScribedLetterPrefix = "SCRIBE:";
    internal const int MaxScribedLetterChars = 32768;
    internal static readonly MethodInfo? GrowthMomentTrySetChoicesMethod =
        AccessTools.Method(typeof(ChoiceLetter_GrowthMoment), "TrySetChoices");

    internal static string BuildLetterPayloadText(Letter letter)
    {
        if (letter == null) return string.Empty;
        if (letter is ChoiceLetter_GrowthMoment { choiceMade: false } gm &&
            (gm.passionChoices == null || gm.traitChoices == null))
        {
            GrowthMomentTrySetChoicesMethod?.Invoke(gm, null);
        }
        if (ThingScribeSerializer.TrySerializeDeepExposable(letter, out string xml) &&
            !string.IsNullOrEmpty(xml) &&
            xml.Length <= MaxScribedLetterChars)
        {
            return ScribedLetterPrefix + xml;
        }
        return ExtractLetterText(letter);
    }

    internal static bool TryDeserializeScribedLetter(string? payloadText, Map? targetMap, out Letter? letter)
    {
        letter = null;
        if (string.IsNullOrEmpty(payloadText) ||
            !payloadText.StartsWith(ScribedLetterPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string xml = payloadText.Substring(ScribedLetterPrefix.Length);
        return ThingScribeSerializer.TryDeserializeDeepExposable<Letter>(xml, targetMap, out letter) &&
               letter != null;
    }

    private static int GetOrAssignHostDialogId(Window win)
    {
        if (HostDialogIds.TryGetValue(win, out int existingId))
        {
            ConsumedHostDialogIds.Remove(existingId);
            HostDialogsById[existingId] = win;
            return existingId;
        }

        int dialogId = _nextDialogId++;
        HostDialogsById[dialogId] = win;
        HostDialogIds[win] = dialogId;
        return dialogId;
    }

    private static bool TryBuildDialogOpenMessage(Dialog_NodeTree dialog, out WorldEventMessage msg)
    {
        msg = default;
        var curNode = DialogCurNodeField?.GetValue(dialog) as DiaNode;
        if (curNode == null) return false;

        int dialogId = GetOrAssignHostDialogId(dialog);
        string title = DialogTitleField?.GetValue(dialog) as string ?? string.Empty;
        if (string.IsNullOrEmpty(title) && dialog is Dialog_Negotiation negotiation)
        {
            string? commLabel = (DialogNegotiationCommTargetField?.GetValue(negotiation) as ICommunicable)?.GetCallLabel();
            string? negLabel = (DialogNegotiationNegotiatorField?.GetValue(negotiation) as Pawn)?.LabelShortCap;
            title = !string.IsNullOrEmpty(commLabel) && !string.IsNullOrEmpty(negLabel)
                ? $"{commLabel} ({negLabel})"
                : (commLabel ?? negLabel ?? string.Empty);
        }
        string text = curNode.text.ToString();
        var options = new List<DialogOptionInfo>();
        if (curNode.options != null)
        {
            for (int i = 0; i < curNode.options.Count; i++)
            {
                var opt = curNode.options[i];
                if (opt == null) continue;
                string optText = DiaOptionTextField?.GetValue(opt) as string ?? $"Option {i + 1}";
                options.Add(new DialogOptionInfo(i, optText, opt.disabled, opt.disabledReason ?? string.Empty, opt.resolveTree));
            }
        }

        msg = new WorldEventMessage(
            RimCoopSession.HostEpoch,
            WorldEventKind.DialogOpen,
            dialogId,
            0, -1, 0, 0, false,
            string.Empty,
            title,
            text,
            options);
        return true;
    }

    private static bool TryBuildForcePauseModalProxyMessage(Window win, out WorldEventMessage msg)
    {
        int dialogId = GetOrAssignHostDialogId(win);
        string fullTypeName = win.GetType().FullName ?? win.GetType().Name;
        string title = !string.IsNullOrWhiteSpace(win.optionalTitle)
            ? win.optionalTitle
            : win.GetType().Name;
        string bodyText = title;
        List<DialogOptionInfo> options;

        if (win is Dialog_GiveName giveName)
        {
            string cur1 = GiveNameCurNameField?.GetValue(giveName) as string ?? string.Empty;
            bool useSecond = GiveNameUseSecondField?.GetValue(giveName) is true;
            string cur2 = useSecond ? (GiveNameCurSecondNameSafe(giveName)) : string.Empty;
            BuildDialogGiveNameLocalizedText(giveName, useSecond, cur1, cur2, out title, out bodyText);
            string okLabel = LanguageDatabase.activeLanguage != null ? "OK".Translate().ToString() : "OK";
            string randLabel = LanguageDatabase.activeLanguage != null ? "Randomize".Translate().ToString() : "Randomize";
            options = new List<DialogOptionInfo>(2)
            {
                new DialogOptionInfo(0, okLabel, false, string.Empty, true),
                new DialogOptionInfo(1, randLabel, false, string.Empty, false)
            };
        }
        else if (win is Dialog_ChooseNewWanderers)
        {
            fullTypeName = string.Empty;
            BuildDialogChooseNewWanderersProxy(out title, out bodyText, out options);
        }
        else if (win is Dialog_MessageBox msgBox)
        {
            fullTypeName = string.Empty;
            title = msgBox.title ?? string.Empty;
            bodyText = ResolveTaggedStringSafe(msgBox.text);
            if (string.IsNullOrWhiteSpace(bodyText))
                bodyText = !string.IsNullOrWhiteSpace(title) ? title : nameof(Dialog_MessageBox);
            options = BuildDialogMessageBoxOptions(msgBox);
        }
        else if (win is Dialog_GrowthMomentChoices growthDlg)
        {
            fullTypeName = string.Empty;
            BuildDialogGrowthMomentProxy(growthDlg, out title, out bodyText, out options);
        }
        else if (win is Dialog_NamePawn namePawnDlg)
        {
            fullTypeName = string.Empty;
            var pawn = NamePawnTargetField?.GetValue(namePawnDlg) as Pawn;
            var preview = NamePawnBuildNameMethod?.Invoke(namePawnDlg, null) as Name;
            title = pawn != null ? pawn.LabelShortCap : nameof(Dialog_NamePawn);
            bodyText = $"{title}\n• {preview?.ToStringFull ?? title}";
            string okLabel = LanguageDatabase.activeLanguage != null ? "OK".Translate().ToString() : "OK";
            string randLabel = LanguageDatabase.activeLanguage != null ? "Randomize".Translate().ToString() : "Randomize";
            options = new List<DialogOptionInfo>(2)
            {
                new DialogOptionInfo(0, okLabel, false, string.Empty, true),
                new DialogOptionInfo(1, randLabel, false, string.Empty, false)
            };
        }
        else
        {
            string closeLabel = LanguageDatabase.activeLanguage != null ? "CloseButton".Translate().ToString() : "Close";
            options = new List<DialogOptionInfo>(1)
            {
                new DialogOptionInfo(0, closeLabel, false, string.Empty, true)
            };
        }

        msg = new WorldEventMessage(
            RimCoopSession.HostEpoch,
            WorldEventKind.DialogOpen,
            dialogId,
            0, -1, 0, 0, false,
            fullTypeName,
            title,
            bodyText,
            options);
        return true;
    }

    private static string GiveNameCurSecondNameSafe(Dialog_GiveName giveName) =>
        GiveNameCurSecondField?.GetValue(giveName) as string ?? string.Empty;

    internal static void BuildDialogGiveNameLocalizedText(
        Dialog_GiveName giveName,
        bool useSecond,
        string cur1,
        string cur2,
        out string title,
        out string bodyText)
    {
        string fallbackTitle = LanguageDatabase.activeLanguage != null ? "Rename".Translate().ToString() : "Rename";
        title = !string.IsNullOrWhiteSpace(giveName.optionalTitle) ? giveName.optionalTitle : fallbackTitle;
        var pawn = GiveNameSuggestingPawnField?.GetValue(giveName) as Pawn;
        string key1 = GiveNameMessageKeyField?.GetValue(giveName) as string ?? string.Empty;
        string key2 = useSecond ? (GiveNameSecondMessageKeyField?.GetValue(giveName) as string ?? string.Empty) : string.Empty;

        string prompt1 = ResolveGiveNameMessageKey(key1, pawn);
        string prompt2 = useSecond ? ResolveGiveNameMessageKey(key2, pawn) : string.Empty;

        var sb = new System.Text.StringBuilder(128);
        sb.Append(!string.IsNullOrWhiteSpace(prompt1) ? prompt1 : title);
        sb.Append("\n• ").Append(cur1);
        if (useSecond)
        {
            if (!string.IsNullOrWhiteSpace(prompt2))
                sb.Append('\n').Append(prompt2);
            sb.Append("\n• ").Append(cur2);
        }
        bodyText = sb.ToString();
    }

    private static string ResolveGiveNameMessageKey(string key, Pawn? suggestingPawn)
    {
        if (string.IsNullOrWhiteSpace(key) || LanguageDatabase.activeLanguage == null)
            return string.Empty;
        try
        {
            return suggestingPawn != null
                ? key.Translate(suggestingPawn.LabelShort, suggestingPawn).CapitalizeFirst().ToString()
                : key.Translate().CapitalizeFirst().ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static void BuildDialogChooseNewWanderersProxy(
        out string title,
        out string bodyText,
        out List<DialogOptionInfo> options)
    {
        title = LanguageDatabase.activeLanguage != null ? "ChooseNewWanderers".Translate().ToString() : "Choose new wanderers";
        var sb = new System.Text.StringBuilder(256);
        sb.Append(title);
        var pawns = Find.GameInitData?.startingAndOptionalPawns;
        int count = pawns != null ? Math.Min(pawns.Count, Math.Max(1, Find.GameInitData?.startingPawnCount ?? pawns.Count)) : 0;
        for (int i = 0; i < count; i++)
        {
            var p = pawns![i];
            if (p == null) continue;
            string name = p.Name?.ToStringFull ?? p.LabelShortCap;
            string roleTitle = p.story?.TitleCap ?? string.Empty;
            sb.Append("\n• ").Append(name);
            if (!string.IsNullOrWhiteSpace(roleTitle))
                sb.Append(" (").Append(roleTitle).Append(')');
        }
        bodyText = sb.ToString();
        string confirmLabel = LanguageDatabase.activeLanguage != null ? "Confirm".Translate().ToString() : "Confirm";
        string randLabel = LanguageDatabase.activeLanguage != null ? "Randomize".Translate().ToString() : "Randomize";
        string cancelLabel = LanguageDatabase.activeLanguage != null ? "Cancel".Translate().ToString() : "Cancel";
        options = new List<DialogOptionInfo>(3)
        {
            new DialogOptionInfo(0, confirmLabel, false, string.Empty, true),
            new DialogOptionInfo(1, randLabel, false, string.Empty, false),
            new DialogOptionInfo(2, cancelLabel, false, string.Empty, true)
        };
    }

    internal static bool TryHandleHostDialogChooseNewWanderersAction(
        Dialog_ChooseNewWanderers? dlg,
        int dialogId,
        int optionIdx)
    {
        if (dlg == null) return true;
        if (optionIdx == 1)
        {
            dlg.PreOpen();
            if (CanBroadcastFromHost && TryBuildForcePauseModalProxyMessage(dlg, out var refreshed))
            {
                if (PeerScopedHostDialogOwners.TryGetValue(dialogId, out int ownerPeerId))
                    SendToPeer(ownerPeerId, refreshed);
                else
                    Broadcast(refreshed);
            }
            return false;
        }
        if (optionIdx == 2)
        {
            if (PeerScopedHostDialogOwners.TryGetValue(dialogId, out int cancelOwnerPeerId))
            {
                RemoveTrackedHostDialog(dialogId);
                SendToPeer(cancelOwnerPeerId, new WorldEventMessage(
                    RimCoopSession.HostEpoch,
                    WorldEventKind.DialogClose,
                    dialogId,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
            dlg.Close(doCloseSound: false);
            if (Current.Game != null)
                Current.Game.InitData = null;
            return true;
        }
        if (optionIdx == 0)
        {
            var parms = new IncidentParms
            {
                target = Find.AnyPlayerHomeMap,
                forced = true
            };
            Find.Storyteller?.TryFire(new FiringIncident(IncidentDefOf.GameEndedWanderersJoin, null, parms));
            var endedLetter = Find.LetterStack?.LettersListForReading?.Find(l => l != null && l.def == LetterDefOf.GameEnded);
            if (endedLetter != null)
                Find.LetterStack?.RemoveLetter(endedLetter);
            if (Find.GameEnder != null)
            {
                Find.GameEnder.gameEnding = false;
                if (Find.TickManager != null)
                    Find.GameEnder.newWanderersCreatedTick = Find.TickManager.TicksGame;
            }
            if (PeerScopedHostDialogOwners.TryGetValue(dialogId, out int confirmOwnerPeerId))
            {
                RemoveTrackedHostDialog(dialogId);
                SendToPeer(confirmOwnerPeerId, new WorldEventMessage(
                    RimCoopSession.HostEpoch,
                    WorldEventKind.DialogClose,
                    dialogId,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
            dlg.Close(doCloseSound: false);
            if (Current.Game != null)
                Current.Game.InitData = null;
            return true;
        }
        return false;
    }

    private static string ResolveTaggedStringSafe(TaggedString ts) =>
        (LanguageDatabase.activeLanguage != null ? ts.Resolve() : ts.RawText) ?? string.Empty;

    internal static void BuildDialogGrowthMomentProxy(
        Dialog_GrowthMomentChoices growthDlg,
        out string title,
        out string bodyText,
        out List<DialogOptionInfo> options)
    {
        var letter = GrowthLetterField?.GetValue(growthDlg) as ChoiceLetter_GrowthMoment;
        title = letter != null && !letter.Label.NullOrEmpty() ? ResolveTaggedStringSafe(letter.Label) : nameof(Dialog_GrowthMomentChoices);
        string rawText = GrowthTextField?.GetValue(growthDlg) is TaggedString ts ? ResolveTaggedStringSafe(ts) : string.Empty;
        bodyText = string.IsNullOrWhiteSpace(rawText) ? title : rawText;

        var chosenPassions = GrowthChosenPassionsField?.GetValue(growthDlg) as List<SkillDef> ?? new List<SkillDef>();
        var chosenTrait = GrowthChosenTraitField?.GetValue(growthDlg) as Trait;
        options = new List<DialogOptionInfo>(8);

        string okLabel = LanguageDatabase.activeLanguage != null ? "OK".Translate().ToString() : "OK";
        options.Add(new DialogOptionInfo(0, okLabel, false, string.Empty, true));

        if (letter != null && !letter.ArchiveView)
        {
            if (letter.passionChoices != null && letter.passionGainsCount > 0)
            {
                for (int i = 0; i < letter.passionChoices.Count; i++)
                {
                    var skill = letter.passionChoices[i];
                    if (skill == null) continue;
                    string mark = chosenPassions.Contains(skill) ? "[✓]" : "[ ]";
                    string lbl = !string.IsNullOrEmpty(skill.label)
                        ? (LanguageDatabase.activeLanguage != null ? skill.LabelCap.ToString() : skill.label)
                        : skill.defName;
                    options.Add(new DialogOptionInfo(100 + i, $"{mark} {lbl}", false, string.Empty, false));
                }
            }

            if (letter.traitChoices != null)
            {
                for (int j = 0; j < letter.traitChoices.Count; j++)
                {
                    var tr = letter.traitChoices[j];
                    if (tr == null) continue;
                    string mark = ReferenceEquals(chosenTrait, tr) ? "(●)" : "( )";
                    string lbl = tr.def != null ? tr.LabelCap : $"Trait {j + 1}";
                    options.Add(new DialogOptionInfo(200 + j, $"{mark} {lbl}", false, string.Empty, false));
                }
            }

            if (letter.noTraitOptionShown)
            {
                string mark = ReferenceEquals(chosenTrait, ChoiceLetter_GrowthMoment.NoTrait) ? "(●)" : "( )";
                string noTraitLbl = LanguageDatabase.activeLanguage != null ? "BirthdayNoTraitChoice".Translate().ToString() : "No trait";
                options.Add(new DialogOptionInfo(299, $"{mark} {noTraitLbl}", false, string.Empty, false));
            }

            if (Current.Game?.tickManager != null && !letter.ShouldAutomaticallyOpenLetter)
            {
                string laterLabel = LanguageDatabase.activeLanguage != null ? "Later".Translate().ToString() : "Later";
                options.Add(new DialogOptionInfo(1, laterLabel, false, string.Empty, true));
            }
        }
    }

    internal static bool TryHandleHostDialogGrowthMomentAction(Dialog_GrowthMomentChoices? growthDlg, int dialogId, int optionIdx)
    {
        if (growthDlg == null) return true;

        static void CloseGrowth(Dialog_GrowthMomentChoices dlg)
        {
            if (Find.WindowStack != null && !Find.WindowStack.TryRemove(dlg, doCloseSound: false))
                dlg.Close(doCloseSound: false);
        }

        var letter = GrowthLetterField?.GetValue(growthDlg) as ChoiceLetter_GrowthMoment;
        if (optionIdx == 1)
        {
            if (letter != null && Current.Game?.tickManager != null && letter.ShouldAutomaticallyOpenLetter)
            {
                ConsumedHostDialogIds.Remove(dialogId);
                BroadcastForcePauseModalProxy(growthDlg);
                return false;
            }
            CloseGrowth(growthDlg);
            return true;
        }

        var chosenPassions = GrowthChosenPassionsField?.GetValue(growthDlg) as List<SkillDef>;
        if (chosenPassions == null)
        {
            chosenPassions = new List<SkillDef>();
            GrowthChosenPassionsField?.SetValue(growthDlg, chosenPassions);
        }

        if (letter != null && !letter.ArchiveView)
        {
            if (optionIdx >= 100 && optionIdx < 200 && letter.passionChoices != null)
            {
                int pIdx = optionIdx - 100;
                if (pIdx >= 0 && pIdx < letter.passionChoices.Count && letter.passionGainsCount > 0)
                {
                    var skill = letter.passionChoices[pIdx];
                    if (letter.passionGainsCount == 1)
                    {
                        chosenPassions.Clear();
                        chosenPassions.Add(skill);
                    }
                    else if (chosenPassions.Contains(skill))
                    {
                        chosenPassions.Remove(skill);
                    }
                    else
                    {
                        while (chosenPassions.Count >= letter.passionGainsCount)
                            chosenPassions.RemoveAt(0);
                        chosenPassions.Add(skill);
                    }
                }
                ConsumedHostDialogIds.Remove(dialogId);
                BroadcastForcePauseModalProxy(growthDlg);
                return false;
            }

            if (optionIdx >= 200 && optionIdx < 299 && letter.traitChoices != null)
            {
                int tIdx = optionIdx - 200;
                if (tIdx >= 0 && tIdx < letter.traitChoices.Count)
                    GrowthChosenTraitField?.SetValue(growthDlg, letter.traitChoices[tIdx]);
                ConsumedHostDialogIds.Remove(dialogId);
                BroadcastForcePauseModalProxy(growthDlg);
                return false;
            }

            if (optionIdx == 299 && letter.noTraitOptionShown)
            {
                GrowthChosenTraitField?.SetValue(growthDlg, ChoiceLetter_GrowthMoment.NoTrait);
                ConsumedHostDialogIds.Remove(dialogId);
                BroadcastForcePauseModalProxy(growthDlg);
                return false;
            }

            // Option 0 (OK): auto-complete any unselected required passions/trait so neither human quick-confirm
            // nor automated confirm deadlocks on SelectionsMade().
            if (letter.passionChoices != null && letter.passionGainsCount > 0 && chosenPassions.Count < letter.passionGainsCount)
            {
                for (int i = 0; i < letter.passionChoices.Count && chosenPassions.Count < letter.passionGainsCount; i++)
                {
                    var cand = letter.passionChoices[i];
                    if (cand != null && !chosenPassions.Contains(cand))
                        chosenPassions.Add(cand);
                }
            }

            var chosenTrait = GrowthChosenTraitField?.GetValue(growthDlg) as Trait;
            if (letter.traitChoices is { Count: > 0 } && chosenTrait == null)
            {
                chosenTrait = letter.traitChoices[0] ?? (letter.noTraitOptionShown ? ChoiceLetter_GrowthMoment.NoTrait : null);
                GrowthChosenTraitField?.SetValue(growthDlg, chosenTrait);
            }

            letter.MakeChoices(chosenPassions, chosenTrait);
            ClientSyncApplier.EnsurePlayerPawnWorkSettingsInitialized(letter.pawn);
            if (letter.pawn?.MapHeld != null)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(letter.pawn, letter.pawn.MapHeld);
            CloseGrowth(growthDlg);
            Find.LetterStack?.RemoveLetter(letter);
            return true;
        }

        CloseGrowth(growthDlg);
        return true;
    }

    internal static bool TryHandleHostDialogNamePawnAction(Dialog_NamePawn? namePawnDlg, int dialogId, int optionIdx)
    {
        if (namePawnDlg == null) return true;

        if (optionIdx == 1)
        {
            if (NamePawnNamesField?.GetValue(namePawnDlg) is System.Collections.IList contexts)
            {
                for (int i = 0; i < contexts.Count; i++)
                {
                    var ctxObj = contexts[i];
                    if (ctxObj == null) continue;
                    ctxObj.GetType().GetMethod("Randomize", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(ctxObj, null);
                }
            }
            ConsumedHostDialogIds.Remove(dialogId);
            BroadcastForcePauseModalProxy(namePawnDlg);
            return false;
        }

        var pawn = NamePawnTargetField?.GetValue(namePawnDlg) as Pawn;
        var built = NamePawnBuildNameMethod?.Invoke(namePawnDlg, null) as Name;
        if (pawn != null && built != null && built.IsValid)
        {
            pawn.Name = built;
            if (pawn.story != null && NamePawnCurTitleProp != null)
                pawn.story.Title = NamePawnCurTitleProp.GetValue(namePawnDlg) as string;
            pawn.babyNamingDeadline = -1;
            if (pawn.MapHeld != null)
                MirrorSyncRuntime.HostPublisher.NotifyThingRefreshed(pawn, pawn.MapHeld);
        }

        if (Find.WindowStack != null && !Find.WindowStack.TryRemove(namePawnDlg, doCloseSound: false))
            namePawnDlg.Close(doCloseSound: false);
        return true;
    }

    internal static List<DialogOptionInfo> BuildDialogMessageBoxOptions(Dialog_MessageBox msgBox)
    {
        var options = new List<DialogOptionInfo>(3);
        if (!string.IsNullOrEmpty(msgBox.buttonAText))
            options.Add(new DialogOptionInfo(0, msgBox.buttonAText, false, string.Empty, true));
        if (!string.IsNullOrEmpty(msgBox.buttonBText))
            options.Add(new DialogOptionInfo(1, msgBox.buttonBText, false, string.Empty, true));
        if (!string.IsNullOrEmpty(msgBox.buttonCText))
            options.Add(new DialogOptionInfo(2, msgBox.buttonCText, false, string.Empty, msgBox.buttonCClose));
        if (options.Count == 0)
        {
            string okLabel = LanguageDatabase.activeLanguage != null ? "OK".Translate().ToString() : "OK";
            options.Add(new DialogOptionInfo(0, okLabel, false, string.Empty, true));
        }
        return options;
    }

    internal static bool TryHandleHostDialogMessageBoxAction(Dialog_MessageBox? msgBox, int dialogId, int optionIdx)
    {
        if (msgBox == null) return true;

        static void CloseBox(Dialog_MessageBox box)
        {
            if (Find.WindowStack != null && !Find.WindowStack.TryRemove(box, doCloseSound: false))
                box.Close(doCloseSound: false);
        }

        switch (optionIdx)
        {
            case 1:
                CloseBox(msgBox);
                (msgBox.buttonBAction ?? msgBox.cancelAction)?.Invoke();
                return true;

            case 2:
                if (msgBox.buttonCClose)
                {
                    CloseBox(msgBox);
                    msgBox.buttonCAction?.Invoke();
                    return true;
                }
                msgBox.buttonCAction?.Invoke();
                ConsumedHostDialogIds.Remove(dialogId);
                BroadcastForcePauseModalProxy(msgBox);
                return false;

            default:
                CloseBox(msgBox);
                (msgBox.buttonAAction ?? msgBox.acceptAction)?.Invoke();
                return true;
        }
    }

    internal static bool TryHandleHostDialogGiveNameAction(Dialog_GiveName? giveName, int dialogId, int optionIdx)
    {
        if (giveName == null) return true;

        var gen1 = GiveNameGenField?.GetValue(giveName) as Func<string>;
        bool useSecond = GiveNameUseSecondField?.GetValue(giveName) is true;
        var gen2 = useSecond ? GiveNameSecondGenField?.GetValue(giveName) as Func<string> : null;

        if (optionIdx == 1)
        {
            if (gen1 != null) GiveNameCurNameField?.SetValue(giveName, gen1());
            if (useSecond && gen2 != null) GiveNameCurSecondField?.SetValue(giveName, gen2());
            ConsumedHostDialogIds.Remove(dialogId);
            BroadcastForcePauseModalProxy(giveName);
            return false;
        }

        string name1 = (GiveNameCurNameField?.GetValue(giveName) as string ?? string.Empty).Trim();
        if ((string.IsNullOrEmpty(name1) || (GiveNameIsValidMethod?.Invoke(giveName, new object[] { name1 }) is false)) && gen1 != null)
        {
            name1 = gen1().Trim();
            GiveNameCurNameField?.SetValue(giveName, name1);
        }

        string name2 = string.Empty;
        if (useSecond)
        {
            name2 = (GiveNameCurSecondField?.GetValue(giveName) as string ?? string.Empty).Trim();
            if ((string.IsNullOrEmpty(name2) || (GiveNameIsValidSecondMethod?.Invoke(giveName, new object[] { name2 }) is false)) && gen2 != null)
            {
                name2 = gen2().Trim();
                GiveNameCurSecondField?.SetValue(giveName, name2);
            }
        }

        if (!string.IsNullOrEmpty(name1))
            GiveNameNamedMethod?.Invoke(giveName, new object[] { name1 });
        if (useSecond && !string.IsNullOrEmpty(name2))
            GiveNameNamedSecondMethod?.Invoke(giveName, new object[] { name2 });

        MirrorSyncRuntime.HostPublisher.NotifyMapSubstateDirty(null, MapSubstateKind.WorldObjects);
        if (Find.WindowStack != null && !Find.WindowStack.TryRemove(giveName, doCloseSound: false))
        {
            giveName.Close(doCloseSound: false);
        }
        return true;
    }

    private static void BroadcastDialogState(Dialog_NodeTree dialog)
    {
        if (TryBuildDialogOpenMessage(dialog, out var msg))
            Broadcast(msg);
    }

    private static void BroadcastForcePauseModalProxy(Window win)
    {
        if (TryBuildForcePauseModalProxyMessage(win, out var msg))
            Broadcast(msg);
    }

    private static string ExtractLetterText(Letter letter)
    {
        if (letter is StandardLetter sl)
        {
            string resolved = sl.Text.ToString();
            if (!string.IsNullOrEmpty(resolved))
                return resolved;
        }
        return letter.Label.ToString();
    }

    private static LookTargets ResolveLookTargets(int mapId, int thingId, int cellX, int cellZ, bool hasCell)
    {
        if (mapId < 0) return LookTargets.Invalid;
        var map = EntityLookup.FindMap(mapId);
        if (map == null) return LookTargets.Invalid;

        if (thingId >= 0)
        {
            var found = EntityLookup.FindThingOnMap(map, thingId);
            if (found != null) return new LookTargets(found);
        }

        if (hasCell)
        {
            var cell = new IntVec3(cellX, 0, cellZ);
            if (cell.InBounds(map))
                return new LookTargets(cell, map);
        }

        return LookTargets.Invalid;
    }

    private static Quest? FindQuestById(int questId)
    {
        var quests = Find.QuestManager?.QuestsListForReading;
        if (quests == null) return null;
        for (int i = 0; i < quests.Count; i++)
            if (quests[i].id == questId) return quests[i];
        return null;
    }

    private static Pawn? FindPawnById(int mapId, int thingId) =>
        EntityLookup.FindPawnEverywhere(mapId, thingId);

    private static bool CanBroadcastFromHost =>
        RimCoopSession.IsHost &&
        RimCoopSession.HostEpoch > 0 &&
        RimCoopSession.AuthenticatedPeerCount > 0 &&
        Current.ProgramState == ProgramState.Playing &&
        !MirrorSyncRuntime.IsApplyingRemote &&
        !LongEventHandler.AnyEventNowOrWaiting;

    private static bool SendToHost(in WorldEventMessage msg)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimCoopSession.HostEpoch <= 0) return false;
        return RimCoopSession.TrySendToHost(PacketType.WorldEventSync, WorldEventProtocol.Encode(msg));
    }

    private static void SendToPeer(int peerId, in WorldEventMessage msg)
    {
        if (peerId <= 0 || !MirrorWorldBootstrap.CanPublish(peerId)) return;
        MirrorSyncRuntime.HostPublisher.FlushPendingLifecycleBeforeWorldEvent();
        byte[] bytes = WorldEventProtocol.Encode(msg);
        RimCoopSession.TrySendToPeer(peerId, PacketType.WorldEventSync, bytes, dropIfFull: false);
    }

    private static bool IsLetterEvent(WorldEventKind kind) =>
        kind is WorldEventKind.LetterReceive or WorldEventKind.LetterRemove;

    private static bool TrySendLetterPayload(int peerId, byte[] payload) =>
        TrySendLetterOverrideForTest != null
            ? TrySendLetterOverrideForTest(peerId, PacketType.WorldEventSync, payload, false)
            : RimCoopSession.TrySendToPeer(peerId, PacketType.WorldEventSync, payload, dropIfFull: false);

    internal static bool SendOrQueueLetter(int peerId, int letterId, long hostEpoch, byte[] payload)
    {
        if (peerId <= 0 || payload == null || payload.Length == 0)
            return false;

        if (PendingLetters.Count == 0 && TrySendLetterPayload(peerId, payload))
            return true;

        if (PendingLetters.Count >= MaxPendingLetters ||
            payload.Length > MaxPendingLetterBytes - _pendingLetterBytes)
        {
            _pendingLetterOverflowCount++;
            string detail = $"CRITICAL_SYNC_FAULT letterId={letterId} peerId={peerId} epoch={hostEpoch} queueLen={PendingLetters.Count} queuedBytes={_pendingLetterBytes} payloadBytes={payload.Length} capCount={MaxPendingLetters} capBytes={MaxPendingLetterBytes}";
            Log.Error($"[RimCoop.WorldEvent] Pending letter queue overflow: {detail}");
            SyncFaultTracker.RecordCritical(
                SyncFaultCategory.TransportSend,
                "WorldEventSync.PendingLettersOverflow",
                detail: detail,
                windowMs: 0);
            return false;
        }

        PendingLetters.Enqueue(new PendingLetterSend(peerId, letterId, hostEpoch, payload));
        _pendingLetterBytes += payload.Length;
        return false;
    }

    internal static int FlushPendingLetters()
    {
        long currentEpoch = RimCoopSession.HostEpoch;
        int sentCount = 0;
        int sentBytes = 0;
        while (PendingLetters.Count > 0 && sentCount < MaxPendingLettersPerFrame)
        {
            var head = PendingLetters.Peek();
            if (head.HostEpoch != currentEpoch)
            {
                PendingLetters.Dequeue();
                _pendingLetterBytes = Math.Max(0, _pendingLetterBytes - head.Payload.Length);
                continue;
            }
            if (sentCount > 0 && head.Payload.Length > MaxPendingLetterBytesPerFrame - sentBytes)
                break;
            if (!TrySendLetterPayload(head.PeerId, head.Payload))
                break;

            PendingLetters.Dequeue();
            _pendingLetterBytes = Math.Max(0, _pendingLetterBytes - head.Payload.Length);
            sentCount++;
            sentBytes += head.Payload.Length;
        }
        return sentCount;
    }

    private static void Broadcast(in WorldEventMessage msg)
    {
        var peers = RimCoopSession.GetAuthenticatedPeersSnapshot();
        if (peers.Count == 0) return;
        MirrorSyncRuntime.HostPublisher.FlushPendingLifecycleBeforeWorldEvent();
        byte[] bytes = WorldEventProtocol.Encode(msg);
        bool isLetter = IsLetterEvent(msg.Kind);
        for (int i = 0; i < peers.Count; i++)
        {
            int peerId = peers[i].PeerId;
            if (!MirrorWorldBootstrap.CanPublish(peerId)) continue;
            if (isLetter)
                SendOrQueueLetter(peerId, msg.PrimaryId, msg.HostEpoch, bytes);
            else
                RimCoopSession.TrySendToPeer(peerId, PacketType.WorldEventSync, bytes, dropIfFull: false);
        }
    }

    private static void TryPatch(Harmony harmony, MethodBase? target, string? prefix = null, string? postfix = null, string? finalizer = null)
    {
        if (target == null) return;
        try
        {
            harmony.Patch(
                target,
                prefix: prefix != null ? new HarmonyMethod(typeof(WorldEventSync), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(WorldEventSync), postfix) : null,
                finalizer: finalizer != null ? new HarmonyMethod(typeof(WorldEventSync), finalizer) : null);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimCoop.WorldEvent] Skipped patch {target.DeclaringType?.Name}.{target.Name}: {ex.Message}");
        }
    }
}
