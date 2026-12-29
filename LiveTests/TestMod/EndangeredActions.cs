using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using RimWorld;
using Verse;

namespace LiveTests;

// Vanilla Animals Expanded - Endangered: a tame animal of the colony to release, or a hungry one that feeds itself. The
// layouts run as synchronized commands, so both peers start a case from the same state.
public static partial class Actions
{
    private const string TestAnimal = "animal";

    private const string RawFish = "AEXP_RawFish";

    private static void RegisterEndangered()
    {
        if (AccessTools.TypeByName("VanillaAnimalsExpandedEndangered.Pawn_GetGizmos_Patch") == null)
        {
            return;
        }

        Sync.RegisterSyncMethod(typeof(Actions), nameof(AnimalLayout));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(KillTestAnimal));
        StateGroups["release"] = _ => ReleaseState();
        StateGroups["animals"] = _ => AnimalsState();
        StopConditions["fish dug"] = _ =>
        {
            var map = Find.Maps.First();
            return () => map.listerThings.ThingsOfDef(ThingDef.Named(RawFish)).Any();
        };
    }

    /// <summary>
    /// Puts "animal", a new tame and rested one of the pawn kind "kind", on bare ground near the first map's centre on every
    /// peer, restricted to the home area and with "food" percent of its food. All other animals and raw fish are removed.
    /// Without a kind it only removes them.
    /// </summary>
    [DebugAction(Category, "Live: animal layout", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void AnimalLayoutRequest()
    {
        var request = Request();
        var kind = Str(request, "kind");
        Require(kind == null || DefDatabase<PawnKindDef>.GetNamedSilentFail(kind) != null, $"Unknown pawn kind {kind}");
        AnimalLayout(kind, Int(request, "food", 100));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void AnimalLayout(string kind, int food)
    {
        RequireSynchronized("Laying out a case must be synchronized");
        var map = Find.Maps.First();
        foreach (var old in map.mapPawns.AllPawnsSpawned.Where(p => p.IsAnimal).ToList())
        {
            old.Destroy();
        }

        foreach (var fish in map.listerThings.ThingsOfDef(ThingDef.Named(RawFish)).ToList())
        {
            fish.Destroy();
        }

        foreach (var letter in Find.LetterStack.LettersListForReading.ToList())
        {
            Find.LetterStack.RemoveLetter(letter);
        }

        Named.ids.Remove(TestAnimal);
        var center = SiteCenter(map);
        ClearSite(map, SiteAround(center));
        if (kind != null)
        {
            var animal = PawnGenerator.GeneratePawn(new PawnGenerationRequest(DefDatabase<PawnKindDef>.GetNamed(kind), Faction.OfPlayer,
                canGeneratePawnRelations: false));
            GenSpawn.Spawn(animal, center, map);
            animal.needs.food.CurLevelPercentage = food / 100f;
            animal.needs.rest.CurLevel = animal.needs.rest.MaxLevel;
            animal.playerSettings.AreaRestrictionInPawnCurrentMap = map.areaManager.Home;
            Named.ids[TestAnimal] = animal.thingIDNumber;
        }

        Emit("animal_layout", new { kind });
    }

    /// <summary>Kills "animal" on every peer.</summary>
    [DebugAction(Category, "Live: kill animal", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void KillTestAnimalRequest() => KillTestAnimal();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void KillTestAnimal()
    {
        RequireSynchronized("Killing must be synchronized");
        ((Pawn)NamedThing(TestAnimal)).Kill(null);
        Emit("animal_killed", new { });
    }

    /// <summary>Vanilla Expanded Framework's options for animal behaviours, as this peer's game has them now.</summary>
    [DebugAction(Category, "Live: animal options", allowedGameStates = AllowedGameStates.Playing)]
    public static void AnimalOptions()
    {
        Emit("animal_options", new
        {
            options = AccessTools.GetDeclaredFields(AccessTools.TypeByName("VEF.AnimalBehaviours.AnimalBehaviours_Settings"))
                .Where(f => f.IsStatic && f.FieldType == typeof(bool)).ToDictionary(f => f.Name, f => (bool)f.GetValue(null)),
        });
    }

    // The animal as a player finds it on the map, and what every faction thinks of the colony.
    private static object ReleaseState()
    {
        var map = Find.Maps.First();
        var animal = Named.ids.TryGetValue(TestAnimal, out var id) ? map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == id) : null;
        return new
        {
            animal = animal == null ? null : new
            {
                kind = animal.kindDef.defName, tame = animal.Faction == Faction.OfPlayer, cell = animal.Position.ToString(),
                area = animal.playerSettings?.AreaRestrictionInPawnCurrentMap?.Label,
                job = animal.CurJobDef?.defName, to = animal.CurJob?.targetA.Cell.ToString(),
            },
            corpse = map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).OfType<Corpse>().Where(c => c.InnerPawn.thingIDNumber == id)
                .Select(c => new { tame = c.InnerPawn.Faction == Faction.OfPlayer, cell = c.Position.ToString() }).FirstOrDefault(),
            goodwill = Find.FactionManager.AllFactionsVisible.Where(f => !f.IsPlayer).OrderBy(f => f.loadID)
                .Select(f => new { id = f.loadID, def = f.def.defName, value = f.PlayerGoodwill }).ToArray(),
        };
    }

    private static object AnimalsState()
    {
        var map = Find.Maps.First();
        return new
        {
            animals = map.mapPawns.AllPawnsSpawned.Where(p => p.IsAnimal).OrderBy(p => p.thingIDNumber).Select(p => new
            {
                id = p.thingIDNumber, kind = p.kindDef.defName, gender = p.gender.ToString(), age = p.ageTracker.AgeBiologicalTicks,
                cell = p.Position.ToString(), wild = p.Faction == null, food = p.needs.food.CurLevelPercentage, job = p.CurJobDef?.defName,
            }).ToArray(),
            fish = map.listerThings.ThingsOfDef(ThingDef.Named(RawFish)).OrderBy(t => t.thingIDNumber)
                .Select(t => new { id = t.thingIDNumber, count = t.stackCount, cell = t.Position.ToString() }).ToArray(),
            letters = Find.LetterStack.LettersListForReading.Select(l => l.Label.ToString()).ToArray(),
        };
    }
}
