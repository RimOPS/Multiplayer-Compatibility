using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal sealed class AlphaAnimalsSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
    : CompatSuite(hostPeer, clientPeer, token)
{
    private const string ModId = "sarg.alphaanimals";
    private const string Animal = "aerofleet", Kind = "AA_Aerofleet";

    private static readonly string[] EventLabels =
    [
        "Allow Black Hive raids", "Allow Stalking Arctic Lion attacks", "Allow Cactipine droppod event",
        "Allow spider clutch mothers event", "Allow colossal aerofleet migrations", "Allow gallatross migrations",
        "Allow Behemoth wandering event", "Allow summit crab event", "Allow bumbledrone queen migrations",
        "Allow Arcturan Sky eel asteroids", "Allow Animalisk", "Allow Mime Wanderer Joins event", "Allow Fungal Husk attack event",
    ];

    // Deliberately omit Insectoids 2. Patching BlackCocoon.Tick can then load an unavailable assembly.
    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "alpha-animals", "Alpha Animals without Insectoids 2",
        [
            VanillaExpandedFramework,
            new(ModId, "Alpha Animals", "https://steamcommunity.com/sharedfiles/filedetails/?id=1541721856"),
            Compat,
        ],
        (h, c, t) => new AlphaAnimalsSuite(h, c, t));

    protected override string Prefix => "AA";
    protected override string[] CompatFor => [ModId];

    protected override IEnumerable<ModCase> ModCases() =>
    [
        new("AA01", "Client spawns an Aerofleet without Insectoids 2 and both games advance its age, Blue Gel and fission", AerofleetAsync),
        new("AA02", "Client cannot change world events or wild animal spawns independently", OptionsAsync) { NeedsWindow = true },
        new("AA03", "Host changes events and spawns for both games, reloads and restores the settings", HostAsync) { NeedsWindow = true },
    ];

    private async Task<JsonNode> AerofleetAsync()
    {
        await client.RequestAsync("spawn aerofleet", "spawned", [], ct);
        await WaitInspect(i => Spawned(i, Animal));
        var before = await AnimalStateAsync();
        // Pawn components can batch several ticks. The map must advance exactly 300, but a counter may lag.
        const int ticks = 300;
        var start = await MapTickAsync();
        await RunAndStopAsync("ticks", new JsonObject { ["count"] = ticks, ["within"] = ticks + 60 }, "Normal");
        var after = await AnimalStateAsync();
        var elapsed = await MapTickAsync() - start;
        if (elapsed != ticks || (long)after["age"]! <= (long)before["age"]! || (int)after["fission"]! <= (int)before["fission"]! ||
            (double)after["gel"]! <= (double)before["gel"]!)
            throw new CaseFailure($"Expected age, fission and Blue Gel to advance over {ticks} map ticks, got {elapsed}. Before {before}, after {after}");

        foreach (var peer in Peers)
            foreach (var error in new[] { "TypeLoadException", "Could not load type", "Could not load file or assembly 'VFEInsectoids" })
                if (peer.LogContains(error))
                    throw new CaseFailure($"{peer.Role} logged {error} without Insectoids 2");

        return new JsonObject { ["before"] = before, ["after"] = after };
    }

    private async Task<JsonNode> AnimalStateAsync()
    {
        var pair = await WaitPeersAsync(new JsonObject { [Animal] = true }, []);
        var state = pair[0]["state"]![Animal]!;
        if ((string?)state["kind"] != Kind || !(bool)state["Spawned"]! || (bool)state["Dead"]! || (bool)state["insectoids"]!)
            throw new CaseFailure($"Expected a live Aerofleet without Insectoids 2, got {state}");
        return state.DeepClone();
    }

    private async Task<JsonNode> OptionsAsync()
    {
        var before = await OptionsStateAsync(true);
        var used = await ChangeAsync(client, false);
        return new JsonObject { ["before"] = before, ["used"] = used, ["after"] = await OptionsStateAsync(true) };
    }

    private async Task<JsonNode> HostAsync()
    {
        await ChangeAsync(host, false);
        var off = await OptionsStateAsync(false);
        var animal = await AnimalStateAsync();
        await SaveReloadKeeps();
        await OptionsStateAsync(false);
        var reloaded = await AnimalStateAsync();
        // Multiplayer can advance the map during reload. Position can change and production can advance,
        // but the same adult is days away from fission or harvest and cannot lose any progress.
        if ((long)reloaded["age"]! < (long)animal["age"]! || (int)reloaded["fission"]! < (int)animal["fission"]! ||
            (double)reloaded["gel"]! < (double)animal["gel"]!)
            throw new CaseFailure($"Reload lost Aerofleet progress. Before {animal}, after {reloaded}");
        await ChangeAsync(host, true);
        return new JsonObject { ["off"] = off, ["reloaded"] = reloaded, ["on"] = await OptionsStateAsync(true) };
    }

    private async Task<JsonNode> ChangeAsync(Peer peer, bool allow)
    {
        var steps = EventLabels.Select(label => (label, (JsonNode)allow)).Append(("slider 1", (JsonNode)(allow ? 1 : 2))).ToArray();
        var events = await UseSettingsAsync(peer, ModId, steps,
            modClass: "AlphaBehavioursAndEvents.AlphaAnimalsEvents_Mod");
        var spawns = await UseSettingsAsync(peer, ModId, [("Allow base game animals", allow), ("Disable Aerofleet", !allow)],
            modClass: "AlphaBehavioursAndEvents.AlphaAnimals_Mod");
        await BothHaveAsync();
        var used = events["used"]!.AsArray().Concat(spawns["used"]!.AsArray()).ToArray();
        if (used.Length != steps.Length + 2 || used.Any(u => JsonNode.DeepEquals(u!["before"], u["after"])))
            throw new CaseFailure($"Expected every control to change during the draw. Events {events}, spawns {spawns}");
        return new JsonArray(events, spawns);
    }

    private async Task<JsonNode> OptionsStateAsync(bool allow)
    {
        var pair = await WaitPeersAsync(new JsonObject { ["alphaOptions"] = true }, [], r =>
            r["state"]!["alphaOptions"] is { } s && s["events"]!.AsObject().Count == EventLabels.Length &&
            s["events"]!.AsObject().All(e => (bool)e.Value! == allow) && (double)s["rate"]! == (allow ? 1 : 2) &&
            (bool)s["vanilla"]! == allow && (bool)s["disabled"]! != allow);
        return pair[0]["state"]!["alphaOptions"]!.DeepClone();
    }
}
