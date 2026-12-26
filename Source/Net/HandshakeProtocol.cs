using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RimCoop.Net;

public enum RejectReason : byte
{
    None = 0,
    ProtocolVersionMismatch = 1,
    GameVersionMismatch = 2,
    ModListMismatch = 3,
    MalformedHandshake = 4,
    HandshakeTimeout = 5,
    UnauthenticatedPacket = 6,
    ServerBusy = 7,
    HostStopping = 8,
    DefDatabaseMismatch = 9,
    InvalidPassword = 10
}

public readonly record struct ModEntry(string PackageId, string Name, string ContentHash)
{
    public string NormalizedPackageId => (PackageId ?? string.Empty).Trim().ToLowerInvariant();
}

public sealed class ModCompatibilityReport
{
    public static ModCompatibilityReport ExactMatch { get; } = new(
        Array.Empty<ModEntry>(),
        Array.Empty<ModEntry>(),
        Array.Empty<string>(),
        orderDiffers: false,
        defsHashDiffers: false);

    public IReadOnlyList<ModEntry> MissingOnClient { get; }
    public IReadOnlyList<ModEntry> ExtraOnClient { get; }
    public IReadOnlyList<string> ContentMismatches { get; }
    public bool OrderDiffers { get; }
    public bool DefsHashDiffers { get; }
    public bool IsExactMatch =>
        MissingOnClient.Count == 0 &&
        ExtraOnClient.Count == 0 &&
        ContentMismatches.Count == 0 &&
        !OrderDiffers &&
        !DefsHashDiffers;

    public string Summary
    {
        get
        {
            if (IsExactMatch) return "exact";
            var parts = new List<string>(4);
            if (MissingOnClient.Count > 0) parts.Add($"missing={MissingOnClient.Count}");
            if (ExtraOnClient.Count > 0) parts.Add($"extra={ExtraOnClient.Count}");
            if (ContentMismatches.Count > 0) parts.Add($"contentDiff={ContentMismatches.Count}");
            if (OrderDiffers) parts.Add("orderDiff");
            if (DefsHashDiffers) parts.Add("defsDiff");
            return string.Join(", ", parts);
        }
    }

    public ModCompatibilityReport(
        IReadOnlyList<ModEntry> missingOnClient,
        IReadOnlyList<ModEntry> extraOnClient,
        IReadOnlyList<string> contentMismatches,
        bool orderDiffers,
        bool defsHashDiffers)
    {
        MissingOnClient = missingOnClient ?? Array.Empty<ModEntry>();
        ExtraOnClient = extraOnClient ?? Array.Empty<ModEntry>();
        ContentMismatches = contentMismatches ?? Array.Empty<string>();
        OrderDiffers = orderDiffers;
        DefsHashDiffers = defsHashDiffers;
    }
}

public sealed class ModManifest
{
    public const int MaxMods = 2048;
    public const int MaxStringBytes = 256;

    public string GameVersion { get; }
    public IReadOnlyList<ModEntry> ActiveMods { get; }
    public string DefsHash { get; }
    private readonly byte[] _fingerprint;
    public ReadOnlySpan<byte> Fingerprint => _fingerprint;
    public string FingerprintHex { get; }

