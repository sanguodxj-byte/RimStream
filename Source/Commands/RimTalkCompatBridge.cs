using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimStream.Core;
using RimStream.Mirror;
using RimStream.Net;
using RimStream.Sync;
using RimWorld;
using Verse;

namespace RimStream.Commands;

public readonly record struct RimTalkUtteranceMessage(
    byte Kind,
    int InitiatorThingId,
    int RecipientThingId,
    string PlayerLabel,
    string Text,
    int ConversationId,
    int InteractionType,
    int TalkType,
    bool HasDirective,
    int TicksAbs,
    int SpokenTick);

public readonly record struct RimTalkCustomDialogueMessage(
    bool InitiatorIsPlayer,
    int InitiatorThingId,
    int RecipientThingId,
    string Message,
    bool IsAnnouncement,
    string ImageBase64);

public readonly record struct RimTalkPersonaMessage(
    int MapId,
    int PawnThingId,
    string HediffPersonaXml);

public readonly record struct RimTalkSmartGenRequest(
    int MapId,
    int PawnThingId,
    int RequestId);

public readonly record struct RimTalkSmartGenResponse(
    int RequestId,
    bool Success,
    string Persona,
    float Chattiness);

/// <summary>
/// Zero-hard-dependency soft-reflection multiplayer bridge for Steam Workshop RimTalk
/// (3551203752 RimTalk, 3631632728 RimTalk Dialogue Patch, 3612632140 RimTalk Event+,
/// 3431511558 DMS Control Spine bridge, and 1516158345 Interaction Bubbles).
/// Enforces Host-authoritative LLM execution and keyless mirror-client sync over CustomModSync (40).
/// </summary>
public static class RimTalkCompatBridge
{
    public const byte WireVersion = 1;
    public const string ChannelUtterance = "rimtalk.utterance";
    public const string ChannelCustomDialogue = "rimtalk.custom_dialogue";
    public const string ChannelPersona = "rimtalk.persona";
    public const string ChannelPersonaSmartGenReq = "rimtalk.persona_smartgen_req";
    public const string ChannelPersonaSmartGenResp = "rimtalk.persona_smartgen_resp";

    public const int MaxLabelBytes = 256;
    public const int MaxTextBytes = 16 * 1024;
    public const int MaxImageBase64Bytes = 180 * 1024;
    public const int MaxPersonaXmlBytes = 192 * 1024;
    public const int MaxPendingSmartGen = 64;
    private const long SmartGenTimeoutMs = 60_000;

    private static bool _patched;
    private static int _nextSmartGenRequestId;

    private sealed class PendingSmartGenEntry
    {
        public required object Tcs;
        public long CreatedMs;
    }

    private sealed class PersonaWindowTrackState
    {
        public int LastMemoryCount = -1;
    }

    private readonly record struct QueuedSmartGenResponse(int PeerId, long HostEpoch, byte[] Payload);

    private static readonly object SmartGenLock = new();
    private static readonly Dictionary<int, PendingSmartGenEntry> PendingSmartGen = new();
    private static readonly ConcurrentQueue<QueuedSmartGenResponse> OutboundSmartGenResponses = new();
    private static readonly Dictionary<int, string> LastSyncedPersonaXmlByPawnId = new();
    private static readonly ConditionalWeakTable<Window, PersonaWindowTrackState> TrackedPersonaWindows = new();

    // Soft-reflected RimTalk types & members (populated only when RimTalk is loaded)
    private static Type? _talkServiceType;
    private static Type? _playLogEntryType;
    private static Type? _worldComponentType;
    private static Type? _apiHistoryType;
    private static Type? _apiLogType;
    private static Type? _talkRequestType;
    private static Type? _overlayType;
    private static Type? _customDialogueServiceType;
    private static Type? _personaServiceType;
    private static Type? _personalityDataType;
    private static Type? _hediffPersonaType;
    private static Type? _personaEditorWindowType;
    private static Type? _pawnUtilType;
    private static Type? _cacheType;
    private static Type? _interactionTypeEnum;
    private static Type? _talkTypeEnum;
    private static Type? _channelEnum;

    // PlayLogEntry_RimTalkInteraction members
    private static FieldInfo? _entryCachedStringField;
    private static FieldInfo? _entryIntDefField;
    private static FieldInfo? _entryInitiatorField;
    private static FieldInfo? _entryRecipientField;
    private static FieldInfo? _entryTicksAbsField;
    private static PropertyInfo? _entryInitiatorProp;
    private static PropertyInfo? _entryRecipientProp;
    private static PropertyInfo? _entryCachedStringProp;
    private static PropertyInfo? _entryConversationIdProp;
    private static PropertyInfo? _entryInteractionTypeProp;
    private static PropertyInfo? _entryTalkTypeProp;
    private static PropertyInfo? _entryHasDirectiveProp;
    private static PropertyInfo? _entryTicksAbsProp;

    // RimTalkWorldComponent / ApiHistory / ApiLog / Overlay
    private static MethodInfo? _worldCompSetTextForMethod;
    private static MethodInfo? _apiHistoryAddRequestMethod;
    private static MethodInfo? _apiHistoryAddResponseMethod;
    private static MethodInfo? _apiHistoryAddUserHistoryMethod;
    private static MethodInfo? _apiHistoryGetAllMethod;
    private static PropertyInfo? _apiLogIdProp;
    private static PropertyInfo? _apiLogNameProp;
    private static PropertyInfo? _apiLogConversationIdProp;
    private static PropertyInfo? _apiLogSpokenTickProp;
    private static PropertyInfo? _apiLogSpokenTimeProp;
    private static PropertyInfo? _apiLogChannelProp;
    private static MethodInfo? _overlayNotifyLogUpdatedMethod;

    // CustomDialogueService / PawnUtil / Cache
    private static MethodInfo? _dispatchDialogueMethod;
    private static MethodInfo? _pawnUtilIsPlayerMethod;
    private static MethodInfo? _cacheGetPlayerMethod;
    private static MethodInfo? _cacheInitPlayerMethod;

    // PersonaService / PersonalityData / Hediff_Persona / PersonaEditorWindow
    private static MethodInfo? _hediffGetOrAddNewMethod;
    private static PropertyInfo? _hediffMemoriesProp;
    private static MethodInfo? _generatePersonaMethod;
    private static FieldInfo? _personaWindowPawnField;
    private static ConstructorInfo? _personalityDataCtor;
    private static PropertyInfo? _personalityDataPersonaProp;
    private static PropertyInfo? _personalityDataChattinessProp;
    private static Type? _tcsGenericType;
    private static PropertyInfo? _tcsTaskProp;
    private static MethodInfo? _tcsTrySetResultMethod;

    private static object? _channelStreamValue;
    private static object? _talkTypeUserValue;
    private static object? _talkTypeAnnouncementValue;

    public static void ApplyAll(Harmony harmony)
    {
        if (_patched) return;
        _patched = true;

        _talkServiceType = GenTypes.GetTypeInAnyAssembly("RimTalk.Service.TalkService");
        if (_talkServiceType == null)
            return;

        WindowLifecycleHub.EnsurePatched(harmony);

        ResolveTypesAndMembers();
        RegisterLocalOnlyPredicates();
        RegisterChannelHandlers();

        int hooks = RegisterEndpoints();
        Log.Message($"[RimStream.ModCompat] RimTalk soft relay bridge activated ({hooks} hooks).");
    }

