using System;
using System.Collections.Generic;
using System.Text.Json;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using RimWorld;
using Verse;

namespace LiveTests;

// Stops the game while something is still going on. The runner's own pause comes a request after the one that saw the
// condition, and on a slow connection a drive or a flight is over by then.
public static partial class Actions
{
    /// <summary>
    /// What "run until" can wait for, by name: each takes the request and returns the condition. They are asked every frame,
    /// so they only read plain fields: making a thing's buttons, for example, can change it.
    /// </summary>
    private static readonly Dictionary<string, Func<JsonElement, Func<bool>>> StopConditions = new();

    // What the running game waits for before it pauses, on the peer that was asked.
    private static Func<bool> stopWhen;
    private static string stopReason;
    private static string stopRequestId;
    private static int stopLimit;
    private static Func<int> stopClock;

    private static void RegisterRunUntil()
    {
        GuiHarmony.Patch(AccessTools.Method(typeof(Root_Play), nameof(Root_Play.Update)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(StopOnceReached)));
        StopConditions["ticks"] = request =>
        {
            var clock = ClockOf(request);
            var end = clock() + Int(request, "count", 0);
            return () => clock() >= end;
        };
        StopConditions["gone"] = request =>
        {
            var name = Str(request, "thing");
            return () => NamedThing(name) is not { Spawned: true };
        };
        StopConditions["powered"] = request =>
        {
            var power = NamedThing(Str(request, "thing")).TryGetComp<CompPowerTrader>();
            Require(power != null, "The thing uses no power");
            return () => power.PowerOn;
        };
    }

    // The game's own clock, or with "clock": "map" that of the first map. They part when the game holds a map at normal
    // speed, as it does in a fight, while the other clock goes on fast.
    private static Func<int> ClockOf(JsonElement request)
    {
        switch (Str(request, "clock"))
        {
            case null:
                return () => Find.TickManager.TicksGame;
            case "map":
                var time = Find.Maps[0].AsyncTime();
                return () => time.mapTicks;
            case var other:
                throw new InvalidOperationException($"\"clock\" is \"map\" or left out, not {other}");
        }
    }

    /// <summary>
    /// Runs the game at "speed" (Normal without one), pauses it as soon as "until" holds, one of
    /// <see cref="StopConditions"/> with its own arguments, and then reports "run_stopped". With "within" it also pauses
    /// after that many ticks, and reports "late". With "clock": "map" the ticks are those of the first map. "nothing"
    /// pauses at once and forgets what an earlier request waited for.
    /// </summary>
    [DebugAction(Category, "Live: run until", allowedGameStates = AllowedGameStates.Playing)]
    public static void RunUntil()
    {
        var request = Request();
        stopWhen = null;
        stopReason = Str(request, "until");
        stopRequestId = RequestId;
        if (stopReason == "nothing")
        {
            StopNow();
            return;
        }

        Require(stopReason != null && StopConditions.ContainsKey(stopReason), $"Unknown thing to wait for: {stopReason}");
        Require(System.Enum.TryParse(Str(request, "speed") ?? nameof(TimeSpeed.Normal), out TimeSpeed speed) && speed != TimeSpeed.Paused,
            "\"speed\" is Normal, Fast, Superfast or Ultrafast");
        stopWhen = StopConditions[stopReason](request.Clone());
        stopLimit = Int(request, "within", 0) is > 0 and var within ? ClockOf(request)() + within : int.MaxValue;
        stopClock = ClockOf(request);
        SetSpeed(speed);
    }

    private static void StopOnceReached()
    {
        if (stopWhen is not { } condition || Current.ProgramState != ProgramState.Playing)
        {
            return;
        }

        // Forgotten first, so that a condition that throws does so once.
        stopWhen = null;
        if (condition())
        {
            StopNow();
        }
        else if (stopClock() >= stopLimit)
        {
            StopNow(late: true);
        }
        else
        {
            stopWhen = condition;
        }
    }

    // The ordinary pause, a command that both peers run at the same tick.
    private static void StopNow(bool late = false)
    {
        SetSpeed(TimeSpeed.Paused);
        Emit("run_stopped", new { until = stopReason, tick = Find.TickManager.TicksGame, late }, stopRequestId);
    }
}
