using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Agent;

namespace OptimizationTool.Tests;

/// <summary>
/// The AI's cards (online check-up and add_card): Fix for me only where Optimus has a fix route (FixRoute, the card's
/// fixRoute), web source titles without forum and site noise (SourceTitles), and capped text that never stops
/// mid-sentence (ResearchPolicy.Shorten). Invented titles, hosts and products only; nothing here reads this PC.
/// </summary>
public sealed class CheckupCardTests
{
    // ---------------------------------------------------------------- fix route

    [Theory]
    [InlineData("hardware", "contoso b550 board bios", "security", "Motherboard BIOS is older than the maker's fixes", false)]
    [InlineData("hardware", "fabrikam 990 ssd", "bug", "SSD firmware has a known wear bug", false)]
    [InlineData("programs", "virtualbox", "security", "VirtualBox 7.2.4 has known flaws", false)]
    [InlineData("programs", "example editor", "bug", "Example Editor crashes on start", false)]
    [InlineData("drivers", "contoso graphics driver", "bug", "This graphics driver version crashes games", true)]
    [InlineData("drivers", "fabrikam nvme firmware", "update", "Newer firmware for this drive", false)]
    [InlineData("windows", "windows 11", "update", "A newer Windows update fixes sign-in hangs", true)]
    [InlineData("windows", "windows 10", "end_of_life", "Windows 10 no longer gets security fixes", false)]
    [InlineData("background", "example updater", "conflict", "This updater slows sign-in", true)]
    [InlineData("windows", "secure boot on", "security", "A UEFI update is needed for the new Secure Boot keys", false)]
    public void CheckupCards_OfferFixForMe_OnlyWithAFixRoute(string area, string entry, string kind, string title, bool expected)
    {
        var card = new JsonObject { ["origin"] = "ai", ["checkupKey"] = $"{area}|{entry}|{kind}", ["title"] = title };
        Assert.Equal(expected, FixRoute.Has(card));
    }

    [Fact]
    public void ReportCards_AlwaysHaveAFixRoute_AndAiCardsLoseItOnlyForFirmware()
    {
        Assert.True(FixRoute.Has(new JsonObject { ["origin"] = "report", ["title"] = "BIOS settings" }));
        Assert.True(FixRoute.Has(new JsonObject { ["title"] = "No origin stored" }));
        Assert.True(FixRoute.Has(new JsonObject { ["origin"] = "ai", ["title"] = "A broken VPN adapter", ["why"] = "Code 28." }));
        Assert.False(FixRoute.Has(new JsonObject { ["origin"] = "ai", ["title"] = "Update the motherboard BIOS", ["why"] = "Older than the fixes." }));
        Assert.False(FixRoute.Has(new JsonObject
        {
            ["origin"] = "ai", ["title"] = "Drive health", ["why"] = "Worth a look.",
            ["found"] = new JsonObject { ["summary"] = "The SSD needs its maker's firmware update." },
        }));
        // A malformed check-up key: unsure, no Fix for me.
        Assert.False(FixRoute.Has(new JsonObject { ["origin"] = "ai", ["checkupKey"] = "windows" }));
    }

    [Fact]
    public async Task FollowupView_CarriesFixRoute_AndCleansStoredSourceTitles()
    {
        await using var host = TestHost.StartAgent(AgentSetup.Options(null, new FakeProvider("anthropic_api")));
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        var first = (await c.Call("followup.get", new JsonObject { ["reportId"] = reportId }))["card"].Str("id");
        string bios = "", startup = "";
        host.Server.Engine.Store.Write(db =>
        {
            static JsonArray Sources(string title, string domain) =>
                new(new JsonObject { ["sourceId"] = "src-0000000000000001", ["title"] = title, ["domain"] = domain });
            bios = Followups.UpsertCheckupCard(db, reportId, "hardware|contoso board bios|security", "security", "Board BIOS is older than the fixes",
                "Update it with the maker's tool.", "security", Sources("BIOS 1.40 security fix - Mark as New - Bookmark - Subscribe - Contoso Community", "community.contoso.com"),
                "Claude", 8, "2026-11-27T00:00:00Z")!;
            startup = Followups.UpsertCheckupCard(db, reportId, "background|example updater|conflict", "conflict", "The updater slows sign-in",
                "Turning it off at startup helps.", "diagnostics", Sources("example-updater-slow-boot.2632571", "forums.example.net"),
                "Claude", 8, "2026-11-27T00:00:00Z")!;
            var state = (JsonObject)Engine.Json.Parse((string)db.Scalar("SELECT state FROM followups WHERE report_id = $r", ("$r", reportId))!)!;
            var queue = state["queue"]!.AsArray().Select(n => n!.GetValue<string>()).Where(id => id != bios && id != startup && id != first).ToList();
            state["queue"] = new JsonArray([.. new[] { first, bios, startup }.Concat(queue).Select(id => (JsonNode?)id)]);
            db.Exec("UPDATE followups SET state = $s WHERE report_id = $r", ("$s", Engine.Json.Write(state)), ("$r", reportId));
        });

        var view = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        SchemaTests.AssertValid("followup", view);
        var cards = new[] { view["card"]! }.Concat(view["upcoming"]!.AsArray().Select(n => n!)).Select(n => n.AsObject()).ToList();
        Assert.True((bool)cards.Single(x => x.Str("id") == first)["fixRoute"]!);
        var b = cards.Single(x => x.Str("id") == bios);
        var s = cards.Single(x => x.Str("id") == startup);
        Assert.False((bool)b["fixRoute"]!);
        Assert.True((bool)s["fixRoute"]!);
        Assert.Equal("BIOS 1.40 security fix", b["checkup"]!["sources"]![0].Str("title"));
        Assert.Equal("Example updater slow boot", s["checkup"]!["sources"]![0].Str("title"));
        Assert.False(b.ContainsKey("checkupKey"));
    }

