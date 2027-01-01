using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>
/// Categorized Cleaning - Combo by PeteTimesSix. The mod keeps its own lists of the dirt outdoors, indoors and in sterile
/// rooms, and moves dirt between them whenever the game works out that a room's role has changed. The game does that when
/// something first asks for the role, which may be one player's menu or inspector. That player's lists then change alone,
/// and the search for dirt that changes its own list fails for the others only.
/// </summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3521792891"/>
[MpCompatFor("PeteTimesSix.CategorizedCleaning.Combo")]
internal class CategorizedCleaning
{
    private static readonly string[] _workGivers =
    [
        "PeteTimesSix.CategorizedCleaning.WorkGiver_CleanFilth_Sterile",
        "PeteTimesSix.CategorizedCleaning.WorkGiver_CleanFilth_Indoors",
        "PeteTimesSix.CategorizedCleaning.WorkGiver_CleanFilth_Outdoors",
    ];

    public CategorizedCleaning(ModContentPack mod)
    {
        foreach (var workGiver in _workGivers)
        {
            var type = AccessTools.TypeByName(workGiver);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "ShouldSkip"),
                prefix: new HarmonyMethod(typeof(CategorizedCleaning), nameof(SkipWithoutDirt)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "PotentialWorkThingsGlobal"),
                prefix: new HarmonyMethod(typeof(CategorizedCleaning), nameof(SearchAllDirt)));
        }
    }

    private static bool SkipWithoutDirt(Pawn pawn, ref bool __result)
    {
        if (!MP.IsInMultiplayer)
        {
            return true;
        }

        __result = pawn.Map.listerFilthInHomeArea.FilthInHomeArea.Count == 0;
        return false;
    }

    // The game's own list of the dirt in the home area, which only ticks and commands change. The mod's HasJobOnThing
    // leaves out the dirt of the other kinds of room.
    private static bool SearchAllDirt(Pawn pawn, ref IEnumerable<Thing> __result)
    {
        if (!MP.IsInMultiplayer)
        {
            return true;
        }

        __result = pawn.Map.listerFilthInHomeArea.FilthInHomeArea;
        return false;
    }
}
