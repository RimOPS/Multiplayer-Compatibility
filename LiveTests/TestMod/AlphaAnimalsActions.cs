using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using Verse;

namespace LiveTests;

public static partial class Actions
{
    [DebugAction(Category, "Live: spawn aerofleet", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void AerofleetRequest() => SpawnAerofleet();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SpawnAerofleet()
    {
        RequireSynchronized("The colony must get the same Aerofleet in both games");
        var map = Find.Maps.First();
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDef.Named("AA_Aerofleet"), Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false, fixedBiologicalAge: 2));
        GenSpawn.Spawn(pawn, SiteCenter(map), map);
        Named.ids.Add("aerofleet", pawn.thingIDNumber);
        Emit("spawned", new { id = pawn.thingIDNumber });
    }

    private static object AerofleetState()
    {
        var pawn = (Pawn)NamedThing("aerofleet");
        var product = pawn.AllComps.OfType<CompHasGatherableBodyResource>().Single(c => c.GetType().Name == "CompAnimalProduct");
        return new
        {
            kind = pawn.kindDef.defName, pawn.Spawned, pawn.Dead, position = pawn.Position.ToString(),
            age = pawn.ageTracker.AgeBiologicalTicks, gel = product.Fullness,
            fission = Traverse.Create(pawn.AllComps.Single(c => c.GetType().Name == "CompAsexualReproduction"))
                .Field("asexualFissionCounter").GetValue<int>(),
            insectoids = ModLister.AnyModActiveNoSuffix(["OskarPotocki.VFE.Insectoid2"]),
        };
    }

    private static object AlphaOptions()
    {
        var events = Traverse.Create(AccessTools.TypeByName("AlphaBehavioursAndEvents.AlphaAnimalsEvents_Mod")).Field("settings");
        var animals = Traverse.Create(AccessTools.TypeByName("AlphaBehavioursAndEvents.AlphaAnimals_Mod")).Field("settings");
        var states = animals.Field("pawnSpawnStates").GetValue<Dictionary<string, bool>>();
        return new
        {
            events = AccessTools.GetDeclaredFields(events.GetValue().GetType())
                .Where(f => !f.IsStatic && f.FieldType == typeof(bool) && f.Name.StartsWith("flag"))
                .ToDictionary(f => f.Name, f => (bool)f.GetValue(events.GetValue())),
            rate = events.Field("alphaAnimalSpawnMultiplier").GetValue<float>(),
            vanilla = animals.Field("flagVanillaAnimals").GetValue<bool>(),
            disabled = states != null && states.TryGetValue("AA_Aerofleet", out var off) && off,
        };
    }
}
