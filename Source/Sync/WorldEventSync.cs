using System.Reflection;
using HarmonyLib;
using RimStream.Commands;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimStream.Sync;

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
    private static readonly FieldInfo? DiaOptionTextField =
        typeof(DiaOption).GetField("text", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? DiaOptionActivateMethod =
        typeof(DiaOption).GetMethod("Activate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? LetterTextField =
        typeof(StandardLetter).GetField("text", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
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

    private static bool _patched;
    private static int _nextDialogId = 1;
    private static bool _questDirty;
    private static readonly List<WorldEventMessage> PendingQuestLetters = new();
    private static ulong _lastPolledQuestSig;
    private static bool _hasPolledQuestSig;
    private static long _lastQuestPollMs;
    private static long _lastQuestPushMs;
    private const long QuestThrottleMs = 250;
    private const long QuestPollIntervalMs = 200;
    internal const int VictoryCreditsDialogId = -777;

    // Host tracking (Dialog_NodeTree + custom non-Dialog_NodeTree forcePause Mod modals for PLAY-15)
    private static readonly Dictionary<int, Window> HostDialogsById = new();
    private static readonly Dictionary<Window, int> HostDialogIds = new();
    private static readonly HashSet<int> ConsumedHostDialogIds = new();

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
        // (such as Better GC running in SavedGameLoaderNow.LoadGameFromSaveFileNow Postfix) outside remote apply.
        TryPatch(harmony,
            AccessTools.Method(typeof(LetterStack), nameof(LetterStack.ReceiveLetter),
                new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) }),
            prefix: nameof(LetterStack_ReceiveLetter_Prefix),
            postfix: nameof(LetterStack_ReceiveLetter_Postfix));

        TryPatch(harmony,
            AccessTools.Method(typeof(LetterStack), nameof(LetterStack.RemoveLetter), new[] { typeof(Letter) }),
            prefix: nameof(LetterStack_RemoveLetter_Prefix),
            postfix: nameof(LetterStack_RemoveLetter_Postfix));

        // QuestManager.Add & Quest.End patches removed in Universal Layer 2 (polled cleanly via ComputeQuestManagerSignature)
        TryPatch(harmony,
            AccessTools.Method(typeof(Quest), nameof(Quest.Accept), new[] { typeof(Pawn) }),
            prefix: nameof(Quest_Accept_Prefix),
            postfix: nameof(Quest_Mutated_Postfix));

        WindowLifecycleHub.EnsurePatched(harmony);
        WindowLifecycleHub.RegisterAddPostfix("WorldEventSync.DialogOpen", WindowStack_Add_Postfix);
        WindowLifecycleHub.RegisterRemovePostfix("WorldEventSync.DialogClose", WindowStack_TryRemove_Postfix);
    }

    public static void Reset()
    {
        _questDirty = false;
        _lastQuestPushMs = 0;
        PendingQuestLetters.Clear();
        _lastPolledQuestSig = 0;
        _hasPolledQuestSig = false;
        _lastQuestPollMs = 0;
        HostDialogsById.Clear();
        HostDialogIds.Clear();
        ConsumedHostDialogIds.Clear();
        ClientDialogsById.Clear();
        ClientDialogIds.Clear();
        ClientModalTypeById.Clear();
        ClientLetterQuestIds.Clear();
        InvokedClientDialogIds.Clear();
        RimStream.Commands.ColonyStateSync.ClearTrackedChoiceLetterWindows();
    }

    internal static ulong ComputeQuestManagerSignature(QuestManager? qm)
    {
        if (qm == null) return 0UL;
        var quests = qm.QuestsListForReading;
        if (quests == null) return 0UL;

        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }

        Mix(ref h, (ulong)quests.Count);
        for (int i = 0; i < quests.Count; i++)
        {
            var q = quests[i];
            if (q == null) continue;
            Mix(ref h, (ulong)(uint)q.id);
            Mix(ref h, (ulong)(int)q.State);
            uint flags = 0;
            if (q.Historical) flags |= 1u;
            if (q.dismissed) flags |= 2u;
            if (q.hidden) flags |= 4u;
            if (q.initiallyAccepted) flags |= 8u;
            Mix(ref h, flags);
        }
        return h;
    }

    public static void FlushTick(long nowMs)
    {
        if (!CanBroadcastFromHost) return;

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
        if (nowMs - _lastQuestPushMs < QuestThrottleMs) return;
        _lastQuestPushMs = nowMs;

        if (qm == null) return;
        _lastPolledQuestSig = ComputeQuestManagerSignature(qm);
        _hasPolledQuestSig = true;
        if (!MirrorSyncRuntime.HostPublisher.PublishQuests(nowMs)) return;
        _questDirty = false;
        foreach (var letter in PendingQuestLetters) Broadcast(letter);
        PendingQuestLetters.Clear();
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
            RimStreamSession.HostEpoch,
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
                    BroadcastDialogState(dialog);
                    return false;
                }
            }
            else if (option.link != null)
            {
                ConsumedHostDialogIds.Remove(dialogId);
                dialog.GotoNode(option.link);
                BroadcastDialogState(dialog);
                return false;
            }

            if (option.resolveTree || (option.link == null && option.linkLateBind == null))
            {
                if (Find.WindowStack != null)
                    dialog.Close(doCloseSound: false);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.WorldEvent] DialogOptionInvoke failed dialogId={dialogId} opt={optionIdx}: {ex.Message}");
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
        if (msg.HostEpoch != RimStreamSession.HostEpoch) return;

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
                    Pawn? accepter = msg.MapId >= 0 ? FindPawnById(msg.MapId, msg.CellX) : null;
                    ResolvePendingQuestChoicesBeforeAccept(quest, msg.Title);
                    quest.Accept(accepter);
                }
                else if (actionKind == QuestActionKind.Dismiss)
                {
                    quest.dismissed = true;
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

    public static void HandleOnClient(long expectedEpoch, ReadOnlySpan<byte> payload)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return;
        if (!WorldEventProtocol.TryDecode(payload, out var msg)) return;
        if (msg.HostEpoch != expectedEpoch) return;

        switch (msg.Kind)
        {
            case WorldEventKind.LetterReceive:
                ApplyLetterReceiveOnClient(msg);
                break;

            case WorldEventKind.LetterRemove:
                ApplyLetterRemoveOnClient(msg.PrimaryId);
                break;

            case WorldEventKind.QuestManagerScribe:
                ApplyQuestManagerOnClient(msg.Text);
                break;

            case WorldEventKind.DialogOpen:
                ApplyDialogOpenOnClient(msg);
                break;

            case WorldEventKind.DialogClose:
                ApplyDialogCloseOnClient(msg.PrimaryId);
                break;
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
                    Log.Warning($"[RimStream.WorldEvent] Failed to deserialize scribed letter id={msg.PrimaryId} def={def.defName}; falling back to plain letter.");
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
        MirrorSyncRuntime.RunAsRemoteApply(() => RimStream.Commands.ColonyStateSync.CloseOpenChoiceLetterWindows(letterId));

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

    internal static void ApplyQuestManagerOnClient(string xml, bool bundled = false)
    {
        if (string.IsNullOrEmpty(xml) || Find.QuestManager == null) return;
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
                RimStreamSession.ClientConnection?.Reconnect();
                return;
            }
            foreach (var old in oldQuests) Find.SignalManager.DeregisterReceiver(old);
            if (bundled) ThingScribeSerializer.InvalidateLiveCrossReferenceCache();
            RebindLettersToLiveQuests(letters, Find.QuestManager.QuestsListForReading, ClientLetterQuestIds);
        });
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
        if (msg.Options != null && msg.Options.Count > 0)
        {
            for (int i = 0; i < msg.Options.Count; i++)
            {
                var optInfo = msg.Options[i];
                int capturedIdx = optInfo.Index;
                var opt = new DiaOption(optInfo.Text)
                {
                    disabled = optInfo.Disabled,
                    disabledReason = optInfo.DisabledReason,
                    resolveTree = optInfo.ResolveTree,
                    action = () =>
                    {
                        if (!InvokedClientDialogIds.Add(dialogId)) return;
                        SendToHost(new WorldEventMessage(
                            RimStreamSession.HostEpoch,
                            WorldEventKind.DialogOptionInvoke,
                            dialogId,
                            capturedIdx,
                            -1, 0, 0, false,
                            string.Empty, string.Empty, string.Empty));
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

    private static bool LetterStack_ReceiveLetter_Prefix()
    {
        return !ShouldBlockClientLocalLetterReceive(
            MirrorWorldBootstrap.IsMirrorWorldLoading,
            MirrorWorldBootstrap.IsCurrentGameMirror,
            MirrorSyncRuntime.IsApplyingRemote);
    }

    private static void LetterStack_ReceiveLetter_Postfix(Letter __0)
    {
        if (__0 == null || !CanBroadcastFromHost) return;

        // Wait for the generation tick to finish before capturing newly created quest dependencies.
        bool waitForQuest = __0 is ChoiceLetter { quest: not null } ||
            (Find.QuestManager != null && (!_hasPolledQuestSig || ComputeQuestManagerSignature(Find.QuestManager) != _lastPolledQuestSig));

        string defName = __0.def?.defName ?? "NeutralEvent";
        string label = __0.Label.ToString();
        string text = BuildLetterPayloadText(__0);

        int mapId = -1;
        int targetThingId = -1;
        int cellX = 0;
        int cellZ = 0;
        bool hasCell = false;

        if (__0.lookTargets != null && __0.lookTargets.IsValid())
        {
            var primary = __0.lookTargets.TryGetPrimaryTarget();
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

        var message = new WorldEventMessage(
            RimStreamSession.HostEpoch,
            WorldEventKind.LetterReceive,
            __0.ID,
            targetThingId,
            mapId,
            cellX,
            cellZ,
            hasCell,
            defName,
            label,
            text);
        if (waitForQuest)
        {
            PendingQuestLetters.Add(message);
            _questDirty = true;
            _lastQuestPushMs = 0;
        }
        else Broadcast(message);
    }

    private static bool LetterStack_RemoveLetter_Prefix(Letter __0)
    {
        if (__0 == null || MirrorSyncRuntime.IsApplyingRemote) return true;
        if (MirrorWorldBootstrap.IsCurrentGameMirror && MirrorWorldBootstrap.IsMirrorWorldReady && RimStreamSession.HostEpoch > 0)
        {
            SendToHost(new WorldEventMessage(
                RimStreamSession.HostEpoch,
                WorldEventKind.LetterRemove,
                __0.ID,
                0, -1, 0, 0, false,
                string.Empty, string.Empty, string.Empty));
        }
        return true;
    }

    private static void LetterStack_RemoveLetter_Postfix(Letter __0)
    {
        if (__0 == null) return;
        // PLAY-40: Whenever a letter is removed on Host or Client (resolution, peer ChoiceLetterOption,
        // or expiration), auto-close any open ChoiceLetter dialog for __0.ID so forcePause never locks up.
        RimStream.Commands.ColonyStateSync.CloseOpenChoiceLetterWindows(__0.ID);
        if (!CanBroadcastFromHost) return;
        PendingQuestLetters.RemoveAll(m => m.PrimaryId == __0.ID);
        Broadcast(new WorldEventMessage(
            RimStreamSession.HostEpoch,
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
            RimStreamSession.HostEpoch,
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
            if (w is Dialog_Options or Dialog_FileList or Dialog_ModSettings or Page)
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

    internal static bool IsSyncableHostForcePauseModal(Window? win)
    {
        if (win == null) return false;
        if (RimStream.Commands.ColonyStateSync.IsTradeSessionWindow(win))
            return false;
        if (win is Dialog_NodeTree or Dialog_GiveName or Dialog_GrowthMomentChoices or Dialog_NamePawn)
            return true;
        if (!win.forcePause) return false;
        if (win is Dialog_MessageBox or Dialog_ChooseNewWanderers or Dialog_ConfigureIdeo or Dialog_ReformIdeo)
            return !IsHostSystemMenuOpen();
        if (win is MainTabWindow or Page or FloatMenu or ImmediateWindow or Dialog_Slider or Dialog_InfoCard or LudeonTK.EditWindow)
            return false;
        var winType = win.GetType();
        if (winType.Assembly == typeof(WorldEventSync).Assembly)
            return false;
        if (IsLocalPlayerUiPickerOrConfigWindow(winType))
            return false;
        return ThingScribeSerializer.IsNonCoreModType(winType);
    }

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

        if (MirrorWorldBootstrap.IsCurrentGameMirror &&
            !MirrorSyncRuntime.IsApplyingRemote &&
            TryBindNativeClientModalToPendingProxy(__0, out var placeholderToClose) &&
            placeholderToClose != null)
        {
            MirrorSyncRuntime.RunAsRemoteApply(() => placeholderToClose.Close(doCloseSound: false));
            return;
        }

        if (!CanBroadcastFromHost || !IsSyncableHostForcePauseModal(__0)) return;
        if (__0 is Dialog_NodeTree dialog)
            BroadcastDialogState(dialog);
        else
            BroadcastForcePauseModalProxy(__0);
    }

    /// <summary>
    /// PLAY-46: Re-broadcasts the updated <see cref="DiaNode"/> state to all connected peers whenever
    /// the Host locally clicks a multi-step <see cref="DiaOption"/> (where <c>resolveTree == false</c>
    /// and <c>GotoNode</c> transitions the open <see cref="Dialog_NodeTree"/> in place).
    /// </summary>
    internal static void NotifyHostDialogNodeChanged(Dialog_NodeTree? dialog)
    {
        if (dialog == null || !CanBroadcastFromHost || !IsSyncableHostForcePauseModal(dialog))
            return;
        if (Find.WindowStack == null || !Find.WindowStack.IsOpen(dialog))
            return;
        BroadcastDialogState(dialog);
    }

    private static void WindowStack_TryRemove_Postfix(Window __0, bool __result)
    {
        if (!__result || __0 == null) return;

        if (__0 is Screen_Credits && !MirrorSyncRuntime.IsApplyingRemote)
        {
            if (MirrorWorldBootstrap.IsCurrentGameMirror &&
                MirrorWorldBootstrap.IsMirrorWorldReady &&
                RimStreamSession.HostEpoch > 0)
            {
                SendToHost(new WorldEventMessage(
                    RimStreamSession.HostEpoch,
                    WorldEventKind.DialogClose,
                    VictoryCreditsDialogId,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
            else if (CanBroadcastFromHost)
            {
                Broadcast(new WorldEventMessage(
                    RimStreamSession.HostEpoch,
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
                RimStreamSession.HostEpoch > 0)
            {
                SendToHost(new WorldEventMessage(
                    RimStreamSession.HostEpoch,
                    WorldEventKind.DialogClose,
                    clientDialogId,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
        }

        if (HostDialogIds.TryGetValue(__0, out int dialogId))
        {
            HostDialogIds.Remove(__0);
            HostDialogsById.Remove(dialogId);
            ConsumedHostDialogIds.Remove(dialogId);
            if (CanBroadcastFromHost)
            {
                Broadcast(new WorldEventMessage(
                    RimStreamSession.HostEpoch,
                    WorldEventKind.DialogClose,
                    dialogId,
                    0, -1, 0, 0, false,
                    string.Empty, string.Empty, string.Empty));
            }
        }
    }

    /// <summary>
    /// PLAY-15: Sends any already-open Host modal <see cref="Dialog_NodeTree"/> or <c>forcePause</c> Mod
    /// modal to a newly ready peer so late-joining Clients never see an unexplained frozen world.
    /// </summary>
    internal static void SendActiveHostDialogsToPeer(int peerId)
    {
        if (!RimStreamSession.IsHost || RimStreamSession.HostEpoch <= 0 || Current.ProgramState != ProgramState.Playing)
            return;

        var windows = Find.WindowStack?.Windows;
        if (windows == null || windows.Count == 0)
            return;

        MirrorSyncRuntime.HostPublisher.FlushPendingLifecycleBeforeWorldEvent();

        for (int i = 0; i < windows.Count; i++)
        {
            var win = windows[i];
            if (!IsSyncableHostForcePauseModal(win)) continue;
            if (win is Dialog_NodeTree dlg)
            {
                if (TryBuildDialogOpenMessage(dlg, out var msg))
                    RimStreamSession.TrySendToPeer(peerId, PacketType.WorldEventSync, WorldEventProtocol.Encode(msg), dropIfFull: false);
            }
            else if (TryBuildForcePauseModalProxyMessage(win, out var proxyMsg))
            {
                RimStreamSession.TrySendToPeer(peerId, PacketType.WorldEventSync, WorldEventProtocol.Encode(proxyMsg), dropIfFull: false);
            }
        }
    }

    // ---- Internal Helpers ----

    internal const string ScribedLetterPrefix = "SCRIBE:";
    internal const int MaxScribedLetterChars = 32768;

    internal static string BuildLetterPayloadText(Letter letter)
    {
        if (letter == null) return string.Empty;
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
            RimStreamSession.HostEpoch,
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
            bodyText = useSecond
                ? $"{title}\n• {cur1}\n• {cur2}"
                : $"{title}\n• {cur1}";
            string okLabel = LanguageDatabase.activeLanguage != null ? "OK".Translate().ToString() : "OK";
            string randLabel = LanguageDatabase.activeLanguage != null ? "Randomize".Translate().ToString() : "Randomize";
            options = new List<DialogOptionInfo>(2)
            {
                new DialogOptionInfo(0, okLabel, false, string.Empty, true),
                new DialogOptionInfo(1, randLabel, false, string.Empty, false)
            };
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
            RimStreamSession.HostEpoch,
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
            var val = LetterTextField?.GetValue(sl);
            if (val != null) return val.ToString() ?? string.Empty;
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
        RimStreamSession.IsHost &&
        RimStreamSession.HostEpoch > 0 &&
        RimStreamSession.AuthenticatedPeerCount > 0 &&
        Current.ProgramState == ProgramState.Playing &&
        !MirrorSyncRuntime.IsApplyingRemote;

    private static void SendToHost(in WorldEventMessage msg)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch <= 0) return;
        RimStreamSession.TrySendToHost(PacketType.WorldEventSync, WorldEventProtocol.Encode(msg));
    }

    private static void Broadcast(in WorldEventMessage msg)
    {
        var peers = RimStreamSession.GetAuthenticatedPeersSnapshot();
        if (peers.Count == 0) return;
        MirrorSyncRuntime.HostPublisher.FlushPendingLifecycleBeforeWorldEvent();
        byte[] bytes = WorldEventProtocol.Encode(msg);
        for (int i = 0; i < peers.Count; i++)
        {
            if (MirrorWorldBootstrap.CanPublish(peers[i].PeerId))
                RimStreamSession.TrySendToPeer(peers[i].PeerId, PacketType.WorldEventSync, bytes, dropIfFull: false);
        }
    }

    private static void TryPatch(Harmony harmony, MethodBase? target, string? prefix = null, string? postfix = null)
    {
        if (target == null) return;
        try
        {
            harmony.Patch(
                target,
                prefix: prefix != null ? new HarmonyMethod(typeof(WorldEventSync), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(WorldEventSync), postfix) : null);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.WorldEvent] Skipped patch {target.DeclaringType?.Name}.{target.Name}: {ex.Message}");
        }
    }
}
