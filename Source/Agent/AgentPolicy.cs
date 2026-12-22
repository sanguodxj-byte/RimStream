using System.Text.Json.Nodes;

namespace RimCoop.Agent;

public enum AgentCompanionMode
{
    CoopPlayer,
    SpectatorAdvisor
}

public sealed class AgentPolicySnapshot
{
    public required string Mode { get; init; }
    public required int[] AllowedPawnIds { get; init; }
    public required bool AllowBuild { get; init; }
    public required bool AllowDeconstruct { get; init; }
    public required bool AllowWorkAndPolicy { get; init; }
    public required bool AllowBills { get; init; }
    public required bool AllowGizmos { get; init; }
    public required bool AllowResearch { get; init; }
    public required bool AllowMedicalAndCare { get; init; }
    public required bool AllowQuests { get; init; }
    public required bool AllowTrade { get; init; }
    public required bool AllowCaravan { get; init; }
    public required bool AllowTimeControl { get; init; }
    public required bool AllowSessionControl { get; init; }
    public required bool TestDiagnosticsEnabled { get; init; }

    public JsonObject ToJson()
    {
        var pawns = new JsonArray();
        for (int i = 0; i < AllowedPawnIds.Length; i++)
            pawns.Add(AllowedPawnIds[i]);

        return new JsonObject
        {
            ["mode"] = Mode,
            ["allowedPawnIds"] = pawns,
            ["allowBuild"] = AllowBuild,
            ["allowDeconstruct"] = AllowDeconstruct,
            ["allowWorkAndPolicy"] = AllowWorkAndPolicy,
            ["allowBills"] = AllowBills,
            ["allowGizmos"] = AllowGizmos,
            ["allowResearch"] = AllowResearch,
            ["allowMedicalAndCare"] = AllowMedicalAndCare,
            ["allowQuests"] = AllowQuests,
            ["allowTrade"] = AllowTrade,
            ["allowCaravan"] = AllowCaravan,
            ["allowTimeControl"] = AllowTimeControl,
            ["allowSessionControl"] = AllowSessionControl,
            ["testDiagnosticsEnabled"] = TestDiagnosticsEnabled
        };
    }
}

/// <summary>
/// Thread-safe companion safety guardrails separating read-only advisor mode from
/// cooperative gameplay control, scoped pawn delegation, and startup-gated test diagnostics.
/// Pure .NET so offline unit tests can verify every guardrail directly.
/// </summary>
public sealed class AgentPolicy
{
    private readonly object _gate = new();
    private readonly HashSet<int> _allowedPawnIds = new();

    private AgentCompanionMode _mode = AgentCompanionMode.CoopPlayer;
    private bool _allowBuild = true;
    private bool _allowDeconstruct = true;
    private bool _allowWorkAndPolicy = true;
    private bool _allowBills = true;
    private bool _allowGizmos = true;
    private bool _allowResearch = true;
    private bool _allowMedicalAndCare = true;
    private bool _allowQuests = true;
    private bool _allowTrade = true;
    private bool _allowCaravan = true;
    private bool _allowTimeControl;
    private bool _allowSessionControl = true;
    private bool _testDiagnosticsEnabled;
    private Func<bool>? _remoteSpectatorCheck;

    public bool TestDiagnosticsEnabled
    {
        get { lock (_gate) return _testDiagnosticsEnabled; }
    }

    internal void SetTestDiagnosticsEnabled(bool enabled)
    {
        lock (_gate) _testDiagnosticsEnabled = enabled;
    }

    public void SetRemoteSpectatorCheck(Func<bool>? check)
    {
        lock (_gate) _remoteSpectatorCheck = check;
    }

    public void Reset(AgentCompanionMode mode = AgentCompanionMode.CoopPlayer, bool testDiagnostics = false)
    {
        lock (_gate)
        {
            _mode = mode;
            _allowedPawnIds.Clear();
            _allowBuild = true;
            _allowDeconstruct = true;
            _allowWorkAndPolicy = true;
            _allowBills = true;
            _allowGizmos = true;
            _allowResearch = true;
            _allowMedicalAndCare = true;
            _allowQuests = true;
            _allowTrade = true;
            _allowCaravan = true;
            _allowTimeControl = testDiagnostics;
            _allowSessionControl = true;
            _testDiagnosticsEnabled = testDiagnostics;
        }
    }

    public AgentPolicySnapshot CaptureSnapshot()
    {
        lock (_gate)
        {
            return new AgentPolicySnapshot
            {
                Mode = FormatMode(_mode),
                AllowedPawnIds = _allowedPawnIds.OrderBy(static x => x).ToArray(),
                AllowBuild = _allowBuild,
                AllowDeconstruct = _allowDeconstruct,
                AllowWorkAndPolicy = _allowWorkAndPolicy,
                AllowBills = _allowBills,
                AllowGizmos = _allowGizmos,
                AllowResearch = _allowResearch,
                AllowMedicalAndCare = _allowMedicalAndCare,
                AllowQuests = _allowQuests,
                AllowTrade = _allowTrade,
                AllowCaravan = _allowCaravan,
                AllowTimeControl = _allowTimeControl,
                AllowSessionControl = _allowSessionControl,
                TestDiagnosticsEnabled = _testDiagnosticsEnabled
            };
        }
    }

