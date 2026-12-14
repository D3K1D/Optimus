using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Transport;

namespace OptimizationTool.Tests;

/// <summary>
/// UI review E/P: the deck's counts (shown, waiting, new from the check-up, snoozed, reviewed, to review), the "n / N"
/// position that holds still while check-up cards arrive and drops when a card is snoozed, followup.snoozed and
/// followup.unsnooze (Later and a finding's Snooze).
/// </summary>
public sealed class FollowupCountsTests
{
    private static JsonObject Counts(JsonNode view) => view["counts"]!.AsObject();
    private static int N(JsonNode view, string key) => Counts(view)[key]!.GetValue<int>();
    private static (int First, int Total) Position(JsonNode view) => (view["position"]!["first"]!.GetValue<int>(), view["position"]!["total"]!.GetValue<int>());

    private static void AssertConsistent(JsonNode view)
    {
        SchemaTests.AssertValid("followup", view);
        var pending = view["pendingCount"]!.GetValue<int>();
        // Design v113 6.2: "n to review" is shown + waiting + the cards for later; new check-up cards wait for +N new.
        Assert.Equal(N(view, "shown") + N(view, "waiting") + N(view, "snoozed"), N(view, "toReview"));
        Assert.Equal(pending, N(view, "shown") + N(view, "waiting") + N(view, "newFromCheckup"));
        Assert.Equal(Math.Min(3, pending), N(view, "shown"));
        Assert.Equal(N(view, "reviewed") + 1, Position(view).First);
        Assert.Equal(N(view, "reviewed") + N(view, "shown") + N(view, "waiting"), Position(view).Total);
    }

    private static string Checkup(Store store, string reportId, string key) =>
        store.Write(db => Followups.UpsertCheckupCard(db, reportId, key, "bug", "A known issue " + key, "Updates fail on some PCs.", "diagnostics",
            new JsonArray(new JsonObject { ["sourceId"] = "src-0000000000000000", ["title"] = "Source", ["domain"] = "example.com" }), "Claude", 8, "2026-11-27T00:00:00Z"))!;

    [Fact]
    public async Task Position_HoldsStill_WhileCheckupCardsArrive_AndCountsThemAsNew_UntilShown()
    {
        await using var host = TestHost.StartAgent(AgentSetup.Options(null, new FakeProvider("anthropic_api")));
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        var view = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        AssertConsistent(view);
        var pending = view["pendingCount"]!.GetValue<int>();
        Assert.True(pending > 3, "the test report needs more than three cards");
        Assert.Equal((0, 0, 0), (N(view, "reviewed"), N(view, "snoozed"), N(view, "newFromCheckup")));
        Assert.Equal((1, pending), Position(view));

        // Three check-up cards arrive while the user reads: the total of "n / N" does not move; they are counted as new.
        var store = host.Server.Engine.Store;
        var ids = new[] { Checkup(store, reportId, "k1"), Checkup(store, reportId, "k2"), Checkup(store, reportId, "k3") };
        view = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        AssertConsistent(view);
        Assert.Equal(3, N(view, "newFromCheckup"));
        Assert.Equal((1, pending), Position(view));
        Assert.Equal(pending, N(view, "toReview")); // v113 6.2: not counted until +N new (was pending + 3)

        // Show moves one to the front: it is on screen now, so it joins the total and is no longer new.
        view = await c.Call("followup.front", new JsonObject { ["reportId"] = reportId, ["cardIds"] = new JsonArray(ids[0]) });
        AssertConsistent(view);
        Assert.Equal(2, N(view, "newFromCheckup"));
        Assert.Equal((1, pending + 1), Position(view));

        // Answering a card advances the first number; the total stays.
        view = await c.Call("followup.respond", Rpc.Respond(reportId, (long)view["revision"]!, "card", view["card"].Str("id"), option: "ignore"));
        AssertConsistent(view);
        Assert.Equal(1, N(view, "reviewed"));
        Assert.Equal((2, pending + 1), Position(view));
    }

