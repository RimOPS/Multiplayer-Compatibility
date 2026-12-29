using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Animals Expanded - Endangered by Oskar Potocki, Sarg Bjornson, Erin, Taranchuk</summary>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaAnimalsExpanded-Endangered"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2366589898"/>
    [MpCompatFor("VanillaExpanded.VAEEndAndExt")]
    class VanillaAnimalsEndangered
    {
        private static AccessTools.FieldRef<object, Pawn> animalField;

        public VanillaAnimalsEndangered(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("VanillaAnimalsExpandedEndangered.Pawn_GetGizmos_Patch");

            // Confirm that the animal is released to the wild (1)
            MP.RegisterSyncDelegateLambda(type, "Postfix", 1);

            // The confirmation doesn't stop the game in multiplayer, so by the answer the animal may have left the map or died,
            // and the mod's method would throw. The check comes before Multiplayer's prefix, which could not send such an animal.
            var confirm = MpMethodUtil.GetLambda(type, "Postfix", lambdaOrdinal: 1);
            animalField = AccessTools.FieldRefAccess<Pawn>(confirm.DeclaringType, "__instance");
            MpCompat.harmony.Patch(confirm,
                prefix: new HarmonyMethod(typeof(VanillaAnimalsEndangered), nameof(IsOnMap)) { priority = Priority.First + 2 });
        }

        private static bool IsOnMap(object __instance) => animalField(__instance) is { Spawned: true };
    }
}
