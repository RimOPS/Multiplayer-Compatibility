using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// RPG Style Inventory: its gear tab's item menu, which forces and unforces worn apparel and drops what a colonist wears,
/// holds or carries. Compat syncs those options for the pawn the tab shows. Eating from the inventory is vanilla's method,
/// which Multiplayer syncs, and the mod's settings only change what a player sees.
/// </summary>
internal sealed class RpgStyleInventorySuite : CompatSuite
{
    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "rpg-style-inventory",
        "RPG Style Inventory gear tab: force, unforce and drop",
        [
            new(
                "sandy.rpgstyleinventory.avilmask.revamped",
                "RPG Style Inventory Revamped",
                "https://steamcommunity.com/sharedfiles/filedetails/?id=2478833213"),
            Compat,
        ],
        (h, c, t) => new RpgStyleInventorySuite(h, c, t));

    private const string GearTab = "Sandy_Detailed_RPG_Inventory.Sandy_Detailed_RPG_GearTab";

    private const string Ui = "LiveTests.RpgGearTabUi:";

    // Long enough to take off trousers and drop a knife, which takes a few seconds of game time.
    private const int DropTicks = 1000;

    public RpgStyleInventorySuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
        : base(hostPeer, clientPeer, token)
    {
    }

    protected override string Prefix => "RPG";

    protected override string[] CompatFor => ["sandy.rpgstyleinventory.avilmask.revamped"];

    // Every case from RPG03 on has a colonist of its own.
    protected override bool ResyncAfterFailure => true;

    protected override IEnumerable<ModCase> ModCases()
    {
        return
        [
            new("RPG01", "A colonist and the apparel they wear", async () =>
                new JsonArray(await Name("colonist", "colonist"), await Name("apparel", "apparel", of: "colonist"))),
            new("RPG02", "Client drops the apparel from the gear tab", DropApparelAsync),
            new("RPG03", "Client forces a worn shirt from the item menu, then clears it", ForceAndClearAsync) { NeedsWindow = true },
            new("RPG04", "Both players force the same shirt at once; clearing it once is enough", ForceTwiceAsync) { NeedsWindow = true },
            new("RPG05", "Client drops the knife, then the trousers with Shift held; both fall", QueueDropAsync) { NeedsWindow = true },
            new("RPG06", "Both players drop the same steel at once; it is dropped once", DropTwiceAsync) { NeedsWindow = true },
        ];
    }

    private async Task<JsonNode> DropApparelAsync()
    {
        await Invoke(client, GearTab, "InterfaceDrop", args: ["apparel"], select: "colonist", newInstance: true);
        await RunAndStopAsync("on the ground", new JsonObject { ["things"] = new JsonArray("apparel") });
        return Arr(await WaitInspect(i => Spawned(i, "apparel")));
    }

    private async Task<JsonNode> ForceAndClearAsync()
    {
        const string wearer = "wearer";
        const string shirt = wearer + " shirt";
        var before = await DressAsync(wearer);
        await OpenMenuAsync(client, wearer, shirt);
        await ChooseAsync(client, wearer, "ChooseForce");
        var forced = await WaitGearAsync(wearer, g => TimesForced(g, shirt) == 1);
        await OpenMenuAsync(client, wearer, shirt);
        await ChooseAsync(client, wearer, "ChooseClearForced");
        var cleared = await WaitGearAsync(wearer, NothingForced);
        return new JsonObject { ["before"] = Arr(before), ["forced"] = Arr(forced), ["cleared"] = Arr(cleared) };
    }

    // Neither game has the other's order yet, so both menus still offer to force the shirt.
    private async Task<JsonNode> ForceTwiceAsync()
    {
        const string wearer = "shared";
        const string shirt = wearer + " shirt";
        await DressAsync(wearer);
        await OpenMenuAsync(client, wearer, shirt);
        await OpenMenuAsync(host, wearer, shirt);
        var waited = await AtOnceAsync(p => ChooseAsync(p, wearer, "ChooseForce"));
        var forced = await WaitGearAsync(wearer, g => TimesForced(g, shirt) == 1);
        await OpenMenuAsync(client, wearer, shirt);
        await ChooseAsync(client, wearer, "ChooseClearForced");
        var cleared = await WaitGearAsync(wearer, NothingForced);
        return new JsonObject { ["waited"] = waited, ["forced"] = Arr(forced), ["cleared"] = Arr(cleared) };
    }

    private async Task<JsonNode> QueueDropAsync()
    {
        const string dropper = "dropper";
        const string knife = dropper + " knife";
        const string trousers = dropper + " trousers";
        await DressAsync(dropper);
        await OpenMenuAsync(client, dropper, knife);
        await ChooseAsync(client, dropper, "ChooseDrop");
        await BothHaveAsync();
        await OpenMenuAsync(client, dropper, trousers);
        await ChooseAsync(client, dropper, "ChooseDropWithShift");
        await BothHaveAsync();
        var ordered = await WaitGearAsync(dropper);
        try
        {
            await RunAndStopAsync("on the ground", new JsonObject
            {
                ["things"] = new JsonArray(knife, trousers),
                ["within"] = DropTicks,
            }, "Ultrafast");
        }
        catch (CaseFailure late)
        {
            // Name what the colonist still has.
            var kept = await WaitGearAsync(dropper);
            throw new CaseFailure($"{late.Message} The colonist still has: {kept[0]["state"]!["gear"]!.ToJsonString()}", Arr(kept));
        }

        var dropped = await WaitGearAsync(dropper, g => !Has(g, "held", knife) && !Has(g, "worn", trousers));
        return new JsonObject { ["ordered"] = Arr(ordered), ["dropped"] = Arr(dropped) };
    }

    // The steel joins the pile under the colonist, so the order that comes second names a stack that is gone.
    // Running it anyway changes nothing, but logs an error in both games, which fails the run.
    private async Task<JsonNode> DropTwiceAsync()
    {
        const string carrier = "carrier";
        const string steel = carrier + " steel";
        const string pile = carrier + " pile";
        await DressAsync(carrier);
        await OpenMenuAsync(client, carrier, steel, "OpenInventoryMenu");
        await OpenMenuAsync(host, carrier, steel, "OpenInventoryMenu");
        var waited = await AtOnceAsync(p => ChooseAsync(p, carrier, "ChooseDrop"));
        var dropped = await WaitGearAsync(carrier, g => (Amount(g, "under", pile) == 30) && (Amount(g, "carried", steel) == 0));
        // Both games go on from the same state, and have time to log an error.
        await RunAndStopAsync("ticks", new JsonObject { ["count"] = 60 });
        return new JsonObject { ["waited"] = waited, ["dropped"] = Arr(dropped) };
    }

    // Both menus offer the original action. The host must choose before processing the client's order.
    private async Task<JsonNode> AtOnceAsync(Func<Peer, Task> act)
    {
        var before = await ReceivedSyncsAsync();
        await host.EventAsync("hold commands", "commands_held", ct);
        await act(client);
        // The hold ends as soon as the host's own command arrives. Wait for delivery, not execution.
        await Until(async () => (await ReceivedSyncsAsync()) > before, 10,
            "The host did not receive the client's gear command during the hold");
        await act(host);
        JsonNode? waited = null;
        await Until(async () => (waited = (await host.EventAsync("held commands", "held_commands", ct))["waited"]?.DeepClone()) != null, 25,
            "The host's game did not go on");
        await BothHaveAsync();
        return (waited is JsonArray order) && order.Select(w => (string?)w).SequenceEqual(["other", "own"])
            ? waited
            : throw new CaseFailure("The two players did not act at once: " + waited?.ToJsonString());
    }

    private async Task<int> ReceivedSyncsAsync()
    {
        return (int?)((await host.SnapshotAsync(ct))["received_command_types"]?["Sync"]) ?? 0;
    }

    private async Task<JsonObject[]> DressAsync(string name)
    {
        await host.RequestAsync("dress colonist", "dressed", new JsonObject { ["name"] = name }, ct);
        await BothHaveAsync();
        return await WaitGearAsync(name, NothingForced);
    }

    // The game is paused, so an order that has not changed the colonist's gear within seconds never does.
    private Task<JsonObject[]> WaitGearAsync(string pawn, Func<JsonObject, bool>? condition = null)
    {
        return WaitPeersAsync(new JsonObject { ["gear"] = new JsonArray(pawn) }, [],
            condition == null ? null : r => condition(r["state"]!["gear"]![pawn]!.AsObject()), timeoutSeconds: 10);
    }

    private Task OpenMenuAsync(Peer peer, string pawn, string item, string open = "OpenMenu")
    {
        return ClickAsync(peer, pawn, open, pawn, item);
    }

    private Task ChooseAsync(Peer peer, string pawn, string choose)
    {
        return ClickAsync(peer, pawn, choose, pawn);
    }

    private Task<JsonObject> ClickAsync(Peer peer, string pawn, string click, params string[] args)
    {
        return GuiRequest(peer, new JsonObject
        {
            ["target"] = "tab",
            ["thing"] = pawn,
            ["tab"] = GearTab,
            ["invoke"] = Ui + click,
            ["args"] = new JsonArray(args.Select(a => (JsonNode)a).ToArray()),
        });
    }

    private static int TimesForced(JsonObject gear, string apparel)
    {
        return Amount(gear, "forced", apparel);
    }

    private static bool NothingForced(JsonObject gear)
    {
        return gear["forced"]!.AsObject().Count == 0;
    }

    private static int Amount(JsonObject gear, string group, string thing)
    {
        return (int?)gear[group]![thing] ?? 0;
    }

    private static bool Has(JsonObject gear, string group, string thing)
    {
        return gear[group]!.AsArray().Any(n => (string?)n == thing);
    }
}
