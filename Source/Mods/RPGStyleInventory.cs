using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;
using RimWorld;

namespace Multiplayer.Compat
{
    /// <summary>RPG Style Inventory by Sandy</summary>
    /// <see href="https://github.com/SandyTheGreat/RPG-Style-Inventory"/>
    /// <see href="https://github.com/catgirlfighter/-1.0-RPG-Style-Inventory-V3.0-"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1561221991"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2478833213"/>
    [MpCompatFor("Sandy.RPGStyleInventory")]
    [MpCompatFor("Nykot.RPGStyleInventory")]
    [MpCompatFor("Sandy.RPGStyleInventory.avilmask.Revamped")]
    class RPGStyleInventory
    {
        private static Type tabType;
        private static AccessTools.FieldRef<ITab_Pawn_Gear, Pawn> cachedPawnField;

        public RPGStyleInventory(ModContentPack mod)
        {
            tabType = AccessTools.TypeByName("Sandy_Detailed_RPG_Inventory.Sandy_Detailed_RPG_GearTab");
            // Revamped versions act on the pawn the tab last drew, which a tab built by the sync worker does not have.
            if (AccessTools.DeclaredField(tabType, "cachedPawn") is { } cachedPawn)
                cachedPawnField = AccessTools.FieldRefAccess<ITab_Pawn_Gear, Pawn>(cachedPawn);

            MP.RegisterSyncWorker<ITab_Pawn_Gear>(SyncITab, tabType);

            // Original re-implemented InterfaceDrop/InterfaceIngest, but some stopped doing that.
            // Sync those methods if they're declared, but skip if they aren't since we don't want
            // to sync vanilla methods (which are already synced). On top of that, vanilla marked
            // InterfaceIngest as obsolete (use FoodUtility.IngestFromInventoryNow instead),
            // so avoid HugsLib warnings about patching obsolete methods.
            // Registered as Multiplayer registers the vanilla methods: Shift queues the order, and an order for a thing
            // that another player's order already used up is dropped.
            foreach (var methodName in new[] { "InterfaceDrop", "InterfaceIngest" })
            {
                var method = AccessTools.DeclaredMethod(tabType, methodName);
                if (method != null)
                {
                    MP.RegisterSyncMethod(method)
                        .SetContext(SyncContext.MapSelected | SyncContext.QueueOrder_Down)
                        .CancelIfAnyArgNull()
                        .CancelIfNoSelectedMapObjects();
                }
            }

            // Remove/add forced apparel
            if (mod.PackageId == "Sandy.RPGStyleInventory.avilmask.Revamped".ToLower())
            {
                foreach (var sync in MpCompat.RegisterLambdaDelegate(tabType, "PopupMenu", 0, 1))
                {
                    sync.CancelIfAnyFieldNull();
                }

                // The option to force adds the apparel to the forced list without looking whether it is there. That is
                // enough for one player, whose menu offers it only for apparel that is not forced. Two players can both
                // have that menu open, and the second mark would survive clearing the first.
                MpCompat.harmony.Patch(MpMethodUtil.GetLambda(tabType, "PopupMenu", lambdaOrdinal: 1),
                    prefix: new HarmonyMethod(typeof(RPGStyleInventory), nameof(SkipIfForced)));
            }
        }

        private static bool SkipIfForced(Pawn ___pawn, Apparel ___apparel)
        {
            return !___pawn.outfits.forcedHandler.ForcedApparel.Contains(___apparel);
        }

        private static void SyncITab(SyncWorker sync, ref ITab_Pawn_Gear gearITab)
        {
            if (sync.isWriting)
            {
                if (cachedPawnField != null)
                    sync.Write(cachedPawnField(gearITab) ?? Find.Selector.SingleSelectedThing as Pawn);
            }
            else
            {
                gearITab = Activator.CreateInstance(tabType) as ITab_Pawn_Gear;
                if (cachedPawnField != null)
                    cachedPawnField(gearITab) = sync.Read<Pawn>();
            }
        }
    }
}