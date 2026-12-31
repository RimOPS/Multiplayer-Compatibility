using System.Collections;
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
    private static Building_Storage DeepShelf => (Building_Storage)NamedThing("shelf");

    private static ThingComp DeepComp => DeepShelf.AllComps.Single(c => c.GetType().FullName == "LWM.DeepStorage.CompDeepStorage");

    [DebugAction(Category, "Live: stock deep shelf", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void StockDeepShelfRequest()
    {
        Request();
        StockDeepShelf();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void StockDeepShelf()
    {
        RequireSynchronized("Stocking the shelf must be synchronized");
        var shelf = DeepShelf;
        foreach (var (name, count) in new[] { ("steel", 13), ("wood", 7) })
        {
            var stack = NamedThing(name);
            stack.DeSpawn();
            stack.stackCount = count;
            GenSpawn.Spawn(stack, shelf.Position, shelf.Map);
            stack.SetForbidden(false, false);
        }
        Emit("shelf_stocked", new { });
    }

    private static int DeepLimit(ThingComp comp) => (int)AccessTools.Property(comp.GetType(), "MaxNumberStacks").GetValue(comp);

    // Reading through the mod's dialog helper would create the very settings being checked.
    private static int? BlueprintLimit()
    {
        if (!Named.ids.ContainsKey("plan")) return null;
        var plan = NamedThing("plan");
        var mapComp = plan.Map.GetComponent(AccessTools.TypeByName("LWM.DeepStorage.MapComponentDS"));
        var settings = (IDictionary)AccessTools.Field(mapComp.GetType(), "settingsForBlueprintsAndFrames").GetValue(mapComp);
        return settings[plan] is ThingComp comp ? DeepLimit(comp) : null;
    }

    private static object DeepShelfState()
    {
        var shelf = DeepShelf;
        var steel = NamedThing("steel");
        var wood = NamedThing("wood");
        Require(steel.Spawned && wood.Spawned && steel.Map == shelf.Map && wood.Map == shelf.Map,
            "Both stacks must still be on the shelf's map");
        var contents = shelf.AllSlotCells().SelectMany(c => shelf.Map.thingGrid.ThingsListAt(c))
            .Where(t => t.def.EverStorable(false)).ToList();
        return new
        {
            cell = shelf.Position.ToString(),
            stacks = contents.Count,
            steel = steel.Position.ToString(), steelCount = steel.stackCount, steelStored = contents.Contains(steel),
            wood = wood.Position.ToString(), woodCount = wood.stackCount, woodStored = contents.Contains(wood),
            group = ((IStorageGroupMember)shelf).Group?.RenamableLabel,
            members = ((IStorageGroupMember)shelf).Group?.MemberCount ?? 0,
            forbidden = wood.IsForbidden(Faction.OfPlayer),
            limit = DeepLimit(DeepComp), blueprintLimit = BlueprintLimit(),
        };
    }

    [DebugAction(Category, "Live: deep shelf", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void DeepShelfCommand()
    {
        RequireInterface("Use shelf controls from the interface");
        var command = Str(Request(), "command");
        var comp = command is "plan limit" or "plan reset"
            ? (ThingComp)AccessTools.Method("LWM.DeepStorage.DSStorageGroupUtility:GetOrTryMakeCompFrom")
                .Invoke(null, new object[] { NamedThing("plan") })
            : DeepComp;
        switch (command)
        {
            case "eject":
                var tab = DeepShelf.GetInspectTabs().Single(t => t.GetType().FullName == "LWM.DeepStorage.ITab_DeepStorage_Inventory");
                AccessTools.Method(tab.GetType(), "EjectTarget").Invoke(null, new object[] { NamedThing("steel") });
                break;
            case "forbid":
                NamedThing("wood").SetForbidden(true, false);
                break;
            case "plan limit":
            case "limit":
                AccessTools.Property(comp.GetType(), "MaxNumberStacks").SetValue(comp, 2);
                break;
            case "plan reset":
            case "reset":
                AccessTools.Method(comp.GetType(), "ResetSettings").Invoke(comp, null);
                break;
            case "rename":
            case "remove name":
                var type = AccessTools.TypeByName("LWM.DeepStorage.Dialog_CompSettings");
                var dialog = (Window)System.Activator.CreateInstance(type, DeepShelf);
                if (command == "rename")
                {
                    AccessTools.Field(type, "curName").SetValue(dialog, "Metals");
                    AccessTools.Method(type, "OnRenamed").Invoke(dialog, new object[] { "Metals" });
                }
                else
                    AccessTools.Method(type, "RemoveName").Invoke(dialog, null);
                break;
            default:
                throw new System.ArgumentException(command);
        }
        Emit("shelf_command", new { command });
    }
}
