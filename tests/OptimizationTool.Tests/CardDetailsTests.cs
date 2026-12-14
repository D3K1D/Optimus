using System.Text.Json.Nodes;
using OptimizationTool.Engine;

namespace OptimizationTool.Tests;

/// <summary>
/// UI review K and O: a report card carries the structured facts behind its text (card.details): the ports its count counts,
/// each error code with a meaning key, a device's name. The meaning keys come from a small fixed table; the page words them.
/// </summary>
public class CardDetailsTests
{
    [Theory]
    [InlineData("0x80073d02", "app_in_use")]       // HRESULT_FROM_WIN32(ERROR_PACKAGES_IN_USE)
    [InlineData("0x80073D02", "app_in_use")]
    [InlineData("0x80070005", "access_denied")]
    [InlineData("0x5", "access_denied")]           // the plain Win32 code
    [InlineData("5", "access_denied")]
    [InlineData("0x80070070", "disk_full")]
    [InlineData("0x80070643", "install_failed")]
    [InlineData("0x800f081f", "source_files_missing")]
    [InlineData("0x8024402c", "no_connection")]
    [InlineData("0x8024ffff", null)]               // unknown: no key, the code alone
    [InlineData("0x80079999", null)]
    [InlineData("unknown", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ErrorCodes_HaveAMeaningKey_WhenTheTableKnowsThem(string? code, string? key) => Assert.Equal(key, ErrorMeanings.Of(code));

    [Theory]
    [InlineData(28, "no_driver")]
    [InlineData(10, "cannot_start")]
    [InlineData(43, "device_reported_problem")]
    [InlineData(999, null)]
    public void DeviceProblemCodes_HaveAMeaningKey(int code, string? key) => Assert.Equal(key, ErrorMeanings.OfDeviceProblem(code));

    [Fact]
    public void TheSchemaListsExactlyTheTablesKeys()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "followup.schema.json")))!;
        var details = schema["$defs"]!["card"]!["properties"]!["details"]!["properties"]!;
        static List<string> Enum(JsonNode n) => [.. n["enum"]!.AsArray().Where(x => x is not null).Select(x => (string)x!)];
        Assert.Equal(ErrorMeanings.Keys, Enum(details["errors"]!["items"]!["properties"]!["meaning"]!));
        Assert.Equal(ErrorMeanings.ProblemKeys, Enum(details["device"]!["properties"]!["problem"]!));
    }

    [Fact]
    public void ARulesDetails_ReachTheCard_AndMatchTheSchema()
    {
        var details = new JsonObject
        {
            ["ports"] = new JsonObject { ["protocol"] = "tcp", ["total"] = 4, ["shown"] = new JsonArray(47984L, 47989L, 47990L, 48010L) },
            ["errors"] = new JsonArray(new JsonObject { ["code"] = "0x80073d02", ["count"] = 2, ["meaning"] = "app_in_use", ["text"] = "Windows' own words." },
                new JsonObject { ["code"] = "0x8024ffff", ["count"] = 1, ["meaning"] = null, ["text"] = null }),
            ["device"] = new JsonObject { ["name"] = "FAKETUN", ["nameFrom"] = "device_id", ["class"] = null, ["problemCode"] = 28, ["problem"] = "no_driver" },
        };
        var finding = new JsonObject
        {
            ["id"] = "fnd-0000000000000001", ["category"] = "security", ["evidenceIds"] = new JsonArray("ev-0000000000000001"),
            ["ruleId"] = "net.wildcard_listener_public", ["fingerprint"] = "fp", ["severity"] = "info", ["subject"] = "s",
        };
        var draft = new FindingDraft("s", "t", "info", "medium", ["ev-0000000000000001"],
            new CardDraft("host.exe accepts connections on 4 ports. Would you like to review it?", ["View steps"], Details: details));
        var card = Followups.CardFromDraft("report-0000000000000001", finding, draft);
        Assert.Equal(details.ToJsonString(), card["details"]!.ToJsonString());
        SchemaTests.AssertValidRef("followup.schema.json#/$defs/card/properties/details", card["details"]);

        // A card without details has none (no empty object).
        var plain = Followups.CardFromDraft("report-0000000000000001", finding, draft with { Card = draft.Card with { Details = null } });
        Assert.False(plain.ContainsKey("details"));
    }

    /// <summary>Design v113 (D, L): the rule's own extra fact reaches the card as observation; never the title or text repeated.</summary>
    [Fact]
    public void ARulesObservation_ReachesTheCard_ButNeverRepeatsTheTitleOrText()
    {
        var finding = new JsonObject
        {
            ["id"] = "fnd-0000000000000002", ["category"] = "security", ["evidenceIds"] = new JsonArray("ev-0000000000000002"),
            ["ruleId"] = "av.signatures_stale", ["fingerprint"] = "fp", ["severity"] = "medium", ["subject"] = "s",
        };
        var draft = new FindingDraft("s", "Virus definitions are out of date", "medium", "high", ["ev-0000000000000002"],
            new CardDraft("Microsoft Defender's virus definitions are 9 days old. Would you like to see how to update them?", ["View steps"],
                Observation: "  Last quick scan: 6 days ago. "));
        var card = Followups.CardFromDraft("report-0000000000000001", finding, draft);
        Assert.Equal("Last quick scan: 6 days ago.", (string?)card["observation"]);
        SchemaTests.AssertValidRef("followup.schema.json#/$defs/card/properties/observation", card["observation"]);

        foreach (var same in new[] { null, "", "   ", "Virus definitions are out of date", "virus definitions are out of date.",
                     "Microsoft Defender's virus definitions are 9 days old. Would you like to see how to update them?" })
        {
            var none = Followups.CardFromDraft("report-0000000000000001", finding, draft with { Card = draft.Card with { Observation = same } });
            Assert.False(none.ContainsKey("observation"), same);
        }
    }
}
