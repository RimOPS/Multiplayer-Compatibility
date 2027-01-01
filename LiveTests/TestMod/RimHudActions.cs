using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using Multiplayer.Common;
using RimWorld;
using Verse;
using Verse.AI;

namespace LiveTests;

// RimHUD: it draws the inspect pane of a pawn itself, or a floating window, with buttons that change the pawn's settings.
public static partial class Actions
{
    private const string HudWidget = "RimHUD.Interface.Hud.Layers.WidgetLayer";

    private const string HudPaneButtons = "RimHUD.Interface.Screen.InspectPaneButtons";

    private const string HudPet = "pet";

    private const string HudInmate = "inmate";

    private const string HudArea = "HUD area";

    private const string HudPolicy = "HUD policy";

    // How many OnGUI events RimHUD has to draw the control in.
    private const int HudFrames = 120;

    // The methods that draw the buttons in the pane's header, and what a request calls them.
    private static readonly Dictionary<string, string> HudHeader = new()
    {
        ["DrawSelfTend"] = "SelfTend",
        ["DrawMedical"] = "Medical",
        [nameof(HostilityResponseModeUtility.DrawResponseButton)] = "Response",
    };

    // The control to click, until it was drawn.
    private static string _hudControl;
    private static string _hudRequestId;
    private static Pawn _hudPawn;
    private static int _hudFramesLeft;
    private static bool _hudDraws;
    private static bool _hudClicked;
    private static FloatMenu _hudMenu;
    private static int _hudDraw;
    private static readonly HashSet<string> _hudDrawn = [];

    // The timer at which the last command that this player sent since the last click runs.
    private static int? _hudCommand;

