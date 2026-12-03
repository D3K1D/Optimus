using System.Text.Json.Nodes;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Windows.Actions.Broker.Reads;

namespace OptimizationTool.Windows.Tests.Actions.Broker;

/// <summary>
/// The administrator-check adapters (m9 §17.2) against fake WMI rows: nothing on this PC is queried. Every item they
/// return must fit its catalog field list exactly; "nothing found" (ok, complete) and "could not read" stay different.
/// </summary>
public sealed class ReadAdapterTests
{
    private sealed class FakeWmi : IReadWmi
    {
        /// <summary>Rows per class name (the word after FROM); a ReadWmiException to throw instead.</summary>
        public readonly Dictionary<string, object> Classes = new(StringComparer.Ordinal);
        public readonly List<string> Queries = [];
        public readonly List<string> Calls = [];

        public IReadOnlyList<IReadOnlyDictionary<string, object?>> Query(string ns, string wql, IReadOnlyList<string> props, int cap)
        {
            Queries.Add(wql);
            var cls = wql[(wql.LastIndexOf(" FROM ", StringComparison.Ordinal) + 6)..].Trim();
            if (!Classes.TryGetValue(cls, out var v)) throw new ReadWmiException(ReadWmiError.NoClass, "0x80041010");
            if (v is ReadWmiException ex) throw ex;
            // The seam returns only the named properties.
            return [.. ((IEnumerable<Dictionary<string, object?>>)v).Take(cap).Select(r => (IReadOnlyDictionary<string, object?>)props.ToDictionary(p => p, p => r.GetValueOrDefault(p), StringComparer.OrdinalIgnoreCase))];
        }

        public IReadOnlyDictionary<string, object?> Call(string ns, string className, string keyProperty, string keyValue, string method, IReadOnlyDictionary<string, object?> args, IReadOnlyList<string> outProps)
        {
            Calls.Add(method);
            throw new InvalidOperationException("No WMI method is allowed (m9 §21.11 item 6).");
        }
    }

    private static readonly DateTimeOffset Now = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