    // ---------------------------------------------------------------- source titles

    [Theory]
    [InlineData("Samsung 990 PRO firmware 4B2QJXD7 - Mark as New", "eu.community.samsung.com", "Samsung 990 PRO firmware 4B2QJXD7")]
    [InlineData("Re: BIOS update bricked board - Page 2 - Contoso Community", "community.contoso.com", "BIOS update bricked board")]
    [InlineData("samsung-990-pro-firmware-bug.2632571", "forums.example.com", "Samsung 990 pro firmware bug")]
    [InlineData("samsung 990 pro firmware bug.2632571", "forums.example.com", "Samsung 990 pro firmware bug")]
    [InlineData("[SOLVED] VirtualBox 7.2 crashes on start | Example Forums", "forums.example.org", "VirtualBox 7.2 crashes on start")]
    [InlineData("VirtualBox 7.2.4 security advisory - Oracle", "www.oracle.com", "VirtualBox 7.2.4 security advisory")]
    [InlineData("BIOS update bricked my board : r/Amd", "www.reddit.com", "BIOS update bricked my board")]
    [InlineData("Known issues in this update   |   Microsoft Learn", "learn.microsoft.com", "Known issues in this update")]
    [InlineData("Driver 31.0 causes black screens #48213", "github.com", "Driver 31.0 causes black screens")]
    [InlineData("Mark as New - Bookmark - Subscribe", "community.example.com", "community.example.com")]
    [InlineData("Contoso Community", "community.contoso.com", "community.contoso.com")]
    [InlineData("", "example.com", "example.com")]
    [InlineData("Contoso Ryzen fixes for the B550 board", "www.contoso.com", "Contoso Ryzen fixes for the B550 board")]
    [InlineData("Windows 11 version 24H2 - known issues", "learn.microsoft.com", "Windows 11 version 24H2 - known issues")]
    [InlineData("Black screens on the RTX 4090", "www.example.com", "Black screens on the RTX 4090")]
    [InlineData("Graphics driver 31.0.101.5333", "www.example.com", "Graphics driver 31.0.101.5333")]
    [InlineData("Crash report 9f3b2c1d7e8a", "www.example.com", "Crash report")]
    public void SourceTitles_DropForumAndSiteNoise(string raw, string host, string expected) =>
        Assert.Equal(expected, ResearchPolicy.DisplayTitle(raw, host));

    [Theory]
    // Design v113 6.6: a trailing site name, a leading "Re:" and runs of spaces go; over 80 characters the title ends at its
    // last whole word with "…", never mid-word.
    [InlineData("Re:   Fan curve resets after   sleep | Contoso", "www.contoso.com", "Fan curve resets after sleep")]
    [InlineData("Known issue with the latest chipset driver - Contoso", "support.contoso.com", "Known issue with the latest chipset driver")]
    [InlineData("Firmware 1903 shortens start-up times on some boards, and owners should update now on GX550 boards",
        "www.example.com", "Firmware 1903 shortens start-up times on some boards, and owners should update…")]
    [InlineData("Firmware 1903 shortens start-up times on some boards when the fast boot option is on GX550",
        "www.example.com", "Firmware 1903 shortens start-up times on some boards when the fast boot option…")]
    public void SourceTitles_Round2_CutAtAWholeWord(string raw, string host, string expected)
    {
        var got = ResearchPolicy.DisplayTitle(raw, host);
        Assert.Equal(expected, got);
        Assert.True(got.Length <= SourceTitles.Max);
    }