    private static void RegisterRimHud()
    {
        var widget = AccessTools.TypeByName(HudWidget);
        if (widget == null)
        {
            return;
        }

        Sync.RegisterSyncMethod(typeof(Actions), nameof(HudLayout));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(HudDeletePolicies));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(HudKill));
        StateGroups["hud_pawns"] = names => Names(names).ToDictionary(n => n, n => HudPawnSettings(NamedPawn(n)));
        StateGroups["hud_needs"] = names => Names(names).ToDictionary(n => n, n => HudPawnNeeds(NamedPawn(n)));
        StateGroups["hud_command"] = _ => _hudCommand;
        StateGroups["hud_draws"] = _ => _hudDraw;

        var starts = new HarmonyMethod(typeof(Actions), nameof(HudWidgetStarts));
        var ends = new HarmonyMethod(typeof(Actions), nameof(HudControlEnds));
        GuiHarmony.Patch(AccessTools.Method(widget, "Draw"), prefix: starts, postfix: ends);
        var headerStarts = new HarmonyMethod(typeof(Actions), nameof(HudHeaderStarts));
        GuiHarmony.Patch(AccessTools.Method(HudPaneButtons + ":DrawSelfTend"), prefix: headerStarts, postfix: ends);
        GuiHarmony.Patch(AccessTools.Method(HudPaneButtons + ":DrawMedical"), prefix: headerStarts, postfix: ends);
        GuiHarmony.Patch(AccessTools.Method(typeof(HostilityResponseModeUtility), nameof(HostilityResponseModeUtility.DrawResponseButton)),
            prefix: headerStarts, postfix: ends);
        GuiHarmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonInvisible)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(HudClickButton)));
        GuiHarmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonInvisibleDraggable)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(HudClickDropdown)));
        GuiHarmony.Patch(AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(HudFrameEnds)));
        GuiHarmony.Patch(AccessTools.Method(typeof(MultiplayerSession), nameof(MultiplayerSession.ScheduleCommand)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(RecordHudCommand)));
    }

    /// <summary>
    /// Lays out a RimHUD case on every peer, on the map named "map" or the home map: the colonist "worker", the tame dog
    /// "pet" and the prisoner "inmate" (the last two only with "others"), each made anew if gone, with their settings as
    /// new ones have them; the allowed area "HUD area" around the map's centre, and a food policy and an outfit "HUD policy".
    /// </summary>
    [DebugAction(Category, "Live: hud layout", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void HudLayoutRequest()
    {
        var request = Request();
        MapByName(Str(request, "map"));
        HudLayout(Str(request, "worker"), Str(request, "map"), Flag(request, "others"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void HudLayout(string worker, string mapName, bool others)
    {
        RequireSynchronized("Laying out a case must be synchronized");
        var map = MapByName(mapName);
        var pawns = new List<Pawn> { HudPawn(worker, map, () => MakeSocialPawn(Faction.OfPlayer)) };
        if (others)
        {
            pawns.Add(HudPawn(HudPet, map, () => PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                DefDatabase<PawnKindDef>.GetNamed("LabradorRetriever"), Faction.OfPlayer, canGeneratePawnRelations: false))));
            var faction = Find.FactionManager.AllFactionsVisibleInViewOrder
                .Where(f => !f.IsPlayer && f.def.humanlikeFaction && !f.HostileTo(Faction.OfPlayer)).OrderBy(f => f.loadID).First();
            var inmate = HudPawn(HudInmate, map, () => MakeSocialPawn(faction));
            if (!inmate.IsPrisonerOfColony)
            {
                inmate.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
            }

            // Without a prison they would walk away.
            inmate.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, GenDate.TicksPerDay), JobCondition.InterruptForced);
            pawns.Add(inmate);
        }

        if (HudAreaOf(map) == null)
        {
            Require(map.areaManager.TryMakeNewAllowed(out var area), "The map has no room for another allowed area");
            area.SetLabel(HudArea);
            foreach (var cell in GenRadial.RadialCellsAround(map.Center, 30, true).Where(c => c.InBounds(map)))
            {
                area[cell] = true;
            }
        }

        if (HudFood() == null)
        {
            Current.Game.foodRestrictionDatabase.MakeNewFoodRestriction().label = HudPolicy;
        }

        if (HudOutfit() == null)
        {
            Current.Game.outfitDatabase.MakeNewOutfit().label = HudPolicy;
        }

        foreach (var pawn in pawns)
        {
            ResetHudSettings(pawn);
        }

        Emit("hud_layout", new { pawns = pawns.Select(ThingName).ToArray(), map = map.uniqueID });
    }

    // The pawn of this name, or the new one if there is none on the map.
    private static Pawn HudPawn(string name, Map map, Func<Pawn> make)
    {
        if (Named.ids.ContainsKey(name) && NamedThing(name) is Pawn { Spawned: true, Dead: false } old)
        {
            return old;
        }

        var cell = GenRadial.RadialCellsAround(map.Center, 20, false)
            .Where(c => c.InBounds(map) && c.Standable(map) && !c.Fogged(map) && (c.GetFirstPawn(map) == null) && ReachesColony(map, c))
            .DefaultIfEmpty(IntVec3.Invalid).First();
        Require(cell.IsValid, $"No free cell for {name}");
        var made = make();
        GenSpawn.Spawn(made, cell, map);
        foreach (var need in new Need[] { made.needs.food, made.needs.rest }.Where(n => n != null))
        {
            need.CurLevel = need.MaxLevel;
        }

        Named.ids[name] = made.thingIDNumber;
        return made;
    }

    private static void ResetHudSettings(Pawn pawn)
    {
        pawn.playerSettings.AreaRestrictionInPawnCurrentMap = null;
        pawn.playerSettings.selfTend = false;
        pawn.playerSettings.medCare = MedicalCareCategory.Best;
        pawn.playerSettings.hostilityResponse = HostilityResponseMode.Flee;
        if (pawn.foodRestriction != null)
        {
            pawn.foodRestriction.CurrentFoodPolicy = Current.Game.foodRestrictionDatabase.DefaultFoodRestriction();
        }

        if (pawn.outfits != null)
        {
            pawn.outfits.CurrentApparelPolicy = Current.Game.outfitDatabase.DefaultOutfit();
        }

        for (var hour = 0; (pawn.timetable != null) && (hour < GenDate.HoursPerDay); hour++)
        {
            pawn.timetable.SetAssignment(hour, TimeAssignmentDefOf.Anything);
        }
    }

    private static Area HudAreaOf(Map map)
    {
        return map.areaManager.AllAreas.OfType<Area_Allowed>().FirstOrDefault(a => a.Label == HudArea);
    }

    private static FoodPolicy HudFood()
    {
        return Current.Game.foodRestrictionDatabase.AllFoodRestrictions.FirstOrDefault(p => p.label == HudPolicy);
    }

    private static ApparelPolicy HudOutfit()
    {
        return Current.Game.outfitDatabase.AllOutfits.FirstOrDefault(p => p.label == HudPolicy);
    }

    /// <summary>Deletes the food policy and the outfit "HUD policy" on every peer, as a player does while nobody has them.</summary>
    [DebugAction(Category, "Live: hud delete policies", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void HudDeletePoliciesRequest()
    {
        HudDeletePolicies();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void HudDeletePolicies()
    {
        RequireSynchronized("Deleting policies must be synchronized");
        var food = Current.Game.foodRestrictionDatabase.TryDelete(HudFood());
        var outfit = Current.Game.outfitDatabase.TryDelete(HudOutfit());
        Require(food.Accepted && outfit.Accepted, $"The policies are in use: {food.Reason} {outfit.Reason}");
        Emit("hud_policies_deleted", new { });
    }

    /// <summary>Kills the named pawn "pawn" on every peer.</summary>
    [DebugAction(Category, "Live: hud kill", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void HudKillRequest()
    {
        HudKill(Str(Request(), "pawn"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void HudKill(string name)
    {
        RequireSynchronized("Killing must be synchronized");
        NamedPawn(name).Kill(null);
        Emit("hud_killed", new { pawn = name });
    }

    // What RimHUD's buttons change, in the words of their menus.
    private static object HudPawnSettings(Pawn pawn)
    {
        return new
        {
            area = AreaUtility.AreaAllowedLabel(pawn),
            outfit = pawn.outfits?.CurrentApparelPolicy?.label,
            food = pawn.foodRestriction?.CurrentFoodPolicy?.label,
            timetable = pawn.timetable?.times.Select((t, hour) => (t, hour)).ToDictionary(p => $"hour {p.hour}", p => p.t.LabelCap.ToString()),
            self_tend = pawn.playerSettings.selfTend,
            medical = pawn.playerSettings.medCare.GetLabel().CapitalizeFirst(),
            response = pawn.playerSettings.hostilityResponse.GetLabel(),
        };
    }

    // What RimHUD shows, and reads each time it draws.
    private static object HudPawnNeeds(Pawn pawn)
    {
        return new
        {
            position = pawn.Position.ToString(),
            job = pawn.CurJobDef?.defName,
            health = pawn.health.summaryHealth.SummaryHealthPercent,
            needs = pawn.needs.AllNeeds.ToDictionary(n => n.def.defName, n => n.CurLevel),
        };
    }

    /// <summary>
    /// Sets where this peer's player has RimHUD draw: "docked", in the inspect pane, as by default, or in a window that
    /// floats. Its tutorial, which covers the pane until the player has gone through it, is over then. Neither is saved.
    /// </summary>
    [DebugAction(Category, "Live: hud settings", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void HudSettings()
    {
        RequireInterface("A player's own settings are set from their interface");
        var docked = Flag(Request(), "docked");
        AccessTools.PropertySetter("RimHUD.Engine.Tutorial:IsComplete").Invoke(null, [true]);
        var setting = AccessTools.PropertyGetter("RimHUD.Configuration.Theme:DockedMode").Invoke(null, null);
        Traverse.Create(setting).Property("Value").SetValue(docked);
        Emit("hud_settings", new { docked });
    }

    /// <summary>Selects the named pawn "pawn" on this peer, so that RimHUD shows it from then on.</summary>
    [DebugAction(Category, "Live: hud watch", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void HudWatch()
    {
        RequireInterface("Select from the interface, like a player");
        var name = Str(Request(), "pawn");
        SelectAlone(NamedPawn(name));
        Emit("hud_watched", new { pawn = name, draws = _hudDraw });
    }

    /// <summary>
    /// Selects the named pawn "pawn" on this peer and clicks a control of RimHUD while RimHUD draws it: "Area", "Outfit",
    /// "Food" or "Timetable", as its layouts name them, or "SelfTend", "Medical" or "Response" in the pane's header. The
    /// menu that opens stays open for hud choose. Reports the menu's "options", and as "values" what the ones that change
    /// the pawn, which come first, set; for the timetable also the "hour" they set it for.
    /// </summary>
    [DebugAction(Category, "Live: hud click", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void HudClick()
    {
        RequireInterface("Click from the interface, like a player");
        var request = Request();
        var pawn = NamedPawn(Str(request, "pawn"));
        HookGui();
        guiEvents = 0;
        lastGuiError = null;
        if (_hudMenu != null)
        {
            Find.WindowStack.TryRemove(_hudMenu, doCloseSound: false);
            _hudMenu = null;
        }

        _hudCommand = null;
        _hudDrawn.Clear();
        _hudClicked = false;
        _hudFramesLeft = HudFrames;
        _hudPawn = pawn;
        SelectAlone(pawn);
        // RimHUD draws after this request is over.
        _hudRequestId = RequestId;
        _hudControl = Str(request, "control");
    }

    /// <summary>Chooses the option at "option" in the menu that hud click opened on this peer, as a click on it does.</summary>
    [DebugAction(Category, "Live: hud choose", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void HudChoose()
    {
        RequireInterface("Choose from the interface, like a player");
        Require((_hudMenu != null) && _hudMenu.IsOpen, "RimHUD's menu is not open");
        var menu = _hudMenu;
        _hudMenu = null;
        var option = HudOptions(menu)[Int(Request(), "option", 0)];
        Require(!option.Disabled, $"The option {option.Label} is disabled");
        option.Chosen(false, menu);
        Find.WindowStack.TryRemove(menu, doCloseSound: false);
        Emit("hud_chosen", new { option = option.Label });
    }

    private static List<FloatMenuOption> HudOptions(FloatMenu menu)
    {
        return Traverse.Create(menu).Field("options").GetValue<List<FloatMenuOption>>();
    }

    private static void HudWidgetStarts(object __instance)
    {
        _hudDraw++;
        if (_hudControl != null)
        {
            HudControlStarts(Traverse.Create(__instance).Property("Id").GetValue<string>());
        }
    }

    private static void HudHeaderStarts(MethodBase __originalMethod)
    {
        if (_hudControl != null)
        {
            HudControlStarts(HudHeader[__originalMethod.Name]);
        }
    }

    private static void HudControlStarts(string control)
    {
        _hudDrawn.Add(control);
        _hudDraws = control == _hudControl;
    }

    private static void HudClickButton(ref bool __result)
    {
        if (_hudDraws && !_hudClicked)
        {
            _hudClicked = true;
            __result = true;
        }
    }

    private static void HudClickDropdown(ref Widgets.DraggableResult __result)
    {
        if (_hudDraws && !_hudClicked)
        {
            _hudClicked = true;
            __result = Widgets.DraggableResult.Pressed;
        }
    }

    private static void HudControlEnds()
    {
        if (!_hudDraws)
        {
            return;
        }

        _hudDraws = false;
        if (_hudClicked)
        {
            ReportHudClick();
        }
    }

    // Gives up when RimHUD did not draw the control.
    private static void HudFrameEnds()
    {
        if ((_hudControl != null) && (--_hudFramesLeft <= 0))
        {
            ReportHudClick();
        }
    }

    private static void ReportHudClick()
    {
        var control = _hudControl;
        _hudControl = null;
        _hudDraws = false;
        _hudMenu = _hudClicked ? Find.WindowStack.WindowOfType<FloatMenu>() : null;
        string[] options = [];
        if (_hudMenu != null)
        {
            // The mouse of a test is somewhere else, and a menu closes when the mouse is far from it.
            _hudMenu.vanishIfMouseDistant = false;
            options = HudOptions(_hudMenu).Select(o => o.Label).ToArray();
        }

        var timetable = control == "Timetable";
        Emit("hud_clicked", new
        {
            control,
            clicked = _hudClicked,
            drawn = _hudDrawn.OrderBy(d => d, StringComparer.Ordinal).ToArray(),
            options,
            values = timetable ? DefDatabase<TimeAssignmentDef>.AllDefs.Select(d => d.LabelCap.ToString()).ToArray() : options,
            hour = timetable ? GenLocalDate.HourOfDay(_hudPawn) : -1,
        }, _hudRequestId);
    }

    // Every game gets every command, also those of its own player, from the server. A command runs at its timer.
    private static void RecordHudCommand(ScheduledCommand cmd)
    {
        if ((cmd.type == CommandType.Sync) && cmd.IsIssuedBySelf())
        {
            _hudCommand = Math.Max(_hudCommand ?? cmd.ticks, cmd.ticks);
        }
    }
}
