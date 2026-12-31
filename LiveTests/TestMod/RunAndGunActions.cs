using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using RimWorld;
using Verse;
using Verse.AI;

namespace LiveTests;

public static partial class Actions
{
    private static Pawn Gunner => (Pawn)NamedThing("gunner");

    private static void RegisterRunAndGun()
    {
        Sync.RegisterSyncMethod(typeof(Actions), nameof(MakeRange));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(PanicGunner));
        StateGroups["rag"] = _ =>
        {
            var pawn = Gunner;
            var target = NamedThing("scyther");
            var comp = pawn.AllComps.Single(c => c.GetType().FullName == "RunAndGun.CompRunAndGun");
            return new
            {
                fleeing = pawn.MentalStateDef == MentalStateDefOf.PanicFlee,
                sharedRoll = pawn.MentalStateDef == MentalStateDefOf.PanicFlee && UsesGameRandom(),
                enabled = (bool)ReadPath(comp, "isEnabled"),
                drafted = pawn.Drafted, fire = pawn.drafter.FireAtWill,
                pawn.Position.x, pawn.Position.z, target = target.Position.ToString(),
                moving = pawn.pather.Moving, shots = pawn.records.GetValue(RecordDefOf.ShotsFired),
                aimed = (pawn.stances.curStance as Stance_Busy)?.focusTarg.Thing == target,
                stance = pawn.stances.curStance.GetType().Name,
            };
        };
        StopConditions["moving shot"] = _ =>
        {
            var pawn = Gunner;
            var start = pawn.Position;
            var shots = pawn.records.GetValue(RecordDefOf.ShotsFired);
            return () => pawn.Position != start && pawn.records.GetValue(RecordDefOf.ShotsFired) > shots;
        };
    }

    // With default settings every fleeing pawn enables firing. That alone would also pass
    // with the mod's wall-clock seed, which can split peers at intermediate percentages.
    // Probe the same roll in an isolated stream and check that it consumes a game draw.
    private static bool UsesGameRandom()
    {
        Rand.PushState(42);
        try
        {
            Rand.Range(1, 100);
            var expected = Rand.Int;
            Rand.Seed = 42;
            AccessTools.Method("RunAndGun.Harmony.MentalStateHandler_TryStartMentalState:shouldRunAndGun").Invoke(null, null);
            return Rand.Int == expected;
        }
        finally
        {
            Rand.PopState();
        }
    }

    [DebugAction(Category, "Live: rag panic", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void RagPanic()
    {
        PanicGunner();
        Emit("panic", new { });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void PanicGunner()
    {
        RequireSynchronized("Start panic on both peers");
        Gunner.mindState.mentalStateHandler.TryStartMentalState(MentalStateDefOf.PanicFlee, forced: true);
    }

    [DebugAction(Category, "Live: rag range", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void RagRange()
    {
        MakeRange();
        Emit("range", new { });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void MakeRange()
    {
        RequireSynchronized("Make the firing range on both peers");
        var pawn = Gunner;
        var map = pawn.Map;
        // Keep the whole lane clear so the pawn can shoot the same target from either end.
        var start = GenRadial.RadialCellsAround(map.Center, 65, true).FirstOrDefault(c =>
            CellRect.FromLimits(c, c + new IntVec3(20, 0, 10)).Cells.All(p =>
                p.Standable(map) && !p.Fogged(map) && p.GetEdifice(map) == null && p.GetFirstPawn(map) == null));
        Require(start != default, "No clear 21 by 11 firing lane near the map center");
        pawn.Position = start;
        pawn.Notify_Teleported();
        var target = PawnGenerator.GeneratePawn(PawnKindDefOf.Mech_Scyther, Faction.OfMechanoids);
        GenSpawn.Spawn(target, start + new IntVec3(10, 0, 10), map);
        target.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, 3000), JobCondition.InterruptForced);
        Named.ids["scyther"] = target.thingIDNumber;
    }

    [DebugAction(Category, "Live: rag move", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void RagMove()
    {
        RequireInterface("Order the gunner from the client");
        Gunner.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, Gunner.Position + IntVec3.East * 20));
        Emit("moving", new { });
    }
}
