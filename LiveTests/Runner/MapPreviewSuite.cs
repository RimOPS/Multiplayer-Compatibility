using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// Map Preview with Geological Landforms: the client looks at the world and selects tiles, and its game alone generates
/// their previews, on the mod's own thread and with the game's own map generator. The colony runs meanwhile, and a caravan
/// makes both games generate a real map. The mod's reroll of a tile's map seed is not covered here (RIMW-262).
/// </summary>
internal sealed class MapPreviewSuite : CompatSuite
{
    private const string Landforms = "m00nl1ght.geologicallandforms";

    private const string Workshop = "https://steamcommunity.com/sharedfiles/filedetails/?id=";

    // The third button of the time controls.
    private const string Speed3 = "Superfast";

    private const string Caravan = "travellers";

    private const string Site = "site";

    private const int Tiles = 10;

    // The caravan's last ticks before the client begins to select tiles. The first preview is held until the map begins.
    private const int ArrivalTicks = 60;

    // For a difference to show as a desync.
    private const int TicksAfter = 1000;

    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "map-preview",
        "Map Preview's previews during play, next to a running colony and a real map",
        [],
        (h, c, t) => new MapPreviewSuite(h, c, t),
        // Not the sterile map of the other suites: plants, animals and weather draw random numbers all the time, so that a
        // preview that takes one shows as a desync.
        startingGame: new StartingGame("map-preview", NoThreats: true)) with
    {
        // Geological Landforms asks to load before Multiplayer, which otherwise misses the types that it loads itself.
        Mods =
        [
            new(Landforms, "Geological Landforms", Workshop + "2773943594"),
            Multiplayer,
            Compat,
            new("m00nl1ght.mappreview", "Map Preview", Workshop + "2800857642"),
        ],
    };

    public MapPreviewSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
        : base(hostPeer, clientPeer, token)
    {
    }

    protected override string Prefix => "MPV";

    // Compat has no patch for Map Preview yet (RIMW-262).
    protected override string[] CompatFor => [Landforms];

    protected override bool ResyncAfterFailure => true;

    // As a game hosted from Multiplayer's window has them: the preview thread's random numbers pass through them too.
    protected override bool DesyncTraces => true;

    protected override IEnumerable<ModCase> ModCases()
    {
        return
        [
            new("MPV01", "Client selects ten world tiles in a row while the colony runs at speed 3; no desync, and both keep the speed",
                () => AttributedAsync(BrowseAsync)),
            new("MPV02", "A caravan arrives at a new site while the client's game generates a preview; both games generate the same map",
                () => AttributedAsync(ArriveAsync)),
        ];
    }

    private async Task<JsonNode> BrowseAsync()
    {
        await client.RequestAsync("view", "view_requested", new JsonObject { ["world"] = true }, ct);
        await WaitPair(p => (string?)p[1]["view"] == "world");
        JsonObject[] own;
        await host.RequestAsync("resume at", "speed_requested", new JsonObject { ["speed"] = Speed3 }, ct);
        try
        {
            await WaitPair(p => p.All(v => (string?)v["maps"]?[0]?["speed"] == Speed3));
            await Both(p => p.EventAsync("watch speeds", "watching_speeds", ct));
            await client.RequestAsync("browse tiles", "browsing", new JsonObject { ["count"] = Tiles }, ct);
            await WaitBrowsedAsync();
            own = await Both(OwnAsync);
        }
        finally
        {
            await host.InvokeAsync("pause", ct);
        }

        var evidence = new JsonObject { ["host"] = own[0], ["client"] = own[1] };
        RequirePreviews(own[1], evidence);
        foreach (var (peer, state) in new[] { (host, own[0]), (client, own[1]) })
        {
            var speeds = state["speeds"]!.AsArray().Select(s => (string?)s).ToList();
            if ((speeds.Count != 1) || (speeds[0] != $"map {Speed3}, game {Speed3}"))
            {
                throw new CaseFailure($"The {peer.Role}'s speed changed while the client selected tiles: {string.Join("; ", speeds)}", evidence);
            }
        }

        // A game that a preview set going again would not stop here.
        await WaitPair(p => p.All(MultiplayerAcceptance.Paused));
        evidence["after"] = await RunOnAsync();
        return evidence;
    }

    private async Task<JsonNode> ArriveAsync()
    {
        await host.RequestAsync("view", "view_requested", [], ct);
        await client.RequestAsync("view", "view_requested", [], ct);
        await WaitPair(p => p.All(v => (string?)v["view"] == "map"));
        await host.RequestAsync("colonist", "spawned", new JsonObject { ["name"] = "traveller" }, ct);
        await WaitInspect(i => Spawned(i, "traveller"));
        await host.RequestAsync("preview site", "preview_site_made", new JsonObject { ["name"] = Site }, ct);
        await host.RequestAsync("caravan", "caravan_formed",
            new JsonObject { ["name"] = Caravan, ["pawns"] = new JsonArray("traveller") }, ct);
        // The state fails on a game that doesn't know the caravan by its name yet.
        await BothHaveAsync();
        await WaitState(new JsonObject { ["world_objects"] = new JsonArray(Caravan, Site) });
        // The client now looks at the world.
        var sent = await SendCaravan(client, Caravan, Site, "ApproachSite");
        await WaitCaravanSentAsync(sent);
        // A costly tile alone takes up to 30,000 ticks.
        await RunAndStopAsync("caravan near", new JsonObject { ["caravan"] = Caravan, ["ticks"] = 2000, ["within"] = 60_000 },
            "Ultrafast", timeoutSeconds: 600);

        await client.RequestAsync("browse tiles", "browsing",
            new JsonObject { ["count"] = Tiles, ["caravan"] = Caravan, ["ticks"] = ArrivalTicks }, ct);
        await RunUntilArrivedAsync(sent, speed: Speed3);
        await WaitBrowsedAsync();
        var own = await Both(OwnAsync);
        var evidence = new JsonObject { ["host"] = own[0], ["client"] = own[1] };
        RequirePreviews(own[1], evidence);
        foreach (var (peer, state) in new[] { (host, own[0]), (client, own[1]) })
        {
            if ((string?)MapOfSite(state)?["error"] is { } error)
            {
                throw new CaseFailure($"The site's map was not generated on the {peer.Role}: {error.Split('\n')[0]}", evidence);
            }
        }

        if (MapOfSite(own[1])?["during_preview_of"] is null)
        {
            throw new CaseFailure("setup: no preview was under way on the client when the site's map was generated", evidence);
        }

        evidence["maps"] = Arr(await WaitState(new JsonObject { ["all_maps"] = true }, s => s["all_maps"]!.AsObject().Count == 2));
        // Checked after the maps, so that a map that differs is reported as such.
        if ((long)MapOfSite(own[1])!["waited"]! == 0)
        {
            throw new CaseFailure("Map Preview did not hold the client's map back until its preview was finished", evidence);
        }

        evidence["after"] = await RunOnAsync();
        return evidence;
    }

    private static JsonNode? MapOfSite(JsonObject state)
    {
        return state["maps"]!.AsArray().LastOrDefault();
    }

    // What a peer's own game did.
    private async Task<JsonObject> OwnAsync(Peer peer)
    {
        var state = await peer.RequestAsync("state", "state", new JsonObject { ["map_previews"] = true }, ct);
        return state["map_previews"]!.DeepClone().AsObject();
    }

    // A desync during the wait fails at once.
    private async Task WaitBrowsedAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds((Tiles * 30) + 60);
        var looks = new Looks();
        while ((bool)(await OwnAsync(client))["browsing"]!)
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new CaseFailure("The client did not get through its tiles", await OwnAsync(client));
            }

            await WaitPair();
            await looks.NextAsync(ct);
        }
    }

    // Without previews the case shows nothing.
    private static void RequirePreviews(JsonObject state, JsonObject evidence)
    {
        var browsed = state["browsed"]!.AsArray();
        var failed = browsed.Where(b => (string?)b!["error"] is not null)
            .Select(b => $"tile {b!["tile"]}: {((string)b["error"]!).Split('\n')[0]}").ToList();
        if (failed.Count > 0)
        {
            throw new CaseFailure($"{failed.Count} of the client's previews failed: {string.Join("; ", failed)}", evidence);
        }

        var without = browsed.Where(b => !(bool)b!["previewed"]!).Select(b => b!["tile"]!.ToJsonString()).ToList();
        if ((browsed.Count != Tiles) || (without.Count > 0))
        {
            throw new CaseFailure($"The client selected {browsed.Count} of {Tiles} tiles; no preview for: {string.Join(", ", without)}", evidence);
        }
    }

    private async Task<JsonNode> RunOnAsync()
    {
        await RunAndStopAsync("ticks", new JsonObject { ["count"] = TicksAfter }, Speed3);
        return Arr(await WaitState(new JsonObject { ["all_maps"] = true }));
    }
}
