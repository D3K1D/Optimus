using OptimizationTool.Engine;
using OptimizationTool.Windows.Reliability;
using OptimizationTool.Windows.Reliability.Rules;
using static OptimizationTool.Windows.Tests.Reliability.EventsTests;

namespace OptimizationTool.Windows.Tests.Reliability;

/// <summary>
/// UI review O: an update card showed a bare error code, and a device card never named its device. The cards now carry
/// details: each code with a meaning key (and Windows' own message), and the device's name with where it came from. Synthetic
/// inputs only; the made-up device IDs name no real hardware.
/// </summary>
public class CardDetailsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 9, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 1, 10, 0, 0, 0, TimeSpan.Zero);

    private static RuleContext Upd(params RawEvent[] events) => TestKit.Ctx("win.events.update", Normalize(EventChannelSpec.Update, events));

    [Fact]
    public void Update_failure_facts_carry_the_codes_meaning_key()
    {
        var r = Normalize(EventChannelSpec.Update, UpdateFail(T0, "0x80073D02", "g1"), UpdateFail(T0.AddDays(1), "0x8024FFFF", "g2"));
        var inUse = r.Facts.Single(f => RuleKit.Str(f.Value["errorCode"]) == "0x80073d02");
        Assert.Equal("app_in_use", RuleKit.Str(inUse.Value["errorMeaning"]));
        var unknown = r.Facts.Single(f => RuleKit.Str(f.Value["errorCode"]) == "0x8024ffff");
        Assert.Null(RuleKit.Str(unknown.Value["errorMeaning"]));
        // The display (the card body today) is unchanged: no new words.
        Assert.StartsWith("Update install failure 0x80073d02 logged once", inUse.Display, StringComparison.Ordinal);
    }

    [Fact]
    public void Update_card_details_list_each_code_with_its_count_and_meaning()
    {
        var f = Assert.Single(new UpdateFailuresRule().Evaluate(Upd(
            UpdateFail(T0, "0x80073d02", "g1"), UpdateFail(T0.AddDays(1), "0x80073d02", "g1"), UpdateFail(T0.AddDays(2), "0x80070070", "g2"),
            UpdateFail(T0.AddDays(2), "0x8024ffff", "g3"))).Findings);
        Assert.Contains("4 times", f.Card.Text, StringComparison.Ordinal);
        var errors = f.Card.Details!["errors"]!.AsArray().Select(e => e!.AsObject()).ToList();
        Assert.Equal(["0x80073d02", "0x80070070", "0x8024ffff"], errors.Select(e => RuleKit.Str(e["code"])));
        Assert.Equal([2, 1, 1], errors.Select(e => RuleKit.Int(e["count"])));
        Assert.Equal(4, errors.Sum(e => RuleKit.Int(e["count"]))); // the same count as the text
        Assert.Equal(["app_in_use", "disk_full", null], errors.Select(e => RuleKit.Str(e["meaning"])));
        Assert.All(errors, e => Assert.True(e.ContainsKey("text")));

        // A single failure carries its details too.
        var one = Assert.Single(new UpdateFailuresRule().Evaluate(Upd(UpdateFail(T0, "0x80070005", "g1"))).Findings);
        Assert.Equal("access_denied", RuleKit.Str(Assert.Single(one.Card.Details!["errors"]!.AsArray())!["meaning"]));
    }

    [Fact]
    public void Windows_own_message_is_read_for_win32_codes_and_hresults()
    {
        // Read-only FormatMessage from the system table; the words depend on the Windows language, so only presence is checked.
        Assert.False(string.IsNullOrWhiteSpace(EventNormalizer.ErrorText("0x80070005")));
        Assert.False(string.IsNullOrWhiteSpace(EventNormalizer.ErrorText("0x5")));
        Assert.Null(EventNormalizer.ErrorText("0x0"));
        Assert.Null(EventNormalizer.ErrorText("unknown"));
    }

    // ---- devices ----

    private static RawDevice Dev(string id, int problem, string? name, string? from = null, string? cls = null) =>
        new(id, name, cls, null, null, null, true, problem, from);

    [Fact]
    public void A_device_with_no_name_is_named_by_its_root_device_type()
    {
        var r = PnpNormalizer.Normalize(new RawDevices([Dev(@"ROOT\FAKETUN\0000", 28, null)], false, 0), Now);
        var fact = r.Facts.Single(f => f.Subject != "devices.pnp.summary");
        Assert.Equal("FAKETUN", RuleKit.Str(fact.Value["name"]));
        Assert.Equal("device_id", RuleKit.Str(fact.Value["nameFrom"]));
        Assert.DoesNotContain(@"ROOT\", fact.Value.ToJsonString() + fact.Display, StringComparison.OrdinalIgnoreCase); // never the instance ID

        var f = Assert.Single(new DeviceProblemRule().Evaluate(TestKit.Ctx("win.devices.pnp", r)).Findings);
        Assert.StartsWith("FAKETUN isn't working correctly (code 28).", f.Card.Text, StringComparison.Ordinal);
        var device = f.Card.Details!["device"]!.AsObject();
        Assert.Equal("FAKETUN", RuleKit.Str(device["name"]));
        Assert.Equal("device_id", RuleKit.Str(device["nameFrom"]));
        Assert.Equal(28, RuleKit.Int(device["problemCode"]));
        Assert.Equal("no_driver", RuleKit.Str(device["problem"]));
    }

    [Theory]
    [InlineData(@"USB\VID_FAKE&PID_0001\5&1", null)]   // hardware IDs are numbers, never a name
    [InlineData(@"PCI\VEN_FAKE&DEV_0002\3&2", null)]
    [InlineData(@"ROOT\NET\0000", null)]               // a generic type names no device
    [InlineData(@"ROOT\LEGACY_FAKE\0000", null)]
    [InlineData(@"ROOT\*FAKE0001\0000", null)]
    [InlineData(@"ROOT\FAKETUN\0000", "FAKETUN")]
    [InlineData(@"root\FakeVpn\0001", "FakeVpn")]
    public void Only_a_root_devices_own_type_is_used_as_a_name(string instanceId, string? expected) =>
        Assert.Equal(expected, PnpNormalizer.IdName(instanceId));

    [Fact]
    public void A_named_device_keeps_its_name_and_says_where_it_came_from()
    {
        var r = PnpNormalizer.Normalize(new RawDevices([Dev(@"ROOT\FAKETUN\0000", 10, "Contoso Tunnel Adapter", "description", "Net"),
            Dev(@"USB\VID_FAKE\9", 43, null)], false, 0), Now);
        var rule = new DeviceProblemRule().Evaluate(TestKit.Ctx("win.devices.pnp", r));
        var named = rule.Findings.Single(f => f.Card.Text.StartsWith("Contoso", StringComparison.Ordinal)).Card.Details!["device"]!;
        Assert.Equal("Contoso Tunnel Adapter", RuleKit.Str(named["name"]));
        Assert.Equal("description", RuleKit.Str(named["nameFrom"]));
        Assert.Equal("Net", RuleKit.Str(named["class"]));
        Assert.Equal("cannot_start", RuleKit.Str(named["problem"]));

        // No name anywhere (a USB device without a driver or bus name): the text stays "A device", details say none was found.
        var anon = rule.Findings.Single(f => f.Card.Text.StartsWith("A device", StringComparison.Ordinal)).Card.Details!["device"]!;
        Assert.Null(RuleKit.Str(anon["name"]));
        Assert.Null(RuleKit.Str(anon["nameFrom"]));
        Assert.Equal("device_reported_problem", RuleKit.Str(anon["problem"]));
    }
}
