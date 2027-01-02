using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace LiveTests;

// One colony day with the player's default mod list. Each case's scene is laid out by one synchronized command on the
// same ground near the map's centre: it removes what the scene before left, parks the colonists the game started with
// out of the way, and spawns the scene's own cast, so the cases share one colony and one clock. What happens is noted
// as it happens, on each peer, and the two peers' notes are then compared.
public static partial class Actions
{
    // Everything a scene names starts with this, so the next scene finds it again, also in a client that joined since.
    private const string DayPrefix = "cd ";

    // Half the side of the square a scene is laid out on.
    private const int DayGround = 24;

    private const string DayZoneLabel = "Live day stockpile";

    // Ticks until the spoiling meal of the food scene rots: under three days, where Eat Spoiling Food First starts to
    // prefer a meal, and over half a day, where the game itself does.
    private const int SpoilingTicks = 50000;

    // What happened on this peer since the last scene was laid out, or DayForget, in order.
    private static readonly List<DayNote> _dayLog = [];

    private static readonly Dictionary<string, Action<Map, IntVec3>> _dayScenes = new()
    {
        ["triage"] = TriageScene,
        ["food"] = FoodScene,
        ["carried meal"] = CarriedMealScene,
        ["haul and clean"] = HaulAndCleanScene,
        ["room"] = RoomScene,
        ["orders"] = OrdersScene,
        ["bills"] = BillsScene,
        ["fight"] = FightScene,
        ["smoke"] = SmokeScene,
        ["walk"] = WalkScene,
        ["day"] = WholeDayScene,
    };

    // The last mark a player's game sent; see DayMark.
    private static int _dayMark;

    private sealed record DayNote(int Tick, string What, string Text);

