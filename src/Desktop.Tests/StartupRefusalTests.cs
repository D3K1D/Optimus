using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using OptimizationTool.Desktop.Backend;
using OptimizationTool.Desktop.Bridge;
using OptimizationTool.Transport;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Desktop.Tests;

/// <summary>
/// A host that refuses a database written by a newer Optimus leaves its reason (code data_newer_than_app, the file's
/// and the app's versions); the shell passes it to the page beside detail "needs_update".
/// </summary>
public sealed class StartupRefusalTests
{
    [Fact]
    public void The_refusal_round_trips_and_an_older_one_is_ignored()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ot-refusal-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(StartupRefusal.Read(dir, DateTime.UtcNow.AddMinutes(-1)));
            StartupRefusal.Write(dir, "data_newer_than_app", 11, 10);
            Assert.Equal("""{"code":"data_newer_than_app","fileVersion":11,"appVersion":10}""",
                StartupRefusal.Read(dir, DateTime.UtcNow.AddMinutes(-1))!.ToJsonString());
            Assert.Null(StartupRefusal.Read(dir, DateTime.UtcNow.AddMinutes(1))); // left by an earlier launch
            StartupRefusal.Clear(dir);
            Assert.Null(StartupRefusal.Read(dir, DateTime.UtcNow.AddMinutes(-1)));
        }
        finally { try { Directory.Delete(dir, true); } catch (DirectoryNotFoundException) { } }
    }

    [Fact]
    public void The_backend_message_carries_the_reason_only_beside_needs_update()
    {
        var reason = new JsonObject { ["code"] = "data_newer_than_app", ["fileVersion"] = 11, ["appVersion"] = 10 };
        var m = JsonNode.Parse(BridgeMessages.Backend("connecting", JsonValue.Create("needs_update"), new CultureInfo("en-US"), new CultureInfo("en-US"), reason))!;
        Assert.Equal("needs_update", m["detail"]!.GetValue<string>());
        Assert.Equal(reason.ToJsonString(), m["reason"]!.ToJsonString());
        var other = JsonNode.Parse(BridgeMessages.Backend("connecting", JsonValue.Create("cant_start"), new CultureInfo("en-US"), new CultureInfo("en-US"), reason))!.AsObject();
        Assert.False(other.ContainsKey("reason"));
        Assert.False(JsonNode.Parse(BridgeMessages.Backend("ready", null))!.AsObject().ContainsKey("reason"));
    }

    [Fact]
    public async Task A_host_that_exits_as_needs_update_gives_the_shell_its_reason_until_the_page_retries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ot-refusal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // The fake host is cmd: it writes the refusal file the way the host does, then exits with code 4.
            var refusal = StartupRefusal.PathFor(dir);
            Directory.CreateDirectory(Path.GetDirectoryName(refusal)!);
            var at = DateTime.UtcNow.AddSeconds(5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            File.WriteAllText(refusal, $$"""{"code":"data_newer_than_app","fileVersion":12,"appVersion":10,"at":"{{at}}"}""");
            await using var backend = new BackendConnection(new BackendOptions
            {
                PipeName = "OptimizationTool.test." + Guid.NewGuid().ToString("N"),
                HostPath = Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                LaunchHost = true, AllowAnyHost = true,
                HostArguments = ["/d", "/c", $"exit {HostExitCodes.NeedsUpdate}"],
                ConnectBudget = TimeSpan.FromMinutes(5),
                DataDir = dir,
            }, AppLog.Disabled);
            var seen = new List<JsonObject?>();
            backend.StateChanged += (_, detail) =>
            {
                if (detail is JsonValue v && v.GetValue<string>() == "needs_update") lock (seen) seen.Add(backend.StartupReason);
            };
            backend.Start();
            var sw = Stopwatch.StartNew();
            while (!(backend.Current.Detail is JsonValue d && d.GetValue<string>() == "needs_update"))
            {
                if (sw.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("Never reported needs_update.");
                await Task.Delay(20);
            }

            Assert.Equal("""{"code":"data_newer_than_app","fileVersion":12,"appVersion":10}""", backend.StartupReason!.ToJsonString());
            lock (seen) Assert.Equal(backend.StartupReason!.ToJsonString(), Assert.Single(seen)!.ToJsonString()); // set before the detail was raised

            File.Delete(refusal); // the next launch leaves none: the reason goes with the retry
            backend.RetryNow();
            sw.Restart();
            while (backend.StartupReason is not null)
            {
                if (sw.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("The retry kept the old reason.");
                await Task.Delay(20);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    /// <summary>
    /// F-6: shell.setNewerDataAside works only while the "newer data" refusal is in force; it moves the data set aside under
    /// one stamp (nothing deleted), clears the refusal and relaunches. The database here is a fake: a SQLite header whose
    /// user_version is newer than this build (all the check reads).
    /// </summary>
    [Fact]
    public async Task Setting_the_newer_data_aside_needs_the_refusal_and_moves_the_set_without_deleting_it()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ot-newer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var db = Path.Combine(dir, "state.db");
            var header = new byte[4096];
            "SQLite format 3\0"u8.CopyTo(header);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(60), (uint)OptimizationTool.Engine.Store.SchemaVersion + 1);
            File.WriteAllBytes(db, header);
            File.WriteAllText(db + "-wal", "log");
            var refusal = StartupRefusal.PathFor(dir);
            Directory.CreateDirectory(Path.GetDirectoryName(refusal)!);
            var at = DateTime.UtcNow.AddSeconds(5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            File.WriteAllText(refusal, $$"""{"code":"data_newer_than_app","fileVersion":12,"appVersion":10,"at":"{{at}}"}""");
            await using var backend = new BackendConnection(new BackendOptions
            {
                PipeName = "OptimizationTool.test." + Guid.NewGuid().ToString("N"),
                HostPath = Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                LaunchHost = true, AllowAnyHost = true,
                HostArguments = ["/d", "/c", $"exit {HostExitCodes.NeedsUpdate}"],
                ConnectBudget = TimeSpan.FromMinutes(5),
                DataDir = dir,
            }, AppLog.Disabled);

            // No refusal yet: nothing moves.
            Assert.Equal("""{"movedAside":false,"reason":"not_newer_data"}""", backend.SetNewerDataAside().ToJsonString());
            Assert.True(File.Exists(db));

            backend.Start();
            var sw = Stopwatch.StartNew();
            while (!(backend.Current.Detail is JsonValue d && d.GetValue<string>() == "needs_update"))
            {
                if (sw.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("Never reported needs_update.");
                await Task.Delay(20);
            }

            Assert.Equal("""{"movedAside":true}""", backend.SetNewerDataAside().ToJsonString());
            Assert.False(File.Exists(db));
            Assert.False(File.Exists(db + "-wal"));
            var moved = Assert.Single(Directory.GetFiles(dir, "state.db.newer-*"), f => !f.EndsWith("-wal", StringComparison.Ordinal));
            Assert.Equal(header, File.ReadAllBytes(moved));
            Assert.Equal("log", File.ReadAllText(moved + "-wal"));
            Assert.False(File.Exists(refusal));
            // It relaunched (the fake host leaves no refusal this time), so the reason is gone.
            sw.Restart();
            while (backend.StartupReason is not null)
            {
                if (sw.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("The relaunch kept the old reason.");
                await Task.Delay(20);
            }
            Assert.Equal("""{"movedAside":false,"reason":"not_newer_data"}""", backend.SetNewerDataAside().ToJsonString());
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