    [Fact]
    public async Task Later_IsCountedAsSnoozed_TheTotalDrops_ListedBySnoozed_AndUnsnoozeBringsItBack()
    {
        await using var host = TestHost.StartAgent(AgentSetup.Options(null, new FakeProvider("anthropic_api")));
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        var view = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        var pending = view["pendingCount"]!.GetValue<int>();
        var later = view["card"].Str("id");

        view = await c.Call("followup.respond", Rpc.Respond(reportId, (long)view["revision"]!, "card", later, option: "later"));
        AssertConsistent(view);
        Assert.Equal((1, 0), (N(view, "snoozed"), N(view, "reviewed")));
        Assert.Equal((1, pending - 1), Position(view)); // the next card is 1 of one fewer, not "2 / N"
        Assert.Equal(pending, N(view, "toReview")); // v113 6.2: the card for later still counts (was pending - 1)

        var list = await c.Call("followup.snoozed", new JsonObject { ["reportId"] = reportId });
        var only = Assert.Single(list["cards"]!.AsArray());
        Assert.Equal((later, "later"), (only.Str("cardId"), only.Str("status")));
        Assert.Null(only!["until"]);
        Assert.Equal((long)view["revision"]!, (long)list["revision"]!);

        var back = await c.Call("followup.unsnooze", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["reportId"] = reportId, ["cardId"] = later });
        AssertConsistent(back);
        Assert.Equal(later, back["card"].Str("id")); // to the front
        Assert.Equal((0, pending), (N(back, "snoozed"), Position(back).Total));
        Assert.Empty((await c.Call("followup.snoozed", new JsonObject { ["reportId"] = reportId }))["cards"]!.AsArray());

        var again = await c.Fails("followup.unsnooze", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["reportId"] = reportId, ["cardId"] = later });
        Assert.Equal("not_snoozed", again.ErrorData.Str("reason"));
        Assert.Equal(ErrorCodes.NotFound, (await c.Fails("followup.snoozed", new JsonObject { ["reportId"] = "report-missing" })).Code);
        Assert.Contains("followup.snoozed", AuditEngine.DesktopMethods);
        Assert.Contains("followup.unsnooze", AuditEngine.DesktopMethods);
    }

    [Fact]
    public async Task FindingSnooze_IsListedWithItsEnd_AndUnsnoozeClearsTheDisposition()
    {
        await using var host = TestHost.StartAgent(AgentSetup.Options(null, new FakeProvider("anthropic_api")));
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        var view = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        var pending = view["pendingCount"]!.GetValue<int>();
        var card = view["card"]!;
        var until = DateTimeOffset.UtcNow.AddDays(30).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        view = await c.Call("finding.setDisposition", new JsonObject
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(), ["reportId"] = reportId, ["findingId"] = card.Str("findingId"),
            ["status"] = "snoozed", ["scope"] = "finding", ["expiresAt"] = until,
        });
        AssertConsistent(view);
        Assert.Equal(1, N(view, "snoozed"));
        Assert.Equal((1, pending - 1), Position(view));

        var only = Assert.Single((await c.Call("followup.snoozed", new JsonObject { ["reportId"] = reportId }))["cards"]!.AsArray());
        Assert.Equal((card.Str("id"), card.Str("findingId"), "snoozed"), (only.Str("cardId"), only.Str("findingId"), only.Str("status")));
        Assert.NotNull(only!["until"]);

        var back = await c.Call("followup.unsnooze", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["reportId"] = reportId, ["cardId"] = card.Str("id") });
        AssertConsistent(back);
        Assert.Equal(card.Str("id"), back["card"].Str("id"));
        Assert.Equal(0, N(back, "snoozed"));
        Assert.Equal(0L, host.Server.Engine.Store.Read(db => (long)db.Scalar("SELECT COUNT(*) FROM dispositions")!));
    }
}
