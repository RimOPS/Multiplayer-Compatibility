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

// RPG Style Inventory: a colonist dressed for a case, and what they wear, hold, carry and are forced to wear.
public static partial class Actions
{
    private static void RegisterRpgGear()
    {
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DressColonist));
        StateGroups["gear"] = request => Names(request).ToDictionary(n => n, n => GearState(NamedPawn(n)));
        ExactConditions["on the ground"] = request =>
        {
            var names = Names(request.GetProperty("things")).ToList();
            return () => names.All(n => NamedThing(n) is { Spawned: true });
        };
    }

    /// <summary>
    /// Makes the player colonist "name" on every peer, near the first map's centre, with nothing but a shirt, trousers, a
    /// knife in hand and 20 steel in the inventory, named "name shirt", "name trousers", "name knife" and "name steel".
    /// 10 more steel, "name pile", lies forbidden under the colonist, so steel they drop joins it. For example {"name":
    /// "wearer"}.
    /// </summary>
    [DebugAction(Category, "Live: dress colonist", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void DressColonistRequest()
    {
        var name = Str(Request(), "name");
        Require((name != null) && !Named.ids.ContainsKey(name), $"{name ?? "A colonist without a name"} already exists");
        DressColonist(name);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void DressColonist(string name)
    {
        RequireSynchronized("Dressing a colonist must be synchronized");
        var map = Find.Maps[0];
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            canGeneratePawnRelations: false, validatorPostGear: p => !p.WorkTagIsDisabled(WorkTags.Violent)));
        pawn.needs.rest.CurLevel = 1f;
        pawn.needs.food.CurLevel = 1f;
        pawn.apparel.DestroyAll();
        pawn.equipment.DestroyAllEquipment();
        pawn.inventory.DestroyAll();
        var cell = GenRadial.RadialCellsAround(map.Center, 40, true)
            .Where(c => c.InBounds(map) && c.Standable(map) && !c.Fogged(map) && (c.GetFirstPawn(map) == null)
                && (c.GetFirstItem(map) == null) && map.reachability.CanReachColony(c))
            .DefaultIfEmpty(IntVec3.Invalid)
            .First();
        Require(cell.IsValid, $"No free cell near the map's centre for {name}");
        GenSpawn.Spawn(pawn, cell, map);
        Named.ids[name] = pawn.thingIDNumber;

        pawn.apparel.Wear((Apparel)MakeGear(name + " shirt", "Apparel_BasicShirt", 1));
        pawn.apparel.Wear((Apparel)MakeGear(name + " trousers", "Apparel_Pants", 1));
        pawn.equipment.AddEquipment((ThingWithComps)MakeGear(name + " knife", "MeleeWeapon_Knife", 1));
        Require(pawn.inventory.innerContainer.TryAdd(MakeGear(name + " steel", "Steel", 20), canMergeWithExistingStacks: false),
            $"{name} could not take the steel");
        var pile = GenSpawn.Spawn(MakeGear(name + " pile", "Steel", 10), cell, map);
        pile.SetForbidden(true, warnOnFail: false);
        Emit("dressed", new { name, id = pawn.thingIDNumber, cell = cell.ToString() });
    }

    private static Thing MakeGear(string name, string defName, int count)
    {
        var def = DefDatabase<ThingDef>.GetNamed(defName);
        var thing = ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def));
        thing.stackCount = count;
        Named.ids[name] = thing.thingIDNumber;
        return thing;
    }

    // "forced" is how often the forced list holds each thing: more than once, clearing the mark once leaves it forced.
    private static object GearState(Pawn pawn)
    {
        return new
        {
            worn = pawn.apparel.WornApparel.Select(ThingName).OrderBy(n => n, StringComparer.Ordinal).ToArray(),
            forced = pawn.outfits.forcedHandler.ForcedApparel.GroupBy(a => a == null ? "nothing" : ThingName(a))
                .OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            held = pawn.equipment.AllEquipmentListForReading.Select(ThingName).ToArray(),
            carried = pawn.inventory.innerContainer.ToDictionary(ThingName, t => t.stackCount),
            job = pawn.CurJobDef?.defName,
            queued = pawn.jobs.jobQueue.Select(j => $"{j.job.def.defName} {Target(j.job.targetA)}").ToArray(),
            under = pawn.Position.GetThingList(pawn.Map).Where(t => t.def.category == ThingCategory.Item)
                .ToDictionary(ThingName, t => t.stackCount),
        };
    }
}