    // ---------------------------------------------------------------- check-up titles (Design v113 6.7)

    [Fact]
    public void CheckupTitle_UpTo100Characters_IsKeptWhole()
    {
        var t = new string('a', 14) + " " + string.Join(" ", Enumerable.Repeat("word", 17)) + ".";   // 100 characters
        Assert.Equal(100, t.Length);
        Assert.Equal(t, CheckupPolicy.Title(t));
    }

    [Fact]
    public void CheckupTitle_Longer_EndsAtTheLastSentenceEnd_ThatLeavesAtLeast40Characters()
    {
        const string first = "Driver 551.23 makes games and videos freeze for a moment after sleep.";   // 69 characters
        var t = first + " Version 552.12 fixes it, and you can update from the Contoso app today.";
        Assert.True(t.Length > 100);
        Assert.Equal(first, CheckupPolicy.Title(t));
    }

    [Fact]
    public void CheckupTitle_WithoutAUsableSentenceEnd_EndsAtTheLastWholeWord_WithAnEllipsis()
    {
        // A sentence end only before 40 characters doesn't count.
        const string t = "Fix is out. This graphics driver version can make games and videos freeze for a moment after the PC wakes from sleep";
        var got = CheckupPolicy.Title(t)!;
        Assert.Equal("Fix is out. This graphics driver version can make games and videos freeze for a moment after the PC…", got);
        Assert.True(got.Length <= 100);
        Assert.StartsWith(got[..^1], t);
        Assert.Equal(' ', t[got.Length - 1]); // never mid-word
        // No space to cut at: not kept.
        Assert.Null(CheckupPolicy.Title(new string('x', 120)));
        // The fixture sample (ui/js/adapter-fixture-research.js) reads the same way.
        Assert.Equal("This graphics driver version can make games and videos freeze for a moment after the PC wakes from…",
            CheckupPolicy.Title("This graphics driver version can make games and videos freeze for a moment after the PC wakes from sleep"));
    }

    [Fact]
    public void SourceTitle_FallsBackToTheHost_WithoutATitle() =>
        Assert.Equal("example.com", ResearchPolicy.SourceTitle(new ObservedSource("https://example.com/a", null)));

    // ---------------------------------------------------------------- capped text

    [Fact]
    public void Shorten_CutsAtTheLastSentenceEnd_ThatFits()
    {
        var text = "Older versions have a flaw. The maker fixed it in a later release. Update with the maker's own tool, then restart the PC.";
        var cut = ResearchPolicy.Shorten(text, 80);
        Assert.Equal("Older versions have a flaw. The maker fixed it in a later release.", cut);
        Assert.True(cut.Length <= 80);
    }

    [Fact]
    public void Shorten_WithoutASentenceEnd_CutsOnAWord_WithAnEllipsis()
    {
        var text = "A flaw in this version could let a program that is already running take control of the computer without asking";
        var cut = ResearchPolicy.Shorten(text, 60);
        Assert.EndsWith("…", cut);
        Assert.True(cut.Length <= 60);
        Assert.StartsWith(cut[..^1], text);
        Assert.Equal(' ', text[cut.Length - 1]); // the word before the ellipsis is whole
    }

    [Fact]
    public void Shorten_IgnoresAbbreviations_AndTooEarlySentenceEnds()
    {
        // "e.g. the" is no sentence end; the only real one is too early (under a third of the room), so the cut is on a word.
        var text = "Fix it. Some tools, e.g. the maker's updater, fail when the disk is nearly full and the update is large and slow";
        var cut = ResearchPolicy.Shorten(text, 70);
        Assert.EndsWith("…", cut);
        Assert.True(cut.Length <= 70);
        Assert.NotEqual("Fix it.", cut);
    }

    [Fact]
    public void Shorten_LeavesShortText_AndCleanTextUsesIt()
    {
        Assert.Equal("Short.", ResearchPolicy.Shorten("Short.", 400));
        var what = string.Join(" ", Enumerable.Repeat("This sentence is ten words long and ends right here.", 10));
        var clean = ResearchPolicy.CleanText(what, CheckupPolicy.MaxWhat)!;
        Assert.True(clean.Length <= CheckupPolicy.MaxWhat);
        Assert.EndsWith("here.", clean);
    }
}
