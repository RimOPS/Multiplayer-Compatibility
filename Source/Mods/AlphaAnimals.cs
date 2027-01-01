using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Alpha Animals by Sarg Bjornson</summary>
    /// <see href="https://github.com/juanosarg/AlphaAnimals"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1541721856"/>
    /// contribution to Multiplayer Compatibility by Reshiram and Sokyran
    [MpCompatFor("sarg.alphaanimals")]
    class AlphaAnimals
    {
        #region Fields

        private static MethodBase unsafeMethod;

        #endregion

        #region Main patch

        public AlphaAnimals(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(LatePatch);

            #region MP unsafe method patching

            // Only apply if VFE-I2 is inactive.
            // Need to check for _steam due to RW bug when
            // running a workshop version while a local
            // copy of a mod is active.
            if (!ModLister.AnyModActiveNoSuffix(["OskarPotocki.VFE.Insectoid2"]))
            {
                unsafeMethod = AccessTools.DeclaredMethod("AlphaBehavioursAndEvents.BlackCocoon:Tick");

                // Make sure the method actually exists
                if (unsafeMethod != null)
                    MpCompat.harmony.Patch(AccessTools.DeclaredMethod("Multiplayer.Client.Extensions:PatchMeasure"),
                        prefix: new HarmonyMethod(DontPatchUnsafeMethods));
            }

            #endregion

            ShareWorldSettings(mod);
        }

        private static void ShareWorldSettings(ModContentPack mod)
        {
            var events = AccessTools.TypeByName("AlphaBehavioursAndEvents.AlphaAnimalsEvents_Mod");
            var animals = AccessTools.TypeByName("AlphaBehavioursAndEvents.AlphaAnimals_Mod");
            var general = AccessTools.StaticFieldRefAccess<object>(AccessTools.DeclaredField(events, "settings"));
            var spawns = AccessTools.StaticFieldRefAccess<object>(AccessTools.DeclaredField(animals, "settings"));

            // The alternate graphics option is personal. Events and wild animals affect the whole world.
            var settings = new List<SyncedModSettings.Setting>();
            foreach (var field in AccessTools.GetDeclaredFields(general().GetType())
                .Where(f => !f.IsStatic && f.FieldType == typeof(bool) && f.Name.StartsWith("flag", StringComparison.Ordinal)))
            {
                var value = AccessTools.FieldRefAccess<object, bool>(field);
                settings.Add(new SyncedModSettings.Setting<bool>(field.Name, () => ref value(general())));
            }

            const string rate = "alphaAnimalSpawnMultiplier", vanilla = "flagVanillaAnimals";
            var multiplier = AccessTools.FieldRefAccess<float>(general().GetType(), rate);
            var allowVanilla = AccessTools.FieldRefAccess<bool>(spawns().GetType(), vanilla);
            var states = AccessTools.FieldRefAccess<Dictionary<string, bool>>(spawns().GetType(), "pawnSpawnStates");
            settings.Add(new SyncedModSettings.Setting<float>(rate, () => ref multiplier(general()), valid: v => v >= 0.1f && v <= 5f));
            settings.Add(new SyncedModSettings.Setting<bool>(vanilla, () => ref allowVanilla(spawns())));
            settings.Add(new DisabledAnimals(() => ref states(spawns())));
            SyncedModSettings.RegisterShared(mod, events, settings.ToArray(), null, null, null).AddWindow(animals);
        }

        // Opening Spawn Toggles adds false entries for every available species. Only true entries block spawns.
        private sealed class DisabledAnimals(AccessTools.FieldRef<Dictionary<string, bool>> field)
            : SyncedModSettings.Setting("pawnSpawnStates")
        {
            public override object Read() =>
                (field() ?? []).Where(p => p.Value).Select(p => p.Key).OrderBy(n => n, StringComparer.Ordinal).ToArray();

            public override void Write(object value) => field() = ((string[])value).ToDictionary(n => n, _ => true);

            public override bool Holds(object value) => ((string[])Read()).SequenceEqual((string[])value);

            // Keep the empty list distinct from a missing save value. Def names cannot contain commas.
            public override string ToText(object value) => "+" + string.Join(",", (string[])value);

            public override bool TryParse(string text, out object value)
            {
                value = null;
                if (string.IsNullOrEmpty(text) || text[0] != '+')
                    return false;
                value = text.Substring(1).Split(',', StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
                return true;
            }
        }

        private static void LatePatch()
        {
            #region Gizmos

            {
                // Detonate.
                // Unused in 1.4 (code moved to Alpha Memes), so it could potentially
                // be removed in the future. Include a null method check.
                var method = AccessTools.DeclaredMethod($"AlphaBehavioursAndEvents.Pawn_Detonator:{nameof(Pawn.GetGizmos)}");
                if (method != null)
                    MP.RegisterSyncMethodLambda(method.DeclaringType, method.Name, 0);
            }

            #endregion
        }

        #endregion

        #region MP unsafe method patching

        private static bool DontPatchUnsafeMethods(MethodBase original)
        {
            // Multiplayer patches all ticking methods for any Thing
            // subtype. Alpha Animals uses methods from Vanilla
            // Factions Expanded - Insectoids 2, which (if that mod
            // is not loaded) will cause an exception when attempting
            // to patch that mod. We cannot patch VFE-I2 method
            // directly, as that is specifically the issue MP itself
            // is encountering, so we have to prevent MP from patching
            // that method to make sure that it can load correctly.
            return original != unsafeMethod;
        }

        #endregion
    }
}