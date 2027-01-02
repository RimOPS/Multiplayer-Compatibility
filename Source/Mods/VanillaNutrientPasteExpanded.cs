using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Nutrient Paste Expanded by Oskar Potocki, Kikohi</summary>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaNutrientPasteExpanded"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2920385763"/>
    [MpCompatFor("VanillaExpanded.VNutrientE")]
    public class VanillaNutrientPasteExpanded
    {
        public VanillaNutrientPasteExpanded(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(LatePatch);

            // The bedside dripper reads this setting on each rare tick before drawing a meal.
            const string threshold = "nutrientPasteDripperThreshold";
            var settings = AccessTools.TypeByName("VNPE.NutrientPasteMod_Settings");
            SyncedModSettings.Register(mod, AccessTools.TypeByName("VNPE.NutrientPasteMod"),
            [
                new SyncedModSettings.Setting<float>(threshold,
                    AccessTools.StaticFieldRefAccess<float>(AccessTools.DeclaredField(settings, threshold))),
            ]);

            // Drop 5/10/20 meals
            MpCompat.RegisterLambdaDelegate("VNPE.Building_NutrientPasteDispenser_GetGizmos", "Postfix", 0, 1, 2);
        }

        private static void LatePatch()
        {
            // Drop 5/10/20 meals
            MpCompat.RegisterLambdaMethod("VNPE.Building_NutrientPasteTap", "GetGizmos", 0, 1, 2);

            // Drain
            MpCompat.RegisterLambdaMethod("VNPE.CompRegisterIngredients", "CompGetGizmosExtra", 0);
        }
    }
}