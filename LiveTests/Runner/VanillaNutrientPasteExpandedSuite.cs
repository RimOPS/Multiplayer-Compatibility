using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal sealed class VanillaNutrientPasteExpandedSuite : CompatSuite
{
    private const string ModId = "vanillaexpanded.vnutriente";

    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "vanilla-nutrient-paste-expanded",
        "Vanilla Nutrient Paste Expanded taps, dispensers, vats and drippers",
        [
            VanillaExpandedFramework,
            new(ModId, "Vanilla Nutrient Paste Expanded", "https://steamcommunity.com/sharedfiles/filedetails/?id=2920385763"),
            Compat,
        ],
        (h, c, t) => new VanillaNutrientPasteExpandedSuite(h, c, t));

    public VanillaNutrientPasteExpandedSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
        : base(hostPeer, clientPeer, token)
    {
    }

    protected override string Prefix => "VNPE";

    protected override string[] CompatFor => [ModId];

    protected override IEnumerable<ModCase> ModCases() =>
    [
        new("VNPE01", "Client drops five meals at the tap", () => DropAsync(true, 5)),
        new("VNPE02", "Client drains the vat without losing the five meals", DrainAsync),
        new("VNPE03", "Client drops ten meals at the tap", () => DropAsync(true, 10)),
        new("VNPE04", "Client asks for twenty at a tap with only thirteen left", () => DropAsync(true, 20, 13)),
        new("VNPE05", "Client drops five at a dispenser using rice first and paste for the rest", () => DropAsync(false, 5, hopper: true)),
        new("VNPE06", "Client drops ten meals at the dispenser", () => DropAsync(false, 10)),
        new("VNPE07", "Client drops twenty meals at the dispenser", () => DropAsync(false, 20)),
        new("VNPE08", "Client changes the bedside dripper's hunger threshold on both peers", ThresholdAsync) { NeedsWindow = true },
    ];

    private async Task<JsonNode> DropAsync(bool tap, int count, int stock = 30, bool hopper = false)
    {
        await host.RequestAsync("paste layout", "paste_layout", new JsonObject { ["tap"] = tap, ["hopper"] = hopper }, ct);
        await BothHaveAsync();
        await RunAndStopAsync("paste power", new JsonObject { ["within"] = 600 });
        await host.RequestAsync("fill paste", "paste_filled", new JsonObject { ["amount"] = stock }, ct);
        await BothHaveAsync();
        await RefreshAsync();
        var before = await CheckAsync(stock, 0, hopper ? 6 : 0);

        // A tap ignores clicks while paused. Use the ordinary pause for this step because
        // an exact wait can only start from a stopped game.
        return await WithOrdinaryPauseAsync(async () =>
        {
            if (tap)
            {
                await host.InvokeAsync("resume", ct);
                await WaitPair(p => p.All(v => !MultiplayerAcceptance.Paused(v)));
            }

            await PressLabel(client, "outlet", $"VNPE_Extract{count}");
            await RefreshAsync();
            var meals = Math.Min(count, stock);
            var left = stock - meals + (hopper ? 1 : 0);
            var after = await CheckAsync(left, meals, 0, hopper);
            return new JsonObject { ["before"] = before, ["after"] = after };
        });
    }

    private async Task<JsonNode> DrainAsync()
    {
        var dropped = await DropAsync(true, 5);
        await PressLabel(client, "vat", "VNPE_Drain");
        await RefreshAsync();
        var drained = await CheckAsync(0, 5, 0, drained: true);
        if (!JsonNode.DeepEquals(dropped["after"]![0]!["state"]!["paste"]!["meals"], drained[0]!["state"]!["paste"]!["meals"]))
            throw new CaseFailure("Draining changed the spawned meals", drained);
        return new JsonObject { ["drop"] = dropped, ["drained"] = drained };
    }

    // PipeNetManager refreshes Stored every 100 ticks. Wait one full interval after the command,
    // even if the command was lost, so the failure includes both games' balances and stacks.
    private Task RefreshAsync() =>
        RunAndStopAsync("ticks", new JsonObject { ["count"] = 105, ["within"] = 300 }, "Ultrafast");

    private async Task<JsonNode> CheckAsync(int left, int meals, int rice, bool hopper = false, bool drained = false)
    {
        var pair = await WaitPeersAsync(new JsonObject { ["paste"] = true }, [], timeoutSeconds: 5);
        var state = pair[0]["state"]!["paste"]!;
        var stacks = state["meals"]!.AsArray();
        string[] expected = hopper ? ["RawRice", "RawCorn"] : ["RawCorn"];
        // The tap and dispenser split a batch into full stacks of ten and one remainder.
        var sizes = Enumerable.Range(0, (meals + 9) / 10).Select(i => Math.Min(10, meals - (10 * i)));
        if ((double)state["stored"]! != left || (double)state["balance"]! != left || (int)state["rice"]! != rice
            || (drained && state["ingredients"]!.AsArray().Count != 0)
            || (left > 0 && !state["ingredients"]!.AsArray().Select(i => (string?)i).SequenceEqual(["RawCorn"]))
            || !stacks.Select(s => (int)s!["count"]!).SequenceEqual(sizes)
            || stacks.Any(s => !s!["ingredients"]!.AsArray().Select(i => (string?)i).SequenceEqual(expected)))
            throw new CaseFailure($"Expected {left} paste, {meals} meals and {rice} rice", Arr(pair));
        return Arr(pair);
    }

    private async Task<JsonNode> ThresholdAsync()
    {
        var request = new JsonObject { ["dripper"] = true };
        var before = await WaitPeersAsync(request, []);
        var target = (double)before[0]["state"]!["dripper"]! < 0.5 ? 0.7 : 0.3;
        await UseSettingsAsync(client, ModId, [("slider 1", target)]);
        var after = await WaitPeersAsync(request, [], r => (double)r["state"]!["dripper"]! == target);
        return new JsonObject { ["before"] = Arr(before), ["after"] = Arr(after) };
    }
}
