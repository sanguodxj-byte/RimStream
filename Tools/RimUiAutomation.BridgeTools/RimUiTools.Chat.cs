using System.Collections;
using System.Reflection;
using System.Text;
using RimBridgeServer.Sdk;
using Verse;
#if RIMCOOP_CHECKS
using RimCoop.Core;
using RimCoop.Sync;
using RimCoop.UI;
#endif

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    private static string? DecodeChatWireText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value;
        const string prefix = "b64u8:";
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return value;
        try
        {
            byte[] raw = Convert.FromBase64String(value.Substring(prefix.Length));
            return Encoding.UTF8.GetString(raw);
        }
        catch
        {
            return value;
        }
    }

#if !RIMCOOP_CHECKS
    private static bool _chatBindingsResolved;
    private static Type? _chatSessionType;
    private static Type? _chatPresenceType;
    private static Type? _chatOverlayType;
    private static PropertyInfo? _sessionRoleProp;
    private static PropertyInfo? _sessionIsHostProp;
    private static PropertyInfo? _sessionIsClientProp;
    private static PropertyInfo? _sessionLocalPeerIdProp;
    private static PropertyInfo? _sessionLocalPlayerNameProp;
    private static PropertyInfo? _presenceLatestSeqProp;
    private static MethodInfo? _presenceGetSnapshotMethod;
    private static MethodInfo? _presenceTrySendChatMethod;
    private static MethodInfo? _overlayOpenChatMethod;
    private static PropertyInfo? _overlayIsOpenProp;

    private static Type? FindTypeAcrossAssemblies(string fullName)
    {
        var t = GenTypes.GetTypeInAnyAssembly(fullName);
        if (t != null) return t;
        var asms = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < asms.Length; i++)
        {
            if (asms[i].IsDynamic) continue;
            t = asms[i].GetType(fullName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    private static bool EnsureChatBindings()
    {
        if (_chatBindingsResolved)
            return _chatSessionType != null && _chatPresenceType != null;

        _chatBindingsResolved = true;
        _chatSessionType = FindTypeAcrossAssemblies("RimCoop.Core.RimCoopSession");
        _chatPresenceType = FindTypeAcrossAssemblies("RimCoop.Sync.CoopPresenceManager");
        _chatOverlayType = FindTypeAcrossAssemblies("RimCoop.UI.RimCoopChatOverlay");

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        if (_chatSessionType != null)
        {
            _sessionRoleProp = _chatSessionType.GetProperty("Role", flags);
            _sessionIsHostProp = _chatSessionType.GetProperty("IsHost", flags);
            _sessionIsClientProp = _chatSessionType.GetProperty("IsMirrorClient", flags);
            _sessionLocalPeerIdProp = _chatSessionType.GetProperty("LocalPeerId", flags);
            _sessionLocalPlayerNameProp = _chatSessionType.GetProperty("LocalPlayerName", flags);
        }
        if (_chatPresenceType != null)
        {
            _presenceLatestSeqProp = _chatPresenceType.GetProperty("LatestChatSequence", flags);
            _presenceGetSnapshotMethod = _chatPresenceType.GetMethod("GetChatSnapshot", flags, null, [typeof(long), typeof(int)], null);
            _presenceTrySendChatMethod = _chatPresenceType.GetMethod("TrySendChat", flags, null, [typeof(string), typeof(string).MakeByRefType()], null);
        }
        if (_chatOverlayType != null)
        {
            _overlayOpenChatMethod = _chatOverlayType.GetMethod("OpenChatWindow", flags, null, Type.EmptyTypes, null);
            _overlayIsOpenProp = _chatOverlayType.GetProperty("IsChatWindowOpen", flags);
        }
        return _chatSessionType != null && _chatPresenceType != null;
    }
#endif

#if RIMCOOP_CHECKS
    [Tool("rimcoop/get_chat",
#else
    [Tool("rimui/get_chat",
#endif
        Description = "Read RimCoop multiplayer chat messages. Supports incremental polling via sinceSequence and returns sender info, sequence numbers, and timestamps.",
        ResultDescription = "{ ok, role, inSession, localPeerId, localPlayerName, latestSequence, count, messages: [{ sequence, senderPeerId, senderName, text, receivedMs, utcUnixMs, isSelf }] }")]
    public Task<object> GetChat(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Only return messages with sequence > sinceSequence (default 0 returns latest messages).", Required = false)] long sinceSequence = 0,
        [ToolParameter(Description = "Maximum number of messages to return (1..128, default 32).", Required = false)] int limit = 32,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            int clampedLimit = Math.Clamp(limit, 1, 128);
#if RIMCOOP_CHECKS
            bool isHost = RimCoopSession.IsHost;
            bool isClient = RimCoopSession.IsMirrorClient;
            int localPeerId = isHost ? 0 : RimCoopSession.LocalPeerId;
            string role = RimCoopSession.Role.ToString();
            string localPlayerName = RimCoopSession.LocalPlayerName;
            long latestSequence = CoopPresenceManager.LatestChatSequence;
            var entries = CoopPresenceManager.GetChatSnapshot(sinceSequence, clampedLimit);
            var messages = new object[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                messages[i] = new
                {
                    sequence = e.Sequence,
                    senderPeerId = e.SenderPeerId,
                    senderName = e.SenderName,
                    text = e.Text,
                    receivedMs = e.ReceivedMs,
                    utcUnixMs = e.UtcUnixMs,
                    isSelf = (isHost || isClient) && e.SenderPeerId == localPeerId
                };
            }
            return new
            {
                ok = true,
                role,
                inSession = isHost || isClient,
                localPeerId,
                localPlayerName,
                latestSequence,
                count = messages.Length,
                messages
            };
#else
            if (!EnsureChatBindings() || _presenceGetSnapshotMethod == null)
                return new { ok = false, error = "RimCoop assembly not loaded." };

            bool isHost = _sessionIsHostProp?.GetValue(null) is true;
            bool isClient = _sessionIsClientProp?.GetValue(null) is true;
            int localPeerId = isHost ? 0 : (_sessionLocalPeerIdProp?.GetValue(null) is int pid ? pid : 0);
            string role = _sessionRoleProp?.GetValue(null)?.ToString() ?? "Off";
            string localPlayerName = _sessionLocalPlayerNameProp?.GetValue(null)?.ToString() ?? string.Empty;
            long latestSequence = _presenceLatestSeqProp?.GetValue(null) is long seq ? seq : 0L;

            var list = new List<object>();
            if (_presenceGetSnapshotMethod.Invoke(null, [sinceSequence, clampedLimit]) is IEnumerable entries)
            {
                foreach (var item in entries)
                {
                    if (item == null) continue;
                    var t = item.GetType();
                    int senderPeerId = t.GetProperty("SenderPeerId")?.GetValue(item) is int sp ? sp : -1;
                    string senderName = t.GetProperty("SenderName")?.GetValue(item)?.ToString() ?? string.Empty;
                    string text = t.GetProperty("Text")?.GetValue(item)?.ToString() ?? string.Empty;
                    long receivedMs = t.GetProperty("ReceivedMs")?.GetValue(item) is long rm ? rm : 0L;
                    long sequence = t.GetProperty("Sequence")?.GetValue(item) is long sq ? sq : 0L;
                    long utcUnixMs = t.GetProperty("UtcUnixMs")?.GetValue(item) is long um ? um : 0L;
                    list.Add(new
                    {
                        sequence,
                        senderPeerId,
                        senderName,
                        text,
                        receivedMs,
                        utcUnixMs,
                        isSelf = (isHost || isClient) && senderPeerId == localPeerId
                    });
                }
            }

            return new
            {
                ok = true,
                role,
                inSession = isHost || isClient,
                localPeerId,
                localPlayerName,
                latestSequence,
                count = list.Count,
                messages = list.ToArray()
            };
#endif
        }, cancellationToken);

#if RIMCOOP_CHECKS
    [Tool("rimcoop/send_chat",
#else
    [Tool("rimui/send_chat",
#endif
        Description = "Send a RimCoop multiplayer chat message to all peers in the active room. Supports optional 'b64u8:' UTF-8 base64 prefix for non-ASCII/CJK text.",
        ResultDescription = "{ ok, role, localPeerId, localPlayerName, text, latestSequence, chatWindowOpen, error }")]
    public Task<object> SendChat(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Chat message text to send (supports 'b64u8:' base64-UTF8 prefix).", Required = true)] string text,
        [ToolParameter(Description = "Also open the local in-game chat window (default false).", Required = false)] bool openChat = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            string decoded = DecodeChatWireText(text) ?? string.Empty;
#if RIMCOOP_CHECKS
            if (!CoopPresenceManager.TrySendChat(decoded, out string error))
                return new { ok = false, error };

            if (openChat)
                RimCoopChatOverlay.OpenChatWindow();

            bool isHost = RimCoopSession.IsHost;
            return new
            {
                ok = true,
                role = RimCoopSession.Role.ToString(),
                localPeerId = isHost ? 0 : RimCoopSession.LocalPeerId,
                localPlayerName = RimCoopSession.LocalPlayerName,
                text = CoopPresenceManager.SanitizeChatText(decoded),
                latestSequence = CoopPresenceManager.LatestChatSequence,
                chatWindowOpen = RimCoopChatOverlay.IsChatWindowOpen
            };
#else
            if (!EnsureChatBindings() || _presenceTrySendChatMethod == null)
                return new { ok = false, error = "RimCoop assembly not loaded." };

            object?[] args = [decoded, string.Empty];
            bool ok = _presenceTrySendChatMethod.Invoke(null, args) is true;
            string error = args[1]?.ToString() ?? string.Empty;
            if (!ok)
                return new { ok = false, error = string.IsNullOrEmpty(error) ? "Failed to send chat." : error };

            if (openChat)
                _overlayOpenChatMethod?.Invoke(null, null);

            bool isHost = _sessionIsHostProp?.GetValue(null) is true;
            return new
            {
                ok = true,
                role = _sessionRoleProp?.GetValue(null)?.ToString() ?? "Off",
                localPeerId = isHost ? 0 : (_sessionLocalPeerIdProp?.GetValue(null) is int pid ? pid : 0),
                localPlayerName = _sessionLocalPlayerNameProp?.GetValue(null)?.ToString() ?? string.Empty,
                text = decoded.Trim(),
                latestSequence = _presenceLatestSeqProp?.GetValue(null) is long seq ? seq : 0L,
                chatWindowOpen = _overlayIsOpenProp?.GetValue(null) is true
            };
#endif
        }, cancellationToken);
}