    private static void ResolveTypesAndMembers()
    {
        _playLogEntryType = GenTypes.GetTypeInAnyAssembly("RimTalk.PlayLogEntry_RimTalkInteraction");
        _worldComponentType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.RimTalkWorldComponent");
        _apiHistoryType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.ApiHistory");
        _apiLogType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.ApiLog");
        _talkRequestType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.TalkRequest");
        _overlayType = GenTypes.GetTypeInAnyAssembly("RimTalk.UI.Overlay");
        _customDialogueServiceType = GenTypes.GetTypeInAnyAssembly("RimTalk.Service.CustomDialogueService");
        _personaServiceType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.PersonaService");
        _personalityDataType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.PersonalityData");
        _hediffPersonaType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.Hediff_Persona");
        _personaEditorWindowType = GenTypes.GetTypeInAnyAssembly("RimTalk.UI.PersonaEditorWindow");
        _pawnUtilType = GenTypes.GetTypeInAnyAssembly("RimTalk.Util.PawnUtil");
        _cacheType = GenTypes.GetTypeInAnyAssembly("RimTalk.Data.Cache");
        _interactionTypeEnum = GenTypes.GetTypeInAnyAssembly("RimTalk.Source.Data.InteractionType");
        _talkTypeEnum = GenTypes.GetTypeInAnyAssembly("RimTalk.Source.Data.TalkType");
        _channelEnum = GenTypes.GetTypeInAnyAssembly("RimTalk.Source.Data.Channel");

        if (_playLogEntryType != null)
        {
            _entryCachedStringField = AccessTools.Field(_playLogEntryType, "_cachedString");
            _entryIntDefField = AccessTools.Field(typeof(PlayLogEntry_Interaction), "intDef");
            _entryInitiatorField = AccessTools.Field(typeof(PlayLogEntry_Interaction), "initiator");
            _entryRecipientField = AccessTools.Field(typeof(PlayLogEntry_Interaction), "recipient");
            _entryTicksAbsField = AccessTools.Field(typeof(LogEntry), "ticksAbs");
            _entryInitiatorProp = AccessTools.Property(_playLogEntryType, "Initiator");
            _entryRecipientProp = AccessTools.Property(_playLogEntryType, "Recipient");
            _entryCachedStringProp = AccessTools.Property(_playLogEntryType, "CachedString");
            _entryConversationIdProp = AccessTools.Property(_playLogEntryType, "ConversationId");
            _entryInteractionTypeProp = AccessTools.Property(_playLogEntryType, "InteractionType");
            _entryTalkTypeProp = AccessTools.Property(_playLogEntryType, "TalkType");
            _entryHasDirectiveProp = AccessTools.Property(_playLogEntryType, "HasDirective");
            _entryTicksAbsProp = AccessTools.Property(_playLogEntryType, "TicksAbs");
        }

        if (_worldComponentType != null)
            _worldCompSetTextForMethod = AccessTools.Method(_worldComponentType, "SetTextFor", new[] { typeof(LogEntry), typeof(string) });

        if (_apiHistoryType != null && _talkRequestType != null && _channelEnum != null)
        {
            _apiHistoryAddRequestMethod = AccessTools.Method(_apiHistoryType, "AddRequest", new[] { _talkRequestType, _channelEnum });
            _apiHistoryAddResponseMethod = AccessTools.Method(
                _apiHistoryType,
                "AddResponse",
                new[] { typeof(Guid), typeof(string), typeof(string), typeof(string), GenTypes.GetTypeInAnyAssembly("RimTalk.Client.Payload"), typeof(int), typeof(string) });
            if (_apiHistoryAddResponseMethod == null)
            {
                _apiHistoryAddResponseMethod = AccessTools.Method(
                    _apiHistoryType,
                    "AddResponse",
                    new[] { typeof(Guid), typeof(string), typeof(string), typeof(string) });
            }
            if (_talkTypeEnum != null)
            {
                _apiHistoryAddUserHistoryMethod = AccessTools.Method(
                    _apiHistoryType,
                    "AddUserHistory",
                    new[] { typeof(Pawn), typeof(Pawn), typeof(string), _talkTypeEnum, typeof(string), typeof(int) });
            }
            _apiHistoryGetAllMethod = AccessTools.Method(_apiHistoryType, "GetAll", Type.EmptyTypes);
        }

        if (_apiLogType != null)
        {
            _apiLogIdProp = AccessTools.Property(_apiLogType, "Id");
            _apiLogNameProp = AccessTools.Property(_apiLogType, "Name");
            _apiLogConversationIdProp = AccessTools.Property(_apiLogType, "ConversationId");
            _apiLogSpokenTickProp = AccessTools.Property(_apiLogType, "SpokenTick");
            _apiLogSpokenTimeProp = AccessTools.Property(_apiLogType, "SpokenTime");
            _apiLogChannelProp = AccessTools.Property(_apiLogType, "Channel");
        }

        if (_overlayType != null)
            _overlayNotifyLogUpdatedMethod = AccessTools.Method(_overlayType, "NotifyLogUpdated", Type.EmptyTypes);

        if (_customDialogueServiceType != null)
        {
            _dispatchDialogueMethod = AccessTools.Method(
                _customDialogueServiceType,
                "DispatchDialogue",
                new[] { typeof(Pawn), typeof(Pawn), typeof(string), typeof(bool), typeof(string) });
        }

        if (_pawnUtilType != null)
            _pawnUtilIsPlayerMethod = AccessTools.Method(_pawnUtilType, "IsPlayer", new[] { typeof(Pawn) });

        if (_cacheType != null)
        {
            _cacheGetPlayerMethod = AccessTools.Method(_cacheType, "GetPlayer", Type.EmptyTypes);
            _cacheInitPlayerMethod = AccessTools.Method(_cacheType, "InitializePlayerPawn", Type.EmptyTypes);
        }

        if (_hediffPersonaType != null)
        {
            _hediffGetOrAddNewMethod = AccessTools.Method(_hediffPersonaType, "GetOrAddNew", new[] { typeof(Pawn) });
            _hediffMemoriesProp = AccessTools.Property(_hediffPersonaType, "Memories");
        }

        if (_personaEditorWindowType != null)
            _personaWindowPawnField = AccessTools.Field(_personaEditorWindowType, "_pawn");

        if (_personalityDataType != null)
        {
            _personalityDataCtor = _personalityDataType.GetConstructor(new[] { typeof(string), typeof(float) });
            _personalityDataPersonaProp = AccessTools.Property(_personalityDataType, "Persona");
            _personalityDataChattinessProp = AccessTools.Property(_personalityDataType, "Chattiness");
            _tcsGenericType = typeof(TaskCompletionSource<>).MakeGenericType(_personalityDataType);
            _tcsTaskProp = _tcsGenericType.GetProperty("Task");
            _tcsTrySetResultMethod = _tcsGenericType.GetMethod("TrySetResult", new[] { _personalityDataType });
        }

        if (_channelEnum != null)
            TryParseEnum(_channelEnum, "Stream", out _channelStreamValue);
        if (_talkTypeEnum != null)
        {
            TryParseEnum(_talkTypeEnum, "User", out _talkTypeUserValue);
            TryParseEnum(_talkTypeEnum, "Announcement", out _talkTypeAnnouncementValue);
        }
    }

