using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal sealed class VanillaTemperatureExpandedSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
    : CompatSuite(hostPeer, clientPeer, token)
{
    private const string ModId = "vanillaexpanded.temperature";

    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "vanilla-temperature-expanded", "Vanilla Temperature Expanded AC network controls",
        [
            VanillaExpandedFramework,
            new(ModId, "Vanilla Temperature Expanded", "https://steamcommunity.com/sharedfiles/filedetails/?id=3202046258"),
            Compat,
        ],
        (h, c, t) => new VanillaTemperatureExpandedSuite(h, c, t));

    protected override string Prefix => "VTEMP";
    protected override string[] CompatFor => [ModId];

    protected override IEnumerable<ModCase> ModCases() =>
    [
        new("VTEMP01", "Client raises and lowers both linked AC targets by one and ten degrees", AdjustAsync),
        new("VTEMP02", "Client resets the controller to ambient, then adjusts both units", ResetAsync),
        new("VTEMP03", "Client unlinks one unit, changes the network and independent targets, then relinks", RelinkAsync),
        new("VTEMP04", "Client changes proxy heat settings, rejoins and resets the heat source", ProxyHeatAsync)
            { NeedsWindow = true },
    ];

    private double ambient;

    private async Task<JsonNode> AdjustAsync()
    {
        await host.InvokeAsync("pause", ct);
        await host.RequestAsync("temperature layout", "temperature_layout", [], ct);
        await WaitInspect(i => Spawned(i, "controller") && Spawned(i, "first") && Spawned(i, "second"));
        await RunAndStopAsync("ac ready", new JsonObject { ["within"] = 1200 });
        var before = await CheckAsync(21, 21, 21);
        ambient = (double)before[0]!["state"]!["ac"]!["ambient"]!;
        return new JsonObject
        {
            ["initial"] = before,
            ["plusOne"] = await AdjustAsync(1, 22),
            ["plusTen"] = await AdjustAsync(10, 32),
            ["minusOne"] = await AdjustAsync(-1, 31),
            ["minusTen"] = await AdjustAsync(-10, 21),
        };
    }

    private async Task<JsonNode> ResetAsync()
    {
        // Reset changes only the controller. Start away from ambient so a missed reset cannot pass.
        var evidence = new JsonObject();
        var previous = 21;
        if (Math.Abs(ambient - previous) < 1)
        {
            previous = 31;
            evidence["before"] = await AdjustAsync(10, previous);
        }
        await PressLabel(client, "controller", "CommandResetTemp");
        evidence["reset"] = await CheckAsync(ambient, previous, previous);
        evidence["adjusted"] = await AdjustAsync(-10, ambient - 10);
        return evidence;
    }

    private async Task<JsonNode> RelinkAsync()
    {
        var old = ambient - 10;
        await PressLabel(client, "second", "VTE.Unlink");
        var evidence = new JsonObject { ["unlinked"] = await CheckAsync(old, old, old, true) };
        await ButtonAsync("controller", 10);
        evidence["network"] = await CheckAsync(ambient, ambient, old, true);
        await ButtonAsync("second", 1);
        evidence["independent"] = await CheckAsync(ambient, ambient, old + 1, true);
        await PressLabel(client, "second", "VTE.Relink");
        evidence["relinked"] = await CheckAsync(ambient, ambient, ambient);
        evidence["linked"] = await AdjustAsync(1, ambient + 1);
        return evidence;
    }

    private async Task<JsonNode> ProxyHeatAsync()
    {
        const string modClass = "ProxyHeat.ProxyHeatMod";
        var request = new JsonObject { ["proxy_heat"] = true };
        static JsonNode Heat(JsonObject report) => report["state"]!["proxy_heat"]!;
        var before = await WaitPeersAsync(request, []);
        var initial = Heat(before[0]);
        var expected = initial.DeepClone();
        expected["enabled"] = false;
        expected["indoors"] = true;
        expected["plants"] = true;
        expected["disabled"] = true;
        expected["radius"] = 9;
        expected["temperature"] = 37;
        bool Changed(JsonObject r) => JsonNode.DeepEquals(Heat(r), expected);

        var used = await UseSettingsAsync(client, ModId,
            [("Enable proxy heat effect indoors", true), ("Allow plant growth", true),
             ("Enabled", false), ("slider 1", 9), ("slider 2", 37), ("Enable proxy heat", false)],
            modClass: modClass);
        var after = await WaitPeersAsync(request, [], Changed);
        var join = await WarmJoinAsync();
        var joined = await WaitPeersAsync(request, [], Changed);

        // Reset replaces the source dictionary. The three global switches are separate.
        var reset = await UseSettingsAsync(client, ModId,
            [("Enable proxy heat", true), ("Enable proxy heat effect indoors", false),
             ("Allow plant growth", false), ("button Reset", true)], modClass: modClass);
        var restored = await WaitPeersAsync(request, [], r => JsonNode.DeepEquals(Heat(r), initial));
        return new JsonObject
        {
            ["before"] = Arr(before), ["used"] = used, ["after"] = Arr(after),
            ["join"] = join, ["joined"] = Arr(joined), ["reset"] = reset, ["restored"] = Arr(restored),
        };
    }

    private Task ButtonAsync(string thing, int degrees) =>
        client.RequestAsync("temperature button", "temperature_pressed",
            new JsonObject { ["thing"] = thing, ["degrees"] = degrees }, ct);

    private async Task<JsonNode> AdjustAsync(int degrees, double expected)
    {
        await ButtonAsync("controller", degrees);
        return await CheckAsync(expected, expected, expected);
    }

    private async Task<JsonNode> CheckAsync(double network, double first, double second, bool independent = false)
    {
        var pair = await WaitPeersAsync(new JsonObject { ["ac"] = true }, [], report =>
        {
            var ac = report["state"]!["ac"]!;
            return Math.Abs((double)ac["network"]! - network) < 0.001
                && Math.Abs((double)ac["first"]!["target"]! - first) < 0.001
                && Math.Abs((double)ac["second"]!["target"]! - second) < 0.001
                && !(bool)ac["first"]!["independent"]!
                && (bool)ac["second"]!["independent"]! == independent;
        });
        return Arr(pair);
    }
}
