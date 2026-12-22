using System.Text;
using RimWorld;
using Verse;
using Verse.AI.Group;

namespace RimCoop.Commands;

/// <summary>
/// Unified target + role-assignment wire codec for the <see cref="Dialog_BeginLordJob"/>
/// ritual dialog family (Ideology rituals, Odyssey gravship launch, Anomaly psychic rituals,
/// and modded rituals), eliminating duplicated pack/unpack logic.
/// </summary>
public static class UniversalRitualPayload
{
    public static string PackRitual(
        TargetInfo target,
        int organizerId,
        RitualRoleAssignments assignments,
        int obligationId = -1)
    {
        var sb = new StringBuilder(256);
        int thingId = target.HasThing ? target.Thing.thingIDNumber : -1;
        IntVec3 cell = target.Cell;
        sb.Append(thingId).Append(',').Append(cell.x).Append(',').Append(cell.z).Append(',').Append(organizerId).Append('|');

        AppendRitualRoleMap(sb, assignments);
        sb.Append('|');
        AppendPawnIds(sb, assignments.SpectatorsForReading);
        sb.Append('|');
        sb.Append(assignments.RoleChangeSelection?.def?.defName ?? string.Empty);
        sb.Append('|');
        sb.Append(obligationId);
        sb.Append('|');
        AppendForcedRoleMap(sb, assignments.ForcedRolesForReading);
        return sb.ToString();
    }

    public static bool TryUnpackRitual(
        string packed,
        Map map,
        out TargetInfo target,
        out int organizerId,
        out Dictionary<string, List<int>> rolePawnIds,
        out List<int> spectatorIds,
        out string roleChangeDefName) =>
        TryUnpackRitual(
            packed, map, out target, out organizerId, out rolePawnIds, out spectatorIds,
            out roleChangeDefName, out _, out _);

    public static bool TryUnpackRitual(
        string packed,
        Map map,
        out TargetInfo target,
        out int organizerId,
        out Dictionary<string, List<int>> rolePawnIds,
        out List<int> spectatorIds,
        out string roleChangeDefName,
        out int obligationId,
        out Dictionary<string, int> forcedRolePawnIds)
    {
        target = TargetInfo.Invalid;
        organizerId = -1;
        rolePawnIds = new Dictionary<string, List<int>>();
        spectatorIds = new List<int>();
        roleChangeDefName = string.Empty;
        obligationId = -2; // Legacy payload without explicit obligation slot
        forcedRolePawnIds = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(packed)) return false;

        string[] parts = packed.Split('|');
        if (parts.Length < 4) return false;

        string[] hdr = parts[0].Split(',');
        if (hdr.Length < 4) return false;
        if (!TryResolveTargetHeader(hdr, map, out target) || !int.TryParse(hdr[3], out organizerId))
            return false;

