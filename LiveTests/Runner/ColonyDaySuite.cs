using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// One colony day with the player's whole default mod list, in one colony that goes on from case to case. Each case lays
/// out a scene for the mods it is about, the client gives the orders a player would, and the game runs to a checkpoint
/// where both peers must have noted the same things happening at the same ticks (who was tended, what was eaten, cleaned,
/// stored, built and hit) and have the same colonists doing the same jobs. The suite of each mod tests that mod closely;
/// this one looks for mods that part the peers only together, so the first desync is its main failure, and the case
/// names the mods whose code ran where the games parted. Triage is Search and Rescue's, the mod of the list that treats
/// the dying first.
/// </summary>
internal sealed class ColonyDaySuite : CompatSuite
{
    private const string BillDialog = "RimWorld.Dialog_BillConfig";

    private const string LandingWindow = "PrepareLanding.MainWindow";

    private const string CtrlFWindow = "Ctrl_F.CtrlFSearchWindow";

    // The ticks the patients lie untended before the doctor is free, as in the search-and-rescue suite.
    private const int SettleTicks = 625;

    // Dirt is not cleaned in its first 600 ticks.
    private const int DirtSettles = 700;

    private const int QuarterDay = 15000;

    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "colony-day",
        "A colony day with a player's default mod list, with orders from the client",
        DefaultModsSuite.Definition.Mods,
        (h, c, t) => new ColonyDaySuite(h, c, t));

    // The last mark the client sent.
    private int _mark;

    public ColonyDaySuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
        : base(hostPeer, clientPeer, token)
    {
    }

    protected override string Prefix => "CD";

    protected override string[] CompatFor =>
    [
        "unlimitedhugs.allowtool",
        "petetimessix.categorizedcleaning.combo",
        "avilmask.commonsense",
        "mehni.pickupandhaul",
        "petetimessix.simplesidearms",
    ];

    protected override bool DesyncTraces => true;

    // Each case lays out its own scene, whatever the one before did.
    protected override bool ResyncAfterFailure => true;

    protected override IEnumerable<ModCase> ModCases()
    {
        return
        [
            Day("CD-triage", "The doctor the client undrafts tends the far patient who bleeds out first, then the near one", TriageAsync),
            Day("CD-food", "A hungry colonist eats the meal that spoils first, and another eats the meal a third one carries", FoodAsync),
            Day("CD-haul", "One colonist hauls stacks in its inventory while another cleans the kitchen, the bedroom, then outdoors",
                HaulAsync),
            Day("CD-room", "The client right-clicks in a dirty room that has just become a kitchen; both peers clean alike", RoomAsync),
            Day("CD-orders", "The client orders a drafted rescue, an animal shooed, steel destroyed and a dog petted", OrdersAsync),
            Day("CD-bills", "A workbench burns down and the client has it rebuilt; its bills come back alike, and the client moves one",
                BillsAsync),
            Day("CD-bills-join", "The client joins again between the fire and the rebuilding; the bills still come back alike",
                () => WithOrdinaryPauseAsync(BillsJoinAsync)),
            Day("CD-walk-join", "The client joins while a drafted colonist walks to a place that has just been walled in",
                () => WithOrdinaryPauseAsync(WalkJoinAsync)),
            Day("CD-fight", "A colonist with a pistol and a knife fights raiders while the peers look at different maps", FightAsync),
            Day("CD-day", "The colony runs a whole day, with an order from the client at each quarter", WholeDayAsync),
            // Last: they need windows that are drawn.
            Day("CD-bills-edit", "The client changes the count of a restored bill in its details window; the host has it too",
                BillsEditAsync) with { NeedsWindow = true },
            Day("CD-smoke", "The client opens Prepare Landing, toggles the turret overlay and keeps Ctrl F open while the game runs",
                SmokeAsync) with { NeedsWindow = true },
        ];
    }

    private ModCase Day(string id, string name, Func<Task<JsonNode>> run)
    {
        return new ModCase(id, name, () => AttributedAsync(run));
    }

    private async Task<JsonNode> TriageAsync()
    {
        var evidence = new JsonObject { ["scene"] = await SceneAsync("triage") };
        await DraftAsync("cd doctor", true);
        await RunTicksAsync(SettleTicks);
        evidence["settled"] = await CheckpointAsync();
        await DraftAsync("cd doctor", false);
        await RunUntilNotedAsync(new JsonObject { ["tended"] = 2 }, within: 5000);
        var tended = await CheckpointAsync();
        evidence["tended"] = tended;
        var order = Notes(tended, "tended").Select(n => n.Split(" by ")[0]).ToList();
        Expect(order.SequenceEqual(["cd far", "cd near"]), $"The doctor tended {Listed(order)}, not the far patient first", evidence);
        return evidence;
    }

    private async Task<JsonNode> FoodAsync()
    {
        var evidence = new JsonObject { ["scene"] = await SceneAsync("food") };
        await AllowAsync("cd fresh meal");
        await AllowAsync("cd spoiling meal");
        await RunUntilNotedAsync(new JsonObject { ["ate"] = 1 }, within: 3000);
        var spoiling = await CheckpointAsync();
        evidence["spoiling"] = spoiling;
        Expect(Notes(spoiling, "ate").Single().StartsWith("cd spoiling meal by cd eater", StringComparison.Ordinal),
            $"The eater did not eat the spoiling meal: {Listed(Notes(spoiling, "ate"))}", evidence);

        evidence["carried_scene"] = await SceneAsync("carried meal");
        await DraftAsync("cd diner", false);
        await RunUntilNotedAsync(new JsonObject { ["ate"] = 1 }, within: 3000);
        var carried = await CheckpointAsync();
        evidence["carried"] = carried;
        Expect(Notes(carried, "ate").Single().StartsWith("cd carried meal by cd diner", StringComparison.Ordinal),
            $"The diner did not eat the meal another colonist carried: {Listed(Notes(carried, "ate"))}", evidence);
        return evidence;
    }

    private async Task<JsonNode> HaulAsync()
    {
        var evidence = new JsonObject { ["scene"] = await SceneAsync("haul and clean") };
        var dirt = evidence["scene"]!["dirt"]!.AsArray().Select(id => $"{(int)id!} ").ToArray();
        Expect(dirt.Length == 12, $"Expected 12 original dirt targets, found {dirt.Length}", evidence);
        // The cleaner starts when the dirt may be cleaned; the hauler once the client allows the stacks.
        await RunTicksAsync(DirtSettles);
        foreach (var item in new[] { "cd far knife", "cd near knife", "cd steel" })
        {
            await AllowAsync(item);
        }

        await DraftAsync("cd cleaner", false);
        var checkpoints = new JsonArray();
        evidence["checkpoints"] = checkpoints;
        for (var i = 0; i < 4; i++)
        {
            await RunTicksAsync(250);
            checkpoints.Add((JsonNode)await CheckpointAsync(HaulState()));
        }

        var required = new JsonObject { ["stored"] = 3 };
        foreach (var target in dirt)
        {
            required[$"cleaned: {target}"] = 1;
        }

        await RunUntilNotedAsync(required, within: 6000);
        var done = await CheckpointAsync(HaulState());
        evidence["done"] = done;
        var held = done["haul_log"]!.AsArray().Where(n => (string?)n!["what"] == "picked up").Select(n => (int)n!["held"]!).DefaultIfEmpty().Max();
        Expect(held >= 2, $"The hauler never held more than {held} stacks in its inventory, so Pick Up And Haul did not haul", evidence);

        // The cells of the scene: the kitchen is 10 cells east of the map's centre, the bedroom 6 west, both north of it.
        var kitchen = Cell(evidence["scene"]!, "cd stove");
        var bedroom = Cell(evidence["scene"]!, "cd bed");
        var order = Notes(done, "cleaned").Where(n => dirt.Any(id => n.StartsWith(id, StringComparison.Ordinal)))
            .Select(n => Near(n, kitchen) ? "kitchen" : Near(n, bedroom) ? "bedroom" : "outdoors").ToList();
        var wanted = new[] { "kitchen", "bedroom", "outdoors" }.SelectMany(r => Enumerable.Repeat(r, 4));
        Expect(order.SequenceEqual(wanted), $"The cleaner did not go by Categorized Cleaning's order: {Listed(order)}", evidence);
        return evidence;
    }

    private static JsonObject HaulState()
    {
        return new JsonObject { ["haul_log"] = true, ["hauling"] = new JsonObject { ["pawn"] = "cd hauler" }, ["day_filth"] = true };
    }

    private async Task<JsonNode> RoomAsync()
    {
        var evidence = new JsonObject { ["scene"] = await SceneAsync("room") };
        await RunTicksAsync(DirtSettles);
        await DraftAsync("cd cleaner", false);
        await host.RequestAsync("day stove", "day_stove", new JsonObject { ["near"] = "cd stool" }, ct);
        await BothHaveAsync();
        evidence["before"] = await CheckpointAsync(new JsonObject { ["day_filth"] = true });
        // The menu names the room, "Clean the kitchen", so the client's game works out what the room is now.
        await Select(client, "cd cleaner");
        var menu = await OpenRightClickMenu(client, "cd stool");
        evidence["menu"] = menu.DeepClone();
        Expect(menu["keys"]!.AsArray().Any(k => (string?)k == "CleanRoom"), $"The client's menu offers no cleaning: {menu["options"]?.ToJsonString()}", evidence);
        foreach (var peer in Peers)
        {
            // Read once and for evidence: what each peer's lists are before the game runs on.
            evidence["lists_" + peer.Role] = (await peer.RequestAsync("state", "state", new JsonObject { ["day_filth"] = true }, ct)).DeepClone();
        }

        await RunUntilNotedAsync(new JsonObject { ["cleaned"] = 8 }, within: 6000);
        evidence["done"] = await CheckpointAsync(new JsonObject { ["day_filth"] = true });
        return evidence;
    }

    private async Task<JsonNode> OrdersAsync()
    {
        var evidence = new JsonObject { ["scene"] = await SceneAsync("orders") };
        await DraftAsync("cd rescuer", true);
        await Select(client, "cd rescuer");
        evidence["rescue"] = (await RightClick(client, "cd victim", "Rescue")).DeepClone();
        await Select(client, "cd petter");
        evidence["pet"] = (await RightClick(client, "cd dog", "NM_PetAnimal")).DeepClone();
        await Designate(client, "Shoo.Designator_Shoo", at: "cd hare");
        await Designate(client, "DestroyItem.Designator_DestroyItem", at: "cd steel");
        await BothRanOrdersAsync();
        var ordered = await CheckpointAsync(new JsonObject { ["designations"] = new JsonArray("cd hare", "cd steel") });
        evidence["ordered"] = ordered;
        Expect(ordered["designations"]!["cd hare"]!.AsArray().Any(d => (string?)d == "Shoo")
            && ordered["designations"]!["cd steel"]!.AsArray().Any(d => (string?)d == "Designation_DestroyItem"),
            $"The hare and the steel are not both marked: {ordered["designations"]!.ToJsonString()}", evidence);
        await RunUntilNotedAsync(new JsonObject
        {
            ["tucked"] = 1, ["undrafted"] = 1, ["petted"] = 1, ["undesignated"] = 1, ["destroyed"] = 1,
        }, within: 6000);
        var done = await CheckpointAsync();
        evidence["done"] = done;
        Expect(Notes(done, "tucked").Single() == "cd victim into cd bed", "The victim is not in the bed", evidence);
        Expect(Notes(done, "undrafted").Single() == "cd rescuer", "The rescuer was not undrafted after the rescue", evidence);
        Expect(Notes(done, "undesignated").Any(n => n == "Shoo on cd hare"), "The hare was not shooed", evidence);
        Expect(Notes(done, "destroyed").Single() == "cd steel", "The steel was not destroyed", evidence);
        var cooldowns = new JsonObject();
        foreach (var peer in Peers)
        {
            cooldowns[peer.Role] = (await peer.RequestAsync("nuzzle cooldowns", "nuzzle_cooldowns", new JsonObject(), ct))["cooldowns"]!.DeepClone();
        }

        evidence["cooldowns"] = cooldowns;
        Expect(JsonNode.DeepEquals(cooldowns[host.Role], cooldowns[client.Role]) && (cooldowns[host.Role]!.AsObject().Count == 1),
            $"The dog's petting cooldown differs: {cooldowns.ToJsonString()}", evidence);
        return evidence;
    }

    private async Task<JsonNode> BillsAsync()
    {
        var (evidence, bench) = await BurnBenchAsync();
        var restored = await RebuildAsync(evidence, bench);
        // The client moves the last restored bill to the top, one place at a time as its arrow does.
        await client.RequestAsync("day bill", "day_bill", At(bench, ("index", 2), ("move", -2)), ct);
        await BothRanOrdersAsync();
        var moved = await CheckpointAsync(new JsonObject { ["day_bills"] = At(bench) });
        evidence["moved"] = moved;
        var wanted = new JsonArray(restored[2]!.DeepClone(), restored[0]!.DeepClone(), restored[1]!.DeepClone());
        Expect(JsonNode.DeepEquals(moved["day_bills"], wanted), "The bill the client moved is not at the top on both peers: "
            + moved["day_bills"]!.ToJsonString(), evidence);
        return evidence;
    }

    private async Task<JsonNode> BillsJoinAsync()
    {
        var (evidence, bench) = await BurnBenchAsync();
        evidence["join"] = await WarmJoinAsync();
        await RebuildAsync(evidence, bench);
        return evidence;
    }

    // Loading ends the walk, and the colonist's next job starts before the mods have heard that a game was loaded.
    private async Task<JsonNode> WalkJoinAsync()
    {
        var evidence = new JsonObject { ["scene"] = await SceneAsync("walk") };
        await DraftAsync("cd walker", true);
        await Select(client, "cd walker");
        evidence["order"] = (await RightClick(client, "cd steel", "GoHere")).DeepClone();
        await BothRanOrdersAsync();
        await RunTicksAsync(60);
        await host.RequestAsync("day wall", "day_wall", new JsonObject { ["around"] = "cd steel" }, ct);
        await BothHaveAsync();
        var walking = await CheckpointAsync();
        evidence["walking"] = walking;
        var start = Cell(evidence["scene"]!, "cd walker");
        var walled = Cell(evidence["scene"]!, "cd steel");
        var onTheWay = PawnCell(walking, "cd walker");
        Expect((onTheWay != start) && !InWalls(onTheWay, walled), $"The walker is at {onTheWay}, not on the way from {start} to {walled}", evidence);
        evidence["join"] = await WarmJoinAsync();
        await ForgetAsync();
        // A colonist who cannot get there waits 250 ticks first.
        await RunTicksAsync(600, "Superfast");
        var joined = await CheckpointAsync();
        evidence["joined"] = joined;
        // The checkpoint found both the same on both peers.
        var end = PawnCell(joined, "cd walker");
        Expect(!InWalls(end, walled), $"The walker got to {end}, inside the walls around {walled}", evidence);
        Expect((bool?)joined["day_pawns"]!["cd walker"]!["drafted"] == true, "The walker is not drafted any more", evidence);
        return evidence;
    }

    private async Task<JsonNode> BillsEditAsync()
    {
        var (evidence, bench) = await BurnBenchAsync();
        var restored = await RebuildAsync(evidence, bench);
        await client.RequestAsync("day bill", "day_bill", At(bench, ("index", 0)), ct);
        try
        {
            evidence["edit"] = (await GuiWindow(client, BillDialog, "bill.repeatCount", 9)).DeepClone();
        }
        finally
        {
            await CloseAsync(BillDialog);
        }

        var wanted = restored.DeepClone().AsArray();
        wanted[0]!["repeatCount"] = 9;
        // Multiplayer may still be buffering the edit when a later client command arrives.
        var id = (string)wanted[0]!["load_id"]!;
        var state = new JsonObject { ["day_bills"] = At(bench) };
        int? Count(JsonNode snapshot)
        {
            return (int?)snapshot["day_bills"]?.AsArray().FirstOrDefault(b => (string?)b!["load_id"] == id)?["repeatCount"];
        }

        try
        {
            await WaitPeersAsync(state, [], peer => Count(peer["state"]!) == 9);
        }
        catch (CaseFailure e)
        {
            var hostBills = await host.RequestAsync("state", "state", state, ct);
            var clientBills = await client.RequestAsync("state", "state", state, ct);
            evidence["host"] = hostBills.DeepClone();
            evidence["client"] = clientBills.DeepClone();
            throw new CaseFailure($"Expected {id} repeatCount 9, host {Count(hostBills)?.ToString() ?? "missing"}, "
                + $"client {Count(clientBills)?.ToString() ?? "missing"}. {e.Message}", evidence);
        }

        var edited = await CheckpointAsync(state);
        evidence["edited"] = edited;
        Expect(JsonNode.DeepEquals(edited["day_bills"], wanted), "The restored bill the client set to 9 is not so on both peers: "
            + edited["day_bills"]!.ToJsonString(), evidence);
        return evidence;
    }

    // The bench with its bills burns down. Returns the bench's cell, and in the evidence the bills as they were.
    private async Task<(JsonObject Evidence, (int X, int Z) Bench)> BurnBenchAsync()
    {
        var scene = await SceneAsync("bills");
        var bench = Cell(scene, "cd bench");
        var before = await CheckpointAsync(new JsonObject { ["day_bills"] = At(bench) });
        var evidence = new JsonObject { ["scene"] = scene, ["bills"] = before["day_bills"]!.DeepClone() };
        await host.RequestAsync("day burn", "day_burn", new JsonObject { ["bench"] = "cd bench" }, ct);
        await BothHaveAsync();
        // The rejoin case's ordinary pause would otherwise run this and the rebuilding at Normal.
        await RunAndStopAsync("gone", new JsonObject { ["thing"] = "cd bench", ["within"] = 5000 }, "Superfast");
        await host.RequestAsync("day douse", "day_douse", new JsonObject(), ct);
        await BothHaveAsync();
        var burnt = await CheckpointAsync(new JsonObject { ["day_bills"] = At(bench) });
        evidence["burnt"] = burnt;
        Expect(burnt["day_bills"] == null, "A bench still stands where the fire was", evidence);
        return (evidence, bench);
    }

    // The client places the bench again where it stood and a colonist builds it. Its bills must be those of before the
    // fire, load IDs included, on both peers.
    private async Task<JsonArray> RebuildAsync(JsonObject evidence, (int X, int Z) bench)
    {
        await ForgetAsync();
        await client.RequestAsync("day build", "day_build", At(bench, ("def", "HandTailoringBench"), ("stuff", "WoodLog")), ct);
        await BothRanOrdersAsync();
        await RunUntilNotedAsync(new JsonObject { ["built"] = 1 }, within: 12000, "Superfast");
        var built = await CheckpointAsync(new JsonObject { ["day_bills"] = At(bench) });
        evidence["built"] = built;
        var bills = built["day_bills"]?.AsArray() ?? throw new CaseFailure("No bench stands where the client placed it", evidence);
        Expect(JsonNode.DeepEquals(bills, evidence["bills"]), "The rebuilt bench's bills are not those it had: before "
            + $"{evidence["bills"]!.ToJsonString()}, after {bills.ToJsonString()}", evidence);
        return bills;
    }

    private async Task<JsonNode> FightAsync()
    {
        var evidence = new JsonObject { ["scene"] = await SceneAsync("fight") };
        await host.RequestAsync("new map", "map_created", new JsonObject { ["name"] = "outpost", ["size"] = 75 }, ct, timeoutSeconds: 120);
        await BothHaveAsync(120);
        await Select(client, "cd fighter");
        evidence["knife"] = (await RightClick(client, "cd knife", "Equip", "as sidearm")).DeepClone();
        await BothRanOrdersAsync();
        await RunAndStopAsync("gone", new JsonObject { ["thing"] = "cd knife", ["within"] = 1500 });
        evidence["client_away"] = await RaidAsync("cd raider 1", away: client);
        evidence["host_away"] = await RaidAsync("cd raider 2", away: host);
        return evidence;
    }

    // A raider with a club fights at close range while one peer looks at the other map. It is then removed: it
    // could still get up, or die, during the next raid.
    private async Task<JsonNode> RaidAsync(string raider, Peer away)
    {
        await DraftAsync("cd fighter", true);
        await ForgetAsync();
        await host.RequestAsync("day raider", "day_raider", new JsonObject { ["name"] = raider, ["against"] = "cd fighter" }, ct);
        await BothHaveAsync();
        await away.RequestAsync("view", "view_requested", new JsonObject { ["map"] = "outpost" }, ct);
        JsonObject fought;
        try
        {
            await RunUntilNotedAsync(new JsonObject { [$"fell: {raider} "] = 1 }, within: 5000);
            fought = await CheckpointAsync();
            var hits = Notes(fought, "hit").Where(n => n.StartsWith(raider, StringComparison.Ordinal)).ToList();
            Expect(hits.Count > 0, $"Nobody hit {raider}, so there was no damage to show", fought);
            Expect(Notes(fought, "armed").Any(n => n == "cd fighter with MeleeWeapon_Knife"),
                "The fighter never drew the knife, so Simple Sidearms did not act", fought);
        }
        finally
        {
            await away.RequestAsync("view", "view_requested", new JsonObject(), ct);
        }

        await host.RequestAsync("remove patients", "patients_removed", new JsonObject { ["names"] = new JsonArray(raider) }, ct);
        await BothHaveAsync();
        // A drafted colonist goes back to the pistol on a hundredth tick, when no strike is under way.
        await RunTicksAsync(300);
        var rested = await CheckpointAsync();
        var weapon = (string?)rested["day_pawns"]!["cd fighter"]!["weapon"];
        Expect(weapon?.StartsWith("Gun_Autopistol", StringComparison.Ordinal) == true,
            $"The fighter holds {weapon ?? "nothing"} after the raid, not the pistol", rested);
        return fought;
    }

    private async Task<JsonNode> WholeDayAsync()
    {
        var evidence = new JsonObject { ["scene"] = await SceneAsync("day") };
        var start = (int)(await host.RequestAsync("state", "state", new JsonObject(), ct))["tick"]!;
        var quarters = new (string Name, Func<Task> Order)[]
        {
            ("the client has a knife destroyed", () => Designate(client, "DestroyItem.Designator_DestroyItem", at: "cd goods 3")),
            ("the client has a hare shooed", () => Designate(client, "Shoo.Designator_Shoo", at: "cd hare")),
            ("the client has the handler pet the dog", async () =>
            {
                await Select(client, "cd handler");
                await RightClick(client, "cd dog", "NM_PetAnimal");
            }),
            ("the client drafts the tailor", () => DraftAsync("cd tailor", true)),
        };
        var checkpoints = new JsonObject();
        evidence["checkpoints"] = checkpoints;
        foreach (var (name, order) in quarters)
        {
            await order();
            await BothRanOrdersAsync();
            await RunTicksAsync(QuarterDay, timeoutSeconds: 900);
            checkpoints[name] = await CheckpointAsync();
        }

        var end = checkpoints[quarters[^1].Name]!.AsObject();
        Expect((int)end["tick"]! >= (start + (4 * QuarterDay)), $"The day went from {start} to {end["tick"]} only", evidence);
        foreach (var what in new[] { "ate", "cleaned", "stored", "tended", "petted" })
        {
            Expect(Notes(end, what).Count > 0, $"Nothing was {what} all day, so the day does not test the mods", evidence);
        }

        return evidence;
    }

    private async Task<JsonNode> SmokeAsync()
    {
        var evidence = new JsonObject { ["scene"] = await SceneAsync("smoke") };
        await client.RequestAsync("view", "view_requested", new JsonObject { ["world"] = true }, ct);
        evidence["landing"] = await OpenAsync("prepare landing", LandingWindow);
        await RunTicksAsync(500);
        evidence["with_landing"] = await CheckpointAsync();
        await StillOpenAsync(evidence, "landing_windows", LandingWindow);
        await CloseAsync(LandingWindow);
        await client.RequestAsync("view", "view_requested", new JsonObject(), ct);

        await Select(client, "cd turret");
        var overlay = await client.RequestAsync("day overlay", "day_overlay", new JsonObject { ["turret"] = "cd turret" }, ct);
        evidence["overlay"] = overlay.DeepClone();
        Expect((bool)overlay["on"]!, "The client's turret overlay is not on", evidence);
        evidence["ctrl_f"] = await OpenAsync("ctrl f", CtrlFWindow);
        await StillOpenAsync(evidence, "ctrl_f_opened", CtrlFWindow);
        await RunTicksAsync(2500);
        evidence["with_windows"] = await CheckpointAsync();
        await StillOpenAsync(evidence, "ctrl_f_after", CtrlFWindow);
        return evidence;
    }

    private async Task<JsonNode> OpenAsync(string window, string type)
    {
        var opened = await client.RequestAsync("day window", "day_window", new JsonObject { ["window"] = window }, ct);
        return opened["open"]!.AsArray().Any(w => (string?)w == type)
            ? opened.DeepClone()
            : throw new CaseFailure($"{window} did not open: {opened["open"]!.ToJsonString()}");
    }

    // Asked anew, so that a window that closed by itself a frame after it opened fails too.
    private async Task StillOpenAsync(JsonObject evidence, string key, string type)
    {
        var windows = (await client.SnapshotAsync(ct))["windows"]!.AsArray();
        evidence[key] = windows.DeepClone();
        Expect(windows.Any(w => (string?)w == type), $"The client's {type} is not open; it has {windows.ToJsonString()}", evidence);
    }

    private Task CloseAsync(string type)
    {
        return client.RequestAsync("day window", "day_window", new JsonObject { ["close"] = type }, ct);
    }

    private async Task<JsonObject> SceneAsync(string scene)
    {
        await host.InvokeAsync("pause", ct);
        var laidOut = await host.RequestAsync("day scene", "day_scene", new JsonObject { ["scene"] = scene }, ct);
        await BothHaveAsync();
        await CheckpointAsync();
        return (JsonObject)laidOut.DeepClone();
    }

    // What both peers must have alike at a checkpoint: every note since the scene began, every colonist, and "also".
    private async Task<JsonObject> CheckpointAsync(JsonObject? also = null)
    {
        var state = also ?? [];
        state["day_log"] = true;
        state["day_pawns"] = true;
        var pair = await WaitPeersAsync(state, []);
        return (JsonObject)pair[0]["state"]!.DeepClone();
    }

    private async Task ForgetAsync()
    {
        await host.RequestAsync("day forget", "day_forgot", new JsonObject(), ct);
        await BothHaveAsync();
    }

    private Task RunTicksAsync(int ticks, string? speed = null, int timeoutSeconds = 300)
    {
        return RunAndStopAsync("ticks", new JsonObject { ["count"] = ticks }, speed, timeoutSeconds);
    }

    // Runs until each kind in "want" has been noted that often. A wait that fails says what it had.
    private async Task RunUntilNotedAsync(JsonObject want, int within, string? speed = null)
    {
        try
        {
            await RunAndStopAsync("day log", new JsonObject { ["want"] = want, ["within"] = within }, speed);
        }
        catch (CaseFailure e)
        {
            var state = new JsonObject { ["day_log"] = true, ["day_pawns"] = true };
            var had = (await host.RequestAsync("state", "state", state, ct)).DeepClone();
            throw new CaseFailure($"{e.Message}. The host noted: {Listed(had["day_log"]!.AsArray().TakeLast(12).Select(n => (string)n!))}",
                new JsonObject { ["host"] = had, ["failure"] = e.Evidence?.DeepClone() });
        }
    }

    private async Task DraftAsync(string pawn, bool drafted)
    {
        await client.RequestAsync("draft", "draft", new JsonObject { ["pawn"] = pawn, ["drafted"] = drafted }, ct);
        await WaitPeersAsync(null, [(pawn, "drafter.Drafted")],
            s => string.Equals(ReadValue(s, pawn, "drafter.Drafted"), drafted.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    private async Task AllowAsync(string item)
    {
        await Designate(client, "RimWorld.Designator_Unforbid", at: item);
        await BothRanOrdersAsync();
    }

    // Waits until both games have run everything the client has ordered so far.
    private async Task BothRanOrdersAsync()
    {
        var mark = ++_mark;
        await client.RequestAsync("day mark", "day_mark_sent", new JsonObject { ["mark"] = mark }, ct);
        await WaitPeersAsync(new JsonObject { ["day_mark"] = true }, [], r => (int?)r["state"]!["day_mark"] == mark);
    }

    // The notes of one kind, without their tick and kind.
    private static List<string> Notes(JsonObject checkpoint, string what)
    {
        return checkpoint["day_log"]!.AsArray().Select(n => (string)n!)
            .Select(n => n[(n.IndexOf(' ', StringComparison.Ordinal) + 1)..])
            .Where(n => n.StartsWith(what + ": ", StringComparison.Ordinal))
            .Select(n => n[(what.Length + 2)..]).ToList();
    }

    private static (int X, int Z) PawnCell(JsonObject checkpoint, string pawn)
    {
        return ParseCell((string)checkpoint["day_pawns"]![pawn]!["cell"]!);
    }

    // The walls of CD-walk-join stand three cells from the thing they close in.
    private static bool InWalls((int X, int Z) cell, (int X, int Z) around)
    {
        return (Math.Abs(cell.X - around.X) <= 3) && (Math.Abs(cell.Z - around.Z) <= 3);
    }

    private static (int X, int Z) Cell(JsonNode scene, string thing)
    {
        var cell = scene["cells"]![thing]!;
        return ((int)cell[0]!, (int)cell[1]!);
    }

    // Whether a note that ends in a cell, such as "(125, 0, 137)", is about one in the room around the other cell.
    private static bool Near(string note, (int X, int Z) room)
    {
        var cell = ParseCell(note);
        return (Math.Abs(cell.X - room.X) <= 2) && (Math.Abs(cell.Z - room.Z) <= 2);
    }

    // The cell a text ends in, as the game writes it.
    private static (int X, int Z) ParseCell(string text)
    {
        var cell = text[(text.LastIndexOf('(') + 1)..].TrimEnd(')').Split(',').Select(c => int.Parse(c.Trim())).ToArray();
        return (cell[0], cell[2]);
    }

    private static JsonObject At((int X, int Z) cell, params (string Key, JsonNode Value)[] more)
    {
        var request = new JsonObject { ["x"] = cell.X, ["z"] = cell.Z };
        foreach (var (key, value) in more)
        {
            request[key] = value;
        }

        return request;
    }

    private static string Listed(IEnumerable<string> entries)
    {
        return string.Join(", ", entries);
    }

    private static void Expect(bool holds, string failure, JsonNode evidence)
    {
        if (!holds)
        {
            throw new CaseFailure(failure, evidence.DeepClone());
        }
    }
}
