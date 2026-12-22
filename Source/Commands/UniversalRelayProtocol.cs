using System.Buffers.Binary;
using System.Reflection;
using System.Text;

namespace RimCoop.Commands;

/// <summary>
/// Controls how a registered method in <see cref="UniversalActionRelay"/> is routed.
/// </summary>
public enum RelayMode : byte
{
    /// <summary>Client intercepts and forwards to Host; Host executes authoritatively (side effects replicate via normal mirror deltas).</summary>
    HostOnly = 0,

    /// <summary>Client intercepts and forwards to Host; Host executes and broadcasts the exact call back to all clients.</summary>
    HostAndBroadcast = 1
}

/// <summary>
/// Declarative attribute for third-party mods or RimCoop modules to opt a method into <see cref="UniversalActionRelay"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class RimCoopSyncAttribute : Attribute
{
    public RelayMode Mode { get; }
    public RimCoopSyncAttribute(RelayMode mode = RelayMode.HostAndBroadcast) => Mode = mode;
}

public enum RelayArgKind : byte
{
    Null = 0,
    Bool = 1,
    Int32 = 2,
    Int64 = 3,
    Float = 4,
    Double = 5,
    String = 6,
    Enum = 7,
    Def = 8,
    Thing = 9,
    ThingComp = 10,
    Zone = 11,
    Area = 12,
    WorldObject = 13,
    Faction = 14,
    IntVec3 = 15,
    Rot4 = 16,
    Color = 17,
    ColorInt = 18,
    FloatRange = 19,
    PlanetTile = 20,
    ExposableXml = 21,
    List = 22,
    PawnTracker = 23,
    Ability = 24,
    LocalTargetInfo = 25,
    GlobalTargetInfo = 26,
    Hediff = 27,
    GameComponent = 28,
    WorldComponent = 29,
    MapComponent = 30,
    Bill = 31,
    IntRange = 32,
    Policy = 33,
    WorldObjectTracker = 34,
    HeldThing = 35,
    Gene = 36,
    HediffComp = 37,
    AbilityComp = 38,
    WorldObjectComp = 39,
    ThingSubObject = 40
}

internal enum HeldTargetKind { Thing, Local, Global, Component }

