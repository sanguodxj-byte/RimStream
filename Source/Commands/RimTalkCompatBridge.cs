using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimCoop.Core;
using RimCoop.Mirror;
using RimCoop.Sync;
using RimWorld;
using Verse;

namespace RimCoop.Commands;

/// <summary>
/// Soft-reflection compatibility bridge for dialogue and persona extensions.
/// Delegates transport, PlayLog replication, async host calls, and Hediff dialog diffs
/// to WorldEventSync, UniversalActionRelay, and UniversalConfigDialogRelay.
/// </summary>
public static class RimTalkCompatBridge
{
    public const int MaxLabelBytes = 256;
    public const int MaxTextBytes = 16 * 1024;
    public const int MaxImageBase64Bytes = 180 * 1024;

    private const string PlayLogHookKey = "RimTalk.PlayLog";
    private const string CompanionPrefix = "RT1|";
    internal const string PlayerPawnSentinel = "__rimtalk_player__";

    private static bool _patched;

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
    private static Type? _pawnUtilType;
    private static Type? _cacheType;
    private static Type? _interactionTypeEnum;
    private static Type? _talkTypeEnum;
    private static Type? _channelEnum;

    private static FieldInfo? _entryCachedStringField;
    private static FieldInfo? _entryIntDefField;
    private static FieldInfo? _entryInitiatorField;
    private static FieldInfo? _entryRecipientField;
    private static PropertyInfo? _entryInitiatorProp;
    private static PropertyInfo? _entryRecipientProp;
    private static PropertyInfo? _entryCachedStringProp;
    private static PropertyInfo? _entryConversationIdProp;
    private static PropertyInfo? _entryInteractionTypeProp;
    private static PropertyInfo? _entryTalkTypeProp;
    private static PropertyInfo? _entryHasDirectiveProp;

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
    private static PropertyInfo? _talkRequestConvIdProp;
    private static MethodInfo? _overlayNotifyLogUpdatedMethod;

    private static MethodInfo? _dispatchDialogueMethod;
    private static MethodInfo? _pawnUtilIsPlayerMethod;
    private static MethodInfo? _cacheGetPlayerMethod;
    private static MethodInfo? _cacheInitPlayerMethod;

    private static MethodInfo? _generatePersonaMethod;
    private static ConstructorInfo? _personalityDataCtor;
    private static PropertyInfo? _personalityDataPersonaProp;
    private static PropertyInfo? _personalityDataChattinessProp;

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

