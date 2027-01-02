using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal sealed class MedicalTabSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
    : CompatSuite(hostPeer, clientPeer, token)
{
    public static readonly SuiteDefinition Definition = MultiplayerSuite.Define(
        "medical-tab", "Medical Tab - Continued",
        [
            new("memegoddess.MedicalTab", "Medical Tab - Continued",
                "https://steamcommunity.com/sharedfiles/filedetails/?id=3658588582"),
            Compat,
        ],
        (h, c, t) => new MedicalTabSuite(h, c, t));

    protected override string Prefix => "MED";
    protected override string[] CompatFor => ["memegoddess.medicaltab"];
    protected override IEnumerable<ModCase> ModCases() =>
    [
        new("MED01", "Client changes only the doctor's care", IndividualAsync) { NeedsWindow = true },
        new("MED02", "Ctrl-click changes the colonist default without editing existing pawns", () => EditAsync("default")) { NeedsWindow = true },
        new("MED03", "Client toggles the doctor's self-tend", () => EditAsync("self")) { NeedsWindow = true },
        new("MED04", "Shift-click changes all colonists without changing the default", () => EditAsync("mass")) { NeedsWindow = true },
    ];

    private async Task<JsonNode> IndividualAsync()
    {
        await host.InvokeAsync("pause", ct);
        await host.RequestAsync("colonist", "spawned", new JsonObject
        {
            ["name"] = "doctor", ["work"] = new JsonArray("Doctor"), ["only"] = true,
        }, ct);
        await WaitInspect(i => Spawned(i, "doctor"));
        return await EditAsync("cell");
    }

    private static JsonNode Medical(JsonObject peer) => peer["state"]!["medical_tab"]!;

    private async Task<JsonNode> EditAsync(string action)
    {
        var query = new JsonObject { ["medical_tab"] = new JsonObject() };
        var before = await WaitPeersAsync(query, []);
        var expected = Medical(before[0]).DeepClone();
        var care = expected["care"]!.AsObject();
        var doctor = (string)expected["doctor"]!;
        if (care.Count < 2)
            throw new CaseFailure("Need at least two colonists to distinguish individual and mass care");

        // Pick an unused level so even an edit that skips one pawn cannot pass.
        var level = new[] { "HerbalOrWorse", "NoMeds", "NormalOrWorse", "Best", "NoCare" }
            .First(x => x != (string?)expected["defaultCare"] && care.All(p => x != (string?)p.Value));
        switch (action)
        {
            case "cell": care[doctor] = level; break;
            case "default": expected["defaultCare"] = level; break;
            case "self": expected["selfTend"] = !(bool)expected["selfTend"]!; break;
            case "mass":
                foreach (var id in care.Select(p => p.Key).ToArray())
                    care[id] = level;
                break;
        }

        await WaitDrawn(client, "medical tab", "medical_edit", new JsonObject { ["action"] = action, ["care"] = level });
        var after = await WaitPeersAsync(query, [], peer => JsonNode.DeepEquals(Medical(peer), expected));
        return new JsonObject { ["before"] = Arr(before), ["after"] = Arr(after) };
    }
}