    private static void RegisterColonyDay()
    {
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DayScene));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DayForget));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DayMark));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DayStove));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DayWall));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DayBurn));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DayDouse));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DayRaider));
        StateGroups["day_log"] = _ => _dayLog.Select(n => $"{n.Tick} {n.What}: {n.Text}").ToArray();
        StateGroups["day_mark"] = _ => _dayMark;
        StateGroups["day_pawns"] = _ => DayPawnsState();
        StateGroups["day_bills"] = DayBillsState;
        StateGroups["day_filth"] = _ => DayFilthState();
        ExactConditions["day log"] = DayLogHas;
        // Only in a game with the whole list: the other suites' games stay without these patches.
        if (AccessTools.TypeByName("AutoBillRestore.ABR_BillManager") == null)
        {
            return;
        }

        NoteAfter(AccessTools.Method(typeof(TendUtility), nameof(TendUtility.DoTend)), nameof(NoteTended));
        NoteAfter(AccessTools.Method(typeof(Thing), nameof(Thing.Ingested)), nameof(NoteIngested));
        NoteAfter(AccessTools.Method(typeof(Filth), nameof(Filth.ThinFilth)), nameof(NoteCleaned));
        NoteAfter(AccessTools.Method(typeof(Zone_Stockpile), nameof(Zone_Stockpile.Notify_ReceivedThing)), nameof(NoteReceived));
        NoteAfter(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.Notify_TuckedIntoBed)), nameof(NoteTucked));
        NoteAfter(AccessTools.PropertySetter(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted)), nameof(NoteDrafted));
        NoteAfter(AccessTools.Method(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation)), nameof(NoteUndesignated));
        NoteAfter(AccessTools.Method(typeof(Thing), nameof(Thing.Destroy)), nameof(NoteDestroyed));
        NoteAfter(AccessTools.Method(typeof(Frame), nameof(Frame.CompleteConstruction)), nameof(NoteBuilt));
        NoteAfter(AccessTools.Method(typeof(Thing), nameof(Thing.TakeDamage)), nameof(NoteHit));
        NoteAfter(AccessTools.Method(typeof(Pawn_HealthTracker), "MakeDowned"), nameof(NoteDowned));
        NoteAfter(AccessTools.Method(typeof(Pawn), nameof(Pawn.Kill)), nameof(NoteDied));
        NoteAfter(AccessTools.Method(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.AddEquipment)), nameof(NoteArmed));
        NoteAfter(AccessTools.Method("NuzzleMe.NuzzleCooldownManager:SetCooldown"), nameof(NotePetted));
    }

    private static void NoteAfter(MethodInfo method, string postfix)
    {
        Require(method != null, $"The method {postfix} follows is gone");
        GuiHarmony.Patch(method, postfix: new HarmonyMethod(typeof(Actions), postfix));
    }

    private static void Note(string what, string text)
    {
        // A click on a synced button also gets here on the clicking peer, where Multiplayer only sends the command.
        if ((Current.ProgramState == ProgramState.Playing) && !Multiplayer.Client.Multiplayer.InInterface)
        {
            _dayLog.Add(new DayNote(Find.TickManager.TicksGame, what, text));
        }
    }

    private static void NoteTended(Pawn doctor, Pawn patient, Medicine medicine)
    {
        // The world's pawns, whom nobody sees, are tended by the game now and then.
        if (patient.Spawned)
        {
            Note("tended", $"{NameOrNobody(patient)} by {NameOrNobody(doctor)} with {medicine?.def.defName ?? "no medicine"}");
        }
    }

    private static void NoteIngested(Thing __instance, Pawn ingester, float __result)
    {
        Note("ate", $"{ThingName(__instance)} by {ThingName(ingester)}, {__result:F2} nutrition");
    }

    private static void NoteCleaned(Filth __instance)
    {
        if (__instance.Destroyed)
        {
            Note("cleaned", $"{__instance.thingIDNumber} {ThingName(__instance)} at {__instance.Position}");
        }
    }

    private static void NoteReceived(Zone_Stockpile __instance, Thing newItem)
    {
        if (__instance.label is HaulZoneLabel or DayZoneLabel)
        {
            Note("stored", $"{newItem.stackCount} x {ThingName(newItem)} at {newItem.Position}");
        }
    }

    private static void NoteTucked(Pawn ___pawn, Building_Bed bed)
    {
        Note("tucked", $"{ThingName(___pawn)} into {ThingName(bed)}");
    }

    private static void NoteDrafted(Pawn_DraftController __instance, bool value)
    {
        Note(value ? "drafted" : "undrafted", ThingName(__instance.pawn));
    }

    private static void NoteUndesignated(Designation des)
    {
        Note("undesignated", $"{des.def.defName} on {Target(des.target)}");
    }

    private static void NoteDestroyed(Thing __instance)
    {
        if (Named.ids.ContainsValue(__instance.thingIDNumber))
        {
            Note("destroyed", ThingName(__instance));
        }
    }

    private static void NoteBuilt(Frame __instance, Pawn worker)
    {
        Note("built", $"{__instance.def.entityDefToBuild.defName} at {__instance.Position} by {NameOrNobody(worker)}");
    }

    private static void NoteHit(Thing __instance, DamageInfo dinfo, DamageWorker.DamageResult __result)
    {
        if ((__instance is Pawn pawn) && (__result.totalDamageDealt > 0f))
        {
            Note("hit", $"{ThingName(pawn)} for {__result.totalDamageDealt:F2} {dinfo.Def.defName} by {NameOrNobody(dinfo.Instigator)}"
                + $" with {dinfo.Weapon?.defName ?? "nothing"}");
        }
    }

    private static void NoteDowned(Pawn ___pawn)
    {
        NoteFallen(___pawn, "down");
    }

    private static void NoteDied(Pawn __instance)
    {
        NoteFallen(__instance, "dead");
    }

    // Only a pawn that a scene named: one that the game is still making can be down for a moment before it is healed.
    private static void NoteFallen(Pawn pawn, string how)
    {
        if (Named.ids.ContainsValue(pawn.thingIDNumber))
        {
            Note("fell", $"{ThingName(pawn)} is {how}");
        }
    }

    private static void NoteArmed(Pawn_EquipmentTracker __instance, ThingWithComps newEq)
    {
        Note("armed", $"{ThingName(__instance.pawn)} with {newEq.def.defName}");
    }

    private static void NotePetted(Pawn animal)
    {
        Note("petted", ThingName(animal));
    }

    private static string NameOrNobody(Thing thing)
    {
        return thing == null ? "nobody" : ThingName(thing);
    }

    // Holds once the notes have each kind in "want" at least as often as it says. "fell: cd raider 1 " is that raider's fall
    // alone.
    private static Func<bool> DayLogHas(JsonElement request)
    {
        Require(request.TryGetProperty("want", out var wanted), "Say what the day log must have in \"want\"");
        var counts = wanted.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());
        return () => counts.All(c => _dayLog.Count(n => $"{n.What}: {n.Text}".StartsWith(c.Key, StringComparison.Ordinal)) >= c.Value);
    }

    // Every colonist, and every other pawn a scene named, on all maps. Plain fields only: a stat or a mood asked for here
    // would be worked out on this peer before the game asks.
    private static object DayPawnsState()
    {
        return Find.Maps.SelectMany(m => m.mapPawns.AllPawnsSpawned)
            .Where(p => (p.Faction == Faction.OfPlayer) || Named.ids.ContainsValue(p.thingIDNumber))
            .OrderBy(p => p.thingIDNumber)
            .ToDictionary(ThingName, p => (object)new
            {
                map = p.Map.uniqueID,
                cell = p.Position.ToString(),
                job = p.CurJob == null ? null : $"{p.CurJob.def.defName} {p.CurJob.loadID} {Target(p.CurJob.targetA)}",
                drafted = p.drafter?.Drafted,
                downed = p.Downed,
                food = p.needs?.food?.CurLevel.ToString("F4"),
                rest = p.needs?.rest?.CurLevel.ToString("F4"),
                hands = p.carryTracker?.CarriedThing is { } carried ? $"{carried.stackCount} x {ThingName(carried)}" : null,
                weapon = p.equipment?.Primary is { } weapon ? ThingName(weapon) : null,
                inventory = p.inventory?.innerContainer.Select(t => $"{t.stackCount} x {ThingName(t)}").ToArray(),
                hediffs = p.health.hediffSet.hediffs.Select(h => $"{h.def.defName} {h.Severity:F3}").ToArray(),
            });
    }

    // The bills of the workbench at the cell "x", "z" of the first map, with every setting a player can change; null
    // without a bench there.
    private static object DayBillsState(JsonElement request)
    {
        return BenchAt(request)?.BillStack.Bills.Cast<Bill_Production>().Select(b => new
        {
            load_id = b.GetUniqueLoadID(), type = b.GetType().Name, recipe = b.recipe.defName, label = b.LabelCap, b.suspended,
            repeat = b.repeatMode.defName, b.repeatCount, b.targetCount, b.pauseWhenSatisfied, b.unpauseWhenYouHave, b.paused,
            b.includeEquipped, b.includeTainted, b.limitToAllowedStuff, hit_points = b.hpRange.ToString(), quality = b.qualityRange.ToString(),
            store = b.GetStoreMode().defName, radius = b.ingredientSearchRadius.ToString("F1"), skill = b.allowedSkillRange.ToString(),
            pawn = NameOrNobody(b.PawnRestriction),
            // The names of what it takes are too many to report. Saving the game drops those the recipe can never use.
            ingredients = GenText.StableStringHash(string.Join(" ", b.ingredientFilter.AllowedThingDefs
                .Where(d => b.recipe.fixedIngredientFilter?.Allows(d) ?? true).Select(d => d.defName).OrderBy(d => d))),
        }).ToArray();
    }

    private static Building_WorkTable BenchAt(JsonElement request)
    {
        var map = Find.Maps[0];
        return new IntVec3(Int(request, "x", -1), 0, Int(request, "z", -1)).GetEdifice(map) as Building_WorkTable;
    }

    private static Bill_Production BillAt(JsonElement request)
    {
        var bench = BenchAt(request);
        Require(bench != null, "No workbench stands there");
        var index = Int(request, "index", 0);
        Require((index >= 0) && (index < bench.BillStack.Count), $"The bench has {bench.BillStack.Count} bills, none at {index}");
        return (Bill_Production)bench.BillStack[index];
    }

    // The dirt Categorized Cleaning keeps in each of its lists, in the order it keeps it.
    private static object DayFilthState()
    {
        var type = AccessTools.TypeByName("PeteTimesSix.CategorizedCleaning.FilthCache");
        var cache = Find.Maps[0].components.FirstOrDefault(type.IsInstanceOfType);
        return new[] { "filthInSterileRooms", "filthIndoors", "filthOutdoors" }.ToDictionary(f => f,
            f => ((List<Filth>)AccessTools.Field(type, f).GetValue(cache)).Select(ThingName).ToArray());
    }

    /// <summary>
    /// Lays out the colony day's scene "scene", one of <see cref="_dayScenes"/>, on every peer. Everything an earlier scene
    /// named is removed, and the ground around the map's centre is cleared. The colonists the game started with are
    /// drafted and parked at a corner of it, rested and fed, and it will not rain for half a day. For example {"scene": "food"}.
    /// </summary>
    [DebugAction(Category, "Live: day scene", allowedGameStates = AllowedGameStates.Playing)]
    public static void DaySceneRequest()
    {
        var scene = Str(Request(), "scene");
        Require((scene != null) && _dayScenes.ContainsKey(scene), $"No scene {scene}; there are {string.Join(", ", _dayScenes.Keys)}");
        DayScene(scene);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void DayScene(string scene)
    {
        RequireSynchronized("Laying out a scene must be synchronized");
        var map = Find.Maps[0];
        ClearDayGround(map);
        _dayScenes[scene](map, map.Center);
        _dayLog.Clear();
        Emit("day_scene", new
        {
            scene, tick = Find.TickManager.TicksGame,
            dirt = scene == "haul and clean"
                ? map.listerThings.ThingsOfDef(ThingDef.Named("Filth_Dirt"))
                    .Where(t => CellRect.CenteredOn(map.Center, DayGround).Contains(t.Position))
                    .Select(t => t.thingIDNumber).OrderBy(id => id).ToArray()
                : null,
            cells = Named.ids.Where(p => p.Key.StartsWith(DayPrefix, StringComparison.Ordinal) && (ById(p.Value) is { Spawned: true }))
                .OrderBy(p => p.Key).ToDictionary(p => p.Key, p => new[] { ById(p.Value).Position.x, ById(p.Value).Position.z }),
        });
    }

    /// <summary>
    /// Forgets what either peer has noted so far. Not by a tick: each map has a clock of its own, and a client that joined
    /// since the scene was laid out has noted nothing from before.
    /// </summary>
    [DebugAction(Category, "Live: day forget", allowedGameStates = AllowedGameStates.Playing)]
    public static void DayForgetRequest()
    {
        DayForget();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void DayForget()
    {
        RequireSynchronized("Both peers must forget at the same tick");
        _dayLog.Clear();
        Emit("day_forgot", new { tick = Find.TickManager.TicksGame });
    }

    /// <summary>
    /// Sends the mark "mark" from this peer. The server keeps one player's commands in order, so a peer that has the mark
    /// has run everything this player ordered before it. For example {"mark": 3}.
    /// </summary>
    [DebugAction(Category, "Live: day mark", allowedGameStates = AllowedGameStates.Playing)]
    public static void DayMarkRequest()
    {
        var mark = Int(Request(), "mark", 0);
        DayMark(mark);
        Emit("day_mark_sent", new { mark });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void DayMark(int mark)
    {
        _dayMark = mark;
    }

    private static void ClearDayGround(Map map)
    {
        foreach (var name in Named.ids.Keys.Where(n => n.StartsWith(DayPrefix, StringComparison.Ordinal)).OrderBy(n => n).ToList())
        {
            var thing = ById(Named.ids[name]);
            Named.ids.Remove(name);
            if (thing is { Destroyed: false })
            {
                thing.Destroy();
            }
        }

        foreach (var corpse in map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).OrderBy(c => c.thingIDNumber).ToList())
        {
            corpse.Destroy();
        }

        foreach (var zone in map.zoneManager.AllZones.ToList())
        {
            zone.Delete();
        }

        var ground = CellRect.CenteredOn(map.Center, DayGround);
        foreach (var cell in ground)
        {
            // Before the walls go: a roof without them would fall.
            map.roofGrid.SetRoof(cell, null);
            map.areaManager.Home[cell] = false;
        }

        ClearSite(map, ground);
        // Auto Bill Restore would give the next bench built here the bills of those that stood here before.
        var storage = map.components.Single(c => c.GetType().FullName == "AutoBillRestore.ABR_MapComponent_BillStorage");
        ((IDictionary)AccessTools.Field(storage.GetType(), "savedBills").GetValue(storage)).Clear();
        var parked = 0;
        foreach (var colonist in map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).ToList())
        {
            colonist.inventory.DestroyAll();
            colonist.Position = map.Center + new IntVec3((2 * parked++) - 22, 0, -22);
            colonist.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
            colonist.drafter.Drafted = true;
            Refresh(colonist);
        }

        // Rain would put the bench's fire out and wash the dirt away.
        map.weatherManager.TransitionTo(WeatherDefOf.Clear);
        map.weatherDecider.DisableRainFor(GenDate.TicksPerDay / 2);
    }

    private static void Refresh(Pawn pawn)
    {
        pawn.needs.rest.CurLevel = 1f;
        pawn.needs.food.CurLevel = 1f;
        if (pawn.needs.joy != null)
        {
            pawn.needs.joy.CurLevel = 1f;
        }
    }

    // A colonist of the scene at this offset from the map's centre, who does the named work and nothing else.
    private static Pawn Cast(Map map, string name, int dx, int dz, params string[] work)
    {
        return CastArmed(map, name, dx, dz, null, false, work);
    }

    private static Pawn CastArmed(Map map, string name, int dx, int dz, string weapon, bool violent, params string[] work)
    {
        MakeColonist(DayPrefix + name, null, violent, work, true, weapon, 1f, null);
        var pawn = NamedPawn(DayPrefix + name);
        // Some are made old and ill, and then take several times as long.
        pawn.health.RemoveAllHediffs();
        pawn.inventory.DestroyAll();
        pawn.Position = map.Center + new IntVec3(dx, 0, dz);
        pawn.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
        return pawn;
    }

    private static Thing Put(Map map, string name, string defName, int dx, int dz, int count = 1, string stuff = null)
    {
        var def = DefDatabase<ThingDef>.GetNamed(defName);
        var thing = ThingMaker.MakeThing(def, def.MadeFromStuff
            ? stuff == null ? GenStuff.DefaultStuffFor(def) : DefDatabase<ThingDef>.GetNamed(stuff)
            : null);
        thing.stackCount = count;
        if (def.CanHaveFaction)
        {
            thing.SetFaction(Faction.OfPlayer);
        }

        GenSpawn.Spawn(thing, map.Center + new IntVec3(dx, 0, dz), map);
        if (name != null)
        {
            Named.ids[DayPrefix + name] = thing.thingIDNumber;
        }

        return thing;
    }

    private static Pawn PutAnimal(Map map, string name, string kind, int dx, int dz, bool tame)
    {
        var animal = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed(kind), tame ? Faction.OfPlayer : null);
        GenSpawn.Spawn(animal, map.Center + new IntVec3(dx, 0, dz), map);
        animal.needs.food.CurLevel = animal.needs.food.MaxLevel;
        Named.ids[DayPrefix + name] = animal.thingIDNumber;
        return animal;
    }

    // A closed room of 2 x radius + 1 cells square around a thing, in the home area, with a door in the wall towards the
    // map's centre.
    private static void PutRoom(Map map, string around, int radius)
    {
        BuildRoom(DayPrefix + around, radius, "BlocksGranite");
        var center = NamedThing(DayPrefix + around).Position;
        var door = center + new IntVec3(0, 0, -radius - 1);
        door.GetEdifice(map).Destroy();
        Put(map, null, "Door", door.x - map.Center.x, door.z - map.Center.z, stuff: "BlocksGranite");
        foreach (var cell in CellRect.CenteredOn(center, radius + 1))
        {
            map.areaManager.Home[cell] = true;
        }
    }

    private static void TriageScene(Map map, IntVec3 center)
    {
        Cast(map, "doctor", 0, 0, "Doctor", "SAR_FieldRescue");
        // As the search-and-rescue suite's bleeding layout: the near one dies in about 29,400 ticks, the far one in about 4,500.
        PatientInBed(DayPrefix + "near", DayPrefix + "doctor", 3, "Cut=17,BloodLoss=0.5");
        PatientInBed(DayPrefix + "far", DayPrefix + "doctor", 15, "Cut=20,BloodLoss=0.91");
    }

    private static void FoodScene(Map map, IntVec3 center)
    {
        Cast(map, "eater", 0, 0).needs.food.CurLevel = 0.1f;
        // Nearer, and fresh: what the eater takes without the mod.
        Put(map, "fresh meal", "MealSimple", 4, 0).SetForbidden(true, false);
        var spoiling = Put(map, "spoiling meal", "MealSimple", -9, 0);
        spoiling.SetForbidden(true, false);
        var rottable = spoiling.TryGetComp<CompRottable>();
        var rate = GenTemperature.RotRateAtTemperature(Mathf.RoundToInt(spoiling.AmbientTemperature));
        Require(rate > 0f, $"Nothing rots at {spoiling.AmbientTemperature} degrees");
        rottable.RotProgress = rottable.PropsRot.TicksToRotStart - (SpoilingTicks * rate);
    }

    private static void CarriedMealScene(Map map, IntVec3 center)
    {
        var diner = Cast(map, "diner", 0, 0);
        diner.needs.food.CurLevel = 0.1f;
        diner.drafter.Drafted = true;
        Cast(map, "carrier", 8, 0);
        GiveNamed(DayPrefix + "carrier", "MealSimple", 1, DayPrefix + "carried meal");
    }

    private static void HaulAndCleanScene(Map map, IntVec3 center)
    {
        // North of the ground the haul layout clears and uses. The bedroom is the nearer one; the mod cleans the kitchen first.
        Put(map, "bed", "Bed", -6, 12);
        PutRoom(map, "bed", 2);
        Put(map, "stove", "FueledStove", 10, 12);
        PutRoom(map, "stove", 2);
        MakeDirt(DayPrefix + "bed", 4);
        MakeDirt(DayPrefix + "stove", 4);
        for (var dx = 0; dx < 4; dx++)
        {
            map.areaManager.Home[center + new IntVec3(dx, 0, 7)] = true;
            Put(map, null, "Filth_Dirt", dx, 7);
        }

        Cast(map, "cleaner", -6, 7, "Cleaning");
        var hauler = Cast(map, "hauler", 0, 0, "Hauling");
        // Drafts the cleaner too, whom the client then undrafts.
        HaulLayout(hauler, @"[
            {""name"": ""cd far knife"", ""def"": ""MeleeWeapon_Knife"", ""dx"": -12, ""dz"": 1},
            {""name"": ""cd near knife"", ""def"": ""MeleeWeapon_Knife"", ""dx"": -8, ""dz"": -1},
            {""name"": ""cd steel"", ""def"": ""Steel"", ""count"": 10, ""dx"": -10, ""dz"": 0}]");
    }

    // Two dirty rooms, neither of them a kitchen yet.
    private static void RoomScene(Map map, IntVec3 center)
    {
        Put(map, "bed", "Bed", -4, 8);
        PutRoom(map, "bed", 2);
        Put(map, "stool", "Stool", 10, 8);
        PutRoom(map, "stool", 2);
        MakeDirt(DayPrefix + "bed", 4);
        MakeDirt(DayPrefix + "stool", 4);
        Cast(map, "cleaner", -4, 2, "Cleaning").drafter.Drafted = true;
    }

    private static void OrdersScene(Map map, IntVec3 center)
    {
        Cast(map, "rescuer", 0, 0);
        var victim = Cast(map, "victim", 6, 0);
        victim.health.AddHediff(HediffDefOf.Anesthetic);
        Require(victim.Downed, "The victim is not down");
        Put(map, "bed", "SleepingSpot", 6, 6);
        // At this skill shooing a hare always succeeds; otherwise the next try comes half an hour later.
        Cast(map, "handler", -6, 0, "Handling").skills.GetSkill(SkillDefOf.Animals).Level = 20;
        PutAnimal(map, "hare", "Hare", -10, 4, tame: false);
        Cast(map, "destroyer", -6, -6, "Hauling");
        Put(map, "steel", "Steel", -10, -6, 10);
        Cast(map, "petter", 6, -6);
        PutAnimal(map, "dog", "YorkshireTerrier", 10, -6, tame: true);
    }

    // A tailor bench with a bill for each kind of setting, two of them for clothes, whose bills have a type of their own.
    private static void BillsScene(Map map, IntVec3 center)
    {
        var builder = Cast(map, "builder", 0, -4, "Construction");
        builder.skills.GetSkill(SkillDefOf.Construction).Level = 20;
        var bench = (Building_WorkTable)Put(map, "bench", "HandTailoringBench", 0, 6, stuff: "WoodLog");

        var counted = AddDayBill(bench, "Make_Apparel_TribalA");
        counted.repeatCount = 7;
        counted.RenamableLabel = "Seven for the guests";
        counted.hpRange = new FloatRange(0.5f, 1f);
        counted.ingredientSearchRadius = 30f;
        counted.allowedSkillRange = new IntRange(3, 15);
        counted.ingredientFilter.SetAllow(ThingDefOf.Cloth, false);

        var target = AddDayBill(bench, "Make_Apparel_Parka");
        target.repeatMode = BillRepeatModeDefOf.TargetCount;
        target.targetCount = 12;
        target.pauseWhenSatisfied = true;
        target.unpauseWhenYouHave = 4;
        target.includeEquipped = true;
        target.qualityRange = new QualityRange(QualityCategory.Normal, QualityCategory.Legendary);
        target.SetPawnRestriction(builder);

        var forever = AddDayBill(bench, "Make_Patchleather");
        forever.repeatMode = BillRepeatModeDefOf.Forever;
        forever.SetStoreMode(BillStoreModeDefOf.DropOnFloor);
        forever.suspended = true;

        // Out of the fire's reach.
        Put(map, "wood a", "WoodLog", 3, -8, 75);
        Put(map, "wood b", "WoodLog", 5, -8, 75);
    }

    private static Bill_Production AddDayBill(Building_WorkTable bench, string recipe)
    {
        var bill = (Bill_Production)DefDatabase<RecipeDef>.GetNamed(recipe).MakeNewBill();
        bench.BillStack.AddBill(bill);
        return bill;
    }

    private static void FightScene(Map map, IntVec3 center)
    {
        var fighter = CastArmed(map, "fighter", 0, 0, "Gun_Autopistol", violent: true);
        // Simple Sidearms gives a colonist the kind of weapon they have more passion for, and the knife when someone is next to
        // them. Start each fight at melee range so even a lethal first shot cannot skip the switch.
        var shooting = fighter.skills.GetSkill(SkillDefOf.Shooting);
        shooting.passion = Passion.Major;
        shooting.Level = 0;
        var melee = fighter.skills.GetSkill(SkillDefOf.Melee);
        melee.passion = Passion.None;
        melee.Level = 20;
        Put(map, "knife", "MeleeWeapon_Knife", 3, 0);
    }

    private static void SmokeScene(Map map, IntVec3 center)
    {
        Put(map, "turret", "Turret_MiniTurret", 0, 6);
        Cast(map, "walker", 0, 0, "Hauling");
        DayStockpile(map, 8, -2, 3, 5);
        Put(map, "steel", "Steel", -8, 0, 40);
    }

    private static void WalkScene(Map map, IntVec3 center)
    {
        Cast(map, "walker", -16, 0);
        Put(map, "steel", "Steel", 12, 0, 10);
    }

    // A small colony that looks after itself for a day: beds, food of different ages, dirt, goods to store, a tailor at work,
    // a wounded colonist, a dog and hares. The colonists of the start live in it too.
    private static void WholeDayScene(Map map, IntVec3 center)
    {
        Put(map, "bed 1", "Bed", 0, 14);
        PutRoom(map, "bed 1", 5);
        for (var i = 0; i < 8; i++)
        {
            if (i != 2)
            {
                Put(map, $"bed 1{i}", "Bed", -4 + (i % 4 * 2), i < 4 ? 14 : 17);
            }
        }

        Put(map, "stove", "FueledStove", 12, 13);
        PutRoom(map, "stove", 2);
        MakeDirt(DayPrefix + "bed 1", 10);
        MakeDirt(DayPrefix + "stove", 5);
        foreach (var cell in CellRect.CenteredOn(center, 14))
        {
            map.areaManager.Home[cell] = true;
        }

        for (var i = 0; i < 4; i++)
        {
            var meals = Put(map, $"meals {i}", "MealSimple", 4 + i, 2, 10);
            var rottable = meals.TryGetComp<CompRottable>();
            rottable.RotProgress = i * 0.2f * rottable.PropsRot.TicksToRotStart;
        }

        DayStockpile(map, 12, -6, 4, 6);
        var goods = new[] { "Steel", "WoodLog", "Cloth", "MeleeWeapon_Knife", "Steel", "MeleeWeapon_Club" };
        for (var i = 0; i < goods.Length; i++)
        {
            Put(map, $"goods {i}", goods[i], -12 + (2 * i), -8, Math.Min(25, DefDatabase<ThingDef>.GetNamed(goods[i]).stackLimit));
        }

        var bench = (Building_WorkTable)Put(map, "bench", "HandTailoringBench", -10, 4, stuff: "WoodLog");
        AddDayBill(bench, "Make_Apparel_TribalA").repeatMode = BillRepeatModeDefOf.Forever;
        Put(map, "cloth a", "Cloth", -10, 1, 75);
        Put(map, "cloth b", "Cloth", -12, 1, 75);

        Cast(map, "doctor", 2, 0, "Doctor", "SAR_FieldRescue", "Cleaning");
        Cast(map, "tailor", -8, 0, "Tailoring");
        Cast(map, "hauler", -4, -4, "Hauling", "Cleaning");
        Cast(map, "handler", 0, -4, "Handling", "Hauling").skills.GetSkill(SkillDefOf.Animals).Level = 20;
        var wounded = Cast(map, "wounded", 6, -2);
        Injure(DayPrefix + "wounded", "Cut", 6f, false);
        wounded.workSettings.SetPriority(DefDatabase<WorkTypeDef>.GetNamed("Patient"), 1);
        PutAnimal(map, "dog", "YorkshireTerrier", 4, -6, tame: true);
        PutAnimal(map, "hare", "Hare", -14, -12, tame: false);
        PutAnimal(map, "hare 2", "Hare", 14, -12, tame: false);
        foreach (var colonist in map.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber))
        {
            colonist.drafter.Drafted = false;
        }
    }

    private static void DayStockpile(Map map, int dx, int dz, int width, int height)
    {
        var stockpile = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager) { label = DayZoneLabel };
        map.zoneManager.RegisterZone(stockpile);
        foreach (var cell in new CellRect(map.Center.x + dx, map.Center.z + dz, width, height))
        {
            stockpile.AddCell(cell);
        }

        // The game shuffles a zone's cells the first time something asks for them; here both peers do it alike.
        _ = stockpile.Cells.Count;
    }

    /// <summary>
    /// Puts a stove next to the named thing "near" on every peer, which makes its room a kitchen. For example {"near":
    /// "cd stool"}.
    /// </summary>
    [DebugAction(Category, "Live: day stove", allowedGameStates = AllowedGameStates.Playing)]
    public static void DayStoveRequest()
    {
        DayStove(Str(Request(), "near"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void DayStove(string near)
    {
        RequireSynchronized("Building must be synchronized");
        var anchor = NamedThing(near);
        var at = anchor.Position - anchor.Map.Center;
        Put(anchor.Map, "stove", "FueledStove", at.x, at.z + 1);
        Emit("day_stove", new { near });
    }

    /// <summary>Walls in the named thing "around" on every peer, with no way through.</summary>
    [DebugAction(Category, "Live: day wall", allowedGameStates = AllowedGameStates.Playing)]
    public static void DayWallRequest()
    {
        DayWall(Str(Request(), "around"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void DayWall(string around)
    {
        RequireSynchronized("Building must be synchronized");
        BuildRoom(around, 2, "BlocksGranite");
        Emit("day_wall", new { around });
    }

    /// <summary>Sets the workbench named "bench", nearly broken already, on fire on every peer.</summary>
    [DebugAction(Category, "Live: day burn", allowedGameStates = AllowedGameStates.Playing)]
    public static void DayBurnRequest()
    {
        DayBurn(Str(Request(), "bench"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void DayBurn(string bench)
    {
        RequireSynchronized("A fire must start on every peer");
        var thing = NamedThing(bench);
        thing.HitPoints = 9;
        Require(FireUtility.TryStartFireIn(thing.Position, thing.Map, 0.5f, null), $"{bench} does not burn");
        Emit("day_burn", new { bench, cell = new[] { thing.Position.x, thing.Position.z } });
    }

    /// <summary>Puts out every fire on the first map on every peer, as left alone it spreads from tree to tree for days.</summary>
    [DebugAction(Category, "Live: day douse", allowedGameStates = AllowedGameStates.Playing)]
    public static void DayDouseRequest()
    {
        DayDouse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void DayDouse()
    {
        RequireSynchronized("A fire must go out on every peer");
        var fires = Find.Maps[0].listerThings.ThingsOfDef(ThingDefOf.Fire).ToList();
        foreach (var fire in fires)
        {
            fire.Destroy();
        }

        Emit("day_douse", new { fires = fires.Count });
    }

    /// <summary>
    /// Spawns a hostile club wielder next to the healed fighter on both peers.
    /// </summary>
    [DebugAction(Category, "Live: day raider", allowedGameStates = AllowedGameStates.Playing)]
    public static void DayRaiderRequest()
    {
        var request = Request();
        DayRaider(Str(request, "name"), Str(request, "against"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void DayRaider(string name, string against)
    {
        RequireSynchronized("A raider must come on every peer");
        Require((name != null) && !Named.ids.ContainsKey(name), $"{name ?? "A raider without a name"} already exists");
        var fighter = PatientNamed(against);
        fighter.health.RemoveAllHediffs();
        var map = fighter.Map;
        var faction = Find.FactionManager.AllFactionsListForReading
            .Where(f => f.def.humanlikeFaction && !f.Hidden && !f.defeated && f.HostileTo(Faction.OfPlayer))
            .OrderBy(f => f.loadID).FirstOrDefault();
        Require(faction != null, "The world has no hostile human faction");
        var raider = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Drifter, faction,
            canGeneratePawnRelations: false, mustBeCapableOfViolence: true));
        raider.health.RemoveAllHediffs();
        raider.skills.GetSkill(SkillDefOf.Melee).Level = 0;
        raider.equipment.DestroyAllEquipment();
        raider.apparel.DestroyAll();
        raider.inventory.DestroyAll();
        raider.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(ThingDef.Named("MeleeWeapon_Club"), ThingDefOf.WoodLog));
        GenSpawn.Spawn(raider, fighter.Position + IntVec3.East, map);
        Named.ids[name] = raider.thingIDNumber;
        LordMaker.MakeNewLord(faction, new LordJob_AssaultColony(faction, canKidnap: false, canTimeoutOrFlee: false, canSteal: false), map, [raider]);
        Emit("day_raider", new { name, faction = faction.def.defName });
    }

    /// <summary>
    /// Places the blueprint of "def" made of "stuff" at the cell "x", "z" from this peer's interface, as the architect menu
    /// does; Multiplayer syncs the designator.
    /// </summary>
    [DebugAction(Category, "Live: day build", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void DayBuild()
    {
        RequireInterface("Build from the interface, like a player");
        var request = Request();
        var designator = new Designator_Build(DefDatabase<ThingDef>.GetNamed(Str(request, "def")));
        designator.SetStuffDef(DefDatabase<ThingDef>.GetNamed(Str(request, "stuff")));
        var cell = new IntVec3(Int(request, "x", -1), 0, Int(request, "z", -1));
        var accepted = designator.CanDesignateCell(cell);
        Require(accepted.Accepted, $"It cannot be built at {cell}: {accepted.Reason}");
        designator.DesignateSingleCell(cell);
        Emit("day_build", new { cell = new[] { cell.x, cell.z } });
    }

    /// <summary>
    /// Uses the bill "index" of the workbench at the cell "x", "z" from this peer's interface: with "move" moves it that many
    /// places, as its arrows do; without, opens its details window.
    /// </summary>
    [DebugAction(Category, "Live: day bill", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void DayBill()
    {
        RequireInterface("Change a bill from the interface, like a player");
        var request = Request();
        var bill = BillAt(request);
        var move = Int(request, "move", 0);
        if (move != 0)
        {
            bill.billStack.Reorder(bill, move);
        }
        else
        {
            Find.WindowStack.Add(new Dialog_BillConfig(bill, BenchAt(request).Position));
        }

        Emit("day_bill", new { bill = bill.GetUniqueLoadID(), move });
    }

    /// <summary>
    /// Opens or closes a mod's window on this peer: "window" is "prepare landing", on the world view, or "ctrl f", by its
    /// main button, or with "close" the full name of an open window's type to close. Returns the types of the open windows.
    /// </summary>
    [DebugAction(Category, "Live: day window", allowedGameStates = AllowedGameStates.Playing)]
    public static void DayWindow()
    {
        RequireInterface("Open a window from the interface, like a player");
        var request = Request();
        if (Str(request, "close") is { } close)
        {
            var window = Find.WindowStack.Windows.FirstOrDefault(w => w.GetType().FullName == close);
            Require(window != null, $"No {close} is open");
            window.Close(doCloseSound: false);
        }
        else if (Str(request, "window") == "prepare landing")
        {
            Require(WorldRendererUtility.WorldSelected, "Prepare Landing opens on the world view");
            // As the mod's key on the world view does.
            var mod = AccessTools.Property(AccessTools.TypeByName("PrepareLanding.PrepareLanding"), "Instance").GetValue(null);
            var main = AccessTools.Property(mod.GetType(), "MainWindow");
            if (main.GetValue(mod) == null)
            {
                main.SetValue(mod, Activator.CreateInstance(main.PropertyType, AccessTools.Property(mod.GetType(), "GameData").GetValue(mod)));
            }

            AccessTools.Method(main.PropertyType, "Show").Invoke(main.GetValue(mod), [false]);
        }
        else if (Str(request, "window") == "ctrl f")
        {
            DefDatabase<MainButtonDef>.GetNamed("TD_Ctrl-F").Worker.Activate();
        }

        Emit("day_window", new { open = Find.WindowStack.Windows.Select(w => w.GetType().FullName).ToArray() });
    }

    /// <summary>
    /// Presses the "LOS overlay" button Turret Line of Sight gives the named turret "turret", on this peer, and returns
    /// whether the overlay is on. It is saved with the map.
    /// </summary>
    [DebugAction(Category, "Live: day overlay", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void DayOverlay()
    {
        RequireInterface("Press from the interface, like a player");
        // The mod's label is not a translation, so the press action does not find it.
        var turret = NamedThing(Str(Request(), "turret"));
        var button = turret.GetGizmos().OfType<Command_Toggle>().FirstOrDefault(g => g.defaultLabel == "LOS overlay");
        Require(button != null, "The turret has no LOS overlay button");
        button.toggleAction();
        Emit("day_overlay", new { on = button.isActive() });
    }
}
