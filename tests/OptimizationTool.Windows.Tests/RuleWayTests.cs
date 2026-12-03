using OptimizationTool.Engine;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Windows.Actions.Settings;
using OptimizationTool.Windows.Reliability;
using OptimizationTool.Windows.Reliability.Rules;
using OptimizationTool.Windows.Tests.Actions.Settings;
using OptimizationTool.Windows.Tests.Reliability;

namespace OptimizationTool.Windows.Tests;

/// <summary>
/// m9 §20.2: every card-producing rule says how its card usually ends: a linked change (the card's own ActionId, previewed
/// without an AI), suggestions (catalog action ids or setting ids, a hint in the fix turn), or manual with the reason. The
/// table below is the whole list: a new rule without a way, or one missing from the table, fails here. Every id a way names
/// must be a registered catalog action or a reviewed setting row. Nothing here touches Windows.
/// </summary>
public sealed class RuleWayTests
{
    /// <summary>rule id → "linked:&lt;action&gt;[+suggests]", "suggests:&lt;ids&gt;" or "manual".</summary>
    private static readonly Dictionary<string, string> Table = new()
    {
        ["reliability.app_crashes"] = "suggests:app.uninstall_store,process.end",
        ["devices.problem_code"] = "manual",
        ["display.below_max_refresh"] = "manual",
        ["reliability.kernel_power"] = "suggests:repair.sfc,repair.dism_restorehealth",
        ["apps.large_installs"] = "suggests:app.uninstall_store",
        ["privacy.optional_diag"] = "suggests:privacy.tailored_experiences",
        ["start.suggestions_on"] = "linked:setting.set+start.recommendations,notifications.windows_tips",
        ["reliability.update_failures"] = "suggests:repair.dism_restorehealth,repair.sfc",
        ["av.none_active"] = "suggests:defender.quick_scan",
        ["av.rtp_off"] = "suggests:defender.quick_scan",
        ["av.signatures_stale"] = "suggests:defender.update_signatures",
        ["av.active_threat"] = "suggests:defender.quick_scan,defender.full_scan",
        ["fw.public_off"] = "linked:firewall.enable_public",
        ["fw.profile_off"] = "manual",
        ["uac.disabled"] = "manual",
        ["secureboot.off"] = "manual",
        ["net.wildcard_listener_public"] = "suggests:firewall.block_app,service.disable,process.end",
        ["startup.many_entries"] = "suggests:startup.disable",
        ["power.high_perf_on_battery"] = "linked:power.select_scheme",
        ["perf.sustained_cpu"] = "suggests:process.end,startup.disable",
        ["perf.memory_pressure"] = "suggests:process.end,startup.disable",
        ["perf.uptime_long"] = "manual",
        ["storage.system_low"] = "linked:cleanup.empty_recycle_bin+app.uninstall_store",
        ["storage.volume_low"] = "suggests:cleanup.empty_recycle_bin,app.uninstall_store",
    };

    private static IReadOnlyList<IRule> Rules() => [.. WindowsModules.All.SelectMany(m => m.Rules())];

    private static string Describe(CardWay w) => w.Kind switch
    {
        CardWay.LinkedKind => "linked:" + w.ActionId + (w.Suggests.Count > 0 ? "+" + string.Join(",", w.Suggests) : ""),
        CardWay.SuggestsKind => "suggests:" + string.Join(",", w.Suggests),
        _ => w.Kind,
    };

    [Fact]
    public void Every_card_producing_rule_has_its_way_and_the_table_lists_them_all()
    {
        var rules = Rules();
        Assert.Equal(24, rules.Count);
        foreach (var rule in rules)
        {
            Assert.True(rule.Way is not null, $"{rule.Id} has no way (a linked change, suggestions, or manual with the reason)");
            Assert.True(Table.TryGetValue(rule.Id, out var expected), $"{rule.Id} is not in the table");
            Assert.Equal(expected, Describe(rule.Way!));
        }
        Assert.Equal(Table.Keys.Order(), rules.Select(r => r.Id).Order());
    }

    [Fact]
    public void Each_way_names_only_what_exists_and_manual_ways_say_why()
    {
        var actions = WindowsModules.Actions.SelectMany(m => m.Handlers(new ActionContext(null!, false))).Select(h => h.ActionId).ToHashSet();
        var settings = SettingsCatalog.Rows.Select(r => r.SettingId).ToHashSet();
        foreach (var rule in Rules())
        {
            var way = rule.Way!;
            switch (way.Kind)
            {
                case CardWay.LinkedKind:
                    Assert.Contains(way.ActionId!, actions);
                    break;
                case CardWay.SuggestsKind:
                    Assert.NotEmpty(way.Suggests);
                    break;
                case CardWay.ManualKind:
                    Assert.False(string.IsNullOrWhiteSpace(way.Reason), $"{rule.Id}: a manual way says why");
                    Assert.Empty(way.Suggests);
                    break;
                default:
                    Assert.Fail($"{rule.Id}: unknown way {way.Kind}");
                    break;
            }
            Assert.All(way.Suggests, id => Assert.True(actions.Contains(id) || settings.Contains(id), $"{rule.Id}: {id} is neither a catalog action nor a setting row"));
        }
    }

    [Fact]
    public void Start_suggestions_links_start_recommendations_and_its_card_previews_without_an_AI()
    {
        // The card's own change (m9 §20.2, §20.12): setting.set {settingId: start.recommendations, value: off}, previewable by
        // the setting handler from the card's parameters alone.
        var absent = StartNormalizer.Normalize(new RawStart(RegDword.Absent, RegDword.Absent, RegDword.Absent));
        var f = Assert.Single(new StartSuggestionsRule().Evaluate(TestKit.Ctx("win.custom.start", absent)).Findings);
        TestKit.AssertCard(f);
        Assert.Equal(("setting.set", "preview_available"), (f.Card.ActionId, f.ActionEligibility));
        Assert.Equal("""{"settingId":"start.recommendations","value":"off"}""", f.Card.ActionParameters!.ToJsonString());
        Assert.NotNull(SettingsCatalog.Find(StartSuggestionsRule.SettingId));

        var handler = new SetSettingHandler(new FakeRegistryStore(), new FakeNotifier(), () => 26200);
        var preview = handler.Resolve(new ActionRequest(f.Card.ActionId!, null, f.Card.ActionParameters, null));
        Assert.True(preview.Eligible, preview.IneligibleMessage);
        Assert.Equal("off", preview.After["value"]!.GetValue<string>());
    }
}
