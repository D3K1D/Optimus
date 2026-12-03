using System.Globalization;
using System.Text.Json.Nodes;
using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop.Tests;

/// <summary>m9 §20.7: the page's backend message names Windows' display language and regional format (the page's dates need them).</summary>
public sealed class BackendMessageLanguageTests
{
    [Fact]
    public void The_backend_message_carries_the_display_language_and_the_format()
    {
        var m = JsonNode.Parse(BridgeMessages.Backend("ready", null, new CultureInfo("fr-FR"), new CultureInfo("de-CH")))!.AsObject();
        Assert.Equal(("backend", "ready"), (m["type"]!.GetValue<string>(), m["state"]!.GetValue<string>()));
        Assert.Equal("""{"language":"fr-FR","format":"de-CH"}""", m["windows"]!.ToJsonString());
    }

    [Fact]
    public void A_culture_Windows_does_not_name_is_left_out()
    {
        var m = JsonNode.Parse(BridgeMessages.Backend("connecting", null, CultureInfo.InvariantCulture, new CultureInfo("en-US")))!.AsObject();
        Assert.Equal("""{"format":"en-US"}""", m["windows"]!.ToJsonString());
        // The public form uses this process's cultures.
        Assert.NotNull(JsonNode.Parse(BridgeMessages.Backend("ready", null))!["windows"]);
    }
}