    private static string Dmtf(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".000000+000";

    private static void Fits(string id, AdminReadOutput o) => Assert.All(o.Items, i => Assert.True(AdminChecks.Conforms(AdminChecks.Find(id)!, i), i.ToJsonString()));

    // ---------------------------------------------------------------- security.defender_history

    private static FakeWmi Defender(int detections, int daysApart = 1, string mode = "Normal")
    {
        var w = new FakeWmi();
        w.Classes["MSFT_MpThreatDetection"] = Enumerable.Range(0, detections).Select(i => new Dictionary<string, object?>
        {
            ["ThreatID"] = (long)(i % 3 + 1), ["InitialDetectionTime"] = Dmtf(Now.AddDays(-i * daysApart).AddMinutes(-7).AddSeconds(-13)),
            ["CleaningActionID"] = (byte)2, ["ActionSuccess"] = true, ["DetectionSourceTypeID"] = (byte)3,
            ["Resources"] = new object[] { @"file:_C:\Users\someone\Downloads\evil.exe", @"process:_pid:4242,ProcessStart:1,C:\x.exe" },
        }).ToList();
        w.Classes["MSFT_MpThreat"] = new List<Dictionary<string, object?>>
        {
            new() { ["ThreatID"] = 1L, ["ThreatName"] = "Trojan:Win32/Wacatac.B!ml", ["CategoryID"] = (byte)8, ["SeverityID"] = (byte)5 },
            new() { ["ThreatID"] = 2L, ["ThreatName"] = "PUA:Win32/Bundler\u0007", ["CategoryID"] = (byte)27, ["SeverityID"] = (byte)1 },
            new() { ["ThreatID"] = 3L, ["ThreatName"] = "Behavior:Win32/Mystery.A", ["CategoryID"] = (byte)250, ["SeverityID"] = (byte)9 },
        };
        w.Classes["MSFT_MpComputerStatus"] = new List<Dictionary<string, object?>> { new() { ["AMRunningMode"] = mode } };
        return w;
    }

    [Fact]
    public void Defender_history_returns_the_window_newest_first_with_counts_never_paths()
    {
        var w = Defender(10);
        var o = new DefenderHistoryRead(w).Read(new AdminReadInput(5, Now), CancellationToken.None);
        Assert.Equal("ok", o.State);
        Assert.Equal(5, o.Total); // days 0..4 within the 5-day window
        Assert.True(o.Complete);
        Fits(AdminChecks.DefenderHistory, o);
        var first = o.Items[0];
        Assert.Equal("Trojan:Win32/Wacatac.B!ml", first["threatName"]!.GetValue<string>());
        Assert.Equal(("trojan", "severe", "quarantine", "real_time"), (first["category"]!.GetValue<string>(), first["severity"]!.GetValue<string>(),
            first["action"]!.GetValue<string>(), first["foundBy"]!.GetValue<string>()));
        Assert.Equal("2026-11-19T11:52Z", first["detectedAt"]!.GetValue<string>()); // to the minute
        Assert.Equal(2, first["affectedItems"]!.GetValue<int>());
        Assert.Equal("PUA:Win32/Bundler", o.Items[1]["threatName"]!.GetValue<string>()); // control characters cleaned
        Assert.Equal(("unknown", "unknown"), (o.Items[2]["category"]!.GetValue<string>(), o.Items[2]["severity"]!.GetValue<string>()));
        var all = string.Join("", o.Items.Select(i => i.ToJsonString()));
        Assert.DoesNotContain("evil.exe", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Users", all, StringComparison.Ordinal);
        Assert.All(w.Queries, q => Assert.StartsWith("SELECT ", q));
        Assert.DoesNotContain(w.Queries, q => q.Contains('*'));
    }

    [Fact]
    public void Defender_history_keeps_the_newest_50_and_says_more_matched()
    {
        var o = new DefenderHistoryRead(Defender(80, daysApart: 0)).Read(new AdminReadInput(null, Now), CancellationToken.None);
        Assert.Equal((50, 80, false), (o.Items.Count, o.Total, o.Complete));
    }

    [Fact]
    public void Defender_history_nothing_found_differs_from_could_not_read()
    {
        var none = new DefenderHistoryRead(Defender(0)).Read(new AdminReadInput(30, Now), CancellationToken.None);
        Assert.Equal(("ok", 0, true, (string?)null), (none.State, none.Items.Count, none.Complete, none.Code));

        var passive = new DefenderHistoryRead(Defender(0, mode: "Passive Mode")).Read(new AdminReadInput(30, Now), CancellationToken.None);
        Assert.Equal(("ok", false, "defender_not_primary"), (passive.State, passive.Complete, passive.Code));

        var missing = new FakeWmi(); // no Defender classes at all
        Assert.Equal(("unsupported", "defender_unavailable"), Pair(new DefenderHistoryRead(missing).Read(new AdminReadInput(30, Now), CancellationToken.None)));

        var denied = Defender(3);
        denied.Classes["MSFT_MpThreatDetection"] = new ReadWmiException(ReadWmiError.AccessDenied, "0x80041003");
        Assert.Equal(("failed", "access_denied"), Pair(new DefenderHistoryRead(denied).Read(new AdminReadInput(30, Now), CancellationToken.None)));

        var broken = Defender(3);
        broken.Classes["MSFT_MpThreat"] = new ReadWmiException(ReadWmiError.Other, "0x80004005");
        Assert.Equal(("failed", "read_error"), Pair(new DefenderHistoryRead(broken).Read(new AdminReadInput(30, Now), CancellationToken.None)));
    }

    private static (string, string?) Pair(AdminReadOutput o) => (o.State, o.Code);


    // ---------------------------------------------------------------- review item 6: every query and array cap reaches coverage

    private static List<Dictionary<string, object?>> Rows(int n, Func<int, Dictionary<string, object?>> make) => [.. Enumerable.Range(0, n).Select(make)];

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void Defender_rows_at_the_cap(int rows, bool complete)
    {
        // Every row is older than the window, so only the row cap can make the result incomplete.
        var w = Defender(0);
        w.Classes["MSFT_MpThreatDetection"] = Rows(rows, _ => new()
        {
            ["ThreatID"] = 1L, ["InitialDetectionTime"] = Dmtf(Now.AddDays(-200)), ["CleaningActionID"] = 2, ["ActionSuccess"] = true, ["DetectionSourceTypeID"] = 3,
        });
        var o = new DefenderHistoryRead(w).Read(new AdminReadInput(30, Now), CancellationToken.None);
        Assert.Equal((0, complete), (o.Items.Count, o.Complete));
    }

    [Fact]
    public void No_wmi_method_is_allowed_since_encryption_became_a_command_entry()
    {
        // m9 §21.11 item 6: the BitLocker getters were the only methods; drive encryption is Get-BitLockerVolume now.
        Assert.Empty(WindowsReadWmi.AllowedMethods);
        Assert.Equal([new DefenderHistoryRead(new FakeWmi()).Id], BrokerReads.Create(new FakeWmi()).Select(a => a.Id));
        using var real = new WindowsReadWmi();
        Assert.Throws<InvalidOperationException>(() => real.Call("x", "Win32_EncryptableVolume", "DeviceID", "v", "GetKeyProtectors", new Dictionary<string, object?>(), []));
        Assert.Throws<InvalidOperationException>(() => real.Call("x", "Win32_EncryptableVolume", "DeviceID", "v", "Encrypt", new Dictionary<string, object?>(), []));
        Assert.Throws<InvalidOperationException>(() => real.Call("x", "Win32_Process", "Handle", "1", "Create", new Dictionary<string, object?>(), []));
    }
}
