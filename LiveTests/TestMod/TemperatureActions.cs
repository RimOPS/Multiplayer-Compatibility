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
    private static void RegisterTemperature()
    {
        if (AccessTools.TypeByName("VanillaTemperatureExpanded.Buildings.Building_AcControlUnit") == null)
            return;

        Sync.RegisterSyncMethod(typeof(Actions), nameof(TemperatureLayout));
        ExactConditions["ac ready"] = _ => () => NamedThing("controller").GetGizmos().OfType<Command_Action>()
            .Any(c => LabelMatches("CommandResetTemp", c.Label));
        StateGroups["proxy_heat"] = _ => ProxyHeatState();
        StateGroups["ac"] = _ => TemperatureState();
    }

    [DebugAction(Category, "Live: temperature layout", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void TemperatureLayoutRequest() => TemperatureLayout();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void TemperatureLayout()
    {
        RequireSynchronized("The AC layout must be synchronized");
        var map = Find.Maps.First();
        var center = SiteCenter(map);
        ClearSite(map, SiteAround(center));
        IntVec3 At(int x, int z) => center + new IntVec3(x, 0, z);

        var battery = SpawnOwned("Battery", At(0, -3), map).TryGetComp<CompPowerBattery>();
        battery.AddEnergy(500f);
        SpawnOwned("PowerConduit", At(0, -1), map);
        for (var x = -3; x <= 3; x++)
            SpawnOwned("VTE_AirDuct", At(x, 0), map);
        SpawnOwned("VTE_ACCompressor", At(-3, 1), map);
        Named.ids["controller"] = SpawnOwned("VTE_ACControlUnit", At(-1, 1), map).thingIDNumber;
        Named.ids["first"] = SpawnOwned("VTE_ACUnit", At(1, 1), map).thingIDNumber;
        Named.ids["second"] = SpawnOwned("VTE_ACUnit", At(3, 1), map).thingIDNumber;
        Emit("temperature_layout", new { cell = center.ToString() });
    }

    // The window orders heat sources by def index. Its first slider changes the first source's radius.
    private static object ProxyHeatState()
    {
        var settings = AccessTools.Field("ProxyHeat.ProxyHeatMod:settings").GetValue(null);
        var rows = (System.Collections.IDictionary)AccessTools.Field(settings.GetType(), "compTempData").GetValue(settings);
        var def = DefDatabase<ThingDef>.AllDefs.Where(d => rows.Contains(d.defName)).OrderBy(d => d.index).First();
        var props = def.comps.Single(c => c.GetType().FullName == "ProxyHeat.CompProperties_TemperatureSource");
        bool Flag(string name) => (bool)AccessTools.Field(settings.GetType(), name).GetValue(settings);
        float? Temperature(string name) => (float?)AccessTools.Field(props.GetType(), name).GetValue(props);
        return new
        {
            enabled = Flag("enableProxyHeat"),
            indoors = Flag("enableProxyHeatEffectIndoors"),
            plants = Flag("allowPlantGrowthInsideProxyHeatEffectRadius"),
            disabled = (bool)AccessTools.Field(props.GetType(), "disabled").GetValue(props),
            // The window skips the sliders for unset limits.
            temperature = Temperature("minTemperature") ?? Temperature("maxTemperature") ?? Temperature("tempOutcome"),
            source = def.defName,
            radius = (float)AccessTools.Field(props.GetType(), "radius").GetValue(props),
        };
    }

    private static object TemperatureState()
    {
        var controller = NamedThing("controller");
        object Unit(string name)
        {
            var control = NamedThing(name).TryGetComp<CompTempControl>();
            return new
            {
                target = control.TargetTemperature,
                independent = (bool)AccessTools.Field(control.GetType(), "IndependentTemp").GetValue(control),
            };
        }

        return new
        {
            network = (float)AccessTools.Field(controller.GetType(), "TargetNetworkTemperature").GetValue(controller),
            ambient = controller.AmbientTemperature,
            first = Unit("first"),
            second = Unit("second"),
        };
    }

    [DebugAction(Category, "Live: temperature button", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void TemperatureButton()
    {
        RequireInterface("Use the temperature button from the interface");
        var request = Request();
        var thing = NamedThing(Str(request, "thing"));
        var degrees = Int(request, "degrees", 0);
        var label = (degrees > 0 ? "+" : "") + ((float)degrees).ToStringTemperatureOffset("F0");
        var buttons = thing.GetGizmos().OfType<Command_Action>().ToList();
        var button = buttons.SingleOrDefault(c => c.Label == label);
        Require(button != null, $"Expected {label} on {thing}, found {string.Join(", ", buttons.Select(c => c.Label))}");
        Require(!button.Disabled, button.disabledReason);
        button.action();
        Emit("temperature_pressed", new { label });
    }
}