    public ModManifest(string gameVersion, IReadOnlyList<ModEntry> activeMods, string defsHash = "")
    {
        GameVersion = (gameVersion ?? string.Empty).Trim();
        if (GameVersion.Length == 0 || activeMods == null || activeMods.Count is < 1 or > MaxMods)
            throw new InvalidDataException("Missing or invalid active mod manifest.");
        string normalizedDefsHash = (defsHash ?? string.Empty).Trim();
        if (normalizedDefsHash.Length != 0 &&
            (normalizedDefsHash.Length != 64 || !normalizedDefsHash.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("Invalid DefDatabase fingerprint.");
        DefsHash = normalizedDefsHash.ToUpperInvariant();

        var list = new List<ModEntry>(activeMods.Count);
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in activeMods)
        {
            string pkg = (entry.PackageId ?? string.Empty).Trim();
            string name = (entry.Name ?? string.Empty).Trim();
            if (pkg.Length == 0 || !packages.Add(pkg) || entry.ContentHash is not { Length: 64 } ||
                !entry.ContentHash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Invalid package identity or missing content fingerprint.");
            list.Add(new ModEntry(pkg, name, entry.ContentHash.ToUpperInvariant()));
        }
        ActiveMods = list.AsReadOnly();
        _fingerprint = ComputeFingerprint(GameVersion, ActiveMods, DefsHash);
        FingerprintHex = Convert.ToHexString(Fingerprint);
    }

    public ModManifest WithDefsHash(string defsHash) => new(GameVersion, ActiveMods, defsHash);

    public static byte[] ComputeFingerprint(string gameVersion, IReadOnlyList<ModEntry> activeMods, string defsHash = "")
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendLengthPrefixedUtf8(hasher, gameVersion ?? string.Empty);
        Span<byte> countBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(countBuf, activeMods.Count);
        hasher.AppendData(countBuf);
        foreach (var mod in activeMods)
        {
            AppendLengthPrefixedUtf8(hasher, mod.NormalizedPackageId);
            hasher.AppendData(Convert.FromHexString(mod.ContentHash));
        }
        if (!string.IsNullOrEmpty(defsHash))
        {
            AppendLengthPrefixedUtf8(hasher, defsHash.Trim().ToUpperInvariant());
        }
        return hasher.GetHashAndReset();
    }

    private static void AppendLengthPrefixedUtf8(IncrementalHash hasher, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf8.Length);
        hasher.AppendData(lenBuf);
        hasher.AppendData(utf8);
    }

    public static bool TryParseMajorMinor(string? gameVersion, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(gameVersion)) return false;
        string trimmed = gameVersion.Trim();
        int spaceIdx = trimmed.IndexOfAny([' ', '\t']);
        if (spaceIdx > 0)
            trimmed = trimmed[..spaceIdx];