/// <summary>
/// Wire-safe tagged representation of a target or argument for <see cref="UniversalActionRelay"/>.
/// Pure C# (no Unity runtime dependency) so codecs are 100% offline-testable.
/// </summary>
public readonly record struct RelayArgValue(
    RelayArgKind Kind,
    int IntA = 0,
    int IntB = 0,
    int IntC = 0,
    int IntD = 0,
    long LongVal = 0,
    double DoubleVal = 0,
    string StrA = "",
    string StrB = "",
    RelayArgValue[]? Items = null)
{
    public static readonly RelayArgValue NullValue = new(RelayArgKind.Null);

    public static RelayArgValue FromBool(bool v) => new(RelayArgKind.Bool, IntA: v ? 1 : 0);
    public static RelayArgValue FromInt32(int v) => new(RelayArgKind.Int32, IntA: v);
    public static RelayArgValue FromInt64(long v) => new(RelayArgKind.Int64, LongVal: v);
    public static RelayArgValue FromFloat(float v) => new(RelayArgKind.Float, DoubleVal: v);
    public static RelayArgValue FromDouble(double v) => new(RelayArgKind.Double, DoubleVal: v);
    public static RelayArgValue FromString(string? v) => v == null ? NullValue : new(RelayArgKind.String, StrA: v);
    public static RelayArgValue FromEnum(string enumTypeName, long rawVal) => new(RelayArgKind.Enum, LongVal: rawVal, StrA: enumTypeName);
    public static RelayArgValue FromDef(string defTypeName, string defName) => new(RelayArgKind.Def, StrA: defTypeName, StrB: defName);
    public static RelayArgValue FromThing(int mapId, int thingId) => new(RelayArgKind.Thing, IntA: mapId, IntB: thingId);
    public static RelayArgValue FromThingComp(int mapId, int thingId, string compTypeName) => new(RelayArgKind.ThingComp, IntA: mapId, IntB: thingId, StrA: compTypeName);
    public static RelayArgValue FromZone(int mapId, int zoneId) => new(RelayArgKind.Zone, IntA: mapId, IntB: zoneId);
    public static RelayArgValue FromArea(int mapId, int areaId) => new(RelayArgKind.Area, IntA: mapId, IntB: areaId);
    public static RelayArgValue FromWorldObject(int worldObjId) => new(RelayArgKind.WorldObject, IntA: worldObjId);
    public static RelayArgValue FromFaction(int loadId) => new(RelayArgKind.Faction, IntA: loadId);
    public static RelayArgValue FromIntVec3(int x, int y, int z) => new(RelayArgKind.IntVec3, IntA: x, IntB: y, IntC: z);
    public static RelayArgValue FromRot4(byte rot) => new(RelayArgKind.Rot4, IntA: rot);
    public static RelayArgValue FromColor(float r, float g, float b, float a) =>
        new(RelayArgKind.Color,
            IntA: BitConverter.SingleToInt32Bits(r),
            IntB: BitConverter.SingleToInt32Bits(g),
            IntC: BitConverter.SingleToInt32Bits(b),
            IntD: BitConverter.SingleToInt32Bits(a));
    public static RelayArgValue FromColorInt(int r, int g, int b, int a) =>
        new(RelayArgKind.ColorInt, IntA: r, IntB: g, IntC: b, IntD: a);
    public static RelayArgValue FromFloatRange(float min, float max) =>
        new(RelayArgKind.FloatRange,
            IntA: BitConverter.SingleToInt32Bits(min),
            IntB: BitConverter.SingleToInt32Bits(max));
    public static RelayArgValue FromPlanetTile(int tileId, int layerId) =>
        new(RelayArgKind.PlanetTile, IntA: tileId, IntB: layerId);
    public static RelayArgValue FromExposableXml(string typeName, string xml) =>
        new(RelayArgKind.ExposableXml, StrA: typeName, StrB: xml);
    public static RelayArgValue FromList(string elemTypeName, RelayArgValue[] items) =>
        new(RelayArgKind.List, StrA: elemTypeName, Items: items);
    public static RelayArgValue FromPawnTracker(int mapId, int pawnId, string trackerTypeName) =>
        new(RelayArgKind.PawnTracker, IntA: mapId, IntB: pawnId, StrA: trackerTypeName);
    public static RelayArgValue FromAbility(int mapId, int pawnId, int abilityId, string abilityDefName) =>
        new(RelayArgKind.Ability, IntA: mapId, IntB: pawnId, IntC: abilityId, StrA: abilityDefName);
    public static RelayArgValue FromHediff(int mapId, int pawnId, int hediffLoadId, string hediffDefName) =>
        new(RelayArgKind.Hediff, IntA: mapId, IntB: pawnId, IntC: hediffLoadId, StrA: hediffDefName);
    public static RelayArgValue FromGameComponent(string compTypeName) =>
        new(RelayArgKind.GameComponent, StrA: compTypeName);
    public static RelayArgValue FromWorldComponent(string compTypeName) =>
        new(RelayArgKind.WorldComponent, StrA: compTypeName);
    public static RelayArgValue FromMapComponent(int mapId, string compTypeName) =>
        new(RelayArgKind.MapComponent, IntA: mapId, StrA: compTypeName);
    public static RelayArgValue FromBill(int mapId, int giverThingId, int billIndex, int billLoadId) =>
        new(RelayArgKind.Bill, IntA: mapId, IntB: giverThingId, IntC: billIndex, IntD: billLoadId);
    public static RelayArgValue FromIntRange(int min, int max) =>
        new(RelayArgKind.IntRange, IntA: min, IntB: max);
    public static RelayArgValue FromLocalTargetCell(int x, int y, int z) =>
        new(RelayArgKind.LocalTargetInfo, IntA: 1, IntB: x, IntC: y, IntD: z);
    public static RelayArgValue FromLocalTargetThing(int mapId, int thingId) =>
        new(RelayArgKind.LocalTargetInfo, IntA: 2, IntB: mapId, IntC: thingId);
    public static RelayArgValue FromLocalTargetInvalid() =>
        new(RelayArgKind.LocalTargetInfo, IntA: 0);
    public static RelayArgValue FromGlobalTargetInvalid() =>
        new(RelayArgKind.GlobalTargetInfo, IntA: 0);
    public static RelayArgValue FromGlobalTargetThing(int mapId, int thingId) =>
        new(RelayArgKind.GlobalTargetInfo, IntA: 1, IntB: mapId, IntC: thingId);
    public static RelayArgValue FromGlobalTargetWorldObject(int worldObjId) =>
        new(RelayArgKind.GlobalTargetInfo, IntA: 2, IntB: worldObjId);
    public static RelayArgValue FromGlobalTargetCell(int mapId, int x, int z) =>
        new(RelayArgKind.GlobalTargetInfo, IntA: 3, IntB: mapId, IntC: x, IntD: z);
    public static RelayArgValue FromGlobalTargetTile(int tileId, int layerId) =>
        new(RelayArgKind.GlobalTargetInfo, IntA: 4, IntB: tileId, IntC: layerId);
    public static RelayArgValue FromPolicy(int policyKind, int policyId) =>
        new(RelayArgKind.Policy, IntA: policyKind, IntB: policyId);
    public static RelayArgValue FromWorldObjectTracker(int worldObjId, string trackerTypeName) =>
        new(RelayArgKind.WorldObjectTracker, IntA: worldObjId, StrA: trackerTypeName);
    public static RelayArgValue FromThingSubObject(int mapId, int ownerThingId, int listIndex, int heldRootId, string locator, string typeFullName) =>
        new(RelayArgKind.ThingSubObject, IntA: mapId, IntB: ownerThingId, IntC: listIndex, IntD: heldRootId, StrA: locator, StrB: typeFullName);
}