/// <summary>
/// What a player clicks in RPG Style Inventory's gear tab, for the harness's gui action to call in a real OnGUI event
/// while the tab draws. Opening an item's menu and choosing from it are separate clicks, so two players can have the same
/// item's menu open at once.
/// </summary>
public static class RpgGearTabUi
{
    private const string GearTab = "Sandy_Detailed_RPG_Inventory.Sandy_Detailed_RPG_GearTab";

    // A right click on a worn or held item.
    public static void OpenMenu(Pawn pawn, Thing thing)
    {
        Open(pawn, thing, inventory: false);
    }

    // A right click on an item in the inventory.
    public static void OpenInventoryMenu(Pawn pawn, Thing thing)
    {
        Open(pawn, thing, inventory: true);
    }

    public static void ChooseForce(Pawn _)
    {
        Choose("ForcedApparel".Translate());
    }

    public static void ChooseClearForced(Pawn _)
    {
        // The label the mod writes for it.
        Choose($"{"ForcedApparel".Translate()}: {"ClearForcedApparel".Translate()}");
    }

    public static void ChooseDrop(Pawn _)
    {
        Choose("DropThing".Translate());
    }

    // The same click with Shift held, which queues an order after the current one. The game reads the keys from the event.
    public static void ChooseDropWithShift(Pawn _)
    {
        var drawing = Event.current;
        Event.current = new Event { type = EventType.MouseDown, button = 0, shift = true };
        try
        {
            if (!KeyBindingDefOf.QueueOrder.IsDownEvent)
            {
                throw new InvalidOperationException("Shift does not queue orders in this game's key settings");
            }

            Choose("DropThing".Translate());
        }
        finally
        {
            Event.current = drawing;
        }
    }

    // As the tab does: the menu is made by the open tab, for the pawn it last drew.
    private static void Open(Pawn pawn, Thing thing, bool inventory)
    {
        if (thing == null)
        {
            throw new InvalidOperationException("The item is gone");
        }

        if (OpenMenuWindow() is { } earlier)
        {
            throw new InvalidOperationException($"A menu is still open, with {Labels(OptionsOf(earlier))}");
        }

        var type = AccessTools.TypeByName(GearTab);
        var tab = pawn.GetInspectTabs().First(type.IsInstanceOfType);
        var options = (List<FloatMenuOption>)AccessTools.Method(type, "PopupMenu").Invoke(tab, [pawn, thing, inventory]);
        // The game closes a menu the mouse is far from, and a test has no mouse to keep near it.
        Find.WindowStack.Add(new FloatMenu(options) { vanishIfMouseDistant = false });
    }

    private static void Choose(string label)
    {
        var menu = OpenMenuWindow() ?? throw new InvalidOperationException("No item menu is open");
        try
        {
            var options = OptionsOf(menu);
            var option = options.FirstOrDefault(o => o.Label == label);
            if (option is not { Disabled: false })
            {
                throw new InvalidOperationException($"The item menu does not offer \"{label}\"; it offers {Labels(options)}");
            }

            option.Chosen(colonistOrdering: false, menu);
        }
        finally
        {
            Find.WindowStack.TryRemove(menu, doCloseSound: false);
        }
    }

    private static FloatMenu OpenMenuWindow()
    {
        return Find.WindowStack.WindowOfType<FloatMenu>();
    }

    private static List<FloatMenuOption> OptionsOf(FloatMenu menu)
    {
        return Traverse.Create(menu).Field("options").GetValue<List<FloatMenuOption>>();
    }

    private static string Labels(List<FloatMenuOption> options)
    {
        return string.Join(", ", options.Select(o => $"\"{o.Label}\""));
    }
}
