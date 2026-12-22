using System.Text;

namespace RimCoop.Net;

public enum CoopEventKind : byte
{
    Chat = 1,
    Ping = 2,
    Presence = 3,
    Cursor = 4,
    Roster = 5
}

public readonly record struct RosterPlayerEntry(
    int PeerId,
    string Name,
    long RttMs,
    bool IsHost,
    bool IsSpectator,
    bool IsReady);

public readonly record struct CoopEventPayload(
    long HostEpoch,
    CoopEventKind Kind,
    int SenderPeerId,
    int MapId,
    float PosX,
    float PosZ,
    int TargetId,
    string SenderName,
    string Text);

/// <summary>
/// Item 17: Bounded binary wire codec for PacketType.CoopEvent (42):
/// in-game chat, map pings, and lightweight teammate camera/selection presence.
/// </summary>
public static class CoopProtocol
{
    public const byte WireVersion = 1;
    public const int MaxNameBytes = 64;
    public const int MaxTextBytes = 512;

    public static byte[] Encode(in CoopEventPayload p)
    {
        if (p.HostEpoch <= 0 || !Enum.IsDefined(typeof(CoopEventKind), p.Kind))
            throw new ArgumentOutOfRangeException(nameof(p));
        if (float.IsNaN(p.PosX) || float.IsInfinity(p.PosX) || float.IsNaN(p.PosZ) || float.IsInfinity(p.PosZ))
            throw new ArgumentOutOfRangeException(nameof(p));

        byte[] nameBytes = TruncateUtf8Bytes(p.SenderName, MaxNameBytes);
        byte[] textBytes = TruncateUtf8Bytes(p.Text, MaxTextBytes);

        using var ms = new MemoryStream(34 + nameBytes.Length + textBytes.Length);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write(p.HostEpoch);
        w.Write((byte)p.Kind);
        w.Write(p.SenderPeerId);
        w.Write(p.MapId);
        w.Write(p.PosX);
        w.Write(p.PosZ);
        w.Write(p.TargetId);
        w.Write((ushort)nameBytes.Length);
        if (nameBytes.Length > 0) w.Write(nameBytes);
        w.Write((ushort)textBytes.Length);
        if (textBytes.Length > 0) w.Write(textBytes);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> s, out CoopEventPayload payload)
    {
        payload = default;
        if (s.Length < 34 || s[0] != WireVersion) return false;
        try
        {
            using var ms = new MemoryStream(s.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            byte ver = r.ReadByte();
            if (ver != WireVersion) return false;
            long epoch = r.ReadInt64();
            byte kindByte = r.ReadByte();
            int senderPeerId = r.ReadInt32();
            int mapId = r.ReadInt32();
            float posX = r.ReadSingle();
            float posZ = r.ReadSingle();
            int targetId = r.ReadInt32();
            if (epoch <= 0 || !Enum.IsDefined(typeof(CoopEventKind), kindByte)) return false;
            if (float.IsNaN(posX) || float.IsInfinity(posX) || float.IsNaN(posZ) || float.IsInfinity(posZ)) return false;

            ushort nameLen = r.ReadUInt16();
            if (nameLen > MaxNameBytes || ms.Length - ms.Position < nameLen + 2) return false;
            string name = nameLen == 0 ? string.Empty : Encoding.UTF8.GetString(r.ReadBytes(nameLen));

            ushort textLen = r.ReadUInt16();
            if (textLen > MaxTextBytes || ms.Length - ms.Position != textLen) return false;
            string text = textLen == 0 ? string.Empty : Encoding.UTF8.GetString(r.ReadBytes(textLen));

            payload = new CoopEventPayload(
                epoch,
                (CoopEventKind)kindByte,
                senderPeerId,
                mapId,
                posX,
                posZ,
                targetId,
                name,
                text);
            return true;
        }
        catch { return false; }
    }

    private static byte[] TruncateUtf8Bytes(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value) || maxBytes <= 0)
            return Array.Empty<byte>();
        byte[] raw = Encoding.UTF8.GetBytes(value);
        if (raw.Length <= maxBytes)
            return raw;
        int len = maxBytes;
        while (len > 0 && (raw[len] & 0xC0) == 0x80)
            len--;
        return raw.AsSpan(0, len).ToArray();
    }

    private const int RosterFlagHost = 1;
    private const int RosterFlagSpectator = 2;
    private const int RosterFlagReady = 4;

    public static string PackRoster(IReadOnlyList<RosterPlayerEntry>? entries)
    {
        if (entries == null || entries.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(Math.Min(MaxTextBytes, entries.Count * 28));
        int currentUtf8Bytes = 0;

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            int flags = (e.IsHost ? RosterFlagHost : 0) |
                        (e.IsSpectator ? RosterFlagSpectator : 0) |
                        (e.IsReady ? RosterFlagReady : 0);
            long clampedRtt = Math.Clamp(e.RttMs, 0L, 60_000L);
            string safeName = EscapeRosterName(e.Name);
            string line = $"{e.PeerId}|{clampedRtt}|{flags}|{safeName}";
            int lineBytes = Encoding.UTF8.GetByteCount(line) + (sb.Length > 0 ? 1 : 0);
            if (currentUtf8Bytes + lineBytes > MaxTextBytes)
                break;

            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
            currentUtf8Bytes += lineBytes;
        }

        return sb.ToString();
    }

    public static bool TryUnpackRoster(string? text, out List<RosterPlayerEntry> entries)
    {
        entries = new List<RosterPlayerEntry>();
        if (string.IsNullOrEmpty(text))
            return true;

        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrEmpty(line)) continue;

            int p1 = line.IndexOf('|');
            if (p1 <= 0) return false;
            int p2 = line.IndexOf('|', p1 + 1);
            if (p2 <= p1 + 1) return false;
            int p3 = line.IndexOf('|', p2 + 1);
            if (p3 <= p2 + 1) return false;

            if (!int.TryParse(line.AsSpan(0, p1), out int peerId) ||
                !long.TryParse(line.AsSpan(p1 + 1, p2 - p1 - 1), out long rttMs) ||
                !int.TryParse(line.AsSpan(p2 + 1, p3 - p2 - 1), out int flags))
            {
                return false;
            }

            string name = UnescapeRosterName(line.Substring(p3 + 1));
            entries.Add(new RosterPlayerEntry(
                peerId,
                string.IsNullOrWhiteSpace(name) ? (peerId == 0 ? "Host" : $"Peer {peerId}") : name,
                Math.Clamp(rttMs, 0L, 60_000L),
                (flags & RosterFlagHost) != 0,
                (flags & RosterFlagSpectator) != 0,
                (flags & RosterFlagReady) != 0));
        }

        return true;
    }

    private static string EscapeRosterName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        string trimmed = name.Trim();
        var sb = new StringBuilder(trimmed.Length);
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '|': sb.Append("\\p"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string UnescapeRosterName(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < raw.Length)
            {
                char next = raw[++i];
                switch (next)
                {
                    case '\\': sb.Append('\\'); break;
                    case 'p': sb.Append('|'); break;
                    case 'n': sb.Append(' '); break;
                    default: sb.Append(next); break;
                }
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString().Trim();
    }
}
