using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// RimHUD: the inspect pane it draws for a pawn, or its floating window, where a player changes the pawn's allowed area,
/// outfit, food policy, timetable, self-tend, medical care and response to threats. Multiplayer syncs the game's own setters
/// for the first four and watches the last two, which the game draws; self-tend is a plain field that compat syncs. The
/// client clicks each control while RimHUD draws it, and chooses from the menu that opens. Both games must then have the
/// choice, and nothing else changed.
/// </summary>
internal sealed class RimHudSuite : CompatSuite
{
    private const string ModId = "jaxe.rimhud";

    private const string Worker = "worker";

    private const string Pet = "pet";

    private const string Inmate = "inmate";

    private const string MapB = "HUD map B";

    // The allowed area and the policies that the test mod makes.
    private const string Area = "HUD area";

    private const string Policy = "HUD policy";

    // An in-game hour.
    private const int HourTicks = 2500;

    // The client looks at each pawn for this long.
    private const int WatchHours = 3;

    // RimHUD's controls, and what each changes in the test mod's report of a pawn.
    private static readonly (string Control, string Field, string? Wanted)[] Controls =
    [
        ("Area", "area", Area),
        ("Outfit", "outfit", Policy),
        ("Food", "food", Policy),
        ("Timetable", "timetable", null),
        ("SelfTend", "self_tend", null),
    ];

    private static readonly (string Control, string Field, string? Wanted) Medical = ("Medical", "medical", null);