public readonly record struct RelayCallEnvelope(
    string MethodKey,
    RelayMode Mode,
    RelayArgValue Target,
    RelayArgValue[] Args);

public readonly record struct AsyncRpcRequestEnvelope(
    int RequestId,
    int MapId,
    RelayCallEnvelope Call);

public readonly record struct AsyncRpcResponseEnvelope(
    int RequestId,
    bool Success,
    RelayArgValue Result);

/// <summary>
/// Bounded binary wire codec for <see cref="RelayCallEnvelope"/>.
/// Encoded payloads are carried inside <see cref="ColonyStateActionKind.UniversalMethodRelay"/> as Base64
/// (or raw bytes if used standalone), enforcing strict depth/count/size limits.
/// </summary>
public static class UniversalRelayCodec
{
    public const byte WireVersion = 3;
    public const int MaxArgs = 16;
    public const int MaxListItems = 256;
    public const int MaxStringBytes = 256 * 1024;
    public const int MaxNestingDepth = 3;

    public static string BuildMethodKey(MethodBase method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var decl = method.DeclaringType?.FullName ?? "Global";
        var parms = method.GetParameters();
        var sb = new StringBuilder(decl.Length + method.Name.Length + parms.Length * 24 + 4);
        sb.Append(decl).Append("::").Append(method.Name).Append('(');
        for (int i = 0; i < parms.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(parms[i].ParameterType.FullName ?? parms[i].ParameterType.Name);
        }
        sb.Append(')');
        return sb.ToString();
    }

