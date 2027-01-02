using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using RimWorld;
using UnityEngine;
using Verse;

namespace LiveTests;

// Common Sense: the unload button it adds to the rows of the vanilla Gear tab, and cooks who take every ingredient into
// their inventory before they walk to the stove.
public static partial class Actions
{
    private const string GearWorker = "worker";

    private const string GearStove = "stove";

    private const string GearZoneLabel = "Live gear stockpile";

    // What the worker took into its inventory on this peer since the last layout, in order.
    private static readonly List<object> _pickupLog = [];

    // The row whose button this peer presses, or only looks at, the next time the Gear tab draws it.
    private static Thing _gearRow;
    private static Texture2D _gearIcon;
    private static Texture2D _unloadIcon;
    private static Texture2D _cancelUnloadIcon;
    private static string _gearRequestId;
    private static string _gearShown;
    private static bool _gearRowDrawing;
    private static bool _gearPressed;

    private static void RegisterCommonSense()
    {
        // The gear tab's button belongs to the mod; without it there is nothing to patch.
        if (AccessTools.TypeByName("CommonSense.CompUnloadChecker") == null)
        {
            return;
        }

        Sync.RegisterSyncMethod(typeof(Actions), nameof(GearLayout));
        StateGroups["gear"] = _ => GearState();
        StateGroups["site_items"] = _ => SiteItemsState();
        StateGroups["pickup_log"] = _ => _pickupLog.ToArray();
        StateGroups["common_sense_settings"] = _ => CommonSenseSettings();
        RegisterGearWaits();
        GuiHarmony.Patch(AccessTools.Method("CommonSense.Utility:DrawThingRow"),
            prefix: new HarmonyMethod(typeof(Actions), nameof(GearRowStarts)),
            finalizer: new HarmonyMethod(typeof(Actions), nameof(GearRowEnds)));
        GuiHarmony.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonImage),
                [typeof(Rect), typeof(Texture2D), typeof(Color), typeof(Color), typeof(bool), typeof(string)]),
            postfix: new HarmonyMethod(typeof(Actions), nameof(PressGearIcon)));
        GuiHarmony.Patch(AccessTools.Method(typeof(ThingOwner<Thing>), nameof(ThingOwner<Thing>.TryAdd), [typeof(Thing), typeof(bool)]),
            postfix: new HarmonyMethod(typeof(Actions), nameof(NotePickup)));
    }

    private static void RegisterGearWaits()
    {
        // The worker has at least "stacks" stacks in its inventory.
        ExactConditions["inventory"] = request =>
        {
            var held = NamedPawn(GearWorker).inventory.innerContainer;
            var stacks = Int(request, "stacks", 1);
            return () => held.Count >= stacks;
        };
        // Every one of "names", things the worker has now, lies on the map without a mark.
        ExactConditions["unloaded"] = request =>
        {
            var things = Names(request.GetProperty("names")).Select(NamedThing).ToList();
            return () => things.All(t => t.Spawned && !MarkedToUnload(t));
        };
        // At least "count" of "def" lie on the map, and the worker's hands and inventory are empty.
        ExactConditions["made"] = request =>
        {
            var worker = NamedPawn(GearWorker);
            var def = DefDatabase<ThingDef>.GetNamed(Str(request, "def"));
            var count = Int(request, "count", 1);
            // Looked up each time: before the first one is made, the game hands out a list that stays empty.
            return () => worker.Map.listerThings.ThingsOfDef(def).Sum(t => t.stackCount) >= count
                && worker.carryTracker.CarriedThing == null && worker.inventory.innerContainer.Count == 0;
        };
    }

    /// <summary>
    /// Lays out a Common Sense case on every peer, on cleared ground near the first map's centre: a new colonist
    /// "worker" who can do any work, drafted, as all other colonists are. With "gear" it wears a parka, "jacket", holds a
    /// knife, "knife", and has 20 wood, "wood", in its inventory, and a stockpile east of it takes these. With "cook" it
    /// only cooks, and a fuelled stove, "stove", stands north of it. "items" are laid around it, each {"name", "def",
    /// "count", "dx", "dz"} from the worker.
    /// </summary>
    [DebugAction(Category, "Live: gear layout", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void GearLayoutRequest()
    {
        var request = Request();
        var items = request.TryGetProperty("items", out var list) ? list.GetRawText() : "[]";
        GearLayout(Flag(request, "gear"), Flag(request, "cook"), items);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void GearLayout(bool gear, bool cook, string itemsJson)
    {
        RequireSynchronized("Laying out a case must be synchronized");
        var map = Find.Maps.First();
        var center = SiteCenter(map);
        if (Named.ids.ContainsKey(GearWorker) && NamedThing(GearWorker) is { Destroyed: false } old)
        {
            old.Destroy();
        }

        foreach (var zone in map.zoneManager.AllZones.OfType<Zone_Stockpile>().ToList())
        {
            zone.Delete();
        }

        ClearSite(map, SiteAround(center));
        // A cook takes food from anywhere on the map, and an earlier case's cook may have dropped some off the site.
        foreach (var food in map.listerThings.AllThings
            .Where(t => t.def.IsNutritionGivingIngestible && t.def.category == ThingCategory.Item).ToList())
        {
            food.Destroy();
        }

        var worker = NewGearWorker(cook);
        GenSpawn.Spawn(worker, center, map);
        Named.ids[GearWorker] = worker.thingIDNumber;
        if (gear)
        {
            GiveGear(worker);
            AddGearStockpile(map, center);
        }

        if (cook)
        {
            var stove = SpawnOwned("FueledStove", center + new IntVec3(0, 0, 3), map);
            stove.TryGetComp<CompRefuelable>().Refuel(50f);
            Named.ids[GearStove] = stove.thingIDNumber;
        }

        using var items = JsonDocument.Parse(itemsJson);
        foreach (var item in items.RootElement.EnumerateArray())
        {
            Place(Str(item, "name"), Str(item, "def"), center + new IntVec3(Int(item, "dx", 0), 0, Int(item, "dz", 0)), map, null,
                Int(item, "count", 1));
        }

        foreach (var colonist in map.mapPawns.FreeColonistsSpawned.ToList())
        {
            colonist.drafter.Drafted = true;
        }

        _pickupLog.Clear();
        // A tab that was not drawn in an earlier case must not press its button in this one.
        _gearRow = null;
        Emit("gear_layout", new { center = center.ToString(), worker = worker.thingIDNumber });
    }

    // Nothing about the colonist is left to chance that decides what it can do, or how fast.
    private static Pawn NewGearWorker(bool cook)
    {
        var worker = NewDrinker();
        worker.apparel.DestroyAll();
        worker.equipment.DestroyAllEquipment();
        worker.inventory.DestroyAll();
        worker.needs.rest.CurLevel = 1f;
        worker.needs.food.CurLevel = 1f;
        worker.needs.joy.CurLevel = 1f;
        worker.workSettings.EnableAndInitialize();
        foreach (var type in DefDatabase<WorkTypeDef>.AllDefs)
        {
            worker.workSettings.SetPriority(type, cook && type.defName == "Cooking" ? 1 : 0);
        }

        for (var hour = 0; hour < GenDate.HoursPerDay; hour++)
        {
            worker.timetable.SetAssignment(hour, TimeAssignmentDefOf.Work);
        }

        return worker;
    }

    // Worn and held things are put on directly, as a colonist does, so Common Sense has not seen them in an inventory.
    private static void GiveGear(Pawn worker)
    {
        var parka = DefDatabase<ThingDef>.GetNamed("Apparel_Parka");
        var jacket = (Apparel)ThingMaker.MakeThing(parka, ThingDefOf.Cloth);
        worker.apparel.Wear(jacket);
        Named.ids["jacket"] = jacket.thingIDNumber;
        var knife = (ThingWithComps)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("MeleeWeapon_Knife"), ThingDefOf.Steel);
        worker.equipment.AddEquipment(knife);
        Named.ids["knife"] = knife.thingIDNumber;
        var wood = ThingMaker.MakeThing(ThingDefOf.WoodLog);
        wood.stackCount = 20;
        Require(worker.inventory.innerContainer.TryAdd(wood), "The worker has no room for the wood");
        Named.ids["wood"] = wood.thingIDNumber;
    }

    private static void AddGearStockpile(Map map, IntVec3 center)
    {
        var stockpile = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager) { label = GearZoneLabel };
        stockpile.settings.filter.SetAllowAll(null);
        stockpile.settings.Priority = StoragePriority.Critical;
        map.zoneManager.RegisterZone(stockpile);
        foreach (var cell in new CellRect(center.x + 8, center.z - 1, 3, 3))
        {
            stockpile.AddCell(cell);
        }
    }

    /// <summary>
    /// Opens the Gear tab of the worker on this peer and presses the button that Common Sense adds to the row of the named
    /// thing "thing", as a click on it does: "button" is "unload" or "cancel". Without "button" the row is only drawn.
    /// Answers once the row was drawn, with the button it "shown" and whether that was "pressed".
    /// </summary>
    [DebugAction(Category, "Live: gear button", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void GearButton()
    {
        RequireInterface("Press a button from the interface, like a player");
        var request = Request();
        var thing = NamedThing(Str(request, "thing"));
        Require(thing != null, $"{Str(request, "thing")} is gone");
        _unloadIcon = GearTexture("texUnloadThing");
        _cancelUnloadIcon = GearTexture("texUnloadThingCancel");
        _gearIcon = Str(request, "button") switch
        {
            null => null,
            "unload" => _unloadIcon,
            "cancel" => _cancelUnloadIcon,
            var other => throw new InvalidOperationException($"\"button\" is unload or cancel, not {other}"),
        };
        SelectOnly(NamedThing(GearWorker));
        Require(InspectPaneUtility.OpenTab(typeof(ITab_Pawn_Gear)) != null, "The worker has no Gear tab");
        HookGui();
        guiEvents = 0;
        _gearRow = thing;
        _gearShown = null;
        _gearPressed = false;
        // The tab draws after this request is over.
        _gearRequestId = RequestId;
    }

    private static Texture2D GearTexture(string field)
    {
        return (Texture2D)AccessTools.Field("CommonSense.Utility:" + field).GetValue(null);
    }

    private static void GearRowStarts(Thing thing)
    {
        _gearRowDrawing = _gearRow != null && ReferenceEquals(thing, _gearRow);
    }

    private static void PressGearIcon(Texture2D tex, ref bool __result)
    {
        if (!_gearRowDrawing || (tex != _unloadIcon && tex != _cancelUnloadIcon))
        {
            return;
        }

        _gearShown = tex == _unloadIcon ? "unload" : "cancel";
        if (tex == _gearIcon)
        {
            _gearPressed = true;
            __result = true;
        }
    }

    private static void GearRowEnds()
    {
        if (!_gearRowDrawing)
        {
            return;
        }

        _gearRowDrawing = false;
        _gearRow = null;
        Emit("gear_button", new { shown = _gearShown, pressed = _gearPressed }, _gearRequestId);
    }

    /// <summary>
    /// Adds a bill of "recipe" to the stove from this peer's interface, as pasting a copied one does: made "count" times,
    /// by the worker only, with no other ingredients than "only", thing defs, and dropped on the floor.
    /// </summary>
    [DebugAction(Category, "Live: paste bill", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void PasteBill()
    {
        RequireInterface("Paste a bill from the interface, like a player");
        var request = Request();
        var recipe = DefDatabase<RecipeDef>.GetNamed(Str(request, "recipe"));
        var bill = (Bill_Production)recipe.MakeNewBill();
        bill.repeatMode = BillRepeatModeDefOf.RepeatCount;
        bill.repeatCount = Int(request, "count", 1);
        bill.SetStoreMode(BillStoreModeDefOf.DropOnFloor);
        bill.SetPawnRestriction(NamedPawn(GearWorker));
        bill.ingredientFilter.SetDisallowAll();
        foreach (var only in Names(request.GetProperty("only")))
        {
            bill.ingredientFilter.SetAllow(DefDatabase<ThingDef>.GetNamed(only), true);
        }

        ((IBillGiver)NamedThing(GearStove)).BillStack.AddBill(bill);
        Emit("bill_pasted", new { recipe = recipe.defName, count = bill.repeatCount });
    }

    private static void NotePickup(ThingOwner<Thing> __instance, bool __result, Thing item)
    {
        if (__result && __instance.Owner is Pawn_InventoryTracker { pawn: { } pawn } && Current.ProgramState == ProgramState.Playing
            && Named.ids.TryGetValue(GearWorker, out var id) && pawn.thingIDNumber == id)
        {
            _pickupLog.Add(new
            {
                tick = Find.TickManager.TicksGame, id = item.thingIDNumber, def = item.def.defName, count = item.stackCount,
                held = __instance.Count,
            });
        }
    }

    private static ThingComp UnloadChecker(Thing thing)
    {
        return (thing as ThingWithComps)?.AllComps.FirstOrDefault(c => c.GetType().FullName == "CommonSense.CompUnloadChecker");
    }

    private static bool MarkedToUnload(Thing thing)
    {
        return UnloadChecker(thing) is { } checker && (bool)AccessTools.Field(checker.GetType(), "ShouldUnload").GetValue(checker);
    }

    // Everything the worker wears, holds, carries and has in its inventory, and which of it is marked to unload.
    private static object GearState()
    {
        var worker = NamedPawn(GearWorker);
        return new
        {
            worker.Drafted,
            worn = worker.apparel.WornApparel.Select(Gear).ToArray(),
            equipped = worker.equipment.AllEquipmentListForReading.Select(Gear).ToArray(),
            inventory = worker.inventory.innerContainer.Select(Gear).ToArray(),
            carried = worker.carryTracker.CarriedThing is { } carried ? Gear(carried) : null,
        };
    }

    // The values this peer's game runs by: all the mod's switches and numbers.
    private static object CommonSenseSettings()
    {
        return AccessTools.GetDeclaredFields(AccessTools.TypeByName("CommonSense.Settings"))
            .Where(f => f.IsStatic && (f.FieldType == typeof(bool) || f.FieldType == typeof(int)))
            .ToDictionary(f => f.Name, f => f.GetValue(null));
    }

    // Every item on the site and off it that the case could have made or moved: all that is not forbidden.
    private static object SiteItemsState()
    {
        return Find.Maps.First().listerThings.AllThings
            .Where(t => t.def.category == ThingCategory.Item && t.Spawned && !t.IsForbidden(Faction.OfPlayer))
            .OrderBy(t => t.thingIDNumber).Select(Gear).ToArray();
    }

    private static object Gear(Thing thing)
    {
        var checker = UnloadChecker(thing);
        return new
        {
            thing = ThingName(thing), def = thing.def.defName, count = thing.stackCount,
            cell = thing.Spawned ? thing.Position.ToString() : null, marked = MarkedToUnload(thing),
            // Only a checker the game has: looking at an item must not make one on this peer alone.
            checker = checker != null,
            was_in_inventory = checker != null && (bool)AccessTools.Field(checker.GetType(), "WasInInventory").GetValue(checker),
            ingredients = thing.TryGetComp<CompIngredients>()?.ingredients.Select(i => i.defName).ToArray(),
        };
    }
}