    private static void RegisterLocalOnlyPredicates()
    {
        UniversalIntentPatches.RegisterLocalOnlyGizmoPredicate(static cmd =>
            cmd is Command_Action ca &&
            IsRimTalkAssemblyName(ca.action?.Method.DeclaringType?.Assembly.GetName().Name));

        UniversalIntentPatches.RegisterLocalOnlyFloatMenuPredicate(static opt =>
            opt != null &&
            IsRimTalkAssemblyName(opt.action?.Method.DeclaringType?.Assembly.GetName().Name));
    }

    private static bool IsRimTalkAssemblyName(string? assemblyName) =>
        string.Equals(assemblyName, "RimTalk", StringComparison.Ordinal) ||
        string.Equals(assemblyName, "RimTalkDialoguePatch", StringComparison.Ordinal);

    private static void RegisterChannelHandlers()
    {
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(ChannelUtterance, HandleUtteranceOnClient);
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelCustomDialogue, HandleCustomDialogueOnHost);
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelPersona, HandlePersonaOnHost);
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(ChannelPersona, HandlePersonaOnClient);
        UniversalIntentRouter.Shared.RegisterCustomModHostHandler(ChannelPersonaSmartGenReq, HandleSmartGenRequestOnHost);
        UniversalIntentRouter.Shared.RegisterCustomModClientHandler(ChannelPersonaSmartGenResp, HandleSmartGenResponseOnClient);
    }

    private static int RegisterEndpoints()
    {
        int registered = 0;
        foreach (string name in new[] { "GenerateTalk", "GenerateTalkDebug", "DisplayTalk" })
            if (UniversalActionRelay.SuppressMirrorService(AccessTools.Method(_talkServiceType!, name))) registered++;

        if (UniversalActionRelay.ObserveCall(AccessTools.Method(typeof(PlayLog), nameof(PlayLog.Add), new[] { typeof(LogEntry) }),
            true, (_, args) => PublishLogEntry(args[0] as LogEntry))) registered++;

        if (UniversalActionRelay.CaptureMirrorInput(_dispatchDialogueMethod, (_, args) =>
            {
                SubmitDialogue(args[0] as Pawn, args[1] as Pawn, args[2] as string, args[3] is true, args[4] as string);
                return null;
            })) registered++;

        if (_customDialogueServiceType != null)
        {
            var executed = AccessTools.Method(_customDialogueServiceType, "ExecuteDialogue",
                new[] { typeof(Pawn), typeof(Pawn), typeof(string), typeof(bool), typeof(string) });
            if (UniversalActionRelay.ObserveCall(executed, true, (_, args) =>
                PublishDialogue(args[0] as Pawn, args[1] as Pawn, args[2] as string, args[3] is true, args[4] as string))) registered++;
        }

        if (_personaServiceType != null)
        {
            foreach (var (name, type) in new[] { ("SetPersonality", typeof(string)), ("SetTalkInitiationWeight", typeof(float)) })
            {
                var changed = AccessTools.Method(_personaServiceType, name, new[] { typeof(Pawn), type });
                if (UniversalActionRelay.ObserveCall(changed, false, (_, args) => PublishPersona(args[0] as Pawn))) registered++;
            }
            _generatePersonaMethod = AccessTools.Method(_personaServiceType, "GeneratePersona", new[] { typeof(Pawn) });
            if (_tcsGenericType != null && _tcsTaskProp != null && _tcsTrySetResultMethod != null &&
                UniversalActionRelay.CaptureMirrorInput(_generatePersonaMethod, (_, args) => RequestPersona(args[0] as Pawn))) registered++;
        }

        if (_personaEditorWindowType != null && _personaWindowPawnField != null)
            WindowLifecycleHub.RegisterRemovePostfix("RimTalk.PersonaEditorClose", Window_TryRemove_Postfix);

        RimStreamSession.NetworkPumped += OnNetworkPumped;
        return registered;
    }

    private static void OnNetworkPumped()
    {
        DrainResponses();
        if (_personaEditorWindowType == null || !MirrorWorldBootstrap.IsMirrorWorldReady ||
            Find.WindowStack?.Windows is not { } windows) return;
        for (int i = 0; i < windows.Count; i++)
        {
            if (!_personaEditorWindowType.IsInstanceOfType(windows[i])) continue;
            try { ObservePersonaWindow(windows[i]); }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimStream.ModCompat] Persona window unavailable: {ex.Message}", 192735214);
            }
        }
    }

    private static void PublishLogEntry(LogEntry? entry)
    {
        if (!ColonyStateSync.CanBroadcastFromHost || entry == null || _playLogEntryType == null)
            return;
        if (!_playLogEntryType.IsInstanceOfType(entry))
            return;

        try
        {
            var initiator = _entryInitiatorProp?.GetValue(entry) as Pawn ?? _entryInitiatorField?.GetValue(entry) as Pawn;
            var recipient = _entryRecipientProp?.GetValue(entry) as Pawn ?? _entryRecipientField?.GetValue(entry) as Pawn;
            string cachedText = _entryCachedStringProp?.GetValue(entry) as string
                                ?? _entryCachedStringField?.GetValue(entry) as string
                                ?? string.Empty;
            if (initiator == null || string.IsNullOrWhiteSpace(cachedText))
                return;

            // Ensure Host world component persists the RimTalk interaction text for mid-session hot-joins.
            SetWorldComponentText(entry, cachedText);

            int convId = _entryConversationIdProp?.GetValue(entry) is int c ? c : -1;
            int intType = ToEnumInt(_entryInteractionTypeProp?.GetValue(entry));
            int talkType = ToEnumInt(_entryTalkTypeProp?.GetValue(entry));
            bool hasDirective = _entryHasDirectiveProp?.GetValue(entry) is bool d && d;
            int ticksAbs = _entryTicksAbsProp?.GetValue(entry) is int ta ? ta : entry.Timestamp;
            int spokenTick = Math.Max(1, GenTicks.TicksGame);

            var msg = new RimTalkUtteranceMessage(
                Kind: 1,
                InitiatorThingId: initiator.thingIDNumber,
                RecipientThingId: recipient?.thingIDNumber ?? -1,
                PlayerLabel: string.Empty,
                Text: ClampUtf8(cachedText, MaxTextBytes),
                ConversationId: convId,
                InteractionType: intType,
                TalkType: talkType,
                HasDirective: hasDirective,
                TicksAbs: ticksAbs,
                SpokenTick: spokenTick);

            BroadcastCustomModToClients(ChannelUtterance, EncodeUtterance(msg));
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.ModCompat] RimTalk PlayLog broadcast failed: {ex.Message}");
        }
    }

    private static void SubmitDialogue(
        Pawn? initiator,
        Pawn? recipient,
        string? message,
        bool announcement,
        string? image)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch <= 0)
            return;
        if (initiator == null || string.IsNullOrWhiteSpace(message))
            return;

        bool initiatorIsPlayer = IsPlayerPawn(initiator);
        int initiatorId = initiatorIsPlayer ? -1 : initiator.thingIDNumber;
        if (!initiatorIsPlayer && initiatorId < 0)
            return;

        string img = image ?? string.Empty;
        if (img.Length > 0 && Encoding.UTF8.GetByteCount(img) > MaxImageBase64Bytes)
        {
            Log.Warning("[RimStream.ModCompat] RimTalk vision attachment exceeded 180 KiB cap; sending text only.");
            img = string.Empty;
        }

        string text = ClampUtf8(message, MaxTextBytes);
        if (string.IsNullOrWhiteSpace(text))
            return;

        var msg = new RimTalkCustomDialogueMessage(
            InitiatorIsPlayer: initiatorIsPlayer,
            InitiatorThingId: initiatorId,
            RecipientThingId: recipient?.thingIDNumber ?? -1,
            Message: text,
            IsAnnouncement: announcement,
            ImageBase64: img);

        SendCustomModToHost(ChannelCustomDialogue, EncodeCustomDialogue(msg));
    }

    private static void PublishDialogue(
        Pawn? initiator,
        Pawn? recipient,
        string? message,
        bool announcement,
        string? image)
    {
        if (!ColonyStateSync.CanBroadcastFromHost || initiator == null || string.IsNullOrWhiteSpace(message))
            return;
        if (!IsPlayerPawn(initiator))
            return;

        try
        {
            string playerLabel = ClampUtf8(initiator.LabelShort ?? "Player", MaxLabelBytes);
            int talkType = ToEnumInt(announcement ? _talkTypeAnnouncementValue : _talkTypeUserValue);
            int convId = TryGetLatestUserConversationId();
            int spokenTick = Math.Max(1, GenTicks.TicksGame);

            var msg = new RimTalkUtteranceMessage(
                Kind: 2,
                InitiatorThingId: -1,
                RecipientThingId: recipient?.thingIDNumber ?? -1,
                PlayerLabel: playerLabel,
                Text: ClampUtf8(message, MaxTextBytes),
                ConversationId: convId,
                InteractionType: 0,
                TalkType: talkType,
                HasDirective: false,
                TicksAbs: GenTicks.TicksAbs,
                SpokenTick: spokenTick);

            BroadcastCustomModToClients(ChannelUtterance, EncodeUtterance(msg));
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimStream.ModCompat] RimTalk ExecuteDialogue broadcast failed: {ex.Message}");
        }
    }

    private static void PublishPersona(Pawn? pawn)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (pawn == null || IsPlayerPawn(pawn))
            return;

        TrySendPawnPersonaToHost(pawn);
    }

    private static void ObservePersonaWindow(Window window)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (window == null || _personaWindowPawnField == null || _hediffGetOrAddNewMethod == null)
            return;

        var pawn = _personaWindowPawnField.GetValue(window) as Pawn;
        if (pawn == null || IsPlayerPawn(pawn))
            return;

        var hediff = _hediffGetOrAddNewMethod.Invoke(null, new object[] { pawn });
        if (hediff == null || _hediffMemoriesProp?.GetValue(hediff) is not IList memories)
            return;

        int count = memories.Count;
        if (!TrackedPersonaWindows.TryGetValue(window, out var state))
        {
            state = new PersonaWindowTrackState { LastMemoryCount = count };
            TrackedPersonaWindows.Add(window, state);
            return;
        }

        if (state.LastMemoryCount != count)
        {
            state.LastMemoryCount = count;
            TrySendPawnPersonaToHost(pawn);
        }
    }

    private static void Window_TryRemove_Postfix(Window window, bool __result)
    {
        if (!__result || !MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return;
        if (window == null || _personaEditorWindowType == null || window.GetType() != _personaEditorWindowType)
            return;

        TrackedPersonaWindows.Remove(window);
        var pawn = _personaWindowPawnField?.GetValue(window) as Pawn;
        if (pawn != null && !IsPlayerPawn(pawn))
            TrySendPawnPersonaToHost(pawn);
    }

    private static object? RequestPersona(Pawn? pawn)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || MirrorSyncRuntime.IsApplyingRemote)
            return null;
        if (_tcsGenericType == null || _tcsTaskProp == null || _tcsTrySetResultMethod == null)
            return null;

        var tcs = Activator.CreateInstance(_tcsGenericType, TaskCreationOptions.RunContinuationsAsynchronously)!;
        var result = _tcsTaskProp.GetValue(tcs);

        if (pawn == null || pawn.thingIDNumber < 0 || !MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch <= 0)
        {
            _tcsTrySetResultMethod.Invoke(tcs, new object?[] { null });
            return result;
        }

        int requestId = NextSmartGenRequestId();
        long nowMs = Environment.TickCount64;
        lock (SmartGenLock)
        {
            PruneStaleSmartGenLocked(nowMs);
            if (PendingSmartGen.Count >= MaxPendingSmartGen)
            {
                _tcsTrySetResultMethod.Invoke(tcs, new object?[] { null });
                return result;
            }
            PendingSmartGen[requestId] = new PendingSmartGenEntry { Tcs = tcs, CreatedMs = nowMs };
        }

        int mapId = pawn.MapHeld?.uniqueID ?? pawn.Map?.uniqueID ?? Find.CurrentMap?.uniqueID ?? -1;
        var req = new RimTalkSmartGenRequest(mapId, pawn.thingIDNumber, requestId);
        SendCustomModToHost(ChannelPersonaSmartGenReq, EncodeSmartGenRequest(req));
        return result;
    }

    // ==================== Channel Handlers ====================

    private static void HandleUtteranceOnClient(CustomModSyncPayload packet)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return;
        if (!TryDecodeUtterance(packet.Data, out var msg))
            return;

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            if (msg.Kind == 1)
                ApplyPawnSpeechOnClient(msg);
            else if (msg.Kind == 2)
                ApplyPlayerLineOnClient(msg);
        });
    }

    private static void ApplyPawnSpeechOnClient(in RimTalkUtteranceMessage msg)
    {
        if (_playLogEntryType == null) return;
        var initiator = FindPawnById(msg.InitiatorThingId);
        if (initiator == null) return;
        var recipient = msg.RecipientThingId >= 0 ? FindPawnById(msg.RecipientThingId) : initiator;

        var entryObj = Activator.CreateInstance(_playLogEntryType);
        if (entryObj is not LogEntry entry)
            return;

        var intDef = DefDatabase<InteractionDef>.GetNamedSilentFail("RimTalkInteraction");
        if (intDef != null)
            _entryIntDefField?.SetValue(entry, intDef);

        _entryInitiatorField?.SetValue(entry, initiator);
        _entryRecipientField?.SetValue(entry, recipient ?? initiator);
        _entryCachedStringField?.SetValue(entry, msg.Text);
        _entryTicksAbsField?.SetValue(entry, msg.TicksAbs);
        _entryConversationIdProp?.SetValue(entry, msg.ConversationId);
        if (_interactionTypeEnum != null)
            _entryInteractionTypeProp?.SetValue(entry, Enum.ToObject(_interactionTypeEnum, msg.InteractionType));
        if (_talkTypeEnum != null)
            _entryTalkTypeProp?.SetValue(entry, Enum.ToObject(_talkTypeEnum, msg.TalkType));
        _entryHasDirectiveProp?.SetValue(entry, msg.HasDirective);

        SetWorldComponentText(entry, msg.Text);
        Find.PlayLog?.Add(entry);

        RecordClientSpokenApiLog(initiator, recipient, msg);
        _overlayNotifyLogUpdatedMethod?.Invoke(null, null);
    }

    private static void RecordClientSpokenApiLog(Pawn initiator, Pawn? recipient, in RimTalkUtteranceMessage msg)
    {
        if (_talkRequestType == null || _apiHistoryAddRequestMethod == null || _channelStreamValue == null || _talkTypeEnum == null)
            return;

        object talkTypeVal = Enum.ToObject(_talkTypeEnum, msg.TalkType);
        var req = Activator.CreateInstance(
            _talkRequestType,
            new object?[] { string.Empty, initiator, recipient == initiator ? null : recipient, talkTypeVal });
        if (req == null) return;

        var convProp = AccessTools.Property(_talkRequestType, "ConversationId");
        convProp?.SetValue(req, msg.ConversationId);

        var apiLog = _apiHistoryAddRequestMethod.Invoke(null, new[] { req, _channelStreamValue });
        if (apiLog == null) return;

        Guid logId = _apiLogIdProp?.GetValue(apiLog) is Guid g ? g : Guid.Empty;
        string? intTypeName = _interactionTypeEnum != null
            ? Enum.ToObject(_interactionTypeEnum, msg.InteractionType).ToString()
            : null;
        string? targetName = recipient != null && recipient != initiator ? recipient.LabelShort : null;

        if (_apiHistoryAddResponseMethod != null && logId != Guid.Empty)
        {
            int paramCount = _apiHistoryAddResponseMethod.GetParameters().Length;
            object?[] args = paramCount == 7
                ? new object?[] { logId, msg.Text, initiator.LabelShort, intTypeName, null, 0, targetName }
                : new object?[] { logId, msg.Text, initiator.LabelShort, intTypeName };
            apiLog = _apiHistoryAddResponseMethod.Invoke(null, args) ?? apiLog;
        }

        _apiLogSpokenTickProp?.SetValue(apiLog, Math.Max(1, msg.SpokenTick));
        _apiLogSpokenTimeProp?.SetValue(apiLog, DateTime.Now);
    }

    private static void ApplyPlayerLineOnClient(in RimTalkUtteranceMessage msg)
    {
        if (_apiHistoryAddUserHistoryMethod == null || _talkTypeEnum == null)
            return;

        var playerPawn = _cacheGetPlayerMethod?.Invoke(null, null) as Pawn;
        if (playerPawn == null)
        {
            _cacheInitPlayerMethod?.Invoke(null, null);
            playerPawn = _cacheGetPlayerMethod?.Invoke(null, null) as Pawn;
        }
        if (playerPawn == null)
            return;

        var recipient = msg.RecipientThingId >= 0 ? FindPawnById(msg.RecipientThingId) : null;
        object talkTypeVal = Enum.ToObject(_talkTypeEnum, msg.TalkType);

        var apiLog = _apiHistoryAddUserHistoryMethod.Invoke(
            null,
            new object?[] { playerPawn, recipient, msg.Text, talkTypeVal, null, msg.ConversationId });
        if (apiLog != null)
        {
            if (!string.IsNullOrWhiteSpace(msg.PlayerLabel))
                _apiLogNameProp?.SetValue(apiLog, msg.PlayerLabel);
            _apiLogSpokenTickProp?.SetValue(apiLog, Math.Max(1, msg.SpokenTick));
            _apiLogSpokenTimeProp?.SetValue(apiLog, DateTime.Now);
        }

        _overlayNotifyLogUpdatedMethod?.Invoke(null, null);
    }

    private static void HandleCustomDialogueOnHost(int peerId, CustomModSyncPayload packet)
    {
        if (!RimStreamSession.IsHost || _dispatchDialogueMethod == null)
            return;
        if (!TryDecodeCustomDialogue(packet.Data, out var msg))
            return;

        Pawn? initiator;
        if (msg.InitiatorIsPlayer)
        {
            initiator = _cacheGetPlayerMethod?.Invoke(null, null) as Pawn;
            if (initiator == null)
            {
                _cacheInitPlayerMethod?.Invoke(null, null);
                initiator = _cacheGetPlayerMethod?.Invoke(null, null) as Pawn;
            }
        }
        else
        {
            initiator = FindPawnById(msg.InitiatorThingId);
        }

        var recipient = msg.RecipientThingId >= 0 ? FindPawnById(msg.RecipientThingId) : null;
        if (initiator == null || (!msg.IsAnnouncement && recipient == null))
            return;

        string? img = string.IsNullOrEmpty(msg.ImageBase64) ? null : msg.ImageBase64;
        _dispatchDialogueMethod.Invoke(null, new object?[] { initiator, recipient, msg.Message, msg.IsAnnouncement, img });
    }

    private static void HandlePersonaOnHost(int peerId, CustomModSyncPayload packet)
    {
        if (!RimStreamSession.IsHost || _hediffGetOrAddNewMethod == null)
            return;
        if (!TryDecodePersona(packet.Data, out var msg))
            return;

        var pawn = FindPawnById(msg.PawnThingId, msg.MapId);
        if (pawn == null || IsPlayerPawn(pawn))
            return;

        if (_hediffGetOrAddNewMethod.Invoke(null, new object[] { pawn }) is not IExposable hediff)
            return;

        if (!ThingScribeSerializer.TryRefreshExposableInPlace(hediff, msg.HediffPersonaXml, pawn.MapHeld))
            return;

        if (ThingScribeSerializer.TrySerializeExposable(hediff, out string normalizedXml) &&
            Encoding.UTF8.GetByteCount(normalizedXml) <= MaxPersonaXmlBytes)
        {
            BroadcastCustomModToClients(ChannelPersona, EncodePersona(new RimTalkPersonaMessage(msg.MapId, msg.PawnThingId, normalizedXml)));
        }
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    private static void HandlePersonaOnClient(CustomModSyncPayload packet)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || _hediffGetOrAddNewMethod == null)
            return;
        if (!TryDecodePersona(packet.Data, out var msg))
            return;

        var pawn = FindPawnById(msg.PawnThingId, msg.MapId);
        if (pawn == null || IsPlayerPawn(pawn))
            return;

        MirrorSyncRuntime.RunAsRemoteApply(() =>
        {
            if (_hediffGetOrAddNewMethod.Invoke(null, new object[] { pawn }) is not IExposable hediff)
                return;

            if (ThingScribeSerializer.TryRefreshExposableInPlace(hediff, msg.HediffPersonaXml, pawn.MapHeld))
            {
                if (ThingScribeSerializer.TrySerializeExposable(hediff, out string normalized))
                    LastSyncedPersonaXmlByPawnId[pawn.thingIDNumber] = normalized;
                else
                    LastSyncedPersonaXmlByPawnId[pawn.thingIDNumber] = msg.HediffPersonaXml;
            }
        });
    }

    private static void HandleSmartGenRequestOnHost(int peerId, CustomModSyncPayload packet)
    {
        if (!RimStreamSession.IsHost || _generatePersonaMethod == null)
            return;
        if (!TryDecodeSmartGenRequest(packet.Data, out var req))
            return;

        long epoch = RimStreamSession.HostEpoch;
        if (epoch <= 0) return;

        var pawn = FindPawnById(req.PawnThingId, req.MapId);
        if (pawn == null || IsPlayerPawn(pawn))
        {
            SendSmartGenFailure(peerId, epoch, req.RequestId);
            return;
        }

        if (_generatePersonaMethod.Invoke(null, new object[] { pawn }) is not Task task)
        {
            SendSmartGenFailure(peerId, epoch, req.RequestId);
            return;
        }

        task.ContinueWith(completed =>
        {
            if (completed.Status != TaskStatus.RanToCompletion)
            {
                SendSmartGenFailure(peerId, epoch, req.RequestId);
                return;
            }

            object? result = completed.GetType().GetProperty("Result")?.GetValue(completed);
            if (result == null)
            {
                SendSmartGenFailure(peerId, epoch, req.RequestId);
                return;
            }

            string persona = ClampUtf8(_personalityDataPersonaProp?.GetValue(result) as string ?? string.Empty, MaxTextBytes);
            float chattiness = _personalityDataChattinessProp?.GetValue(result) is float f && float.IsFinite(f)
                ? Math.Clamp(f, 0f, 1f)
                : 1f;

            byte[] respBytes = EncodeSmartGenResponse(new RimTalkSmartGenResponse(req.RequestId, true, persona, chattiness));
            EnqueueSmartGenResponse(peerId, epoch, respBytes);
        }, TaskScheduler.Default);
    }

    private static void SendSmartGenFailure(int peerId, long epoch, int requestId)
    {
        byte[] respBytes = EncodeSmartGenResponse(new RimTalkSmartGenResponse(requestId, false, string.Empty, 1f));
        EnqueueSmartGenResponse(peerId, epoch, respBytes);
    }

    private static void EnqueueSmartGenResponse(int peerId, long epoch, byte[] respBytes)
    {
        if (OutboundSmartGenResponses.Count >= 256)
            return;
        OutboundSmartGenResponses.Enqueue(new QueuedSmartGenResponse(peerId, epoch, respBytes));
    }

    private static void DrainResponses()
    {
        if (OutboundSmartGenResponses.IsEmpty)
            return;
        if (!RimStreamSession.IsHost)
        {
            while (OutboundSmartGenResponses.TryDequeue(out _)) { }
            return;
        }
        while (OutboundSmartGenResponses.TryDequeue(out var item))
        {
            SendCustomModToPeer(item.PeerId, item.HostEpoch, ChannelPersonaSmartGenResp, item.Payload);
        }
    }

    private static void HandleSmartGenResponseOnClient(CustomModSyncPayload packet)
    {
        if (!MirrorWorldBootstrap.IsCurrentGameMirror || _tcsTrySetResultMethod == null)
            return;
        if (!TryDecodeSmartGenResponse(packet.Data, out var resp))
            return;

        PendingSmartGenEntry? entry;
        lock (SmartGenLock)
        {
            if (!PendingSmartGen.Remove(resp.RequestId, out entry))
                return;
        }

        object? personalityData = null;
        if (resp.Success && _personalityDataCtor != null)
            personalityData = _personalityDataCtor.Invoke(new object[] { resp.Persona, resp.Chattiness });

        _tcsTrySetResultMethod.Invoke(entry.Tcs, new[] { personalityData });
    }

    // ==================== Runtime Helpers ====================

    private static void TrySendPawnPersonaToHost(Pawn pawn)
    {
        if (!MirrorWorldBootstrap.IsMirrorWorldReady || RimStreamSession.HostEpoch <= 0)
            return;
        if (_hediffGetOrAddNewMethod == null)
            return;
        if (_hediffGetOrAddNewMethod.Invoke(null, new object[] { pawn }) is not IExposable hediff)
            return;
        if (!ThingScribeSerializer.TrySerializeExposable(hediff, out string xml) || string.IsNullOrEmpty(xml))
            return;
        if (Encoding.UTF8.GetByteCount(xml) > MaxPersonaXmlBytes)
        {
            Log.Warning($"[RimStream.ModCompat] Hediff_Persona XML for pawn {pawn.thingIDNumber} exceeds 192 KiB cap; skipping sync.");
            return;
        }

        if (LastSyncedPersonaXmlByPawnId.TryGetValue(pawn.thingIDNumber, out var prev) &&
            string.Equals(prev, xml, StringComparison.Ordinal))
        {
            return;
        }

        LastSyncedPersonaXmlByPawnId[pawn.thingIDNumber] = xml;
        int mapId = pawn.MapHeld?.uniqueID ?? pawn.Map?.uniqueID ?? Find.CurrentMap?.uniqueID ?? -1;
        SendCustomModToHost(ChannelPersona, EncodePersona(new RimTalkPersonaMessage(mapId, pawn.thingIDNumber, xml)));
    }

    private static void SetWorldComponentText(LogEntry entry, string text)
    {
        if (_worldComponentType == null || _worldCompSetTextForMethod == null || Find.World == null)
            return;
        var comp = Find.World.GetComponent(_worldComponentType);
        if (comp != null)
            _worldCompSetTextForMethod.Invoke(comp, new object[] { entry, text });
    }

    private static int TryGetLatestUserConversationId()
    {
        if (_apiHistoryGetAllMethod?.Invoke(null, null) is not IEnumerable logs)
            return -1;

        int convId = -1;
        foreach (var log in logs)
        {
            if (log == null) continue;
            var ch = _apiLogChannelProp?.GetValue(log);
            if (ch != null && string.Equals(ch.ToString(), "User", StringComparison.Ordinal) &&
                _apiLogConversationIdProp?.GetValue(log) is int id)
            {
                convId = id;
            }
        }
        return convId;
    }

    private static bool IsPlayerPawn(Pawn? pawn)
    {
        if (pawn == null || _pawnUtilIsPlayerMethod == null) return false;
        return _pawnUtilIsPlayerMethod.Invoke(null, new object[] { pawn }) is bool b && b;
    }

    private static Pawn? FindPawnById(int thingId, int preferredMapId = -1) =>
        EntityLookup.FindPawnEverywhere(preferredMapId, thingId);

    private static void BroadcastCustomModToClients(string channelId, byte[] data) =>
        CommandSessionBridge.BroadcastCustomModToClients(channelId, data);

    private static void SendCustomModToPeer(int peerId, long epoch, string channelId, byte[] data) =>
        CommandSessionBridge.SendCustomModToPeer(peerId, epoch, channelId, data);

    private static void SendCustomModToHost(string channelId, byte[] data) =>
        CommandSessionBridge.SendCustomModToHost(channelId, data);

    private static int NextSmartGenRequestId()
    {
        int next = Interlocked.Increment(ref _nextSmartGenRequestId);
        if (next <= 0)
        {
            Interlocked.CompareExchange(ref _nextSmartGenRequestId, 1, next);
            next = Interlocked.Increment(ref _nextSmartGenRequestId);
        }
        return next;
    }

    private static void PruneStaleSmartGenLocked(long nowMs)
    {
        if (PendingSmartGen.Count == 0) return;
        List<int>? expired = null;
        foreach (var kv in PendingSmartGen)
        {
            if (nowMs - kv.Value.CreatedMs > SmartGenTimeoutMs)
            {
                expired ??= new List<int>();
                expired.Add(kv.Key);
            }
        }
        if (expired == null) return;
        for (int i = 0; i < expired.Count; i++)
        {
            if (PendingSmartGen.Remove(expired[i], out var entry))
                _tcsTrySetResultMethod?.Invoke(entry.Tcs, new object?[] { null });
        }
    }

    private static bool TryParseEnum(Type enumType, string name, out object? value)
    {
        try
        {
            value = Enum.Parse(enumType, name, ignoreCase: false);
            return true;
        }
        catch
        {
            value = null;
            return false;
        }
    }

    private static int ToEnumInt(object? enumVal) => enumVal == null ? 0 : Convert.ToInt32(enumVal);

    private static string ClampUtf8(string s, int maxBytes)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        if (Encoding.UTF8.GetByteCount(s) <= maxBytes) return s;

        int lo = 0;
        int hi = s.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Encoding.UTF8.GetByteCount(s.AsSpan(0, mid)) <= maxBytes)
                lo = mid;
            else
                hi = mid - 1;
        }
        return s.Substring(0, lo);
    }

    // ==================== Bounded Wire Codecs (Public for Unit Tests) ====================

    public static byte[] EncodeUtterance(in RimTalkUtteranceMessage m)
    {
        if (m.Kind is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(m), "Invalid utterance Kind.");
        if (m.Kind == 1 && m.InitiatorThingId < 0) throw new ArgumentOutOfRangeException(nameof(m));
        if (m.RecipientThingId < -1) throw new ArgumentOutOfRangeException(nameof(m));

        byte[] labelBytes = Encoding.UTF8.GetBytes(m.PlayerLabel ?? string.Empty);
        byte[] textBytes = Encoding.UTF8.GetBytes(m.Text ?? string.Empty);
        if (labelBytes.Length > MaxLabelBytes) throw new ArgumentOutOfRangeException(nameof(m), "PlayerLabel too long.");
        if (textBytes.Length == 0 || textBytes.Length > MaxTextBytes)
            throw new ArgumentOutOfRangeException(nameof(m), "Utterance Text empty or exceeds bound.");

        int total = 1 + 1 + 4 + 4 + 2 + labelBytes.Length + 4 + textBytes.Length + 4 + 4 + 4 + 1 + 4 + 4;
        byte[] buf = new byte[total];
        int o = 0;
        buf[o++] = WireVersion;
        buf[o++] = m.Kind;
        WriteI32(buf, ref o, m.InitiatorThingId);
        WriteI32(buf, ref o, m.RecipientThingId);
        WriteBytesU16(buf, ref o, labelBytes);
        WriteBytesI32(buf, ref o, textBytes);
        WriteI32(buf, ref o, m.ConversationId);
        WriteI32(buf, ref o, m.InteractionType);
        WriteI32(buf, ref o, m.TalkType);
        buf[o++] = m.HasDirective ? (byte)1 : (byte)0;
        WriteI32(buf, ref o, m.TicksAbs);
        WriteI32(buf, ref o, m.SpokenTick);
        return buf;
    }

    public static bool TryDecodeUtterance(byte[] data, out RimTalkUtteranceMessage msg) =>
        TryDecodeUtterance(data.AsSpan(), out msg);

    public static bool TryDecodeUtterance(ReadOnlySpan<byte> s, out RimTalkUtteranceMessage msg)
    {
        msg = default;
        int o = 0;
        if (!ReadVersion(s, ref o)) return false;
        if (o >= s.Length) return false;
        byte kind = s[o++];
        if (kind is not (1 or 2)) return false;
        if (!TryReadI32(s, ref o, out int initiatorId)) return false;
        if (kind == 1 && initiatorId < 0) return false;
        if (!TryReadI32(s, ref o, out int recipientId) || recipientId < -1) return false;
        if (!TryReadStringU16(s, ref o, MaxLabelBytes, allowEmpty: true, out string playerLabel)) return false;
        if (!TryReadStringI32(s, ref o, MaxTextBytes, allowEmpty: false, out string text)) return false;
        if (!TryReadI32(s, ref o, out int convId)) return false;
        if (!TryReadI32(s, ref o, out int intType)) return false;
        if (!TryReadI32(s, ref o, out int talkType)) return false;
        if (o >= s.Length) return false;
        byte hasDirective = s[o++];
        if (hasDirective > 1) return false;
        if (!TryReadI32(s, ref o, out int ticksAbs)) return false;
        if (!TryReadI32(s, ref o, out int spokenTick)) return false;
        if (o != s.Length) return false;

        msg = new RimTalkUtteranceMessage(
            kind, initiatorId, recipientId, playerLabel, text, convId, intType, talkType,
            hasDirective == 1, ticksAbs, spokenTick);
        return true;
    }

    public static byte[] EncodeCustomDialogue(in RimTalkCustomDialogueMessage m)
    {
        if (!m.InitiatorIsPlayer && m.InitiatorThingId < 0) throw new ArgumentOutOfRangeException(nameof(m));
        if (m.RecipientThingId < -1) throw new ArgumentOutOfRangeException(nameof(m));

        byte[] msgBytes = Encoding.UTF8.GetBytes(m.Message ?? string.Empty);
        byte[] imgBytes = Encoding.UTF8.GetBytes(m.ImageBase64 ?? string.Empty);
        if (msgBytes.Length == 0 || msgBytes.Length > MaxTextBytes)
            throw new ArgumentOutOfRangeException(nameof(m), "Message empty or exceeds bound.");
        if (imgBytes.Length > MaxImageBase64Bytes)
            throw new ArgumentOutOfRangeException(nameof(m), "ImageBase64 exceeds 180 KiB cap.");

        int total = 1 + 1 + 4 + 4 + 4 + msgBytes.Length + 1 + 4 + imgBytes.Length;
        byte[] buf = new byte[total];
        int o = 0;
        buf[o++] = WireVersion;
        buf[o++] = m.InitiatorIsPlayer ? (byte)1 : (byte)0;
        WriteI32(buf, ref o, m.InitiatorThingId);
        WriteI32(buf, ref o, m.RecipientThingId);
        WriteBytesI32(buf, ref o, msgBytes);
        buf[o++] = m.IsAnnouncement ? (byte)1 : (byte)0;
        WriteBytesI32(buf, ref o, imgBytes);
        return buf;
    }

    public static bool TryDecodeCustomDialogue(byte[] data, out RimTalkCustomDialogueMessage msg) =>
        TryDecodeCustomDialogue(data.AsSpan(), out msg);

    public static bool TryDecodeCustomDialogue(ReadOnlySpan<byte> s, out RimTalkCustomDialogueMessage msg)
    {
        msg = default;
        int o = 0;
        if (!ReadVersion(s, ref o)) return false;
        if (o >= s.Length) return false;
        byte isPlayer = s[o++];
        if (isPlayer > 1) return false;
        if (!TryReadI32(s, ref o, out int initiatorId)) return false;
        if (isPlayer == 0 && initiatorId < 0) return false;
        if (!TryReadI32(s, ref o, out int recipientId) || recipientId < -1) return false;
        if (!TryReadStringI32(s, ref o, MaxTextBytes, allowEmpty: false, out string text)) return false;
        if (o >= s.Length) return false;
        byte isAnnounce = s[o++];
        if (isAnnounce > 1) return false;
        if (!TryReadStringI32(s, ref o, MaxImageBase64Bytes, allowEmpty: true, out string imageBase64)) return false;
        if (o != s.Length) return false;

        msg = new RimTalkCustomDialogueMessage(isPlayer == 1, initiatorId, recipientId, text, isAnnounce == 1, imageBase64);
        return true;
    }

    public static byte[] EncodePersona(in RimTalkPersonaMessage m)
    {
        if (m.MapId < -1 || m.PawnThingId < 0) throw new ArgumentOutOfRangeException(nameof(m));
        byte[] xmlBytes = Encoding.UTF8.GetBytes(m.HediffPersonaXml ?? string.Empty);
        if (xmlBytes.Length == 0 || xmlBytes.Length > MaxPersonaXmlBytes)
            throw new ArgumentOutOfRangeException(nameof(m), "HediffPersonaXml empty or exceeds bound.");

        int total = 1 + 4 + 4 + 4 + xmlBytes.Length;
        byte[] buf = new byte[total];
        int o = 0;
        buf[o++] = WireVersion;
        WriteI32(buf, ref o, m.MapId);
        WriteI32(buf, ref o, m.PawnThingId);
        WriteBytesI32(buf, ref o, xmlBytes);
        return buf;
    }

    public static bool TryDecodePersona(byte[] data, out RimTalkPersonaMessage msg) =>
        TryDecodePersona(data.AsSpan(), out msg);

    public static bool TryDecodePersona(ReadOnlySpan<byte> s, out RimTalkPersonaMessage msg)
    {
        msg = default;
        int o = 0;
        if (!ReadVersion(s, ref o)) return false;
        if (!TryReadI32(s, ref o, out int mapId) || mapId < -1) return false;
        if (!TryReadI32(s, ref o, out int pawnId) || pawnId < 0) return false;
        if (!TryReadStringI32(s, ref o, MaxPersonaXmlBytes, allowEmpty: false, out string xml)) return false;
        if (o != s.Length) return false;

        msg = new RimTalkPersonaMessage(mapId, pawnId, xml);
        return true;
    }

    public static byte[] EncodeSmartGenRequest(in RimTalkSmartGenRequest m)
    {
        if (m.MapId < -1 || m.PawnThingId < 0 || m.RequestId <= 0) throw new ArgumentOutOfRangeException(nameof(m));
        byte[] buf = new byte[1 + 4 + 4 + 4];
        int o = 0;
        buf[o++] = WireVersion;
        WriteI32(buf, ref o, m.MapId);
        WriteI32(buf, ref o, m.PawnThingId);
        WriteI32(buf, ref o, m.RequestId);
        return buf;
    }

    public static bool TryDecodeSmartGenRequest(byte[] data, out RimTalkSmartGenRequest msg) =>
        TryDecodeSmartGenRequest(data.AsSpan(), out msg);

    public static bool TryDecodeSmartGenRequest(ReadOnlySpan<byte> s, out RimTalkSmartGenRequest msg)
    {
        msg = default;
        int o = 0;
        if (!ReadVersion(s, ref o)) return false;
        if (!TryReadI32(s, ref o, out int mapId) || mapId < -1) return false;
        if (!TryReadI32(s, ref o, out int pawnId) || pawnId < 0) return false;
        if (!TryReadI32(s, ref o, out int reqId) || reqId <= 0) return false;
        if (o != s.Length) return false;

        msg = new RimTalkSmartGenRequest(mapId, pawnId, reqId);
        return true;
    }

    public static byte[] EncodeSmartGenResponse(in RimTalkSmartGenResponse m)
    {
        if (m.RequestId <= 0) throw new ArgumentOutOfRangeException(nameof(m));
        if (!float.IsFinite(m.Chattiness)) throw new ArgumentOutOfRangeException(nameof(m));

        byte[] personaBytes = Encoding.UTF8.GetBytes(m.Persona ?? string.Empty);
        if (personaBytes.Length > MaxTextBytes) throw new ArgumentOutOfRangeException(nameof(m));

        int total = 1 + 4 + 1 + 4 + personaBytes.Length + 4;
        byte[] buf = new byte[total];
        int o = 0;
        buf[o++] = WireVersion;
        WriteI32(buf, ref o, m.RequestId);
        buf[o++] = m.Success ? (byte)1 : (byte)0;
        WriteBytesI32(buf, ref o, personaBytes);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(o, 4), m.Chattiness);
        return buf;
    }

    public static bool TryDecodeSmartGenResponse(byte[] data, out RimTalkSmartGenResponse msg) =>
        TryDecodeSmartGenResponse(data.AsSpan(), out msg);

    public static bool TryDecodeSmartGenResponse(ReadOnlySpan<byte> s, out RimTalkSmartGenResponse msg)
    {
        msg = default;
        int o = 0;
        if (!ReadVersion(s, ref o)) return false;
        if (!TryReadI32(s, ref o, out int reqId) || reqId <= 0) return false;
        if (o >= s.Length) return false;
        byte success = s[o++];
        if (success > 1) return false;
        if (!TryReadStringI32(s, ref o, MaxTextBytes, allowEmpty: true, out string persona)) return false;
        if (o + 4 != s.Length) return false;
        float chattiness = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(o, 4));
        if (!float.IsFinite(chattiness) || chattiness < 0f || chattiness > 1f) return false;

        msg = new RimTalkSmartGenResponse(reqId, success == 1, persona, chattiness);
        return true;
    }

    // ---- Binary Helpers ----

    private static bool ReadVersion(ReadOnlySpan<byte> s, ref int o)
    {
        if (o >= s.Length) return false;
        return s[o++] == WireVersion;
    }

    private static void WriteI32(byte[] buf, ref int o, int v)
    {
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), v);
        o += 4;
    }

    private static void WriteBytesU16(byte[] buf, ref int o, byte[] data)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o, 2), (ushort)data.Length);
        o += 2;
        if (data.Length > 0)
        {
            data.CopyTo(buf, o);
            o += data.Length;
        }
    }

    private static void WriteBytesI32(byte[] buf, ref int o, byte[] data)
    {
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(o, 4), data.Length);
        o += 4;
        if (data.Length > 0)
        {
            data.CopyTo(buf, o);
            o += data.Length;
        }
    }

    private static bool TryReadI32(ReadOnlySpan<byte> s, ref int o, out int v)
    {
        if (o + 4 > s.Length)
        {
            v = 0;
            return false;
        }
        v = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(o, 4));
        o += 4;
        return true;
    }

    private static bool TryReadStringU16(ReadOnlySpan<byte> s, ref int o, int maxBytes, bool allowEmpty, out string value)
    {
        value = string.Empty;
        if (o + 2 > s.Length) return false;
        ushort len = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(o, 2));
        o += 2;
        if (len > maxBytes || (!allowEmpty && len == 0) || o + len > s.Length) return false;
        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(s.Slice(o, len));
        o += len;
        return true;
    }

    private static bool TryReadStringI32(ReadOnlySpan<byte> s, ref int o, int maxBytes, bool allowEmpty, out string value)
    {
        value = string.Empty;
        if (!TryReadI32(s, ref o, out int len) || len < 0 || len > maxBytes) return false;
        if ((!allowEmpty && len == 0) || o + len > s.Length) return false;
        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(s.Slice(o, len));
        o += len;
        return true;
    }
}
