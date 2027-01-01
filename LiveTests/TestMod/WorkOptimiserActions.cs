using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using Multiplayer.API;
using Multiplayer.Client;
using Multiplayer.Common;
using RimWorld;
using UnityEngine;
using Verse;

namespace LiveTests;

// Work Priority Auto-Optimiser: its button in the work tab opens a window with a button for all colonists and one for
// each. A press works out the priorities from the colonists' skills and from the settings of the player who pressed.
public static partial class Actions
{
    private const string OptimiserWindow = "WorkPriorityOptimiser.WorkOptimiserDialog";

    private const string OpenOptimiser = "Optimize Work";

    private const string OptimiseAllLabel = "Optimize ALL Colonists";

    // Stands for a priority that the mod does not set.
    private const int NotSet = -1;

    // The button to press in the mod's window, until it was drawn.
    private static string _optimiserButton;
    private static string _optimiserRequestId;
    private static bool _optimiserPressed;
    private static bool _workTabDraws;
    private static bool _optimiserDraws;
    private static readonly List<string> _optimiserButtons = [];
    private static Dictionary<string, Dictionary<string, int>> _workedOut;

    // The timer at which each command that this player sent since the last press runs.
    private static readonly List<int> _pressCommands = [];

    private static void RegisterWorkOptimiser()
    {
        var window = AccessTools.TypeByName(OptimiserWindow);
        if (window == null)
        {
            return;
        }

        Sync.RegisterSyncMethod(typeof(Actions), nameof(OptimiserLayout));
        StateGroups["work_tables"] = _ => WorkTables();
        StateGroups["press_commands"] = _ => new { count = _pressCommands.Count, timers = _pressCommands.Distinct().Count() };
        StateGroups["optimiser_settings"] = _ => OptimiserSettingsState();
        GuiHarmony.Patch(AccessTools.Method(typeof(MainTabWindow_Work), nameof(MainTabWindow_Work.DoWindowContents)),
            prefix: new HarmonyMethod(typeof(Actions), nameof(WorkTabStarts)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(WorkTabEnds)) { priority = Priority.Last });
        GuiHarmony.Patch(AccessTools.Method(window, nameof(Window.DoWindowContents)),
            prefix: new HarmonyMethod(typeof(Actions), nameof(OptimiserStarts)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(OptimiserEnds)));
        GuiHarmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonText),
            [typeof(Rect), typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(TextAnchor?)]),
            postfix: new HarmonyMethod(typeof(Actions), nameof(PressOptimiserButton)));
        GuiHarmony.Patch(AccessTools.Method(typeof(MultiplayerSession), nameof(MultiplayerSession.ScheduleCommand)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(RecordPressCommand)));
    }

    /// <summary>
    /// Prepares every colonist on every peer: "count" new ones named "worker 1" and so on, unless they exist, who can do
    /// all work, on the map named "map" or the home map; skills that make each colonist the best at something; and
    /// priority 3 for all work a colonist can do. "manual" is the work tab's manual priorities switch.
    /// </summary>
    [DebugAction(Category, "Live: optimiser layout", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void OptimiserLayoutRequest()
    {
        var request = Request();
        MapByName(Str(request, "map"));
        OptimiserLayout(Str(request, "prefix") ?? "worker", Int(request, "count", 6), Str(request, "map"), Flag(request, "manual"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void OptimiserLayout(string prefix, int count, string mapName, bool manual)
    {
        RequireSynchronized("Laying out a case must be synchronized");
        var map = MapByName(mapName);
        for (var i = 1; i <= count; i++)
        {
            if (!Named.ids.ContainsKey($"{prefix} {i}"))
            {
                MakeWorker($"{prefix} {i}", map);
            }
        }

        // On, so that the game sets and reports the priorities themselves.
        Find.PlaySettings.useWorkPriorities = true;
        var colonists = Colonists();
        for (var i = 0; i < colonists.Count; i++)
        {
            SetSkills(colonists[i], i, colonists.Count);
            var settings = colonists[i].workSettings;
            settings.EnableAndInitializeIfNotAlreadyInitialized();
            foreach (var work in DefDatabase<WorkTypeDef>.AllDefsListForReading)
            {
                settings.SetPriority(work, colonists[i].WorkTypeIsDisabled(work) ? 0 : Pawn_WorkSettings.DefaultPriority);
            }
        }

        Find.PlaySettings.useWorkPriorities = manual;
        foreach (var colonist in colonists)
        {
            colonist.workSettings.Notify_UseWorkPrioritiesChanged();
        }

        Emit("optimiser_layout", new { colonists = colonists.Select(ThingName).ToArray(), manual });
    }

    private static List<Pawn> Colonists()
    {
        return PawnsFinder.AllMaps_FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).ToList();
    }

    // Named as the mod's window and settings list it.
    private static void MakeWorker(string name, Map map)
    {
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            canGeneratePawnRelations: false, validatorPostGear: p => p.GetDisabledWorkTypes().Count == 0));
        Require(pawn.GetDisabledWorkTypes().Count == 0, $"Could not generate a colonist able to do all work for {name}");
        pawn.Name = new NameTriple("Live", name, "Optimiser");
        pawn.needs.rest.CurLevel = 1f;
        pawn.needs.food.CurLevel = 1f;
        var cell = GenRadial.RadialCellsAround(map.Center, 40, false)
            .Where(c => c.InBounds(map) && c.Standable(map) && !c.Fogged(map) && (c.GetFirstPawn(map) == null) && ReachesColony(map, c))
            .DefaultIfEmpty(IntVec3.Invalid).First();
        Require(cell.IsValid, $"No free cell for {name}");
        GenSpawn.Spawn(pawn, cell, map);
        Named.ids[name] = pawn.thingIDNumber;
    }

    // Each skill has one colonist who is best at it, with a passion for it, and the others differ too.
    private static void SetSkills(Pawn pawn, int index, int count)
    {
        for (var i = 0; i < pawn.skills.skills.Count; i++)
        {
            var skill = pawn.skills.skills[i];
            if (skill.TotallyDisabled)
            {
                continue;
            }

            var best = (i % count) == index;
            skill.Level = best ? 15 : 2 + (((3 * i) + (5 * index)) % 8);
            skill.passion = best ? Passion.Major : Passion.None;
            skill.xpSinceLastLevel = 0f;
        }
    }

    // Every colonist's stored priorities. The game reports 3 for all active work while manual priorities are off.
    private static Dictionary<string, Dictionary<string, int>> WorkTables()
    {
        return Colonists().ToDictionary(ThingName, p => WorkTable(p));
    }

    private static Dictionary<string, int> WorkTable(Pawn pawn)
    {
        var priorities = Priorities(pawn.workSettings);
        return DefDatabase<WorkTypeDef>.AllDefsListForReading.OrderByDescending(w => w.naturalPriority)
            .ToDictionary(w => w.defName, w => priorities[w]);
    }

    private static object OptimiserSettings()
    {
        return AccessTools.Field("WorkPriorityOptimiser.WPOMod:settings").GetValue(null);
    }

    private static object OptimiserSettingsState()
    {
        var settings = OptimiserSettings();
        return new
        {
            high = (int)ReadPath(settings, "highPriorityCount"),
            medium = (int)ReadPath(settings, "mediumPriorityCount"),
            low = (int)ReadPath(settings, "lowPriorityCount"),
            strict = (bool)ReadPath(settings, "strictPriority4"),
            pawns = ((HashSet<string>)ReadPath(settings, "excludedPawns")).OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            work = ((HashSet<string>)ReadPath(settings, "excludedWorkTypes")).OrderBy(w => w, StringComparer.Ordinal).ToArray(),
        };
    }

    /// <summary>
    /// Gives this peer's player the mod's default settings, except "high" and "medium": the first "high" kinds of work of a
    /// colonist get priority 1, and the next, up to the number "medium", priority 2. Each player has their own.
    /// </summary>
    [DebugAction(Category, "Live: optimiser settings", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void SetOptimiserSettings()
    {
        RequireInterface("A player's own settings are set from their interface");
        var settings = Traverse.Create(OptimiserSettings());
        settings.Field("highPriorityCount").SetValue(Int(Request(), "high", 3));
        settings.Field("mediumPriorityCount").SetValue(Int(Request(), "medium", 6));
        settings.Field("lowPriorityCount").SetValue(10);
        settings.Field("strictPriority4").SetValue(true);
        settings.Field("excludedPawns").GetValue<HashSet<string>>().Clear();
        settings.Field("excludedWorkTypes").GetValue<HashSet<string>>().Clear();
        Emit("optimiser_settings", OptimiserSettingsState());
    }

    /// <summary>
    /// Opens the work tab on this peer, presses the mod's button in it and then, in the window that opens, the button of
    /// the colonist named "pawn", or the one for all colonists without it. Reports as "worked_out" the priorities the mod
    /// works out for that press when nothing is synchronized, as in single player, -1 where it sets none.
    /// </summary>
    [DebugAction(Category, "Live: optimise work", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void OptimiseWork()
    {
        RequireInterface("Press a button from the interface, like a player");
        var name = Str(Request(), "pawn");
        var pawn = name == null ? null : NamedPawn(name);
        HookGui();
        guiEvents = 0;
        lastGuiError = null;
        _workedOut = WorkOut(pawn);
        _pressCommands.Clear();
        _optimiserButtons.Clear();
        _optimiserPressed = false;
        _optimiserButton = pawn == null ? OptimiseAllLabel : pawn.Name.ToStringShort;
        // The window draws after this request is over.
        _optimiserRequestId = RequestId;
        Find.MainTabsRoot.SetCurrentTab(DefDatabase<MainButtonDef>.GetNamed("Work"), playSound: false);
    }

    // Runs the mod's own method on this peer alone, and puts everything back. Before it, no priority has a value that the
    // mod can give, so what it sets shows. Without their jobs the colonists do not drop work that the method turns off.
    // It runs as if in a command, where neither Multiplayer nor compat's patch takes it for a player's press: the priorities
    // it gives must not come from the patch that the cases test.
    private static Dictionary<string, Dictionary<string, int>> WorkOut(Pawn pawn)
    {
        var works = DefDatabase<WorkTypeDef>.AllDefsListForReading;
        var colonists = Colonists();
        var before = colonists.Select(p => works.Select(w => Priorities(p.workSettings)[w]).ToArray()).ToList();
        var jobs = colonists.Select(p => p.jobs).ToList();
        var showLogs = Traverse.Create(OptimiserSettings()).Field("showLogs");
        var shown = showLogs.GetValue();
        TickPatch.currentExecutingCmdType = CommandType.Sync;
        try
        {
            Require(!MP.InInterface, "The mod's own result must not go through the patch for a player's press");
            showLogs.SetValue(false);
            foreach (var colonist in colonists)
            {
                Priorities(colonist.workSettings).SetAll(NotSet);
                colonist.jobs = null;
            }

            AccessTools.Method("WorkPriorityOptimiser.Optimiser:" + (pawn == null ? "OptimiseAll" : "OptimiseSingle"))
                .Invoke(null, pawn == null ? [] : [pawn]);
            return WorkTables();
        }
        finally
        {
            TickPatch.currentExecutingCmdType = null;
            showLogs.SetValue(shown);
            for (var i = 0; i < colonists.Count; i++)
            {
                colonists[i].jobs = jobs[i];
                for (var j = 0; j < works.Count; j++)
                {
                    Priorities(colonists[i].workSettings)[works[j]] = before[i][j];
                }

                colonists[i].workSettings.Notify_UseWorkPrioritiesChanged();
            }
        }
    }

    // Every game gets every command, also those of its own player, from the server. A command runs at its timer.
    private static void RecordPressCommand(ScheduledCommand cmd)
    {
        if ((cmd.type == CommandType.Sync) && cmd.IsIssuedBySelf())
        {
            _pressCommands.Add(cmd.ticks);
        }
    }

    private static void WorkTabStarts()
    {
        _workTabDraws = true;
    }

    private static void WorkTabEnds()
    {
        _workTabDraws = false;
    }

    private static void OptimiserStarts()
    {
        _optimiserDraws = true;
        _optimiserButtons.Clear();
    }

    private static void PressOptimiserButton(string label, ref bool __result)
    {
        if (_optimiserButton == null)
        {
            return;
        }

        if (_workTabDraws && (label == OpenOptimiser) && !Find.WindowStack.Windows.Any(w => w.GetType().FullName == OptimiserWindow))
        {
            __result = true;
        }
        else if (_optimiserDraws)
        {
            _optimiserButtons.Add(label);
            if (!_optimiserPressed && (label == _optimiserButton))
            {
                _optimiserPressed = true;
                __result = true;
            }
        }
    }

    // The press is over once the window has drawn: the mod's method runs inside it.
    private static void OptimiserEnds()
    {
        _optimiserDraws = false;
        if (_optimiserButton == null)
        {
            return;
        }

        var button = _optimiserButton;
        _optimiserButton = null;
        Find.MainTabsRoot.EscapeCurrentTab(playSound: false);
        Emit("work_optimised", new
        {
            button,
            pressed = _optimiserPressed,
            buttons = _optimiserButtons.ToArray(),
            worked_out = _workedOut,
        }, _optimiserRequestId);
    }
}