        string[] parts = trimmed.Split('.');
        if (parts.Length < 2) return false;
        return int.TryParse(parts[0], out major) && int.TryParse(parts[1], out minor);
    }

    public static bool Compare(ModManifest host, ModManifest client, out RejectReason reason, out string detail)
    {
        return EvaluateCompatibility(host, client, out reason, out detail, out _);
    }

    public static bool EvaluateCompatibility(
        ModManifest host,
        ModManifest client,
        out RejectReason reason,
        out string detail,
        out ModCompatibilityReport report)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(client);

        bool versionMatched = TryParseMajorMinor(host.GameVersion, out int hostMajor, out int hostMinor) &&
                              TryParseMajorMinor(client.GameVersion, out int clientMajor, out int clientMinor)
            ? hostMajor == clientMajor && hostMinor == clientMinor
            : string.Equals(host.GameVersion, client.GameVersion, StringComparison.Ordinal);

        if (!versionMatched)
        {
            reason = RejectReason.GameVersionMismatch;
            detail = $"Game version mismatch (host='{host.GameVersion}', client='{client.GameVersion}').";
            report = ModCompatibilityReport.ExactMatch;
            return false;
        }

        if (host.Fingerprint.SequenceEqual(client.Fingerprint) &&
            host.ActiveMods.Count == client.ActiveMods.Count &&
            string.Equals(host.DefsHash, client.DefsHash, StringComparison.OrdinalIgnoreCase))
        {
            bool exactOrder = true;
            for (int i = 0; i < host.ActiveMods.Count; i++)
            {
                if (!string.Equals(host.ActiveMods[i].NormalizedPackageId, client.ActiveMods[i].NormalizedPackageId, StringComparison.Ordinal))
                {
                    exactOrder = false;
                    break;
                }
            }
            if (exactOrder)
            {
                reason = RejectReason.None;
                detail = string.Empty;
                report = ModCompatibilityReport.ExactMatch;
                return true;
            }
        }

        var hostByPkg = new Dictionary<string, ModEntry>(host.ActiveMods.Count, StringComparer.Ordinal);
        for (int i = 0; i < host.ActiveMods.Count; i++)
        {
            hostByPkg[host.ActiveMods[i].NormalizedPackageId] = host.ActiveMods[i];
        }

        var clientByPkg = new Dictionary<string, ModEntry>(client.ActiveMods.Count, StringComparer.Ordinal);
        for (int i = 0; i < client.ActiveMods.Count; i++)
        {
            clientByPkg[client.ActiveMods[i].NormalizedPackageId] = client.ActiveMods[i];
        }

        var missing = new List<ModEntry>();
        var contentMismatches = new List<string>();
        for (int i = 0; i < host.ActiveMods.Count; i++)
        {
            var hm = host.ActiveMods[i];
            if (!clientByPkg.TryGetValue(hm.NormalizedPackageId, out var cm))
            {
                missing.Add(hm);
            }
            else if (!string.Equals(hm.ContentHash, cm.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                contentMismatches.Add(hm.PackageId);
            }
        }

        var extra = new List<ModEntry>();
        for (int i = 0; i < client.ActiveMods.Count; i++)
        {
            var cm = client.ActiveMods[i];
            if (!hostByPkg.ContainsKey(cm.NormalizedPackageId))
            {
                extra.Add(cm);
            }
        }

        bool orderDiffers = host.ActiveMods.Count != client.ActiveMods.Count;
        if (!orderDiffers)
        {
            for (int i = 0; i < host.ActiveMods.Count; i++)
            {
                if (!string.Equals(host.ActiveMods[i].NormalizedPackageId, client.ActiveMods[i].NormalizedPackageId, StringComparison.Ordinal))
                {
                    orderDiffers = true;
                    break;
                }
            }
        }

        bool defsHashDiffers = !string.Equals(host.DefsHash, client.DefsHash, StringComparison.OrdinalIgnoreCase);

        report = new ModCompatibilityReport(
            missing.AsReadOnly(),
            extra.AsReadOnly(),
            contentMismatches.AsReadOnly(),
            orderDiffers,
            defsHashDiffers);

        reason = RejectReason.None;
        detail = report.IsExactMatch ? string.Empty : $"Compatible mode ({report.Summary})";
        return true;
    }
}

public sealed record HelloPayload(
    ushort ProtocolVersion,
    Guid ClientNonce,
    string PlayerName,
    ModManifest Manifest,
    Guid ResumeKey = default,
    string RoomPasswordHash = "");

public sealed record WelcomePayload(
    ushort ProtocolVersion,
    Guid ServerId,
    long HostEpoch,
    int AssignedPeerId,
    string HostGameVersion,
    long ServerTimeMs,
    Guid HelloNonce,
    string ManifestHash);

public sealed record RejectPayload(
    RejectReason Reason,
    string Detail);

public readonly record struct PingPongPayload(
    uint Sequence,
    long TimestampMs);

public static class HandshakeCodec
{
    // v14 adds the sequenced Host authority result used by local-only prediction.
    public const ushort CurrentProtocolVersion = 14;
    public const int MaxDetailBytes = 1024;
    public const int MaxPlayerNameBytes = 128;
    public const int MaxRoomPasswordChars = 64;
    private const byte PasswordExtensionTag = (byte)'P';

