using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using RimWorld;
using Verse;

namespace LiveTests;

public static partial class Actions
{
    private static void RegisterPaste()
    {
        if (AccessTools.TypeByName("VNPE.Building_NutrientPasteTap") == null)
            return;

        Sync.RegisterSyncMethod(typeof(Actions), nameof(PasteLayout));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(FillPaste));
        StateGroups["paste"] = _ => PasteState();
        StateGroups["dripper"] = _ => AccessTools.Field(AccessTools.TypeByName("VNPE.NutrientPasteMod_Settings"),
            "nutrientPasteDripperThreshold").GetValue(null);
        ExactConditions["paste power"] = _ => () => new[] { "vat", "outlet" }
            .All(name => NamedThing(name).TryGetComp<CompPowerTrader>().PowerOn);
    }

    [DebugAction(Category, "Live: paste layout", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void PasteLayoutRequest()
    {
        var request = Request();
        PasteLayout(Flag(request, "tap"), Flag(request, "hopper"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void PasteLayout(bool tap, bool hopper)
    {
        RequireSynchronized("Laying out the paste network must be synchronized");
        var map = Find.Maps.First();
        var center = SiteCenter(map);
        ClearSite(map, SiteAround(center));
        var outlet = SpawnOwned(tap ? "VNPE_NutrientPasteTap" : "NutrientPasteDispenser", center, map);
        var vat = SpawnOwned("VNPE_NutrientPasteVat", center + IntVec3.South * (tap ? 2 : 3), map);
        Named.ids["outlet"] = outlet.thingIDNumber;
        Named.ids["vat"] = vat.thingIDNumber;
        if (hopper)
        {
            var cell = center + IntVec3.East * 2;
            SpawnOwned("Hopper", cell, map);
            var rice = ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("RawRice"));
            rice.stackCount = 6;
            rice.SetForbidden(true, false);
            GenSpawn.Spawn(rice, cell, map);
        }

        SpawnOwned("Battery", center + IntVec3.West * 3, map).TryGetComp<CompPowerBattery>().SetStoredEnergyPct(1f);
        // The tap checks its room when drawn, even before the first tick of a paused layout.
        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        Emit("paste_layout", new { id = vat.thingIDNumber });
    }

    [DebugAction(Category, "Live: fill paste", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void FillPasteRequest() => FillPaste(Int(Request(), "amount", 0));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void FillPaste(int amount)
    {
        RequireSynchronized("Filling the paste vat must be synchronized");
        var vat = (ThingWithComps)NamedThing("vat");
        Call(CompOf(vat, "CompResourceStorage"), "AddResource", (float)amount);
        vat.GetComp<CompIngredients>().RegisterIngredient(DefDatabase<ThingDef>.GetNamed("RawCorn"));
        Emit("paste_filled", new { amount });
    }

    // Stored is the network's last tick. Read the actual vat separately so a stale balance cannot pass.
    private static float PasteBalance()
    {
        var resource = CompOf((ThingWithComps)NamedThing("outlet"), "CompResource");
        var net = AccessTools.Property(resource.GetType(), "PipeNet").GetValue(resource);
        return (float)AccessTools.Property(net.GetType(), "Stored").GetValue(net);
    }

    private static object PasteState()
    {
        var vat = (ThingWithComps)NamedThing("vat");
        var storage = CompOf(vat, "CompResourceStorage");
        var outlet = NamedThing("outlet");
        var cell = outlet.Position + IntVec3.East * 2;
        return new
        {
            balance = PasteBalance(),
            stored = AccessTools.Property(storage.GetType(), "AmountStored").GetValue(storage),
            ingredients = vat.GetComp<CompIngredients>().ingredients.Select(i => i.defName).ToArray(),
            rice = cell.GetThingList(vat.Map).Where(t => t.def.defName == "RawRice").Sum(t => t.stackCount),
            meals = vat.Map.listerThings.ThingsOfDef(ThingDefOf.MealNutrientPaste)
                .Where(t => t.Position.InHorDistOf(outlet.InteractionCell, 8)).OrderBy(t => t.thingIDNumber)
                .Select(t => new
                {
                    id = t.thingIDNumber, cell = t.Position.ToString(), count = t.stackCount,
                    ingredients = t.TryGetComp<CompIngredients>().ingredients.Select(i => i.defName).ToArray(),
                }).ToArray(),
        };
    }
}
