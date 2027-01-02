using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal sealed class PerformanceOptimizerSuite(Peer h, Peer c, CancellationToken token) : CompatSuite(h, c, token)
{
    private const string Mod = "taranchuk.performanceoptimizer";

    // The ranked Workshop item loads its 1.6 assembly on 1.7. Require the original package ID.
    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "performance-optimizer", "Performance Optimizer caches, autosave, rejoin and speed controls",
        [new(Mod, "Performance Optimizer", "https://steamcommunity.com/sharedfiles/filedetails/?id=2664723367", AnyGameVersion: true), Compat],
        (host, client, ct) => new PerformanceOptimizerSuite(host, client, ct));

    protected override string Prefix => "PO";
    protected override string[] CompatFor => [Mod];

    protected override IEnumerable<ModCase> ModCases() =>
    [
        new("PO01", "Reading a major passion on the client leaves both minor-passion lessons worth 100 XP", LearnAsync),
        new("PO02", "The host writes an autosave with the learning cache intact", SaveAsync),
        new("PO03", "The rejoining client refreshes caches and earns the same XP", RejoinAsync),
        new("PO04", "Fast hotkey with disabled speed buttons changes both maps", FastAsync) { NeedsWindow = true },
    ];

    private async Task<JsonObject[]> ReportsAsync()
    {
        await WaitPair();
        return [await host.EventAsync("optimizer report", "optimizer", ct), await client.EventAsync("optimizer report", "optimizer", ct)];
    }

    private async Task<JsonObject[]> LessonAsync(int step)
    {
        await client.RequestAsync("optimizer lesson", "lesson", new JsonObject { ["step"] = step }, ct);
        var until = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var pair = await ReportsAsync();
            if (pair.All(p => (int)p["step"]! == step))
            {
                CheckLesson(pair, step);
                return pair;
            }
            if (DateTime.UtcNow >= until)
                throw new CaseFailure($"Lesson {step} did not reach both games", Arr(pair));
        }
    }

    private static void CheckLesson(JsonObject[] pair, int step)
    {
        if (pair.Any(p => (int)p["pawn"]! != (int)pair[0]["pawn"]! || (int)p["level"]! != 3 ||
            (double)p["xp"]! != 100 * (step - 1) || (bool)p["cached"]! != (step > 1)))
            throw new CaseFailure($"Expected level 3 and {100 * (step - 1)} XP after step {step}", Arr(pair));
    }

    private async Task<JsonNode> LearnAsync()
    {
        var before = await LessonAsync(1);
        var ui = await client.EventAsync("optimizer inspect", "inspected", ct);
        var read = await ReportsAsync();
        var after = await LessonAsync(2);
        if ((double)ui["rate"]! != 1.5 || !(bool)ui["cached"]! || read.Any(p => (bool)p["cached"]!))
            throw new CaseFailure("Only the client's interface should cache the 150% learning rate",
                new JsonObject { ["ui"] = ui.DeepClone(), ["read"] = Arr(read) });
        return new JsonObject { ["before"] = Arr(before), ["ui"] = ui.DeepClone(), ["read"] = Arr(read), ["after"] = Arr(after) };
    }

    private async Task<JsonNode> SaveAsync()
    {
        var before = await ReportsAsync();
        CheckLesson(before, 2);
        await host.EventAsync("arm reload", "reload_armed", ct);
        await host.EventAsync("optimizer save", "saving_optimizer", ct);
        // Autosaves make a new join point here. Both games reload after the guarded file write.
        await WaitPair(p => (bool?)p[0]["reload_reconstructed"] == true && p.All(MultiplayerAcceptance.Paused));
        var after = await ReportsAsync();
        var evidence = new JsonObject { ["before"] = Arr(before), ["after"] = Arr(after) };
        if (!(bool)after[0]["guarded"]! || !(bool)after[0]["written"]! || !(bool)after[0]["preserved"]!
            || (bool)after[1]["written"]! || after.Any(p => (bool)p["saving"]! || (double)p["xp"]! != 100))
            throw new CaseFailure("Expected a guarded host snapshot, completed file and retained cache", evidence);
        evidence["lesson"] = Arr(await LessonAsync(3));
        return evidence;
    }

    private async Task<JsonNode> RejoinAsync()
    {
        var before = await ReportsAsync();
        CheckLesson(before, 3);
        await client.EventAsync("rejoin", "rejoin_requested", ct);
        var join = Arr(await WaitPair(p => (bool?)p[1]["rejoin_reconstructed"] == true && p.All(MultiplayerAcceptance.Paused)));
        var after = await ReportsAsync();
        var evidence = new JsonObject { ["before"] = Arr(before), ["join"] = join, ["after"] = Arr(after) };
        if ((int)after[0]["refreshes"]! != (int)before[0]["refreshes"]!
            || (int)after[1]["refreshes"]! <= (int)before[1]["refreshes"]!
            || after.Any(p => (double)p["xp"]! != 200 || (int)p["pawn"]! != (int)before[0]["pawn"]!))
            throw new CaseFailure("Expected a FinalizeInit refresh and the same pupil with 200 XP", evidence);
        evidence["lesson"] = Arr(await LessonAsync(4));
        return evidence;
    }

    private async Task<JsonNode> FastAsync()
    {
        var before = await WaitPair(p => p.All(MultiplayerAcceptance.Paused));
        var key = await client.EventAsync("optimizer fast", "optimizer_fast", ct);
        if (!(bool)key["handled"]!)
            throw new CaseFailure("Performance Optimizer did not handle the key", key);
        var start = MapTick(before[0]);
        bool Fast(JsonObject v) => (string?)v["maps"]![0]!["speed"] == "Fast" && MapTick(v) > start;
        var fast = await WaitPair(pair => pair.All(Fast) || pair.Any(v => MapTick(v) > start + 600), 10);
        if (!fast.All(Fast))
            throw new CaseFailure("The Fast key did not advance both maps at Fast within 600 ticks", Arr(fast));
        return new JsonObject { ["before"] = Arr(before), ["fast"] = Arr(fast) };
    }
}
