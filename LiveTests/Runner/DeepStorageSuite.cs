using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal sealed class DeepStorageSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
    : CompatSuite(hostPeer, clientPeer, token)
{
    private const string Mod = "lwm.deepstorage";

    // The original item (1617282896) points to this continuation. It keeps both the package ID and the inventory tab.
    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "deep-storage", "LWM's Deep Storage inventory and shelf limits",
        [new(Mod, "LWM's Deep Storage", "https://steamcommunity.com/sharedfiles/filedetails/?id=3532608331"), Compat],
        (h, c, t) => new DeepStorageSuite(h, c, t));

    protected override string Prefix => "LWMD";
    protected override string[] CompatFor => [Mod];

    protected override IEnumerable<ModCase> ModCases() =>
    [
        new("LWMD01", "Client ejects steel from the Contents tab, leaving wood on the shelf", EjectAsync),
        new("LWMD02", "Client forbids the remaining stack", () => ChangeAsync("forbid", 4)),
        new("LWMD03", "Client lowers the shelf limit to two stacks per cell", () => ChangeAsync("limit", 2)),
        new("LWMD04", "Client resets the shelf limit to four stacks per cell", () => ChangeAsync("reset", 4)),
        new("LWMD05", "Client changes and resets a blueprint limit without changing the built shelf", BlueprintAsync),
        new("LWMD06", "Client names a single shelf and removes the name from its settings", NameAsync),
    ];

    private async Task<JsonNode> EjectAsync()
    {
        await Spawn(("shelf", "LWM_BigShelf"), ("steel", "Steel"), ("wood", "WoodLog"));
        await host.RequestAsync("stock deep shelf", "shelf_stocked", new JsonObject(), ct);
        var before = await ShelfAsync(false, false, 4);
        return new JsonObject { ["before"] = before, ["after"] = await ChangeAsync("eject", 4) };
    }

    private async Task<JsonNode> BlueprintAsync()
    {
        await host.RequestAsync("blueprint", "placed", new JsonObject { ["name"] = "plan", ["def"] = "LWM_BigShelf" }, ct);
        await WaitInspect(i => Spawned(i, "plan"));
        return new JsonObject
        {
            ["lowered"] = await ChangeAsync("plan limit", 4, blueprintLimit: 2),
            ["reset"] = await ChangeAsync("plan reset", 4, blueprintLimit: 4),
        };
    }

    private async Task<JsonNode> NameAsync() => new JsonObject
    {
        ["named"] = await ChangeAsync("rename", 4, blueprintLimit: 4, group: "Metals"),
        ["cleared"] = await ChangeAsync("remove name", 4, blueprintLimit: 4),
    };

    private async Task<JsonNode> ChangeAsync(string command, int limit, int? blueprintLimit = null, string? group = null)
    {
        await client.RequestAsync("deep shelf", "shelf_command", new JsonObject { ["command"] = command }, ct);
        return await ShelfAsync(true, command != "eject", limit, blueprintLimit, group);
    }

    private async Task<JsonNode> ShelfAsync(bool ejected, bool forbidden, int limit, int? blueprintLimit = null, string? group = null) =>
        Arr(await WaitPeersAsync(new JsonObject { ["deepStorage"] = true }, [], r =>
        {
            var s = r["state"]!["deepStorage"]!;
            return (int)s["stacks"]! == (ejected ? 1 : 2) && (bool)s["steelStored"]! == !ejected
                && ((string)s["steel"]! != (string)s["cell"]!) == ejected && (int)s["steelCount"]! == 13
                && (bool)s["woodStored"]! && (string)s["wood"]! == (string)s["cell"]! && (int)s["woodCount"]! == 7
                && (bool)s["forbidden"]! == forbidden && (int)s["limit"]! == limit
                && (int?)s["blueprintLimit"] == blueprintLimit && (string?)s["group"] == group
                && (int)s["members"]! == (group == null ? 0 : 1);
        }));
}
