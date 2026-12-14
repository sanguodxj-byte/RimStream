using RimBridgeServer.Sdk;
using RimWorld;
using Verse;

namespace RimUiAutomation.BridgeTools;

public sealed partial class RimUiTools
{
    [Tool("rimui/interact_work_tab",
        Description = "Open MainTabWindow_Work and read or set colonist WorkTypeDef priorities (supports batch edits like 'Hauling:1,Hauling:4,Cleaning:2' for rapid UI interaction & anti-flicker testing).",
        ResultDescription = "{ ok, pawnId, pawnName, priorities, appliedEdits }")]
    public Task<object> InteractWorkTab(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Colonist Thing ID (-1 for currently selected Pawn).", Required = false)] int pawnId = -1,
        [ToolParameter(Description = "Optional comma-separated edits 'WorkTypeDef:Priority' (0=disabled, 1..4=priority).", Required = false)] string? edits = null,
        [ToolParameter(Description = "Close Work MainTab after applying (default false).", Required = false)] bool closeTabAfter = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            OpenMainTab("Work", typeof(MainTabWindow_Work));
            var pawn = ResolveColonistOrPawn(pawnId);
            if (pawn?.workSettings == null)
                return new { ok = false, error = "Colonist Pawn with Pawn_WorkSettings not found." };

            pawn.workSettings.EnableAndInitializeIfNotAlreadyInitialized();

            var applied = new List<object>();
            if (!string.IsNullOrWhiteSpace(edits))
            {
                foreach (string part in edits.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int sep = part.IndexOf(':');
                    if (sep <= 0) continue;
                    string defName = part[..sep].Trim();
                    if (!int.TryParse(part[(sep + 1)..].Trim(), out int prio)) continue;
                    var wDef = DefDatabase<WorkTypeDef>.GetNamedSilentFail(defName);
                    if (wDef == null)
                        return new { ok = false, error = $"Unknown WorkTypeDef '{defName}'." };
                    int clamped = Math.Clamp(prio, 0, 4);
                    pawn.workSettings.SetPriority(wDef, clamped);
                    applied.Add(new { workType = wDef.defName, priority = pawn.workSettings.GetPriority(wDef) });
                }
            }

            var current = DefDatabase<WorkTypeDef>.AllDefsListForReading
                .Select(w => new { workType = w.defName, priority = pawn.workSettings.GetPriority(w) })
                .ToArray();

            if (closeTabAfter && Find.UIRoot is UIRoot_Play play)
                play.mainButtonsRoot?.tabs?.EscapeCurrentTab(playSound: false);

            return new
            {
                ok = true,
                pawnId = pawn.thingIDNumber,
                pawnName = pawn.LabelShortCap,
                appliedEdits = applied,
                priorities = current
            };
        }, cancellationToken);

    [Tool("rimui/interact_policy_and_schedule",
        Description = "Open Schedule or Assign MainTab and read/set a colonist's TimeAssignmentDef hour, Apparel/Food/Drug/Reading policy by label, or Allowed Area restriction.",
        ResultDescription = "{ ok, pawnId, scheduleHour, policies, allowedArea }")]
    public Task<object> InteractPolicyAndSchedule(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Colonist Thing ID (-1 for selected Pawn).", Required = false)] int pawnId = -1,
        [ToolParameter(Description = "Schedule hour (0..23, -1 to skip).", Required = false)] int hour = -1,
        [ToolParameter(Description = "TimeAssignmentDef defName (Work/Sleep/Joy/Anything/Meditate).", Required = false)] string? timeAssignmentDef = null,
        [ToolParameter(Description = "ApparelPolicy label to assign.", Required = false)] string? apparelPolicy = null,
        [ToolParameter(Description = "FoodPolicy label to assign.", Required = false)] string? foodPolicy = null,
        [ToolParameter(Description = "DrugPolicy label to assign.", Required = false)] string? drugPolicy = null,
        [ToolParameter(Description = "ReadingPolicy label to assign.", Required = false)] string? readingPolicy = null,
        [ToolParameter(Description = "Allowed Area label to assign (or 'Unrestricted' to clear).", Required = false)] string? allowedAreaLabel = null,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            if (hour >= 0) OpenMainTab("Schedule", typeof(MainTabWindow_Schedule));
            else OpenMainTab("Assign", typeof(MainTabWindow_Assign));

            var pawn = ResolveColonistOrPawn(pawnId);
            if (pawn == null) return new { ok = false, error = "Colonist Pawn not found." };

            if (hour >= 0 && hour < 24 && !string.IsNullOrWhiteSpace(timeAssignmentDef) && pawn.timetable != null)
            {
                var td = DefDatabase<TimeAssignmentDef>.GetNamedSilentFail(timeAssignmentDef);
                if (td == null) return new { ok = false, error = $"Unknown TimeAssignmentDef '{timeAssignmentDef}'." };
                pawn.timetable.SetAssignment(hour, td);
            }

            if (!string.IsNullOrWhiteSpace(apparelPolicy) && pawn.outfits != null)
            {
                var match = Current.Game.outfitDatabase?.AllOutfits?.FirstOrDefault(p => string.Equals(p.label, apparelPolicy, StringComparison.OrdinalIgnoreCase));
                if (match == null) return new { ok = false, error = $"ApparelPolicy '{apparelPolicy}' not found." };
                pawn.outfits.CurrentApparelPolicy = match;
            }

            if (!string.IsNullOrWhiteSpace(foodPolicy) && pawn.foodRestriction != null)
            {
                var match = Current.Game.foodRestrictionDatabase?.AllFoodRestrictions?.FirstOrDefault(p => string.Equals(p.label, foodPolicy, StringComparison.OrdinalIgnoreCase));
                if (match == null) return new { ok = false, error = $"FoodPolicy '{foodPolicy}' not found." };
                pawn.foodRestriction.CurrentFoodPolicy = match;
            }

            if (!string.IsNullOrWhiteSpace(drugPolicy) && pawn.drugs != null)
            {
                var match = Current.Game.drugPolicyDatabase?.AllPolicies?.FirstOrDefault(p => string.Equals(p.label, drugPolicy, StringComparison.OrdinalIgnoreCase));
                if (match == null) return new { ok = false, error = $"DrugPolicy '{drugPolicy}' not found." };
                pawn.drugs.CurrentPolicy = match;
            }

            if (!string.IsNullOrWhiteSpace(readingPolicy) && pawn.reading != null)
            {
                var match = Current.Game.readingPolicyDatabase?.AllReadingPolicies?.FirstOrDefault(p => string.Equals(p.label, readingPolicy, StringComparison.OrdinalIgnoreCase));
                if (match == null) return new { ok = false, error = $"ReadingPolicy '{readingPolicy}' not found." };
                pawn.reading.CurrentPolicy = match;
            }

            if (allowedAreaLabel != null && pawn.playerSettings != null)
            {
                if (string.Equals(allowedAreaLabel, "Unrestricted", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(allowedAreaLabel))
                {
                    pawn.playerSettings.AreaRestrictionInPawnCurrentMap = null;
                }
                else
                {
                    var area = pawn.Map?.areaManager?.AllAreas?.FirstOrDefault(a => string.Equals(a.Label, allowedAreaLabel, StringComparison.OrdinalIgnoreCase));
                    if (area == null) return new { ok = false, error = $"Area '{allowedAreaLabel}' not found." };
                    pawn.playerSettings.AreaRestrictionInPawnCurrentMap = area;
                }
            }

            return new
            {
                ok = true,
                pawnId = pawn.thingIDNumber,
                scheduleHourVal = hour is >= 0 and < 24 ? (pawn.timetable?.GetAssignment(hour)?.defName ?? "") : "",
                policies = new
                {
                    apparel = pawn.outfits?.CurrentApparelPolicy?.label ?? "",
                    food = pawn.foodRestriction?.CurrentFoodPolicy?.label ?? "",
                    drug = pawn.drugs?.CurrentPolicy?.label ?? "",
                    reading = pawn.reading?.CurrentPolicy?.label ?? ""
                },
                allowedArea = pawn.playerSettings?.AreaRestrictionInPawnCurrentMap?.Label ?? "Unrestricted"
            };
        }, cancellationToken);

    [Tool("rimui/interact_animals_and_wildlife",
        Description = "Open Animals/Wildlife MainTab or Dialog_AutoSlaughter: inspect/toggle animal Master, FollowDrafted, Trainable wanted, Slaughter/Hunt/Tame designations, or edit & save/cancel Dialog_AutoSlaughter limits.",
        ResultDescription = "{ ok, action, animalState, autoSlaughterState }")]
    public Task<object> InteractAnimalsAndWildlife(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Action: 'inspect' | 'set_animal' | 'auto_slaughter'.", Required = false)] string action = "inspect",
        [ToolParameter(Description = "Animal Pawn ID (for 'set_animal').", Required = false)] int animalPawnId = -1,
        [ToolParameter(Description = "Master Pawn ID (-2 to leave unchanged, -1 to clear master).", Required = false)] int masterPawnId = -2,
        [ToolParameter(Description = "Toggle followDrafted (null to skip).", Required = false)] bool? followDrafted = null,
        [ToolParameter(Description = "TrainableDef defName (e.g. Obedience, Release, Haul, Rescue).", Required = false)] string? trainableDef = null,
        [ToolParameter(Description = "Wanted value for trainableDef (default true).", Required = false)] bool trainableWanted = true,
        [ToolParameter(Description = "Optional designation defName: 'Slaughter' | 'Hunt' | 'Tame' | 'ReleaseAnimalToWild'.", Required = false)] string? toggleDesignation = null,
        [ToolParameter(Description = "For 'auto_slaughter': animal ThingDef defName (e.g. Husky, Muffalo).", Required = false)] string? animalDefName = null,
        [ToolParameter(Description = "For 'auto_slaughter': maxTotal (-2 leave unchanged, -1 unlimited, >=0 cap).", Required = false)] int maxTotal = -2,
        [ToolParameter(Description = "For 'auto_slaughter': 'open_edit_close' (default) | 'open_noop_close' (for dedup check) | 'open_only'.", Required = false)] string autoSlaughterMode = "open_edit_close",
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var map = Find.CurrentMap;
            if (map == null) return new { ok = false, error = "Find.CurrentMap is null." };

            string mode = action?.Trim().ToLowerInvariant() ?? "inspect";
            if (mode == "auto_slaughter")
            {
                OpenMainTab("Animals", typeof(MainTabWindow_Animals));
                var dlg = FindOpenWindow<Dialog_AutoSlaughter>();
                if (dlg == null)
                {
                    dlg = new Dialog_AutoSlaughter(map);
                    Find.WindowStack?.Add(dlg);
                }

                string subMode = autoSlaughterMode?.Trim().ToLowerInvariant() ?? "open_edit_close";
                int? updatedMax = null;
                if (subMode != "open_noop_close" && !string.IsNullOrWhiteSpace(animalDefName))
                {
                    var configs = RimUiReflection.AutoSlaughterConfigsOrdered?.GetValue(dlg) as List<AutoSlaughterConfig>
                        ?? map.autoSlaughterManager?.configs;
                    var cfg = configs?.FirstOrDefault(c => string.Equals(c.animal?.defName, animalDefName, StringComparison.OrdinalIgnoreCase));
                    if (cfg == null)
                        return new { ok = false, error = $"AutoSlaughterConfig for '{animalDefName}' not found." };
                    if (maxTotal >= -1)
                    {
                        cfg.maxTotal = maxTotal;
                        cfg.uiMaxTotalBuffer = maxTotal < 0 ? string.Empty : maxTotal.ToString();
                    }
                    updatedMax = cfg.maxTotal;
                }

                if (subMode != "open_only")
                    Find.WindowStack?.TryRemove(dlg, doCloseSound: false);

                return new
                {
                    ok = true,
                    action = mode,
                    autoSlaughterMode = subMode,
                    animalDefName,
                    updatedMaxTotal = updatedMax,
                    stillOpen = Find.WindowStack?.IsOpen(dlg) ?? false
                };
            }

            if (mode == "set_animal")
            {
                var animal = FindThingOnMap(map, animalPawnId) as Pawn;
                if (animal == null) return new { ok = false, error = $"Animal Pawn {animalPawnId} not found." };

                if (masterPawnId >= -1 && animal.playerSettings != null)
                {
                    animal.playerSettings.Master = masterPawnId < 0 ? null : FindThingOnMap(map, masterPawnId) as Pawn;
                }
                if (followDrafted.HasValue && animal.playerSettings != null)
                {
                    animal.playerSettings.followDrafted = followDrafted.Value;
                }
                if (!string.IsNullOrWhiteSpace(trainableDef) && animal.training != null)
                {
                    var td = DefDatabase<TrainableDef>.GetNamedSilentFail(trainableDef);
                    if (td == null) return new { ok = false, error = $"Unknown TrainableDef '{trainableDef}'." };
                    animal.training.SetWantedRecursive(td, trainableWanted);
                }
                if (!string.IsNullOrWhiteSpace(toggleDesignation))
                {
                    var dd = DefDatabase<DesignationDef>.GetNamedSilentFail(toggleDesignation);
                    if (dd == null) return new { ok = false, error = $"Unknown DesignationDef '{toggleDesignation}'." };
                    var existing = map.designationManager.DesignationOn(animal, dd);
                    if (existing != null) map.designationManager.RemoveDesignation(existing);
                    else map.designationManager.AddDesignation(new Designation(animal, dd));
                }

                return new
                {
                    ok = true,
                    action = mode,
                    animalId = animal.thingIDNumber,
                    masterId = animal.playerSettings?.Master?.thingIDNumber ?? -1,
                    followDrafted = animal.playerSettings?.followDrafted ?? false,
                    trainableWanted = !string.IsNullOrWhiteSpace(trainableDef)
                        ? (animal.training?.GetWanted(DefDatabase<TrainableDef>.GetNamedSilentFail(trainableDef)) ?? false)
                        : (bool?)null,
                    hasSlaughter = map.designationManager.DesignationOn(animal, DesignationDefOf.Slaughter) != null
                };
            }

            OpenMainTab("Animals", typeof(MainTabWindow_Animals));
            var animals = map.mapPawns?.SpawnedColonyAnimals?.Select(p => new
            {
                id = p.thingIDNumber,
                def = p.def?.defName,
                name = p.LabelShortCap,
                masterId = p.playerSettings?.Master?.thingIDNumber ?? -1,
                followDrafted = p.playerSettings?.followDrafted ?? false
            }).ToArray() ?? [];

            return new { ok = true, action = "inspect", colonyAnimals = animals };
        }, cancellationToken);

    [Tool("rimui/interact_research_tab",
        Description = "Open MainTabWindow_Research, inspect active project & progress, or switch active ResearchProjectDef.",
        ResultDescription = "{ ok, currentProject, progress, progressPercent }")]
    public Task<object> InteractResearchTab(
        IRimBridgeContext ctx,
        [ToolParameter(Description = "Optional ResearchProjectDef defName to set active (omit to inspect only).", Required = false)] string? projectDefName = null,
        [ToolParameter(Description = "Close Research MainTab afterwards (default false).", Required = false)] bool closeTabAfter = false,
        CancellationToken cancellationToken = default) =>
        ctx.MainThread.InvokeAsync<object>(() =>
        {
            var tab = OpenMainTab("Research", typeof(MainTabWindow_Research)) as MainTabWindow_Research;
            var rm = Find.ResearchManager;
            if (rm == null) return new { ok = false, error = "Find.ResearchManager is null." };

            if (!string.IsNullOrWhiteSpace(projectDefName))
            {
                var proj = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(projectDefName);
                if (proj == null) return new { ok = false, error = $"Unknown ResearchProjectDef '{projectDefName}'." };
                rm.SetCurrentProject(proj);
                tab?.Select(proj);
            }

            var cur = rm.GetProject();
            if (closeTabAfter && Find.UIRoot is UIRoot_Play play)
                play.mainButtonsRoot?.tabs?.EscapeCurrentTab(playSound: false);

            return new
            {
                ok = true,
                currentProject = cur?.defName ?? "",
                progress = cur != null ? rm.GetProgress(cur) : 0f,
                progressPercent = cur?.ProgressPercent ?? 0f,
                isFinished = cur?.IsFinished ?? false
            };
        }, cancellationToken);
}
