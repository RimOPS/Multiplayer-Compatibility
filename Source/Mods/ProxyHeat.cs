using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace Multiplayer.Compat;

// Vanilla Temperature Expanded bundles Proxy Heat. Its switches affect pawns and plant growth, and its
// per-building settings are copied to the defs used by the active colony.
internal static class ProxyHeat
{
    public static void Register(ModContentPack mod)
    {
        // Startup populates the heat source table from loaded defs, even on a fresh install with no settings file.
        RuntimeHelpers.RunClassConstructor(AccessTools.TypeByName("ProxyHeat.Startup").TypeHandle);
        var type = AccessTools.TypeByName("ProxyHeat.ProxyHeatMod");
        var settings = AccessTools.DeclaredField(type, "settings").GetValue(null);
        var rows = AccessTools.FieldRefAccess<object, IDictionary>(AccessTools.DeclaredField(settings.GetType(), "compTempData"));
        var data = AccessTools.TypeByName("ProxyHeat.CompTempData");
        var apply = AccessTools.MethodDelegate<Action>(AccessTools.DeclaredMethod(type, "ApplySettings"));

        SyncedModSettings.Setting Flag(string name)
        {
            var field = AccessTools.FieldRefAccess<object, bool>(AccessTools.DeclaredField(settings.GetType(), name));
            return new SyncedModSettings.Setting<bool>(name, () => ref field(settings));
        }

        var fields = new List<SyncedModSettings.Setting>
        {
            Flag("enableProxyHeat"),
            Flag("enableProxyHeatEffectIndoors"),
            Flag("allowPlantGrowthInsideProxyHeatEffectRadius"),
        };

        var enabled = AccessTools.FieldRefAccess<object, bool>(AccessTools.DeclaredField(data, "enabled"));
        var radius = AccessTools.FieldRefAccess<object, float>(AccessTools.DeclaredField(data, "radius"));
        // Reset replaces the dictionary and every row. Resolve them at each access, including after a reset.
        // Use the defaults for the loaded defs. A personal file can still contain rows for removed mods.
        var defaults = (IDictionary)AccessTools.DeclaredField(settings.GetType(), "compTempDataReset").GetValue(settings);
        foreach (var key in defaults.Keys.Cast<string>().OrderBy(k => k, StringComparer.Ordinal))
        {
            object Row() => rows(settings)[key];
            fields.Add(new SyncedModSettings.Setting<bool>(key + ".enabled", () => ref enabled(Row())));
            fields.Add(new SyncedModSettings.Setting<float>(key + ".radius", () => ref radius(Row())));
            foreach (var name in new[] { "minTemperature", "maxTemperature", "tempOutcome" })
            {
                var field = AccessTools.FieldRefAccess<object, float?>(AccessTools.DeclaredField(data, name));
                fields.Add(new Temperature(key + "." + name, () => ref field(Row())));
            }
        }

        SyncedModSettings.Register(mod, type, fields.ToArray(), installedChanged: apply);
    }

    // An unset limit and a limit of zero have different effects.
    private sealed class Temperature(string name, AccessTools.FieldRef<float?> field) : SyncedModSettings.Setting(name)
    {
        public override object Read() => field();
        public override void Write(object value) => field() = (float?)value;
        public override bool Holds(object value) => field() == (float?)value;
        public override string ToText(object value) => ((float?)value)?.ToString(CultureInfo.InvariantCulture) ?? "none";

        public override bool TryParse(string text, out object value)
        {
            value = null;
            if (text == "none")
                return true;
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !float.IsFinite(number))
                return false;
            value = number;
            return true;
        }
    }
}
