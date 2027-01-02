using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>
/// Work Priority Auto-Optimiser (WPO) by Cash. A press works out the priorities on the peer of the player who pressed, with
/// their own settings, and sets them one by one. Multiplayer syncs each of those, a command for every colonist and kind of
/// work. Here a press sends all its priorities in one command for each map, so it also takes effect at once and whole.
/// </summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3617850833"/>
[MpCompatFor("Cash.WorkPriorityOptimiser")]
internal class WorkPriorityOptimiser
{
    private const string OptimiserType = "WorkPriorityOptimiser.Optimiser";

    // Stands in a command for a priority the press does not set, such as that of a kind of work the player left out.
    private const byte NotSet = byte.MaxValue;

    // The priorities of the press that runs now, or null.
    private static Dictionary<Pawn, Dictionary<WorkTypeDef, int>> _press;

    public WorkPriorityOptimiser(ModContentPack mod)
    {
        MpCompatPatchLoader.LoadPatch(this);
    }

    [MpCompatPrefix(OptimiserType, "OptimiseAll")]
    [MpCompatPrefix(OptimiserType, "OptimiseSingle")]
    private static void PreOptimise()
    {
        _press = MP.IsInMultiplayer && MP.InInterface ? [] : null;
    }

    [MpCompatFinalizer(OptimiserType, "OptimiseAll")]
    [MpCompatFinalizer(OptimiserType, "OptimiseSingle")]
    private static void PostOptimise()
    {
        var press = _press;
        _press = null;
        if (press == null)
        {
            return;
        }

        // A command can only hold things of one map.
        foreach (var onMap in press.GroupBy(p => p.Key.Map))
        {
            var pawns = onMap.Select(p => p.Key).ToList();
            var works = onMap.SelectMany(p => p.Value.Keys).Distinct().ToList();
            var priorities = onMap.SelectMany(p => works.Select(w => p.Value.TryGetValue(w, out var priority) ? (byte)priority : NotSet));
            SetPriorities(pawns, works, priorities.ToArray());
        }
    }

    [MpCompatTranspiler(OptimiserType, "OptimisePawnWithColonyData")]
    private static IEnumerable<CodeInstruction> CollectPriorities(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
    {
        return instr.ReplaceMethod(
            AccessTools.DeclaredMethod(typeof(Pawn_WorkSettings), nameof(Pawn_WorkSettings.SetPriority)),
            AccessTools.DeclaredMethod(typeof(WorkPriorityOptimiser), nameof(SetOrCollect)),
            baseMethod,
            expectedReplacements: 4);
    }

    private static void SetOrCollect(Pawn_WorkSettings settings, WorkTypeDef work, int priority)
    {
        if (_press == null)
        {
            settings.SetPriority(work, priority);
            return;
        }

        if (!_press.TryGetValue(settings.pawn, out var priorities))
        {
            _press[settings.pawn] = priorities = [];
        }

        priorities[work] = priority;
    }

    // The priorities of the first pawn, in the order of the works, then those of the next.
    [MpCompatSyncMethod]
    private static void SetPriorities(List<Pawn> pawns, List<WorkTypeDef> works, byte[] priorities)
    {
        for (var i = 0; i < pawns.Count; i++)
        {
            // Gone since the press.
            if (pawns[i]?.workSettings is not { EverWork: true } settings)
            {
                continue;
            }

            for (var j = 0; j < works.Count; j++)
            {
                var priority = priorities[(i * works.Count) + j];
                // A colonist can also have become unable to do the work since the press.
                if ((priority == NotSet) || ((priority != 0) && pawns[i].WorkTypeIsDisabled(works[j])))
                {
                    continue;
                }

                settings.SetPriority(works[j], priority);
                // While manual priorities are off, the game reports 3 for any active work, and Multiplayer skips a change to
                // the priority the game reports.
                if (settings.priorities[works[j]] != priority)
                {
                    settings.priorities[works[j]] = priority;
                    settings.workGiversDirty = true;
                }
            }
        }
    }
}
