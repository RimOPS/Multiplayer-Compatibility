using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// Work Priority Auto-Optimiser: one press sets the priority of every kind of work for one colonist or for all of them,
/// from their skills and from the settings of the player who pressed, which each player has their own of. Both games must
/// end with what the mod works out in single player, and the press must not send a command for every priority. The host
/// only lays cases out and lets the game run, except where a case says that it presses too.
/// </summary>
internal sealed class WorkPriorityOptimiserSuite : CompatSuite
{
    private const string ModId = "cash.workpriorityoptimiser";

    // How many commands one press may send. Fixed, as it must not grow with the colonists or the kinds of work: a colony
    // of nine has about 180 priorities.
    private const int MaxCommands = 5;

    private const string MapB = "optimiser map B";

    // An in-game hour.
    private const int HourTicks = 2500;

    // The mod's defaults: a colonist's first 3 kinds of work get priority 1, and the next, up to the sixth, priority 2.
    private const int DefaultHigh = 3;

    private const int DefaultMedium = 6;

    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "work-priority-optimiser",
        "Work Priority Auto-Optimiser's buttons for one colonist and for all of them",
        [
            new(ModId, "Work Priority Auto-Optimiser (WPO)", "https://steamcommunity.com/sharedfiles/filedetails/?id=3617850833",
                AnyGameVersion: true),
            Compat,
        ],
        (h, c, t) => new WorkPriorityOptimiserSuite(h, c, t));

    public WorkPriorityOptimiserSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
        : base(hostPeer, clientPeer, token)
    {
    }

    protected override string Prefix => "WPO";

    protected override string[] CompatFor => [ModId];

    protected override bool ResyncAfterFailure => true;

    protected override IEnumerable<ModCase> ModCases()
    {
        return
        [
            new("WPO01", "Client optimises all colonists; the work priorities are equal on both peers, with at most "
                + $"{MaxCommands} commands", OptimiseAllAsync) { NeedsWindow = true },
            new("WPO02", "Client optimises one colonist; only that colonist's priorities change, alike on both peers", OptimiseOneAsync)
            {
                NeedsWindow = true,
            },
            new("WPO03", "Client optimises with its own settings, a colonist and a kind of work left out, then the host with its own; "
                + "both peers follow the player who pressed", OwnSettingsAsync) { NeedsWindow = true },
            new("WPO04", "Both players optimise at the same moment with different settings; both peers end with one player's "
                + "priorities, not a mix", BothAtOnceAsync) { NeedsWindow = true },
            new("WPO05", "Client optimises while the game runs, plays on for an hour and rejoins; the priorities stay equal",
                WhileRunningAsync) { NeedsWindow = true },
            new("WPO06", "Client optimises twice with manual priorities off, with other settings the second time; both peers have the "
                + "second priorities", ManualOffAsync) { NeedsWindow = true },
            // Last: the second map stays.
            new("WPO07", "Client optimises colonists on two maps; the priorities of both maps are equal on both peers", TwoMapsAsync)
            {
                NeedsWindow = true,
            },
        ];
    }

    private async Task<JsonNode> OptimiseAllAsync()
    {
        var before = await LayOutAsync();
        var press = await PressAsync(client);
        var evidence = new JsonObject { ["before"] = before.DeepClone(), ["press"] = press };
        var after = await WaitTablesAsync(Expected(before, press), evidence);
        await RequireFewCommandsAsync(client, evidence);
        // The default settings give each colonist three kinds of work with priority 1.
        var first = after.Select(p => p.Value!.AsObject().Count(w => (int)w.Value! == 1)).ToList();
        return first.All(n => n == DefaultHigh)
            ? evidence
            : throw new CaseFailure($"Wanted {DefaultHigh} kinds of work with priority 1 for each colonist, not "
                + string.Join(", ", first), evidence);
    }

    private async Task<JsonNode> OptimiseOneAsync()
    {
        var before = await LayOutAsync();
        const string worker = "worker 2";
        var press = await PressAsync(client, worker);
        var evidence = new JsonObject { ["before"] = before.DeepClone(), ["press"] = press };
        var after = await WaitTablesAsync(Expected(before, press), evidence);
        await RequireFewCommandsAsync(client, evidence);
        var changed = after.Where(p => !JsonNode.DeepEquals(p.Value, before[p.Key])).Select(p => p.Key).ToList();
        return changed is [worker]
            ? evidence
            : throw new CaseFailure($"Wanted only {worker}'s priorities changed, not those of: {string.Join(", ", changed)}", evidence);
    }

    private async Task<JsonNode> OwnSettingsAsync()
    {
        var before = await LayOutAsync();
        const string leftOut = "worker 3";
        // The window lists the colonists and the kinds of work with two spaces before their names.
        var used = await UseSettingsAsync(client, ModId,
            [("Strict Priority 4", false), ("slider 1", 5), ("  " + leftOut, true), ("  mine", true)]);
        var evidence = new JsonObject { ["before"] = before.DeepClone(), ["settings"] = used };
        var settings = await SettingsAsync();
        evidence["settings_after"] = Arr(settings);
        if (((int)settings[0]["high"]! != DefaultHigh) || ((int)settings[1]["high"]! != 5) || (settings[1]["pawns"]!.AsArray().Count != 1)
            || (settings[1]["work"]!.AsArray().Count != 1))
        {
            throw new CaseFailure("setup: wanted the client's settings changed and the host's not", evidence);
        }

        var press = await PressAsync(client);
        evidence["client_press"] = press;
        var after = await WaitTablesAsync(Expected(before, press), evidence);
        await RequireFewCommandsAsync(client, evidence);
        if (!JsonNode.DeepEquals(after[leftOut], before[leftOut]))
        {
            throw new CaseFailure($"{leftOut} is left out in the client's settings, but has other priorities", evidence);
        }

        var hostPress = await PressAsync(host);
        evidence["host_press"] = hostPress;
        var afterHost = await WaitTablesAsync(Expected(after, hostPress), evidence);
        return !JsonNode.DeepEquals(after, afterHost)
            ? evidence
            : throw new CaseFailure("The host's settings gave the same priorities as the client's, so the case shows nothing", evidence);
    }

    // The client's game is held back until its own player's command reaches it, so its player presses without having seen
    // the host's press. Without that, one press would be over before the other. The client gives priority 3, which the
    // colonists have already, where the host gives 2: a press that sends only what it changes leaves the host's 2 there.
    private async Task<JsonNode> BothAtOnceAsync()
    {
        var before = await LayOutAsync(clientMedium: DefaultHigh);
        await client.RequestAsync("hold commands", "commands_held", [], ct);
        var hostPress = await PressAsync(host);
        var clientPress = await PressAsync(client);
        var evidence = new JsonObject { ["before"] = before.DeepClone(), ["host_press"] = hostPress, ["client_press"] = clientPress };
        var ofHost = Expected(before, hostPress);
        var ofClient = Expected(before, clientPress);
        if (JsonNode.DeepEquals(ofHost, ofClient))
        {
            throw new CaseFailure("setup: both players' settings give the same priorities", evidence);
        }

        // The host's command came first, so the client's is the last word.
        await WaitTablesAsync(ofClient, evidence);
        return evidence;
    }

    private async Task<JsonNode> WhileRunningAsync()
    {
        var before = await LayOutAsync();
        await host.InvokeAsync("resume", ct);
        var evidence = new JsonObject { ["before"] = before.DeepClone() };
        JsonObject press;
        try
        {
            press = await PressAsync(client);
        }
        finally
        {
            await host.InvokeAsync("pause", ct);
        }

        evidence["press"] = press;
        var expected = Expected(before, press);
        await WaitTablesAsync(expected, evidence);
        await RequireFewCommandsAsync(client, evidence);
        var start = (int)(await host.SnapshotAsync(ct))["game_tick"]!;
        await RunPairUntil(p => p.All(v => (int)v["game_tick"]! >= start + HourTicks), speed: "Superfast");
        await WaitTablesAsync(expected, evidence);
        evidence["join"] = await WarmJoinAsync();
        await WaitTablesAsync(expected, evidence);
        return evidence;
    }

    // With manual priorities off the work tab shows only whether a colonist does a kind of work, but the mod still sets
    // priorities, which show once a player turns manual priorities on. The second press gives priority 3 where the first
    // gave 1, which the game reports as 3 too.
    private async Task<JsonNode> ManualOffAsync()
    {
        var before = await LayOutAsync(manual: false, clientHigh: DefaultMedium);
        var first = await PressAsync(client);
        var evidence = new JsonObject { ["before"] = before.DeepClone(), ["first_press"] = first };
        var after = await WaitTablesAsync(Expected(before, first), evidence);
        await SetSettingsAsync(client, DefaultHigh, DefaultHigh);
        var second = await PressAsync(client);
        evidence["second_press"] = second;
        await WaitTablesAsync(Expected(after, second), evidence);
        return evidence;
    }

    private async Task<JsonNode> TwoMapsAsync()
    {
        await host.InvokeAsync("pause", ct);
        await host.RequestAsync("new map", "map_created", new JsonObject { ["name"] = MapB, ["size"] = 75 }, ct, 180);
        await BothHaveAsync(180);
        await LayOutAsync();
        var before = await LayOutAsync(prefix: "settler", map: MapB, count: 3);
        var press = await PressAsync(client);
        var evidence = new JsonObject { ["before"] = before.DeepClone(), ["press"] = press };
        var after = await WaitTablesAsync(Expected(before, press), evidence);
        await RequireFewCommandsAsync(client, evidence);
        return new[] { "worker 1", "settler 1" }.All(n => !JsonNode.DeepEquals(after[n], before[n]))
            ? evidence
            : throw new CaseFailure("The press did not change the priorities of the colonists of both maps", evidence);
    }

    // Paused, every colonist with priority 3 for all work, and the mod's default settings for both players, except the
    // client's numbers given here. Returns the priorities.
    private async Task<JsonObject> LayOutAsync(bool manual = true, int clientHigh = DefaultHigh, int clientMedium = DefaultMedium,
        string prefix = "worker", string? map = null, int count = 6)
    {
        await host.InvokeAsync("pause", ct);
        await SetSettingsAsync(host, DefaultHigh, DefaultMedium);
        await SetSettingsAsync(client, clientHigh, clientMedium);
        var request = new JsonObject { ["prefix"] = prefix, ["map"] = map, ["count"] = count, ["manual"] = manual };
        await host.RequestAsync("optimiser layout", "optimiser_layout", request, ct);
        await BothHaveAsync();
        return Tables((await WaitPeersAsync(TablesRequest(), []))[0]);
    }

    private async Task SetSettingsAsync(Peer peer, int high, int medium)
    {
        await peer.RequestAsync("optimiser settings", "optimiser_settings", new JsonObject { ["high"] = high, ["medium"] = medium }, ct);
    }

    private async Task<JsonObject[]> SettingsAsync()
    {
        return await Both(async p => (await p.RequestAsync("state", "state", new JsonObject { ["optimiser_settings"] = true }, ct))
            ["optimiser_settings"]!.DeepClone().AsObject());
    }

    // Presses the button of one colonist, or the one for all of them.
    private async Task<JsonObject> PressAsync(Peer peer, string? pawn = null)
    {
        var press = (JsonObject)(await DrawnAsync(peer, "optimise work", "work_optimised", new JsonObject { ["pawn"] = pawn })).DeepClone();
        return (bool)press["pressed"]!
            ? press
            : throw new CaseFailure($"The mod's window drew no button \"{press["button"]}\" on the {peer.Role}", press);
    }

    // What the priorities must be after a press: those the mod worked out for it, and the old ones where it sets none.
    private static JsonObject Expected(JsonObject before, JsonObject press)
    {
        var expected = before.DeepClone().AsObject();
        foreach (var (pawn, works) in press["worked_out"]!.AsObject())
        {
            foreach (var (work, priority) in works!.AsObject())
            {
                var set = (int)priority!;
                if (set >= 0)
                {
                    expected[pawn]![work] = set;
                }
            }
        }

        return expected;
    }

    // Waits until both games have these priorities. A failure names the peer, the colonist and the kind of work.
    private async Task<JsonObject> WaitTablesAsync(JsonObject expected, JsonObject evidence)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var looks = new Looks();
        while (true)
        {
            await WaitPair();
            var tables = await Both(async p => Tables(new JsonObject
            {
                ["state"] = (await p.RequestAsync("state", "state", TablesRequest(), ct)).DeepClone(),
            }));
            var wrong = new[] { host, client }.SelectMany((p, i) => Wrong(p.Role, expected, tables[i])).ToList();
            if (wrong.Count == 0)
            {
                return tables[0];
            }

            if (DateTime.UtcNow >= deadline)
            {
                evidence["tables"] = Arr(tables);
                throw new CaseFailure($"{wrong.Count} work priorities are wrong: " + string.Join("; ", wrong.Take(10)), evidence);
            }

            await looks.NextAsync(ct);
        }
    }

    private static IEnumerable<string> Wrong(string peer, JsonObject expected, JsonObject table)
    {
        foreach (var pawn in expected.Select(p => p.Key).Union(table.Select(p => p.Key)))
        {
            if ((expected[pawn] == null) || (table[pawn] == null))
            {
                yield return $"{pawn} is {(table[pawn] == null ? "missing" : "new")} on the {peer}";
                continue;
            }

            foreach (var (work, priority) in expected[pawn]!.AsObject())
            {
                if ((int)priority! != (int)table[pawn]![work]!)
                {
                    yield return $"{pawn} {work} is {table[pawn]![work]} on the {peer}, not {priority}";
                }
            }
        }
    }

    // Asked once the priorities have arrived: then the player's commands have too.
    private async Task RequireFewCommandsAsync(Peer peer, JsonObject evidence)
    {
        var state = await peer.RequestAsync("state", "state", new JsonObject { ["press_commands"] = true }, ct);
        var commands = state["press_commands"]!;
        evidence["commands"] = commands.DeepClone();
        var count = (int)commands["count"]!;
        Console.WriteLine($"Commands sent by one press on the {peer.Role}: {count}, run at this many ticks: {commands["timers"]}");
        if (count is < 1 or > MaxCommands)
        {
            throw new CaseFailure($"One press sent {count} commands, not 1 to {MaxCommands}", evidence);
        }
    }

    private static JsonObject TablesRequest()
    {
        return new JsonObject { ["work_tables"] = true };
    }

    private static JsonObject Tables(JsonObject report)
    {
        return report["state"]!["work_tables"]!.DeepClone().AsObject();
    }
}