    public static string ComputePasswordHashHex(string? password)
    {
        string clean = (password ?? string.Empty).Trim();
        if (clean.Length == 0)
            return string.Empty;
        if (clean.Length > MaxRoomPasswordChars)
            clean = clean[..MaxRoomPasswordChars];
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes("RimCoop.RoomPw.v1:" + clean));
        return Convert.ToHexString(digest);
    }

    public static byte[] EncodeHello(HelloPayload hello)
    {
        if (hello.ClientNonce == Guid.Empty)
            throw new ArgumentException("ClientNonce must be non-empty.", nameof(hello));
        if (hello.Manifest.ActiveMods.Count > ModManifest.MaxMods)
            throw new InvalidDataException($"Active mod count exceeds limit ({ModManifest.MaxMods}).");
        string pwHash = (hello.RoomPasswordHash ?? string.Empty).Trim();
        if (pwHash.Length != 0 && (pwHash.Length != 64 || !pwHash.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("Invalid RoomPasswordHash hex digest.");

        using var ms = new MemoryStream(289 + hello.Manifest.ActiveMods.Count * 32);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        w.Write(hello.ProtocolVersion);
        w.Write(hello.ClientNonce.ToByteArray());
        w.Write(hello.ResumeKey.ToByteArray());
        WriteString(w, hello.PlayerName ?? string.Empty, MaxPlayerNameBytes);
        WriteString(w, hello.Manifest.GameVersion, ModManifest.MaxStringBytes);
        w.Write(hello.Manifest.Fingerprint); // 32 bytes
        w.Write((ushort)hello.Manifest.ActiveMods.Count);
        foreach (var mod in hello.Manifest.ActiveMods)
        {
            WriteString(w, mod.PackageId, ModManifest.MaxStringBytes);
            WriteString(w, mod.Name, ModManifest.MaxStringBytes);
            w.Write(Convert.FromHexString(mod.ContentHash));
        }
        WriteString(w, hello.Manifest.DefsHash, 64);
        if (pwHash.Length == 64)
        {
            w.Write(PasswordExtensionTag);
            w.Write(Convert.FromHexString(pwHash));
        }
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeHello(ReadOnlySpan<byte> data, out HelloPayload? hello)
    {
        hello = null;
        if (data.Length < 2 + 16 + 16 + 2 + 2 + 32 + 2) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            ushort proto = r.ReadUInt16();
            byte[] nonceBytes = r.ReadBytes(16);
            if (nonceBytes.Length != 16) return false;
            var nonce = new Guid(nonceBytes);
            if (nonce == Guid.Empty) return false;
            var resumeKey = new Guid(r.ReadBytes(16));

            if (!TryReadString(r, MaxPlayerNameBytes, out string playerName)) return false;
            if (!TryReadString(r, ModManifest.MaxStringBytes, out string gameVersion)) return false;

            byte[] wireFingerprint = r.ReadBytes(32);
            if (wireFingerprint.Length != 32) return false;

            ushort modCount = r.ReadUInt16();
            if (modCount > ModManifest.MaxMods) return false;

            var mods = new List<ModEntry>(modCount);
            for (int i = 0; i < modCount; i++)
            {
                if (!TryReadString(r, ModManifest.MaxStringBytes, out string pkg)) return false;
                if (!TryReadString(r, ModManifest.MaxStringBytes, out string name)) return false;
                if (string.IsNullOrWhiteSpace(pkg)) return false;
                byte[] digest = r.ReadBytes(32);
                if (digest.Length != 32) return false;
                mods.Add(new ModEntry(pkg, name, Convert.ToHexString(digest)));
            }

            if (!TryReadString(r, 64, out string defsHash)) return false;
            string roomPasswordHash = string.Empty;
            long remaining = ms.Length - ms.Position;
            if (remaining == 33)
            {
                if (r.ReadByte() != PasswordExtensionTag) return false;
                byte[] pwBytes = r.ReadBytes(32);
                if (pwBytes.Length != 32) return false;
                roomPasswordHash = Convert.ToHexString(pwBytes);
            }
            else if (remaining != 0)
            {
                return false;
            }

            var manifest = new ModManifest(gameVersion, mods, defsHash);
            if (!manifest.Fingerprint.SequenceEqual(wireFingerprint)) return false;

            hello = new HelloPayload(proto, nonce, playerName, manifest, resumeKey, roomPasswordHash);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeWelcome(WelcomePayload welcome)
    {
        if (welcome.ServerId == Guid.Empty || welcome.HostEpoch <= 0 || welcome.AssignedPeerId <= 0)
            throw new ArgumentException("Invalid WelcomePayload fields.", nameof(welcome));

        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(welcome.ProtocolVersion);
        w.Write(welcome.ServerId.ToByteArray());
        w.Write(welcome.HostEpoch);
        w.Write(welcome.AssignedPeerId);
        WriteString(w, welcome.HostGameVersion ?? string.Empty, ModManifest.MaxStringBytes);
        w.Write(welcome.ServerTimeMs);
        if (welcome.HelloNonce == Guid.Empty || welcome.ManifestHash.Length != 64)
            throw new InvalidDataException("Missing handshake binding.");
        w.Write(welcome.HelloNonce.ToByteArray());
        w.Write(Convert.FromHexString(welcome.ManifestHash));
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeWelcome(ReadOnlySpan<byte> data, out WelcomePayload? welcome)
    {
        welcome = null;
        if (data.Length < 2 + 16 + 8 + 4 + 2 + 8) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            ushort proto = r.ReadUInt16();
            byte[] serverBytes = r.ReadBytes(16);
            if (serverBytes.Length != 16) return false;
            var serverId = new Guid(serverBytes);
            long hostEpoch = r.ReadInt64();
            int assignedPeerId = r.ReadInt32();
            if (!TryReadString(r, ModManifest.MaxStringBytes, out string hostGameVersion)) return false;
            long serverTimeMs = r.ReadInt64();
            var nonce = new Guid(r.ReadBytes(16));
            var fingerprint = r.ReadBytes(32);
            if (nonce == Guid.Empty || fingerprint.Length != 32) return false;
            if (ms.Position != ms.Length) return false;
            if (serverId == Guid.Empty || hostEpoch <= 0 || assignedPeerId <= 0) return false;

            welcome = new WelcomePayload(proto, serverId, hostEpoch, assignedPeerId, hostGameVersion, serverTimeMs,
                nonce, Convert.ToHexString(fingerprint));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeReject(RejectPayload reject)
    {
        string detail = TruncateUtf8(reject.Detail ?? string.Empty, MaxDetailBytes);
        using var ms = new MemoryStream(16 + detail.Length);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)reject.Reason);
        WriteString(w, detail, MaxDetailBytes);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeReject(ReadOnlySpan<byte> data, out RejectPayload? reject)
    {
        reject = null;
        if (data.Length < 3) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            byte reasonByte = r.ReadByte();
            if (!Enum.IsDefined(typeof(RejectReason), reasonByte) || reasonByte == (byte)RejectReason.None)
                return false;
            if (!TryReadString(r, MaxDetailBytes, out string detail)) return false;
            if (ms.Position != ms.Length) return false;

            reject = new RejectPayload((RejectReason)reasonByte, detail);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodePingPong(PingPongPayload payload)
    {
        byte[] buf = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), payload.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(4, 8), payload.TimestampMs);
        return buf;
    }

    public static bool TryDecodePingPong(ReadOnlySpan<byte> data, out PingPongPayload payload)
    {
        payload = default;
        if (data.Length != 12) return false;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data[..4]);
        long ts = BinaryPrimitives.ReadInt64LittleEndian(data[4..12]);
        payload = new PingPongPayload(seq, ts);
        return true;
    }

    private static void WriteString(BinaryWriter w, string value, int maxBytes)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > maxBytes)
            throw new InvalidDataException($"String length {bytes.Length} exceeds limit {maxBytes}.");
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static bool TryReadString(BinaryReader r, int maxBytes, out string value)
    {
        value = string.Empty;
        if (r.BaseStream.Length - r.BaseStream.Position < 2) return false;
        ushort len = r.ReadUInt16();
        if (len > maxBytes || r.BaseStream.Length - r.BaseStream.Position < len) return false;
        byte[] bytes = r.ReadBytes(len);
        if (bytes.Length != len) return false;
        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

    internal static string TruncateUtf8(string value, int maxBytes)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(value)) return string.Empty;
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        if (utf8.Length <= maxBytes) return value;
        int len = maxBytes;
        if ((utf8[len] & 0xC0) == 0x80)
        {
            while (len > 0 && (utf8[len - 1] & 0xC0) == 0x80) len--;
            if (len > 0) len--;
        }
        return Encoding.UTF8.GetString(utf8, 0, len);
    }
}