        ResolveTypesAndMembers();
        RegisterLocalOnlyPredicates();
        int hooks = RegisterEndpoints();
        Log.Message($"[RimCoop.ModCompat] RimTalk soft relay bridge activated ({hooks} hooks).");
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
            _entryInitiatorProp = AccessTools.Property(_playLogEntryType, "Initiator");
            _entryRecipientProp = AccessTools.Property(_playLogEntryType, "Recipient");
            _entryCachedStringProp = AccessTools.Property(_playLogEntryType, "CachedString");
            _entryConversationIdProp = AccessTools.Property(_playLogEntryType, "ConversationId");
            _entryInteractionTypeProp = AccessTools.Property(_playLogEntryType, "InteractionType");
            _entryTalkTypeProp = AccessTools.Property(_playLogEntryType, "TalkType");
            _entryHasDirectiveProp = AccessTools.Property(_playLogEntryType, "HasDirective");
        }

        if (_worldComponentType != null)
            _worldCompSetTextForMethod = AccessTools.Method(_worldComponentType, "SetTextFor", new[] { typeof(LogEntry), typeof(string) });

        if (_talkRequestType != null)
            _talkRequestConvIdProp = AccessTools.Property(_talkRequestType, "ConversationId");

        if (_apiHistoryType != null && _talkRequestType != null && _channelEnum != null)
        {
            _apiHistoryAddRequestMethod = AccessTools.Method(_apiHistoryType, "AddRequest", new[] { _talkRequestType, _channelEnum });
            _apiHistoryAddResponseMethod = AccessTools.Method(
                _apiHistoryType,
                "AddResponse",
                new[] { typeof(Guid), typeof(string), typeof(string), typeof(string), GenTypes.GetTypeInAnyAssembly("RimTalk.Client.Payload"), typeof(int), typeof(string) })
                ?? AccessTools.Method(
                    _apiHistoryType,
                    "AddResponse",
                    new[] { typeof(Guid), typeof(string), typeof(string), typeof(string) });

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

        if (_personalityDataType != null)
        {
            _personalityDataCtor = _personalityDataType.GetConstructor(new[] { typeof(string), typeof(float) });
            _personalityDataPersonaProp = AccessTools.Property(_personalityDataType, "Persona");
            _personalityDataChattinessProp = AccessTools.Property(_personalityDataType, "Chattiness");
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

    private static int RegisterEndpoints()
    {
        int registered = 0;

        foreach (string name in new[] { "GenerateTalk", "GenerateTalkDebug", "DisplayTalk" })
        {
            if (UniversalActionRelay.SuppressMirrorService(AccessTools.Method(_talkServiceType!, name)))
                registered++;
        }

        if (_playLogEntryType != null)
        {
            WorldEventSync.RegisterPlayLogHooks(
                PlayLogHookKey,
                beforeHostPublish: BeforeHostPublishPlayLog,
                beforeClientAdd: BeforeClientAddPlayLog,
                afterClientAdd: AfterClientAddPlayLog);
            registered++;
        }

        if (_dispatchDialogueMethod != null && UniversalActionRelay.Register(
                _dispatchDialogueMethod,
                RelayMode.HostOnly,
                customArgEncoder: EncodeDispatchDialogueArg,
                customArgResolver: TryResolveDispatchDialogueArg,
                callGuard: ValidateDispatchDialogueCall))
        {
            registered++;
        }

        var applyPlayerLineMethod = typeof(RimTalkCompatBridge).GetMethod(
            nameof(ApplyPlayerDialogueLine),
            BindingFlags.Static | BindingFlags.NonPublic);
        if (applyPlayerLineMethod != null &&
            UniversalActionRelay.Register(applyPlayerLineMethod, RelayMode.HostAndBroadcast))
        {
            registered++;
        }

        if (_customDialogueServiceType != null)
        {
            var executed = AccessTools.Method(
                _customDialogueServiceType,
                "ExecuteDialogue",
                new[] { typeof(Pawn), typeof(Pawn), typeof(string), typeof(bool), typeof(string) });
            if (UniversalActionRelay.ObserveCall(executed, onHost: true, (_, args) =>
                PublishPlayerDialogue(args[0] as Pawn, args[1] as Pawn, args[2] as string, args[3] is true)))
            {
                registered++;
            }
        }

        if (_personaServiceType != null)
        {
            foreach (var (name, type) in new[] { ("SetPersonality", typeof(string)), ("SetTalkInitiationWeight", typeof(float)) })
            {
                var setter = AccessTools.Method(_personaServiceType, name, new[] { typeof(Pawn), type });
                if (setter != null && UniversalActionRelay.Register(
                        setter,
                        RelayMode.HostAndBroadcast,
                        callGuard: ValidateNonPlayerPawnFirstArg,
                        afterHostExecute: OnPersonaMutatedOnHost,
                        afterRemoteApply: OnPersonaMutatedRemotely))
                {
                    registered++;
                }
            }

            _generatePersonaMethod = AccessTools.Method(_personaServiceType, "GeneratePersona", new[] { typeof(Pawn) });
            if (_generatePersonaMethod != null && _personalityDataCtor != null &&
                UniversalActionRelay.RegisterAsyncHostService(
                    _generatePersonaMethod,
                    resultEncoder: EncodePersonalityDataResult,
                    resultResolver: ResolvePersonalityDataResult,
                    callGuard: ValidateNonPlayerPawnFirstArg))
            {
                registered++;
            }
        }

        return registered;
    }

    // ==================== PlayLog Sync Hooks ====================

    private static string? BeforeHostPublishPlayLog(LogEntry entry)
    {
        if (_playLogEntryType == null || !_playLogEntryType.IsInstanceOfType(entry))
            return null;

        var initiator = _entryInitiatorProp?.GetValue(entry) as Pawn ?? _entryInitiatorField?.GetValue(entry) as Pawn;
        string cachedText = _entryCachedStringProp?.GetValue(entry) as string
                            ?? _entryCachedStringField?.GetValue(entry) as string
                            ?? string.Empty;
        if (initiator == null || string.IsNullOrWhiteSpace(cachedText))
            return null;

        // Persist the text into the host world component so mid-session hot-joins retain it.
        SetWorldComponentText(entry, cachedText);

        int convId = _entryConversationIdProp?.GetValue(entry) is int c ? c : -1;
        int intType = ToEnumInt(_entryInteractionTypeProp?.GetValue(entry));
        int talkType = ToEnumInt(_entryTalkTypeProp?.GetValue(entry));
        bool hasDirective = _entryHasDirectiveProp?.GetValue(entry) is bool d && d;

        return PackPlayLogCompanionMeta(convId, intType, talkType, hasDirective, ClampUtf8(cachedText, MaxTextBytes));
    }

    private static void BeforeClientAddPlayLog(LogEntry entry, string companionMeta, int spokenTick)
    {
        if (_playLogEntryType == null || !_playLogEntryType.IsInstanceOfType(entry))
            return;
        if (!TryUnpackPlayLogCompanionMeta(companionMeta, out int convId, out int intType, out int talkType, out bool hasDirective, out string text))
            return;

        if (_entryIntDefField?.GetValue(entry) == null)
        {
            var intDef = DefDatabase<InteractionDef>.GetNamedSilentFail("RimTalkInteraction");
            if (intDef != null)
                _entryIntDefField?.SetValue(entry, intDef);
        }

        _entryCachedStringField?.SetValue(entry, text);
        _entryConversationIdProp?.SetValue(entry, convId);
        if (_interactionTypeEnum != null)
            _entryInteractionTypeProp?.SetValue(entry, Enum.ToObject(_interactionTypeEnum, intType));
        if (_talkTypeEnum != null)
            _entryTalkTypeProp?.SetValue(entry, Enum.ToObject(_talkTypeEnum, talkType));
        _entryHasDirectiveProp?.SetValue(entry, hasDirective);
        SetWorldComponentText(entry, text);
    }

    private static void AfterClientAddPlayLog(LogEntry entry, string companionMeta, int spokenTick)
    {
        if (_playLogEntryType == null || !_playLogEntryType.IsInstanceOfType(entry))
            return;
        if (!TryUnpackPlayLogCompanionMeta(companionMeta, out int convId, out int intType, out int talkType, out _, out string text))
            return;

        var initiator = _entryInitiatorProp?.GetValue(entry) as Pawn ?? _entryInitiatorField?.GetValue(entry) as Pawn;
        if (initiator == null) return;
        var recipient = _entryRecipientProp?.GetValue(entry) as Pawn ?? _entryRecipientField?.GetValue(entry) as Pawn;

        RecordClientSpokenApiLog(initiator, recipient, text, convId, intType, talkType, spokenTick);
        _overlayNotifyLogUpdatedMethod?.Invoke(null, null);
    }

    internal static string PackPlayLogCompanionMeta(int conversationId, int interactionType, int talkType, bool hasDirective, string text)
    {
        string clamped = ClampUtf8(text ?? string.Empty, MaxTextBytes);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{CompanionPrefix}{conversationId}|{interactionType}|{talkType}|{(hasDirective ? 1 : 0)}|{clamped}");
    }

    internal static bool TryUnpackPlayLogCompanionMeta(
        string? raw,
        out int conversationId,
        out int interactionType,
        out int talkType,
        out bool hasDirective,
        out string text)
    {
        conversationId = -1;
        interactionType = 0;
        talkType = 0;
        hasDirective = false;
        text = string.Empty;

        if (string.IsNullOrEmpty(raw) || !raw.StartsWith(CompanionPrefix, StringComparison.Ordinal))
            return false;

        int p0 = CompanionPrefix.Length;
        int p1 = raw.IndexOf('|', p0);
        if (p1 < 0) return false;
        int p2 = raw.IndexOf('|', p1 + 1);
        if (p2 < 0) return false;
        int p3 = raw.IndexOf('|', p2 + 1);
        if (p3 < 0) return false;
        int p4 = raw.IndexOf('|', p3 + 1);
        if (p4 < 0) return false;

        if (!int.TryParse(raw.AsSpan(p0, p1 - p0), NumberStyles.Integer, CultureInfo.InvariantCulture, out conversationId))
            return false;
        if (!int.TryParse(raw.AsSpan(p1 + 1, p2 - p1 - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out interactionType))
            return false;
        if (!int.TryParse(raw.AsSpan(p2 + 1, p3 - p2 - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out talkType))
            return false;
        var dirSpan = raw.AsSpan(p3 + 1, p4 - p3 - 1);
        if (dirSpan.Length != 1 || (dirSpan[0] != '0' && dirSpan[0] != '1'))
            return false;
        hasDirective = dirSpan[0] == '1';

        string body = raw.Substring(p4 + 1);
        if (string.IsNullOrEmpty(body) || Encoding.UTF8.GetByteCount(body) > MaxTextBytes)
            return false;

        text = body;
        return true;
    }

    // ==================== Dialogue Relay Adapters ====================

    internal static bool EncodeDispatchDialogueArg(int index, object? arg, out RelayArgValue encoded, ref int mapId)
    {
        encoded = RelayArgValue.NullValue;
        switch (index)
        {
            case 0:
                if (arg is Pawn initiator && IsPlayerPawn(initiator))
                {
                    encoded = RelayArgValue.FromString(PlayerPawnSentinel);
                    return true;
                }
                return false;

            case 2:
                if (arg is string msg)
                {
                    encoded = RelayArgValue.FromString(ClampUtf8(msg, MaxTextBytes));
                    return true;
                }
                return false;

            case 4:
                if (arg is string img && img.Length > 0 && Encoding.UTF8.GetByteCount(img) > MaxImageBase64Bytes)
                {
                    Log.Warning("[RimCoop.ModCompat] RimTalk vision attachment exceeded 180 KiB cap; sending text only.");
                    encoded = RelayArgValue.NullValue;
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    internal static bool TryResolveDispatchDialogueArg(int index, in RelayArgValue val, Type expectedType, int mapId, out object? resolved)
    {
        resolved = null;
        switch (index)
        {
            case 0:
                if (val.Kind == RelayArgKind.String && string.Equals(val.StrA, PlayerPawnSentinel, StringComparison.Ordinal))
                {
                    resolved = GetOrInitPlayerPawn();
                    return resolved != null;
                }
                return false;

            case 2:
                if (val.Kind == RelayArgKind.String && Encoding.UTF8.GetByteCount(val.StrA) <= MaxTextBytes)
                {
                    resolved = val.StrA;
                    return true;
                }
                resolved = string.Empty;
                return true;

            case 4:
                if (val.Kind == RelayArgKind.Null)
                {
                    resolved = null;
                    return true;
                }
                if (val.Kind == RelayArgKind.String)
                {
                    resolved = val.StrA.Length == 0 || Encoding.UTF8.GetByteCount(val.StrA) > MaxImageBase64Bytes
                        ? null
                        : val.StrA;
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    private static bool ValidateDispatchDialogueCall(object? _, object?[]? args) =>
        args is { Length: 5 } &&
        args[0] is Pawn &&
        args[2] is string text &&
        !string.IsNullOrWhiteSpace(text) &&
        (args[3] is true || args[1] is Pawn);

    private static void PublishPlayerDialogue(Pawn? initiator, Pawn? recipient, string? message, bool announcement)
    {
        if (!ColonyStateSync.CanBroadcastFromHost || initiator == null || string.IsNullOrWhiteSpace(message))
            return;
        if (!IsPlayerPawn(initiator))
            return;

        string playerLabel = ClampUtf8(initiator.LabelShort ?? "Player", MaxLabelBytes);
        int talkType = ToEnumInt(announcement ? _talkTypeAnnouncementValue : _talkTypeUserValue);
        int convId = TryGetLatestUserConversationId();
        int spokenTick = Math.Max(1, GenTicks.TicksGame);
        ApplyPlayerDialogueLine(recipient, playerLabel, ClampUtf8(message, MaxTextBytes), talkType, convId, spokenTick);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyPlayerDialogueLine(
        Pawn? recipient,
        string playerLabel,
        string text,
        int talkType,
        int conversationId,
        int spokenTick)
    {
        // On Host, UniversalActionRelay postfix broadcasts this invocation to Clients while Host skips duplicate local logging.
        if (!MirrorWorldBootstrap.IsCurrentGameMirror)
            return;
        if (_apiHistoryAddUserHistoryMethod == null || _talkTypeEnum == null || string.IsNullOrWhiteSpace(text))
            return;

        var playerPawn = GetOrInitPlayerPawn();
        if (playerPawn == null)
            return;

        object talkTypeVal = Enum.ToObject(_talkTypeEnum, talkType);
        var apiLog = _apiHistoryAddUserHistoryMethod.Invoke(
            null,
            new object?[] { playerPawn, recipient, text, talkTypeVal, null, conversationId });
        if (apiLog != null)
        {
            if (!string.IsNullOrWhiteSpace(playerLabel))
                _apiLogNameProp?.SetValue(apiLog, playerLabel);
            _apiLogSpokenTickProp?.SetValue(apiLog, Math.Max(1, spokenTick));
            _apiLogSpokenTimeProp?.SetValue(apiLog, DateTime.Now);
        }

        _overlayNotifyLogUpdatedMethod?.Invoke(null, null);
    }

    // ==================== Persona & Async Generation Adapters ====================

    private static bool ValidateNonPlayerPawnFirstArg(object? _, object?[]? args) =>
        args is { Length: >= 1 } &&
        args[0] is Pawn pawn &&
        pawn.thingIDNumber >= 0 &&
        !IsPlayerPawn(pawn);

    private static void OnPersonaMutatedOnHost(object? _, object?[]? args)
    {
        if (args is [Pawn pawn, ..])
        {
            UniversalConfigDialogRelay.SyncOpenPawnHediffBaselines(pawn);
            if (pawn.Spawned && pawn.Map != null)
                HostSyncPublisher.PublishPawnCorrection(pawn.Map, pawn, onlyPeer: null);
        }
        MirrorSyncRuntime.HostPublisher.RequestImmediateFlush();
    }

    private static void OnPersonaMutatedRemotely(object? _, object?[]? args)
    {
        if (args is [Pawn pawn, ..])
            UniversalConfigDialogRelay.SyncOpenPawnHediffBaselines(pawn);
    }

    private static RelayArgValue EncodePersonalityDataResult(object? result)
    {
        if (result == null) return RelayArgValue.NullValue;
        string persona = _personalityDataPersonaProp?.GetValue(result) as string ?? string.Empty;
        float chattiness = _personalityDataChattinessProp?.GetValue(result) is float f ? f : 1f;
        return EncodePersonalityDataValues(persona, chattiness);
    }

    private static object? ResolvePersonalityDataResult(RelayArgValue value)
    {
        if (_personalityDataCtor == null) return null;
        if (!TryDecodePersonalityDataValues(value, out string persona, out float chattiness))
            return null;
        return _personalityDataCtor.Invoke(new object[] { persona, chattiness });
    }

    internal static RelayArgValue EncodePersonalityDataValues(string? persona, float chattiness)
    {
        string clampedPersona = ClampUtf8(persona ?? string.Empty, MaxTextBytes);
        float clampedChat = float.IsFinite(chattiness) ? Math.Clamp(chattiness, 0f, 1f) : 1f;
        return RelayArgValue.FromList("System.Object", new[]
        {
            RelayArgValue.FromString(clampedPersona),
            RelayArgValue.FromFloat(clampedChat)
        });
    }

    internal static bool TryDecodePersonalityDataValues(in RelayArgValue value, out string persona, out float chattiness)
    {
        persona = string.Empty;
        chattiness = 1f;
        if (value.Kind != RelayArgKind.List || value.Items is not { Length: 2 } items)
            return false;
        if (items[0].Kind != RelayArgKind.String || items[1].Kind != RelayArgKind.Float)
            return false;

        string rawPersona = items[0].StrA;
        if (Encoding.UTF8.GetByteCount(rawPersona) > MaxTextBytes)
            return false;

        float rawChat = (float)items[1].DoubleVal;
        if (!float.IsFinite(rawChat) || rawChat < 0f || rawChat > 1f)
            return false;

        persona = rawPersona;
        chattiness = rawChat;
        return true;
    }

    // ==================== Runtime Helpers ====================

    private static void RecordClientSpokenApiLog(
        Pawn initiator,
        Pawn? recipient,
        string text,
        int conversationId,
        int interactionType,
        int talkType,
        int spokenTick)
    {
        if (_talkRequestType == null || _apiHistoryAddRequestMethod == null || _channelStreamValue == null || _talkTypeEnum == null)
            return;

        object talkTypeVal = Enum.ToObject(_talkTypeEnum, talkType);
        var req = Activator.CreateInstance(
            _talkRequestType,
            new object?[] { string.Empty, initiator, recipient == initiator ? null : recipient, talkTypeVal });
        if (req == null) return;

        _talkRequestConvIdProp?.SetValue(req, conversationId);

        var apiLog = _apiHistoryAddRequestMethod.Invoke(null, new[] { req, _channelStreamValue });
        if (apiLog == null) return;

        Guid logId = _apiLogIdProp?.GetValue(apiLog) is Guid g ? g : Guid.Empty;
        string? intTypeName = _interactionTypeEnum != null
            ? Enum.ToObject(_interactionTypeEnum, interactionType).ToString()
            : null;
        string? targetName = recipient != null && recipient != initiator ? recipient.LabelShort : null;

        if (_apiHistoryAddResponseMethod != null && logId != Guid.Empty)
        {
            int paramCount = _apiHistoryAddResponseMethod.GetParameters().Length;
            object?[] args = paramCount == 7
                ? new object?[] { logId, text, initiator.LabelShort, intTypeName, null, 0, targetName }
                : new object?[] { logId, text, initiator.LabelShort, intTypeName };
            apiLog = _apiHistoryAddResponseMethod.Invoke(null, args) ?? apiLog;
        }

        _apiLogSpokenTickProp?.SetValue(apiLog, Math.Max(1, spokenTick));
        _apiLogSpokenTimeProp?.SetValue(apiLog, DateTime.Now);
    }

    private static Pawn? GetOrInitPlayerPawn()
    {
        var playerPawn = _cacheGetPlayerMethod?.Invoke(null, null) as Pawn;
        if (playerPawn == null)
        {
            _cacheInitPlayerMethod?.Invoke(null, null);
            playerPawn = _cacheGetPlayerMethod?.Invoke(null, null) as Pawn;
        }
        return playerPawn;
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
}