    public static byte[] EncodeEnvelope(in RelayCallEnvelope env)
    {
        if (string.IsNullOrEmpty(env.MethodKey) || env.Args.Length > MaxArgs)
            throw new ArgumentOutOfRangeException(nameof(env));

        using var ms = new MemoryStream(128);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        WriteBoundedString(w, env.MethodKey);
        w.Write((byte)env.Mode);
        WriteArg(w, env.Target, 0);
        w.Write((byte)env.Args.Length);
        for (int i = 0; i < env.Args.Length; i++)
            WriteArg(w, env.Args[i], 0);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeEnvelope(ReadOnlySpan<byte> data, out RelayCallEnvelope env)
    {
        env = default;
        if (data.Length < 6 || data[0] != WireVersion) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            byte ver = r.ReadByte();
            if (ver != WireVersion) return false;
            if (!TryReadBoundedString(r, out string methodKey) || string.IsNullOrEmpty(methodKey)) return false;
            byte modeByte = r.ReadByte();
            if (!Enum.IsDefined(typeof(RelayMode), modeByte)) return false;
            if (!TryReadArg(r, 0, out var target)) return false;
            byte argCount = r.ReadByte();
            if (argCount > MaxArgs) return false;
            var args = argCount == 0 ? Array.Empty<RelayArgValue>() : new RelayArgValue[argCount];
            for (int i = 0; i < argCount; i++)
            {
                if (!TryReadArg(r, 0, out args[i])) return false;
            }
            if (ms.Position != ms.Length) return false;
            env = new RelayCallEnvelope(methodKey, (RelayMode)modeByte, target, args);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string EncodeEnvelopeToBase64(in RelayCallEnvelope env) =>
        Convert.ToBase64String(EncodeEnvelope(env));

    public static bool TryDecodeEnvelopeFromBase64(string base64, out RelayCallEnvelope env)
    {
        env = default;
        if (string.IsNullOrEmpty(base64)) return false;
        try
        {
            byte[] raw = Convert.FromBase64String(base64);
            return TryDecodeEnvelope(raw, out env);
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeAsyncRequest(in AsyncRpcRequestEnvelope req)
    {
        if (req.RequestId <= 0 || req.MapId < -1 || string.IsNullOrEmpty(req.Call.MethodKey) || req.Call.Args.Length > MaxArgs)
            throw new ArgumentOutOfRangeException(nameof(req));

        using var ms = new MemoryStream(128);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write(req.RequestId);
        w.Write(req.MapId);
        WriteBoundedString(w, req.Call.MethodKey);
        w.Write((byte)req.Call.Mode);
        WriteArg(w, req.Call.Target, 0);
        w.Write((byte)req.Call.Args.Length);
        for (int i = 0; i < req.Call.Args.Length; i++)
            WriteArg(w, req.Call.Args[i], 0);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeAsyncRequest(ReadOnlySpan<byte> data, out AsyncRpcRequestEnvelope req)
    {
        req = default;
        if (data.Length < 14 || data[0] != WireVersion) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            if (r.ReadByte() != WireVersion) return false;
            int requestId = r.ReadInt32();
            int mapId = r.ReadInt32();
            if (requestId <= 0 || mapId < -1) return false;
            if (!TryReadBoundedString(r, out string methodKey) || string.IsNullOrEmpty(methodKey)) return false;
            byte modeByte = r.ReadByte();
            if (!Enum.IsDefined(typeof(RelayMode), modeByte)) return false;
            if (!TryReadArg(r, 0, out var target)) return false;
            byte argCount = r.ReadByte();
            if (argCount > MaxArgs) return false;
            var args = argCount == 0 ? Array.Empty<RelayArgValue>() : new RelayArgValue[argCount];
            for (int i = 0; i < argCount; i++)
            {
                if (!TryReadArg(r, 0, out args[i])) return false;
            }
            if (ms.Position != ms.Length) return false;
            req = new AsyncRpcRequestEnvelope(requestId, mapId, new RelayCallEnvelope(methodKey, (RelayMode)modeByte, target, args));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeAsyncResponse(in AsyncRpcResponseEnvelope resp)
    {
        if (resp.RequestId <= 0)
            throw new ArgumentOutOfRangeException(nameof(resp));

        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(WireVersion);
        w.Write(resp.RequestId);
        w.Write(resp.Success ? (byte)1 : (byte)0);
        WriteArg(w, resp.Result, 0);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecodeAsyncResponse(ReadOnlySpan<byte> data, out AsyncRpcResponseEnvelope resp)
    {
        resp = default;
        if (data.Length < 7 || data[0] != WireVersion) return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            if (r.ReadByte() != WireVersion) return false;
            int requestId = r.ReadInt32();
            if (requestId <= 0) return false;
            byte successByte = r.ReadByte();
            if (successByte > 1) return false;
            if (!TryReadArg(r, 0, out var result)) return false;
            if (ms.Position != ms.Length) return false;
            resp = new AsyncRpcResponseEnvelope(requestId, successByte == 1, result);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteArg(BinaryWriter w, in RelayArgValue v, int depth)
    {
        if (depth > MaxNestingDepth)
            throw new InvalidOperationException("RelayArgValue nesting depth exceeded.");

        w.Write((byte)v.Kind);
        switch (v.Kind)
        {
            case RelayArgKind.Null:
                break;
            case RelayArgKind.Bool:
            case RelayArgKind.Rot4:
                w.Write((byte)v.IntA);
                break;
            case RelayArgKind.Int32:
            case RelayArgKind.WorldObject:
            case RelayArgKind.Faction:
                w.Write(v.IntA);
                break;
            case RelayArgKind.Int64:
                w.Write(v.LongVal);
                break;
            case RelayArgKind.Float:
                w.Write((float)v.DoubleVal);
                break;
            case RelayArgKind.Double:
                w.Write(v.DoubleVal);
                break;
            case RelayArgKind.String:
            case RelayArgKind.GameComponent:
            case RelayArgKind.WorldComponent:
                WriteBoundedString(w, v.StrA);
                break;
            case RelayArgKind.Enum:
                WriteBoundedString(w, v.StrA);
                w.Write(v.LongVal);
                break;
            case RelayArgKind.Def:
            case RelayArgKind.ExposableXml:
                WriteBoundedString(w, v.StrA);
                WriteBoundedString(w, v.StrB);
                break;
            case RelayArgKind.Thing:
            case RelayArgKind.Zone:
            case RelayArgKind.Area:
            case RelayArgKind.FloatRange:
            case RelayArgKind.IntRange:
            case RelayArgKind.PlanetTile:
            case RelayArgKind.Policy:
                w.Write(v.IntA);
                w.Write(v.IntB);
                break;
            case RelayArgKind.WorldObjectComp:
                w.Write(v.IntA);
                WriteBoundedString(w, v.StrA);
                WriteBoundedString(w, v.StrB);
                break;
            case RelayArgKind.Gene:
            case RelayArgKind.HediffComp:
            case RelayArgKind.AbilityComp:
                w.Write(v.IntA);
                w.Write(v.IntB);
                w.Write(v.IntC);
                WriteBoundedString(w, v.StrA);
                WriteBoundedString(w, v.StrB);
                break;
            case RelayArgKind.HeldThing:
            case RelayArgKind.ThingSubObject:
                w.Write(v.IntA);
                w.Write(v.IntB);
                w.Write(v.IntC);
                w.Write(v.IntD);
                WriteBoundedString(w, v.StrA);
                WriteBoundedString(w, v.StrB);
                break;
            case RelayArgKind.ThingComp:
            case RelayArgKind.PawnTracker:
                w.Write(v.IntA);
                w.Write(v.IntB);
                WriteBoundedString(w, v.StrA);
                break;
            case RelayArgKind.MapComponent:
            case RelayArgKind.WorldObjectTracker:
                w.Write(v.IntA);
                WriteBoundedString(w, v.StrA);
                break;
            case RelayArgKind.Ability:
            case RelayArgKind.Hediff:
                w.Write(v.IntA);
                w.Write(v.IntB);
                w.Write(v.IntC);
                WriteBoundedString(w, v.StrA);
                break;
            case RelayArgKind.IntVec3:
                w.Write(v.IntA);
                w.Write(v.IntB);
                w.Write(v.IntC);
                break;
            case RelayArgKind.Color:
            case RelayArgKind.ColorInt:
            case RelayArgKind.LocalTargetInfo:
            case RelayArgKind.GlobalTargetInfo:
            case RelayArgKind.Bill:
                w.Write(v.IntA);
                w.Write(v.IntB);
                w.Write(v.IntC);
                w.Write(v.IntD);
                break;
            case RelayArgKind.List:
            {
                var items = v.Items ?? Array.Empty<RelayArgValue>();
                if (items.Length > MaxListItems)
                    throw new ArgumentOutOfRangeException(nameof(v));
                WriteBoundedString(w, v.StrA);
                w.Write((ushort)items.Length);
                for (int i = 0; i < items.Length; i++)
                    WriteArg(w, items[i], depth + 1);
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(v));
        }
    }

    private static bool TryReadArg(BinaryReader r, int depth, out RelayArgValue v)
    {
        v = default;
        if (depth > MaxNestingDepth) return false;
        byte kindByte = r.ReadByte();
        if (!Enum.IsDefined(typeof(RelayArgKind), kindByte)) return false;
        var kind = (RelayArgKind)kindByte;

        switch (kind)
        {
            case RelayArgKind.Null:
                v = RelayArgValue.NullValue;
                return true;
            case RelayArgKind.Bool:
            case RelayArgKind.Rot4:
                v = new RelayArgValue(kind, IntA: r.ReadByte());
                return true;
            case RelayArgKind.Int32:
            case RelayArgKind.WorldObject:
            case RelayArgKind.Faction:
                v = new RelayArgValue(kind, IntA: r.ReadInt32());
                return true;
            case RelayArgKind.Int64:
                v = new RelayArgValue(kind, LongVal: r.ReadInt64());
                return true;
            case RelayArgKind.Float:
                v = new RelayArgValue(kind, DoubleVal: r.ReadSingle());
                return true;
            case RelayArgKind.Double:
                v = new RelayArgValue(kind, DoubleVal: r.ReadDouble());
                return true;
            case RelayArgKind.String:
            case RelayArgKind.GameComponent:
            case RelayArgKind.WorldComponent:
                if (!TryReadBoundedString(r, out string s)) return false;
                v = new RelayArgValue(kind, StrA: s);
                return true;
            case RelayArgKind.Enum:
                if (!TryReadBoundedString(r, out string eType)) return false;
                v = new RelayArgValue(kind, LongVal: r.ReadInt64(), StrA: eType);
                return true;
            case RelayArgKind.Def:
            case RelayArgKind.ExposableXml:
                if (!TryReadBoundedString(r, out string sA) || !TryReadBoundedString(r, out string sB)) return false;
                v = new RelayArgValue(kind, StrA: sA, StrB: sB);
                return true;
            case RelayArgKind.Thing:
            case RelayArgKind.Zone:
            case RelayArgKind.Area:
            case RelayArgKind.FloatRange:
            case RelayArgKind.IntRange:
            case RelayArgKind.PlanetTile:
            case RelayArgKind.Policy:
                v = new RelayArgValue(kind, IntA: r.ReadInt32(), IntB: r.ReadInt32());
                return true;
            case RelayArgKind.WorldObjectComp:
            {
                int owner = r.ReadInt32();
                if (owner < 0 || !TryReadBoundedString(r, out string def) || string.IsNullOrWhiteSpace(def) ||
                    !TryReadBoundedString(r, out string key) || string.IsNullOrWhiteSpace(key)) return false;
                v = new(kind, IntA: owner, StrA: def, StrB: key);
                return true;
            }
            case RelayArgKind.Gene:
            case RelayArgKind.HediffComp:
            case RelayArgKind.AbilityComp:
            {
                int map = r.ReadInt32(), pawn = r.ReadInt32(), id = r.ReadInt32();
                if (map < -1 || pawn < 0 || id < 0 ||
                    !TryReadBoundedString(r, out string def) || string.IsNullOrWhiteSpace(def) ||
                    !TryReadBoundedString(r, out string type) || string.IsNullOrWhiteSpace(type)) return false;
                v = new(kind, IntA: map, IntB: pawn, IntC: id, StrA: def, StrB: type);
                return true;
            }
            case RelayArgKind.HeldThing:
            {
                int map = r.ReadInt32(), id = r.ReadInt32(), root = r.ReadInt32(), shape = r.ReadInt32();
                if (map < 0 || id < 0 || root < -1 || !Enum.IsDefined((HeldTargetKind)shape) ||
                    !TryReadBoundedString(r, out string path) || path.Length != 64 ||
                    !TryReadBoundedString(r, out string component) ||
                    ((HeldTargetKind)shape == HeldTargetKind.Component) != (component.Length > 0)) return false;
                v = new RelayArgValue(Kind: RelayArgKind.HeldThing, IntA: map, IntB: id, IntC: root, IntD: shape, StrA: path, StrB: component);
                return true;
            }
            case RelayArgKind.ThingSubObject:
            {
                int map = r.ReadInt32(), ownerId = r.ReadInt32(), listIdx = r.ReadInt32(), heldRoot = r.ReadInt32();
                if (map < -1 || ownerId < 0 || listIdx < -1 || heldRoot < -1 ||
                    !TryReadBoundedString(r, out string locator) || string.IsNullOrWhiteSpace(locator) ||
                    !TryReadBoundedString(r, out string typeName) || string.IsNullOrWhiteSpace(typeName))
                {
                    return false;
                }
                v = new RelayArgValue(Kind: RelayArgKind.ThingSubObject, IntA: map, IntB: ownerId, IntC: listIdx, IntD: heldRoot, StrA: locator, StrB: typeName);
                return true;
            }
            case RelayArgKind.ThingComp:
            case RelayArgKind.PawnTracker:
            {
                int a = r.ReadInt32();
                int b = r.ReadInt32();
                if (!TryReadBoundedString(r, out string cType)) return false;
                v = new RelayArgValue(kind, IntA: a, IntB: b, StrA: cType);
                return true;
            }
            case RelayArgKind.MapComponent:
            case RelayArgKind.WorldObjectTracker:
            {
                int a = r.ReadInt32();
                if (!TryReadBoundedString(r, out string cType)) return false;
                v = new RelayArgValue(kind, IntA: a, StrA: cType);
                return true;
            }
            case RelayArgKind.Ability:
            case RelayArgKind.Hediff:
            {
                int a = r.ReadInt32();
                int b = r.ReadInt32();
                int c = r.ReadInt32();
                if (!TryReadBoundedString(r, out string defName)) return false;
                v = new RelayArgValue(kind, IntA: a, IntB: b, IntC: c, StrA: defName);
                return true;
            }
            case RelayArgKind.IntVec3:
                v = new RelayArgValue(kind, IntA: r.ReadInt32(), IntB: r.ReadInt32(), IntC: r.ReadInt32());
                return true;
            case RelayArgKind.Color:
            case RelayArgKind.ColorInt:
            case RelayArgKind.LocalTargetInfo:
            case RelayArgKind.GlobalTargetInfo:
            case RelayArgKind.Bill:
                v = new RelayArgValue(kind, IntA: r.ReadInt32(), IntB: r.ReadInt32(), IntC: r.ReadInt32(), IntD: r.ReadInt32());
                return true;
            case RelayArgKind.List:
            {
                if (!TryReadBoundedString(r, out string elemType)) return false;
                ushort count = r.ReadUInt16();
                if (count > MaxListItems) return false;
                var items = count == 0 ? Array.Empty<RelayArgValue>() : new RelayArgValue[count];
                for (int i = 0; i < count; i++)
                {
                    if (!TryReadArg(r, depth + 1, out items[i])) return false;
                }
                v = new RelayArgValue(kind, StrA: elemType, Items: items);
                return true;
            }
            default:
                return false;
        }
    }

    private static void WriteBoundedString(BinaryWriter w, string? value)
    {
        byte[] bytes = string.IsNullOrEmpty(value) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(value);
        if (bytes.Length > MaxStringBytes)
            throw new ArgumentOutOfRangeException(nameof(value));
        w.Write(bytes.Length);
        if (bytes.Length > 0) w.Write(bytes);
    }

    private static bool TryReadBoundedString(BinaryReader r, out string value)
    {
        value = string.Empty;
        int len = r.ReadInt32();
        if (len < 0 || len > MaxStringBytes) return false;
        if (len == 0) return true;
        byte[] bytes = r.ReadBytes(len);
        if (bytes.Length != len) return false;
        value = Encoding.UTF8.GetString(bytes);
        return true;
    }
}