        rolePawnIds = ParseRoleMap(parts[1]);
        spectatorIds = ParseIntList(parts[2]);
        roleChangeDefName = parts[3];
        if (parts.Length >= 5 && int.TryParse(parts[4], out int parsedObligationId))
            obligationId = parsedObligationId;
        if (parts.Length >= 6)
            forcedRolePawnIds = ParseSinglePawnRoleMap(parts[5]);
        return true;
    }

    public static string PackPsychicRitual(PsychicRitualRoleAssignments assignments)
    {
        var sb = new StringBuilder(256);
        var target = assignments.Target;
        int thingId = target.HasThing ? target.Thing.thingIDNumber : -1;
        IntVec3 cell = target.Cell;
        sb.Append(thingId).Append(',').Append(cell.x).Append(',').Append(cell.z).Append('|');

        AppendRoleMap(sb, IteratePsychicRoles(assignments));
        return sb.ToString();
    }

    public static bool TryUnpackPsychicRitual(
        string packed,
        Map map,
        out TargetInfo target,
        out Dictionary<string, List<int>> rolePawnIds)
    {
        target = TargetInfo.Invalid;
        rolePawnIds = new Dictionary<string, List<int>>();
        if (string.IsNullOrEmpty(packed)) return false;

        string[] parts = packed.Split('|');
        if (parts.Length < 2) return false;

        string[] hdr = parts[0].Split(',');
        if (hdr.Length < 3 || !TryResolveTargetHeader(hdr, map, out target))
            return false;

        rolePawnIds = ParseRoleMap(parts[1]);
        return true;
    }

    public static void AppendRoleMap(StringBuilder sb, IEnumerable<KeyValuePair<string, IEnumerable<Pawn>>> roleEntries)
    {
        bool firstRole = true;
        foreach (var kv in roleEntries)
        {
            if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
            bool any = false;
            foreach (var p in kv.Value)
            {
                if (p == null) continue;
                if (!any)
                {
                    if (!firstRole) sb.Append(';');
                    firstRole = false;
                    sb.Append(kv.Key).Append(':');
                    any = true;
                }
                else
                {
                    sb.Append(',');
                }
                sb.Append(p.thingIDNumber);
            }
        }
    }

    public static void AppendPawnIds(StringBuilder sb, IReadOnlyList<Pawn> pawns)
    {
        if (pawns == null) return;
        for (int i = 0; i < pawns.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(pawns[i].thingIDNumber);
        }
    }

    public static Dictionary<string, List<int>> ParseRoleMap(string segment)
    {
        var map = new Dictionary<string, List<int>>();
        if (string.IsNullOrEmpty(segment)) return map;

        foreach (string entry in segment.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = entry.IndexOf(':');
            if (colon <= 0) continue;
            string roleKey = entry.Substring(0, colon);
            var ids = ParseIntList(entry.Substring(colon + 1));
            if (ids.Count > 0) map[roleKey] = ids;
        }
        return map;
    }

    public static List<int> ParseIntList(string segment)
    {
        var ids = new List<int>();
        if (string.IsNullOrEmpty(segment)) return ids;

        foreach (string item in segment.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(item, out int id))
                ids.Add(id);
        }
        return ids;
    }

    private static bool TryResolveTargetHeader(string[] hdr, Map map, out TargetInfo target)
    {
        target = TargetInfo.Invalid;
        if (hdr.Length < 3 ||
            !int.TryParse(hdr[0], out int thingId) ||
            !int.TryParse(hdr[1], out int cx) ||
            !int.TryParse(hdr[2], out int cz))
        {
            return false;
        }

        Thing? t = thingId > 0 ? ColonyStateSync.FindThingOnMap(map, thingId) : null;
        target = t != null ? new TargetInfo(t) : new TargetInfo(new IntVec3(cx, 0, cz), map);
        return true;
    }

    private static void AppendForcedRoleMap(StringBuilder sb, Dictionary<string, Pawn>? forcedRoles)
    {
        if (forcedRoles == null || forcedRoles.Count == 0) return;
        bool first = true;
        foreach (var kv in forcedRoles)
        {
            if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
            if (!first) sb.Append(';');
            first = false;
            sb.Append(kv.Key).Append(':').Append(kv.Value.thingIDNumber);
        }
    }

    private static Dictionary<string, int> ParseSinglePawnRoleMap(string segment)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(segment)) return map;
        foreach (string entry in segment.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = entry.IndexOf(':');
            if (colon <= 0) continue;
            string roleKey = entry.Substring(0, colon);
            if (int.TryParse(entry.Substring(colon + 1), out int id))
                map[roleKey] = id;
        }
        return map;
    }

    private static void AppendRitualRoleMap(StringBuilder sb, RitualRoleAssignments assignments)
    {
        var roles = assignments.AllRolesForReading;
        if (roles == null || roles.Count == 0) return;
        var entries = new List<KeyValuePair<string, IEnumerable<Pawn>>>(roles.Count);
        for (int i = 0; i < roles.Count; i++)
        {
            var role = roles[i];
            var assigned = assignments.AssignedPawns(role);
            if (assigned != null)
                entries.Add(new KeyValuePair<string, IEnumerable<Pawn>>(role.id, assigned));
        }
        AppendRoleMap(sb, entries);
    }

    private static IEnumerable<KeyValuePair<string, IEnumerable<Pawn>>> IteratePsychicRoles(PsychicRitualRoleAssignments assignments)
    {
        foreach (var kv in assignments.RoleAssignments)
        {
            if (kv.Key != null && kv.Value != null && kv.Value.Count > 0)
                yield return new KeyValuePair<string, IEnumerable<Pawn>>(kv.Key.defName, kv.Value);
        }
    }
}
