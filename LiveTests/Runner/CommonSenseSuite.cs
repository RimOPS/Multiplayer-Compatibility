using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// Common Sense without RPG Style Inventory: its cleaning toggle on workbenches, the unload button it adds to the vanilla
/// Gear tab, and cooks who take every ingredient into their inventory first ("haul all ingredients", a setting of the mod
/// that is on by default). A mark to unload lives in a component that the mod makes when something first asks for it, a
/// drawn Gear tab included. The mod's settings decide what colonists do in the tick, and each player has their own.
/// The host only lays cases out and lets the game run, except where a case says otherwise.
/// </summary>
internal sealed class CommonSenseSuite : CompatSuite
{
    private const string ModId = "avilmask.commonsense";

    private const string Worker = "worker", Jacket = "jacket", Knife = "knife", Wood = "wood";

    private const string Meal = "MealSimple";

    // The settings' fields, and the starts of their labels.
    private static readonly (string Field, string Label) _haulAll = ("adv_haul_all_ings", "Pawns are encouraged to pick up all ingredients");
    private static readonly (string Field, string Label) _randomIngredients = ("add_meal_ingredients", "Add random ingredients");

    // Unloading three things or cooking two meals takes far less.
    private const int WorkTicks = 15000;

    // A simple meal takes 10 of these, or 11 when the game rounds the last stack's share up, so each comes from at least
    // three stacks: all but the last go into the inventory, and that one stays in the cook's hands.
    private static readonly Stack[] _ingredients =
    [
        new("potatoes", "RawPotatoes", -8, 1), new("rice", "RawRice", -9, -1), new("corn", "RawCorn", -10, 1),
        new("berries", "RawBerries", -11, -1), new("fungus", "RawFungus", -12, 1), new("more potatoes", "RawPotatoes", -13, -1),
    ];

    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "common-sense",
        "Common Sense's cleaning toggle, unload button in the vanilla Gear tab, ingredient hauling and settings",
        [new(ModId, "Common Sense", "https://steamcommunity.com/sharedfiles/filedetails/?id=1561769193"), Compat],
        (h, c, t) => new CommonSenseSuite(h, c, t));

    public CommonSenseSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
        : base(hostPeer, clientPeer, token)
    {
    }

    private sealed record Stack(string Name, string Def, int Dx, int Dz, int Count = 4);

    protected override string Prefix => "CS";

    protected override string[] CompatFor => [ModId];

    protected override bool ResyncAfterFailure => true;

    protected override IEnumerable<ModCase> ModCases()
    {
        return
        [
            new("CS01", "Synchronized stove", () => Spawn(("bench", "FueledStove"))),
            // Saved only when off: the default is on.
            new("CS02", "Client turns cleaning off", async () =>
            {
                await PressLabel(client, "bench", "DoCleanCompToggleLabel");
                return Arr(await WaitThings(t => Value(t["bench"], "active") == "False"));
            }),
            new("CS03", "Host turns cleaning back on", async () =>
            {
                await PressLabel(host, "bench", "DoCleanCompToggleLabel");
                return Arr(await WaitThings(t => Value(t["bench"], "active") == null));
            }),
            new("CS04", "Save/reload keeps the toggle", async () =>
            {
                await PressLabel(client, "bench", "DoCleanCompToggleLabel");
                await WaitThings(t => Value(t["bench"], "active") == "False");
                return await SaveReloadKeeps(("bench", "active"));
            }),
            new("CS05", "Client looks at a colonist's jacket, weapon and wood in the vanilla Gear tab; nothing changes on either peer",
                LookAsync) { NeedsWindow = true },
            new("CS06", "Client marks a worn jacket to unload in the vanilla Gear tab, and the host cancels; the mark is equal on both peers",
                () => MarkAndCancelAsync(Jacket, "worn")) { NeedsWindow = true },
            new("CS07", "Client marks a held weapon to unload in the vanilla Gear tab, and the host cancels; the mark is equal on both peers",
                () => MarkAndCancelAsync(Knife, "equipped")) { NeedsWindow = true },
            new("CS08", "Client marks wood in the inventory to unload in the vanilla Gear tab, and the host cancels; the mark is equal on both peers",
                () => MarkAndCancelAsync(Wood, "inventory")) { NeedsWindow = true },
            new("CS09", "Client marks jacket, weapon and wood; the colonist unloads them onto the same cells on both peers", UnloadAsync)
            {
                NeedsWindow = true,
            },
            new("CS10", "Client cancels the unload of wood from an overloaded colonist, who drops it alike on both peers", OverloadedAsync)
            {
                NeedsWindow = true,
            },
            new("CS11", "Client rejoins while a jacket is marked; the mark is still there, and the colonist unloads it alike on both peers",
                () => WithOrdinaryPauseAsync(RejoinMarkedAsync)) { NeedsWindow = true },
            new("CS12", "A cook takes all ingredients into the inventory for the client's bill; the meals are the same on both peers",
                HaulAllAsync),
            new("CS13", "Client watches the cook's Gear tab and drafts them with ingredients in the inventory; they are used or unloaded alike",
                DraftedCookAsync) { NeedsWindow = true },
            new("CS14", "Client rejoins while a cook has ingredients in the inventory; the meals are the same on both peers", () => WithOrdinaryPauseAsync(RejoinCookAsync)),
            new("CS15", "Client turns off hauling all ingredients in the mod's settings; the cook carries them by hand on both peers",
                HaulAllOffAsync) { NeedsWindow = true },
            // Last: the setting changes every meal the game makes from nothing.
            new("CS16", "Client turns on random ingredients and rejoins; new meals get the same ingredients on both peers",
                () => WithOrdinaryPauseAsync(RandomIngredientsAsync)) { NeedsWindow = true },
        ];
    }

    private async Task<JsonNode> LookAsync()
    {
        await LayOutAsync(gear: true);
        var before = await GearAsync();
        var evidence = new JsonObject { ["before"] = Arr(before) };
        foreach (var thing in new[] { Jacket, Knife, Wood })
        {
            evidence[thing] = await GearButtonAsync(client, thing, null, "unload");
        }

        // Read at once, and not waited for: a change on one peer must not get the time to go away again.
        foreach (var peer in Peers)
        {
            var after = await peer.RequestAsync("state", "state", GearRequest(), ct);
            evidence["after_" + peer.Role] = after.DeepClone();
            if (!JsonNode.DeepEquals(before[0]["state"]!["gear"], after["gear"]))
            {
                throw new CaseFailure($"Looking changed the gear on the {peer.Role}: {before[0]["state"]!["gear"]?.ToJsonString()} -> "
                    + after["gear"]?.ToJsonString(), evidence);
            }
        }

        return evidence;
    }

    private async Task<JsonNode> MarkAndCancelAsync(string thing, string where)
    {
        await LayOutAsync(gear: true);
        var evidence = new JsonObject { ["unload"] = await GearButtonAsync(client, thing, "unload") };
        evidence["marked"] = Arr(await WaitMarkAsync(thing, where, true));
        // Each player's own tab offers to cancel now.
        evidence["client_sees"] = await GearButtonAsync(client, thing, null, "cancel");
        evidence["cancel"] = await GearButtonAsync(host, thing, "cancel");
        evidence["cancelled"] = Arr(await WaitMarkAsync(thing, where, false));
        evidence["host_sees"] = await GearButtonAsync(host, thing, null, "unload");
        return evidence;
    }

    private async Task<JsonNode> UnloadAsync()
    {
        await LayOutAsync(gear: true);
        await MarkAsync(Jacket, "worn");
        await MarkAsync(Knife, "equipped");
        await MarkAsync(Wood, "inventory");
        var marked = await GearAsync();
        return new JsonObject { ["marked"] = Arr(marked), ["unloaded"] = Arr(await RunUnloadAsync(Jacket, Knife, Wood)) };
    }

    private async Task<JsonNode> OverloadedAsync()
    {
        await LayOutAsync(gear: true);
        await host.RequestAsync("give", "given", new JsonObject { ["to"] = Worker, ["def"] = "Steel", ["count"] = 150 }, ct);
        await BothHaveAsync();
        await MarkAsync(Wood, "inventory");
        var evidence = new JsonObject { ["marked"] = Arr(await GearAsync()) };
        evidence["cancel"] = await GearButtonAsync(client, Wood, "cancel");
        // The mod drops the thing for an overloaded colonist, at once and also while the game is paused.
        evidence["dropped"] = Arr(await WaitPeersAsync(GearRequest(), [], r => OnSite(r, Wood) is { } wood && !(bool)wood["marked"]!));
        return evidence;
    }

    private async Task<JsonNode> RejoinMarkedAsync()
    {
        await LayOutAsync(gear: true);
        await MarkAsync(Jacket, "worn");
        var before = await GearAsync();
        var join = await WarmJoinAsync();
        var after = await WaitMarkAsync(Jacket, "worn", true);
        return new JsonObject
        {
            ["before"] = Arr(before), ["join"] = join, ["after"] = Arr(after), ["unloaded"] = Arr(await RunUnloadAsync(Jacket)),
        };
    }

    private async Task<JsonNode> HaulAllAsync()
    {
        await LayOutCookAsync();
        await PasteBillAsync();
        await DraftAsync(false);
        var cooked = await CookAsync();
        RequireHauledAll(cooked);
        return cooked;
    }

    private async Task<JsonNode> DraftedCookAsync()
    {
        await LayOutCookAsync();
        await PasteBillAsync();
        // The tab asks for the component of every ingredient in the inventory while the cook's job marks them.
        await client.RequestAsync("watch tab", "tab_watched", new JsonObject { ["thing"] = Worker, ["tab"] = "RimWorld.ITab_Pawn_Gear" }, ct);
        await DraftAsync(false);
        var held = await RunUntilHeldAsync();
        await DraftAsync(true);
        await RunAndStopAsync("ticks", new JsonObject { ["count"] = 120 });
        var drafted = await GearAsync(g => (bool)g["Drafted"]!);
        // The client's tab must have had ingredients to draw.
        if (drafted[0]["state"]!["gear"]!["inventory"]!.AsArray().Count == 0)
        {
            throw new CaseFailure("The drafted cook has no ingredients in the inventory any more", Arr(drafted));
        }

        await DraftAsync(false);
        var cooked = await CookAsync();
        return new JsonObject { ["held"] = Arr(held), ["drafted"] = Arr(drafted), ["cooked"] = cooked };
    }

    private async Task<JsonNode> RejoinCookAsync()
    {
        await LayOutCookAsync();
        await PasteBillAsync();
        await DraftAsync(false);
        var held = await RunUntilHeldAsync();
        var join = await WarmJoinAsync();
        var after = await GearAsync();
        if (!JsonNode.DeepEquals(held[0]["state"]!["gear"], after[0]["state"]!["gear"]))
        {
            throw new CaseFailure("The rejoin changed what the cook holds", new JsonObject { ["held"] = Arr(held), ["after"] = Arr(after) });
        }

        // The new client game has noted nothing from before it joined, so only what follows is compared.
        var tick = await MapTickAsync();
        return new JsonObject { ["held"] = Arr(held), ["join"] = join, ["after"] = Arr(after), ["cooked"] = await CookAsync(tick) };
    }

    private async Task<JsonNode> HaulAllOffAsync()
    {
        var evidence = new JsonObject { ["off"] = await SwitchAsync(_haulAll, false) };
        await LayOutCookAsync();
        await PasteBillAsync();
        await DraftAsync(false);
        var byHand = await CookAsync();
        evidence["by_hand"] = byHand;
        if (byHand["log"]!.AsArray().Count > 0)
        {
            throw new CaseFailure("The cook still took ingredients into the inventory after the client turned that off", evidence);
        }

        evidence["on"] = await SwitchAsync(_haulAll, true);
        await LayOutCookAsync();
        await PasteBillAsync();
        await DraftAsync(false);
        var again = await CookAsync();
        evidence["again"] = again;
        RequireHauledAll(again);
        return evidence;
    }

    // The mod picks a recipe at random the first time a kind of meal is made, and remembers it until the game is closed. The
    // host's game remembers it across the rejoin, and the client's new one does not.
    private async Task<JsonNode> RandomIngredientsAsync()
    {
        await LayOutAsync(gear: false);
        var evidence = new JsonObject { ["on"] = await SwitchAsync(_randomIngredients, true) };
        evidence["before"] = await MakeMealsAsync("before");
        evidence["join"] = await WarmJoinAsync();
        evidence["after"] = await MakeMealsAsync("after");
        await RunAndStopAsync("ticks", new JsonObject { ["count"] = 300 });
        evidence["later"] = Arr(await WaitPeersAsync(GearRequest(), []));
        evidence["off"] = await SwitchAsync(_randomIngredients, false);
        return evidence;
    }

    // The client changes a setting in the mod's window. The change is a command, so what follows waits until both games have it.
    private async Task<JsonNode> SwitchAsync((string Field, string Label) setting, bool on)
    {
        var used = await UseSettingsAsync(client, ModId, [(setting.Label, on)]);
        var settings = new JsonObject { ["common_sense_settings"] = true };
        var pair = await WaitPeersAsync(settings, [], r => (bool)r["state"]!["common_sense_settings"]![setting.Field]! == on);
        return new JsonObject { ["used"] = used, ["settings"] = Arr(pair) };
    }

    // Meals the game makes from nothing, as for a trader's stock or a drop pod.
    private async Task<JsonNode> MakeMealsAsync(string part)
    {
        var names = new[] { $"{part} meal a", $"{part} meal b" };
        foreach (var name in names)
        {
            await host.RequestAsync("spawn", "spawned", new JsonObject { ["name"] = name, ["def"] = "MealFine", ["near"] = Worker }, ct);
        }

        var pair = await WaitPeersAsync(GearRequest(), [], r => names.All(n => OnSite(r, n) != null));
        return names.All(n => OnSite(pair[0], n)!["ingredients"]!.AsArray().Count > 0)
            ? Arr(pair)
            : throw new CaseFailure("The meals have no random ingredients after the client turned them on", Arr(pair));
    }

    private Task LayOutCookAsync()
    {
        return LayOutAsync(gear: false, cook: true, _ingredients);
    }

    private async Task LayOutAsync(bool gear, bool cook = false, params Stack[] items)
    {
        await host.InvokeAsync("pause", ct);
        await host.RequestAsync("gear layout", "gear_layout", new JsonObject
        {
            ["gear"] = gear, ["cook"] = cook,
            ["items"] = new JsonArray(items.Select(i => (JsonNode)new JsonObject
            {
                ["name"] = i.Name, ["def"] = i.Def, ["count"] = i.Count, ["dx"] = i.Dx, ["dz"] = i.Dz,
            }).ToArray()),
        }, ct);
        await BothHaveAsync();
        await WaitPeersAsync(GearRequest(), []);
    }

    /// <summary>
    /// Draws the thing's row in the Gear tab of one peer, and with a button presses it. Fails when the row offers another
    /// button than the one to press or, without one, than <paramref name="shown"/>.
    /// </summary>
    private async Task<JsonNode> GearButtonAsync(Peer peer, string thing, string? button, string? shown = null)
    {
        var request = new JsonObject { ["thing"] = thing, ["button"] = button };
        var drawn = await DrawnAsync(peer, "gear button", "gear_button", request);
        return (string?)drawn["shown"] == (button ?? shown) && (bool)drawn["pressed"]! == (button != null)
            ? drawn.DeepClone()
            : throw new CaseFailure($"The {peer.Role}'s Gear tab offers \"{(string?)drawn["shown"] ?? "nothing"}\" for the {thing}, not "
                + $"\"{button ?? shown}\"", drawn.DeepClone());
    }

    private async Task MarkAsync(string thing, string where)
    {
        await GearButtonAsync(client, thing, "unload");
        await WaitMarkAsync(thing, where, true);
    }

    private async Task<JsonObject[]> WaitMarkAsync(string thing, string where, bool marked)
    {
        try
        {
            return await GearAsync(g => Marked(g, where, thing) == marked);
        }
        catch (CaseFailure failure)
        {
            throw new CaseFailure($"The {thing} should be {(marked ? "marked to unload" : "without a mark")} in both games. {failure.Message}",
                failure.Evidence);
        }
    }

    // Undrafts the worker, who unloads what is marked, and compares where it ends up.
    private async Task<JsonObject[]> RunUnloadAsync(params string[] things)
    {
        await DraftAsync(false);
        await RunGearUntilAsync("unloaded", new JsonObject { ["names"] = new JsonArray(things.Select(t => (JsonNode)t).ToArray()) }, "Fast");
        return await WaitPeersAsync(GearRequest(), [], r => things.All(t => OnSite(r, t) != null));
    }

    private async Task PasteBillAsync()
    {
        await client.RequestAsync("paste bill", "bill_pasted", new JsonObject
        {
            ["recipe"] = "CookMealSimple", ["count"] = 2,
            ["only"] = new JsonArray(_ingredients.Select(i => i.Def).Distinct().Select(d => (JsonNode)d).ToArray()),
        }, ct);
        await WaitPeersAsync(new JsonObject { ["bills"] = new JsonArray("stove") }, [],
            r => r["state"]!["bills"]!["stove"] is JsonArray { Count: 1 });
    }

    private async Task<JsonObject[]> RunUntilHeldAsync()
    {
        await RunGearUntilAsync("inventory", new JsonObject { ["stacks"] = 2 }, "Normal");
        return await GearAsync(g => g["inventory"]!.AsArray().Count >= 2);
    }

    // Runs until both meals are made, then compares them, what is left, and what the cook took into the inventory on the way.
    private async Task<JsonObject> CookAsync(int since = 0)
    {
        await RunGearUntilAsync("made", new JsonObject { ["def"] = Meal, ["count"] = 2 }, "Fast");
        var pair = await WaitPeersAsync(GearRequest(), []);
        var logs = new JsonArray[2];
        for (var i = 0; i < 2; i++)
        {
            var log = await Peers[i].RequestAsync("state", "state", new JsonObject { ["pickup_log"] = true }, ct);
            logs[i] = new JsonArray(log["pickup_log"]!.AsArray().Where(e => (int)e!["tick"]! > since).Select(e => e!.DeepClone()).ToArray());
        }

        var evidence = new JsonObject { ["cooked"] = pair[0].DeepClone(), ["log"] = logs[0].DeepClone(), ["client_log"] = logs[1].DeepClone() };
        var differences = Acceptance.Differences(logs[0], logs[1], Peers[0].Role, Peers[1].Role);
        if (differences.Count > 0)
        {
            throw new CaseFailure("The cook took other ingredients into the inventory: " + string.Join("; ", differences.Take(10)), evidence);
        }

        var items = pair[0]["state"]!["site_items"]!.AsArray();
        var meals = items.Where(i => (string?)i!["def"] == Meal).ToList();
        var left = items.Where(i => _ingredients.Any(s => s.Def == (string?)i!["def"])).Sum(i => (int)i!["count"]!);
        var used = _ingredients.Sum(i => i.Count) - left;
        return meals.Sum(m => (int)m!["count"]!) == 2 && meals.All(m => m!["ingredients"]!.AsArray().Count > 0) && used is >= 20 and <= 22
            ? evidence
            : throw new CaseFailure($"There should be two meals with ingredients, made of 20 to 22 raw food, not of {used}: "
                + new JsonArray(meals.Select(m => m!.DeepClone()).ToArray()).ToJsonString(), evidence);
    }

    private static void RequireHauledAll(JsonObject cooked)
    {
        var most = cooked["log"]!.AsArray().Select(e => (int)e!["held"]!).DefaultIfEmpty(0).Max();
        if (most < 2)
        {
            throw new CaseFailure($"The cook had at most {most} stacks in the inventory, not two: the ingredients were not hauled at once",
                cooked);
        }
    }

    // Reports what the worker was left with when it did not get there.
    private async Task RunGearUntilAsync(string until, JsonObject with, string speed)
    {
        with["within"] = WorkTicks;
        try
        {
            await RunAndStopAsync(until, with, speed);
        }
        catch (CaseFailure failure)
        {
            var reports = new JsonArray();
            foreach (var peer in Peers)
            {
                var request = GearRequest();
                request["jobs"] = new JsonArray(Worker);
                request["pickup_log"] = true;
                reports.Add((JsonNode)(await peer.RequestAsync("state", "state", request, ct)).DeepClone());
            }

            throw new CaseFailure(failure.Message, reports);
        }
    }

    private async Task DraftAsync(bool drafted)
    {
        await client.RequestAsync("draft", "draft", new JsonObject { ["pawn"] = Worker, ["drafted"] = drafted }, ct);
        await GearAsync(g => (bool)g["Drafted"]! == drafted);
    }

    private Task<JsonObject[]> GearAsync(Func<JsonNode, bool>? condition = null)
    {
        return WaitPeersAsync(GearRequest(), [], condition == null ? null : r => condition(r["state"]!["gear"]!));
    }

    private static bool Marked(JsonNode gear, string where, string thing)
    {
        return gear[where]!.AsArray().Any(t => (string?)t!["thing"] == thing && (bool)t["marked"]!);
    }

    private static JsonNode? OnSite(JsonObject report, string thing)
    {
        return report["state"]!["site_items"]!.AsArray().FirstOrDefault(t => (string?)t!["thing"] == thing);
    }

    private static JsonObject GearRequest()
    {
        return new JsonObject { ["gear"] = true, ["site_items"] = true };
    }
}
