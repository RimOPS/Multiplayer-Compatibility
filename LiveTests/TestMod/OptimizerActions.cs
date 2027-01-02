using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using MP = Multiplayer.Client.Multiplayer;
using RimWorld;
using UnityEngine;
using Verse;

namespace LiveTests;

public static partial class Actions
{
    private static IDictionary learningCache;
    private static int optimizerStep;
    private static int refreshes;
    private static bool finalizing;
    private static bool guarded;
    private static bool preserved;
    private static string optimizerSave;
    private static object savedEntry;

    private static void RegisterOptimizer()
    {
        if (!ModsConfig.IsActive("taranchuk.performanceoptimizer"))
            return;

        learningCache = (IDictionary)AccessTools.Field("PerformanceOptimizer.Optimization_SkillRecord_LearnRateFactor:cachedResults").GetValue(null);
        Sync.RegisterSyncMethod(typeof(Actions), nameof(OptimizerLesson));
        var probe = new Harmony("rwmt.live-tests.optimizer");
        HarmonyMethod Observe(string name, int order) => new(typeof(Actions), name) { priority = order };
        probe.Patch(AccessTools.Method(typeof(Autosaving), nameof(Autosaving.SaveGameToFile_Overwrite),
            [typeof(string), typeof(GameDataSnapshot)]), prefix: Observe(nameof(ObserveWrite), Priority.Last),
            postfix: Observe(nameof(AfterWrite), Priority.Last));

        // The mod resets in a prefix too. Only count a reset between the original returning and the last postfix.
        probe.Patch(AccessTools.Method(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit)),
            postfix: Observe(nameof(BeginRefresh), Priority.First));
        probe.Patch(AccessTools.Method(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit)),
            postfix: Observe(nameof(EndRefresh), Priority.Last));
        probe.Patch(AccessTools.Method("PerformanceOptimizer.PerformanceOptimizerMod:ResetStaticData"),
            postfix: Observe(nameof(ObserveReset), Priority.Last));
    }

    private static bool Saving => (bool)AccessTools.Field("Multiplayer.Compat.PerformanceOptimizer:isAutoSaving").GetValue(null);

    private static void ObserveWrite(string __0, GameDataSnapshot __1)
    {
        if (__0.StartsWith("Autosave-", StringComparison.Ordinal))
        {
            guarded = __1 != null && Saving;
            optimizerSave = Path.Combine(MP.ReplaysDir, __0 + ".zip");
        }
    }

    private static void AfterWrite(string __0, bool __result)
    {
        if (__0.StartsWith("Autosave-", StringComparison.Ordinal))
            preserved = __result && !Saving && savedEntry != null && ReferenceEquals(savedEntry, learningCache[Student]);
    }

    private static void BeginRefresh() => finalizing = true;

    private static void EndRefresh() => finalizing = false;

    private static void ObserveReset(bool __runOriginal)
    {
        if (finalizing && __runOriginal && learningCache.Count == 0)
            refreshes++;
    }

    private static Pawn Student => Find.Maps.First().mapPawns.FreeColonists.OrderBy(p => p.thingIDNumber)
        .First(p => !p.skills.GetSkill(SkillDefOf.Shooting).TotallyDisabled);

    private static SkillRecord Lesson => Student.skills.GetSkill(SkillDefOf.Shooting);

    [DebugAction(Category, "Live: optimizer lesson", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void LessonRequest() => OptimizerLesson(Int(Request(), "step", 0));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void OptimizerLesson(int step)
    {
        RequireSynchronized("The lesson must run on both peers");
        // Direct learning depends only on passion. An interface entry leaking into simulation gives
        // the client 150 XP while the host computes the new 100% rate.
        var skill = Lesson;
        if (step == 1)
        {
            skill.Level = 3;
            skill.xpSinceLastLevel = 0;
            skill.passion = Passion.Major;
            learningCache.Remove(Student);
        }
        else
        {
            skill.passion = Passion.Minor;
            skill.Learn(100, direct: true);
        }
        optimizerStep = step;
        Emit("lesson", new { step, xp = skill.xpSinceLastLevel });
    }

    [DebugAction(Category, "Live: optimizer inspect", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void InspectLearning()
    {
        Require(MP.InInterface, "Learning rate must be read from the interface");
        var rate = Lesson.LearnRateFactor(direct: true);
        var caches = (IDictionary)AccessTools.Field("Multiplayer.Compat.PerformanceOptimizer:SimulationToInterfaceCaches").GetValue(null);
        Emit("inspected", new { rate, cached = caches[learningCache] is IDictionary ui && ui.Contains(Student) });
    }

    [DebugAction(Category, "Live: optimizer report", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void ReportOptimizer() => Emit("optimizer", new
    {
        step = optimizerStep, pawn = Student.thingIDNumber, level = Lesson.Level, xp = Lesson.xpSinceLastLevel,
        cached = learningCache.Contains(Student), refreshes, guarded, saving = Saving,
        written = optimizerSave != null && File.Exists(optimizerSave) && new FileInfo(optimizerSave).Length > 0,
        preserved
    });

    [DebugAction(Category, "Live: optimizer save", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void SaveOptimizer()
    {
        savedEntry = learningCache[Student];
        Autosaving.DoAutosave();
        Emit("saving_optimizer", new { started = true });
    }

    [DebugAction(Category, "Live: optimizer fast", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void OptimizerFast()
    {
        // Exercise the mod's disabled-buttons branch with the configured key, without changing user settings.
        var controls = AccessTools.TypeByName("PerformanceOptimizer.Optimization_DoPlaySettings_DoTimespeedControls");
        var disabled = AccessTools.Field(controls, "disableSpeedButtons");
        var previous = disabled.GetValue(null);
        var current = Event.current;
        try
        {
            disabled.SetValue(null, true);
            Event.current = new Event { type = EventType.KeyDown, keyCode = KeyBindingDefOf.TimeSpeed_Fast.MainKey };
            var handled = !(bool)AccessTools.Method(controls, "Prefix").Invoke(null, null);
            Emit("optimizer_fast", new { handled });
        }
        finally
        {
            Event.current = current;
            disabled.SetValue(null, previous);
        }
    }
}