    public bool IsPawnAssigned(int pawnId)
    {
        lock (_gate)
        {
            return _allowedPawnIds.Count == 0 || _allowedPawnIds.Contains(pawnId);
        }
    }

    public bool TryUpdate(JsonObject? patch, out string error)
    {
        error = string.Empty;
        if (patch == null)
            return true;

        lock (_gate)
        {
            if (patch.TryGetPropertyValue("mode", out var modeNode) && modeNode != null)
            {
                string raw = modeNode.GetValue<string>().Trim();
                if (!TryParseMode(raw, out var parsed))
                {
                    error = $"Unknown mode '{raw}'. Expected 'coop_player' or 'spectator_advisor'.";
                    return false;
                }
                _mode = parsed;
            }

            if (patch.TryGetPropertyValue("allowedPawnIds", out var pawnsNode) && pawnsNode is JsonArray arr)
            {
                _allowedPawnIds.Clear();
                foreach (var item in arr)
                {
                    if (item != null && item.AsValue().TryGetValue<int>(out int pid) && pid > 0)
                        _allowedPawnIds.Add(pid);
                }
            }

            ApplyBool(patch, "allowBuild", ref _allowBuild);
            ApplyBool(patch, "allowDeconstruct", ref _allowDeconstruct);
            ApplyBool(patch, "allowWorkAndPolicy", ref _allowWorkAndPolicy);
            ApplyBool(patch, "allowBills", ref _allowBills);
            ApplyBool(patch, "allowGizmos", ref _allowGizmos);
            ApplyBool(patch, "allowResearch", ref _allowResearch);
            ApplyBool(patch, "allowMedicalAndCare", ref _allowMedicalAndCare);
            ApplyBool(patch, "allowQuests", ref _allowQuests);
            ApplyBool(patch, "allowTrade", ref _allowTrade);
            ApplyBool(patch, "allowCaravan", ref _allowCaravan);
            ApplyBool(patch, "allowTimeControl", ref _allowTimeControl);
            ApplyBool(patch, "allowSessionControl", ref _allowSessionControl);
            return true;
        }
    }

    public bool TryAuthorizeAction(string category, int? pawnId, out string error)
    {
        lock (_gate)
        {
            if (string.Equals(category, "session", StringComparison.Ordinal))
            {
                if (!_allowSessionControl)
                {
                    error = "Denied by agent policy: session control is disabled.";
                    return false;
                }
                error = string.Empty;
                return true;
            }

            if (_mode == AgentCompanionMode.SpectatorAdvisor)
            {
                error = "Denied by agent policy: currently in spectator_advisor mode (chat, pings, cursor, and observation only).";
                return false;
            }

            if (_remoteSpectatorCheck?.Invoke() == true)
            {
                error = "Denied by host room permissions: connected peer is currently a read-only spectator.";
                return false;
            }

            bool allowed = category switch
            {
                "pawn" => true,
                "dialog" => true,
                "build" => _allowBuild,
                "storage" => _allowBuild,
                "deconstruct" => _allowDeconstruct,
                "work" => _allowWorkAndPolicy,
                "bill" => _allowBills,
                "gizmo" => _allowGizmos,
                "target" => _allowGizmos,
                "research" => _allowResearch,
                "care" => _allowMedicalAndCare,
                "quest" => _allowQuests,
                "trade" => _allowTrade,
                "caravan" => _allowCaravan,
                "time" => _allowTimeControl,
                _ => false
            };

            if (!allowed)
            {
                error = $"Denied by agent policy: '{category}' actions are disabled.";
                return false;
            }

            if (pawnId.HasValue && _allowedPawnIds.Count > 0 && !_allowedPawnIds.Contains(pawnId.Value))
            {
                error = $"Denied by agent policy: pawn {pawnId.Value} is outside assigned allowedPawnIds.";
                return false;
            }

            error = string.Empty;
            return true;
        }
    }

    public static bool TryParseMode(string? raw, out AgentCompanionMode mode)
    {
        switch ((raw ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "coop_player":
            case "coop":
            case "player":
                mode = AgentCompanionMode.CoopPlayer;
                return true;
            case "spectator_advisor":
            case "spectator":
            case "advisor":
                mode = AgentCompanionMode.SpectatorAdvisor;
                return true;
            default:
                mode = AgentCompanionMode.CoopPlayer;
                return false;
        }
    }

    public static string FormatMode(AgentCompanionMode mode) => mode switch
    {
        AgentCompanionMode.SpectatorAdvisor => "spectator_advisor",
        _ => "coop_player"
    };

    private static void ApplyBool(JsonObject patch, string key, ref bool field)
    {
        if (patch.TryGetPropertyValue(key, out var node) && node != null && node.AsValue().TryGetValue<bool>(out bool v))
            field = v;
    }
}