    private static readonly (string Control, string Field, string? Wanted) Response = ("Response", "response", null);

    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "rimhud",
        "RimHUD's buttons for a pawn's area, outfit, food policy, timetable, self-tend, medical care and response to threats",
        [
            new(ModId, "RimHUD", "https://steamcommunity.com/sharedfiles/filedetails/?id=1508850027"),
            Compat,
        ],
        (h, c, t) => new RimHudSuite(h, c, t));

    public RimHudSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
        : base(hostPeer, clientPeer, token)
    {
    }

    protected override string Prefix => "RH";

    protected override string[] CompatFor => [ModId];

    protected override bool ResyncAfterFailure => true;

    // The client reads far more of a pawn than the host while it looks at RimHUD.
    protected override bool DesyncTraces => true;

    protected override IEnumerable<ModCase> ModCases()
    {
        return
        [
            Case("RH01", "Client changes a colonist's allowed area, outfit, food policy, one timetable hour and self-tend, one at a time",
                () => ChangeAllAsync(Worker, Controls)),
            Case("RH02", "Client changes the colonist's medical care and response to threats in the pane's header",
                () => ChangeAllAsync(Worker, Medical, Response)),
            Case("RH03", "Client changes a pet's area and medical care, and a prisoner's food policy and medical care", OthersAsync),
            Case("RH04", "Client changes the same settings as in RH01 in RimHUD's floating window, while the host's is docked", FloatingAsync),
            Case("RH05", "Client changes the settings while the game runs, plays on for an hour and rejoins; they stay equal",
                () => WithOrdinaryPauseAsync(WhileRunningAsync)),
            Case("RH06", $"Client looks at a colonist, a pet and a prisoner for {WatchHours} hours each while the colony runs; no desync",
                WatchAsync),
            Case("RH07", "Host deletes an outfit and a food policy that the client's open menu lists; the colonist keeps their own",
                DeletedPolicyAsync),
            Case("RH08", "The colonist dies as the client chooses; neither game fails", DeadAsync),
            // Last: the second map stays.
            Case("RH09", "Client changes a colonist on a second map while the host looks at the first", SecondMapAsync),
        ];
    }

    // RimHUD draws nothing in a headless game. An error that a game logs fails the case that caused it.
    private ModCase Case(string id, string name, Func<Task<JsonNode>> run)
    {
        return new ModCase(id, name, () => AttributedAsync(run))
        {
            NeedsWindow = true,
        };
    }

    private async Task<JsonNode> ChangeAllAsync(string pawn, params (string Control, string Field, string? Wanted)[] changes)
    {
        var evidence = new JsonObject();
        await ChangeAsync(await LayOutAsync(), pawn, evidence, changes);
        return evidence;
    }

    private async Task<JsonNode> OthersAsync()
    {
        var evidence = new JsonObject();
        var settings = await LayOutAsync(others: true);
        settings = await ChangeAsync(settings, Pet, evidence, Controls[0], Medical);
        await ChangeAsync(settings, Inmate, evidence, Controls[2], Medical);
        return evidence;
    }

    private async Task<JsonNode> FloatingAsync()
    {
        var evidence = new JsonObject();
        var settings = await LayOutAsync();
        await SettingsAsync(client, docked: false);
        await ChangeAsync(settings, Worker, evidence, Controls);
        return evidence;
    }

    private async Task<JsonNode> WhileRunningAsync()
    {
        var expected = await LayOutAsync();
        var evidence = new JsonObject();
        await host.InvokeAsync("resume", ct);
        try
        {
            foreach (var change in Controls.Append(Medical).Append(Response))
            {
                expected = await ChooseAsync(expected, Worker, change, evidence);
            }
        }
        finally
        {
            await host.InvokeAsync("pause", ct);
        }

        await WaitSettingsAsync(expected, evidence);
        evidence["ran"] = await RunHoursAsync(1);
        await WaitSettingsAsync(expected, evidence);
        evidence["join"] = await WarmJoinAsync();
        await WaitSettingsAsync(expected, evidence);
        return evidence;
    }

    private async Task<JsonNode> WatchAsync()
    {
        await LayOutAsync(others: true);
        var evidence = new JsonObject();
        foreach (var pawn in new[] { Worker, Pet, Inmate })
        {
            var before = (int)(await client.RequestAsync("hud watch", "hud_watched", new JsonObject { ["pawn"] = pawn }, ct))["draws"]!;
            evidence[pawn + " ran"] = await RunHoursAsync(WatchHours);
            var request = new JsonObject { ["hud_needs"] = new JsonArray(Worker, Pet, Inmate) };
            evidence[pawn] = Arr(await WaitState(request));
            var state = await client.RequestAsync("state", "state", new JsonObject { ["hud_draws"] = true }, ct);
            var draws = (int)state["hud_draws"]! - before;
            evidence[pawn + " draws"] = draws;
            if (draws == 0)
            {
                throw new CaseBlocked($"The client's RimHUD drew nothing while it looked at the {pawn}. Keep both game windows visible");
            }
        }

        return evidence;
    }

    // As in the game's own menu, where Multiplayer drops the choice of a policy that is gone.
    private async Task<JsonNode> DeletedPolicyAsync()
    {
        var before = await LayOutAsync();
        var evidence = new JsonObject();
        var failures = new List<string>();
        // The colonist has another policy than the default, so that a reset to the default shows.
        var expected = before;
        foreach (var (control, field, _) in new[] { Controls[1], Controls[2] })
        {
            expected = await ChooseAsync(expected, Worker, (control, field, null), evidence);
        }

        await WaitSettingsAsync(expected, evidence);
        foreach (var (control, _, _) in new[] { Controls[1], Controls[2] })
        {
            var click = await ClickAsync(Worker, control, evidence);
            await host.RequestAsync("hud delete policies", "hud_policies_deleted", [], ct);
            await BothHaveAsync();
            await ChooseOptionAsync(IndexOf(click, Policy), evidence);
            await WaitCommandsAsync(evidence);
            try
            {
                await WaitSettingsAsync(expected, evidence);
            }
            catch (CaseFailure failure)
            {
                // Both menus are tried, so that the failure names each one.
                failures.Add($"{control}: {failure.Message}");
            }

            await LayOutAsync();
            foreach (var (again, field, _) in new[] { Controls[1], Controls[2] })
            {
                await ChooseAsync(before, Worker, (again, field, null), evidence);
            }

            await WaitSettingsAsync(expected, evidence);
        }

        return failures.Count == 0
            ? evidence
            : throw new CaseFailure(string.Join("; ", failures), evidence);
    }

    // The client's game is held back until its own player's choice reaches it, so its player chooses without having seen
    // the death, which the server has before the choice.
    private async Task<JsonNode> DeadAsync()
    {
        var evidence = new JsonObject();
        foreach (var (control, _, wanted) in Controls)
        {
            await LayOutAsync();
            // Self-tend has no menu, so its click is the choice.
            var click = control == "SelfTend" ? null : await ClickAsync(Worker, control, evidence);
            await client.RequestAsync("hold commands", "commands_held", [], ct);
            await host.RequestAsync("hud kill", "hud_killed", new JsonObject { ["pawn"] = Worker }, ct);
            if (click == null)
            {
                await ClickAsync(Worker, control, evidence);
            }
            else
            {
                await ChooseOptionAsync(wanted == null ? 1 : IndexOf(click, wanted), evidence);
            }

            await WaitCommandsAsync(evidence);
            var held = await client.EventAsync("held commands", "held_commands", ct);
            evidence[control + " held"] = held["waited"]?.DeepClone();
            if (held["waited"] is not JsonArray { Count: 2 })
            {
                throw new CaseFailure("setup: the client chose after it saw the colonist die", evidence);
            }
        }

        return evidence;
    }

    private async Task<JsonNode> SecondMapAsync()
    {
        await host.InvokeAsync("pause", ct);
        await host.RequestAsync("new map", "map_created", new JsonObject { ["name"] = MapB, ["size"] = 75 }, ct, 180);
        await BothHaveAsync(180);
        await LayOutAsync();
        const string settler = "settler";
        var settings = await LayOutAsync(settler, MapB);
        await client.RequestAsync("view", "view_requested", new JsonObject { ["map"] = MapB }, ct);
        await WaitPair(p => (int?)p[1]["current_map"] != (int?)p[0]["current_map"]);
        var evidence = new JsonObject();
        await ChangeAsync(settings, settler, evidence, [.. Controls, Medical, Response]);
        return evidence;
    }

    // Paused, with new settings for the pawns and RimHUD docked in both games. Returns the pawns' settings.
    private async Task<JsonObject> LayOutAsync(string worker = Worker, string? map = null, bool others = false)
    {
        await host.InvokeAsync("pause", ct);
        foreach (var peer in Peers)
        {
            await SettingsAsync(peer, docked: true);
        }

        await host.RequestAsync("hud layout", "hud_layout", new JsonObject { ["worker"] = worker, ["map"] = map, ["others"] = others }, ct);
        await BothHaveAsync();
        var pawns = others ? new JsonArray(worker, Pet, Inmate) : new JsonArray(worker);
        return (await WaitState(new JsonObject { ["hud_pawns"] = pawns }))[0]["hud_pawns"]!.DeepClone().AsObject();
    }

    private async Task SettingsAsync(Peer peer, bool docked)
    {
        await peer.RequestAsync("hud settings", "hud_settings", new JsonObject { ["docked"] = docked }, ct);
    }

    // Returns how many ticks the first map ran in each game.
    private async Task<JsonObject> RunHoursAsync(int hours)
    {
        var before = await Both(p => p.SnapshotAsync(ct));
        await RunAndStopAsync("ticks", new JsonObject { ["count"] = hours * HourTicks }, "Ultrafast");
        var after = await Both(p => p.SnapshotAsync(ct));
        return new JsonObject
        {
            [host.Role] = FirstMapTicks(after[0]) - FirstMapTicks(before[0]),
            [client.Role] = FirstMapTicks(after[1]) - FirstMapTicks(before[1]),
        };
    }

    private static int FirstMapTicks(JsonObject snapshot)
    {
        return (int)snapshot["maps"]![0]!["ticks"]!;
    }

    // Makes the changes one after the other, and checks all of the pawns' settings after each. Returns the last.
    private async Task<JsonObject> ChangeAsync(JsonObject before, string pawn, JsonObject evidence,
        params (string Control, string Field, string? Wanted)[] changes)
    {
        var expected = before;
        foreach (var change in changes)
        {
            expected = await ChooseAsync(expected, pawn, change, evidence);
            await WaitSettingsAsync(expected, evidence);
        }

        return expected;
    }

    // Clicks a control on the client and chooses the option that sets the wanted value, or else the first that changes
    // something. Returns the settings that both games must have then.
    private async Task<JsonObject> ChooseAsync(JsonObject before, string pawn, (string Control, string Field, string? Wanted) change,
        JsonObject evidence)
    {
        var click = await ClickAsync(pawn, change.Control, evidence);
        var expected = before.DeepClone().AsObject();
        var settings = expected[pawn]!.AsObject();
        if (change.Control == "SelfTend")
        {
            settings[change.Field] = !(bool)settings[change.Field]!;
            return expected;
        }

        var field = change.Field;
        if (change.Control == "Timetable")
        {
            settings = settings[field]!.AsObject();
            field = $"hour {click["hour"]}";
        }

        var current = (string?)settings[field];
        var index = change.Wanted == null
            ? click["values"]!.AsArray().ToList().FindIndex(v => (string?)v != current)
            : IndexOf(click, change.Wanted);
        await ChooseOptionAsync(index, evidence);
        settings[field] = click["values"]![index]!.DeepClone();
        return expected;
    }

    private async Task<JsonObject> ClickAsync(string pawn, string control, JsonObject evidence)
    {
        var request = new JsonObject { ["pawn"] = pawn, ["control"] = control };
        var click = (JsonObject)(await DrawnAsync(client, "hud click", "hud_clicked", request)).DeepClone();
        evidence[$"{pawn} {control}"] = click.DeepClone();
        if (!(bool)click["clicked"]!)
        {
            throw new CaseFailure($"RimHUD drew no {control} for the {pawn} on the client", evidence);
        }

        return (control == "SelfTend") || (click["options"]!.AsArray().Count > 0)
            ? click
            : throw new CaseFailure($"A click on {control} for the {pawn} opened no menu on the client", evidence);
    }

    private static int IndexOf(JsonObject click, string value)
    {
        var index = click["values"]!.AsArray().ToList().FindIndex(v => (string?)v == value);
        return index >= 0
            ? index
            : throw new CaseFailure($"RimHUD's {click["control"]} menu has no {value}: {click["values"]!.ToJsonString()}");
    }

    private async Task ChooseOptionAsync(int index, JsonObject evidence)
    {
        var chosen = await client.RequestAsync("hud choose", "hud_chosen", new JsonObject { ["option"] = index }, ct);
        evidence["last choice"] = chosen["option"]?.DeepClone();
    }

    // Waits until both games have run what the client's player sent since the last click.
    private async Task WaitCommandsAsync(JsonObject evidence)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var looks = new Looks();
        while (true)
        {
            var state = await client.RequestAsync("state", "state", new JsonObject { ["hud_command"] = true }, ct);
            if ((int?)state["hud_command"] is { } timer)
            {
                await WaitPair(p => p.All(v => (int)v["timer"]! > timer));
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new CaseFailure("The client's choice sent no command", evidence);
            }

            await looks.NextAsync(ct);
        }
    }

    // Waits until both games have these settings. A failure names the peer, the pawn and the setting.
    private async Task WaitSettingsAsync(JsonObject expected, JsonObject evidence)
    {
        var request = new JsonObject { ["hud_pawns"] = new JsonArray(expected.Select(p => (JsonNode)p.Key).ToArray()) };
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var looks = new Looks();
        while (true)
        {
            await WaitPair();
            var found = await Both(async p => (await p.RequestAsync("state", "state", request, ct))["hud_pawns"]!.DeepClone().AsObject());
            var wrong = found.SelectMany((f, i) => Acceptance.Differences(expected, f, "wanted", i == 0 ? host.Role : client.Role)).ToList();
            if (wrong.Count == 0)
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                evidence["settings"] = Arr(found);
                throw new CaseFailure("Settings are wrong: " + string.Join("; ", wrong.Take(10)), evidence);
            }

            await looks.NextAsync(ct);
        }
    }
}
