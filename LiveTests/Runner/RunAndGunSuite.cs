using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal sealed class RunAndGunSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
    : CompatSuite(hostPeer, clientPeer, token)
{
    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "run-and-gun", "RunAndGun: fire while moving",
        [
            HugsLib,
            // The ranked original stops at 1.5. Continued has its own package and patch.
            new("roolo.RunAndGun", "RunAndGun",
                "https://steamcommunity.com/sharedfiles/filedetails/?id=1204108550", AnyGameVersion: true),
            Compat,
        ],
        (h, c, t) => new RunAndGunSuite(h, c, t));

    protected override string Prefix => "RAG";
    protected override string[] CompatFor => ["roolo.runandgun"];
    protected override IEnumerable<ModCase> ModCases() =>
    [
        new("RAG01", "Client changes firing mode and keeps it after rejoining", ToggleAsync),
        new("RAG02", "Client orders a move past a stationary enemy", ShootAsync),
        new("RAG03", "Panic re-enables firing with the shared game random stream", PanicAsync),
    ];

    private static JsonNode State(JsonObject r) => r["state"]!["rag"]!;

    private Task<JsonObject[]> Check(bool? enabled) =>
        WaitPeersAsync(new JsonObject { ["rag"] = new JsonObject() }, [],
            r => (enabled == null || (bool?)State(r)["enabled"] == enabled) &&
                 (bool?)State(r)["drafted"] == true && (bool?)State(r)["fire"] == true);

    private async Task<JsonNode> ToggleAsync()
    {
        await host.InvokeAsync("pause", ct);
        await host.RequestAsync("colonist", "spawned", new JsonObject
        {
            ["name"] = "gunner", ["violent"] = true, ["weapon"] = "Gun_Revolver",
        }, ct);
        await BothHaveAsync();
        await host.RequestAsync("rag range", "range", new JsonObject(), ct);
        await BothHaveAsync();
        await client.RequestAsync("draft", "draft", new JsonObject { ["pawn"] = "gunner", ["drafted"] = true }, ct);
        var initial = await Check(null);
        if ((bool)State(initial[0])["enabled"]!)
            await PressLabel(client, "gunner", "RG_Action_Enable_Label");
        var before = await Check(false);
        await PressLabel(client, "gunner", "RG_Action_Enable_Label");
        var after = await Check(true);
        // The mod saves isEnabled on the pawn. Reload the host's save before using it.
        var join = await WarmJoinAsync();
        return new JsonArray(Arr(before), Arr(after), join, Arr(await Check(true)));
    }

    private async Task<JsonNode> ShootAsync()
    {
        var before = State((await Check(true))[0]);
        await client.RequestAsync("rag move", "moving", new JsonObject(), ct);
        // At Ultrafast the pause can land several shots later. Keep the first cooldown in view.
        await RunUntilStoppedAsync("moving shot", new JsonObject { ["clock"] = "map", ["within"] = 600 }, "Fast");
        var pair = await Check(true);
        var after = State(pair[0]);
        if ((double)after["shots"]! <= (double)before["shots"]! ||
            (int)after["x"]! <= (int)before["x"]! || (bool?)after["moving"] != true ||
            (bool?)after["aimed"] != true || (string?)before["target"] != (string?)after["target"])
            throw new CaseFailure("Expected a shot at the stationary scyther while moving", Arr(pair));
        return Arr(pair);
    }

    private async Task<JsonNode> PanicAsync()
    {
        await PressLabel(client, "gunner", "RG_Action_Enable_Label");
        var before = await Check(false);
        await client.RequestAsync("rag panic", "panic", new JsonObject(), ct);
        var pair = await WaitPeersAsync(new JsonObject { ["rag"] = new JsonObject() }, [],
            r => (bool?)State(r)["fleeing"] == true && (bool?)State(r)["enabled"] == true);
        if ((bool?)State(pair[0])["sharedRoll"] != true)
            throw new CaseFailure("Fleeing enabled firing, but the chance roll bypassed the game random stream", Arr(pair));
        return new JsonArray(Arr(before), Arr(pair));
    }
}
