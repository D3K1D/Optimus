using System.Collections.Concurrent;
using System.Text.Json;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Broker.Tests;

/// <summary>
/// m9 §21.11 item 6: the helper's elevated command worker, faked. Parses come from the classifier's captured Windows
/// PowerShell 5.1 fixtures (tests/OptimizationTool.Tests/Commands/Fixtures/ast-fixtures.json); runs return scripted output.
/// Nothing starts PowerShell, nothing is elevated, nothing on the PC is read.
/// </summary>
internal sealed class FakeCommandWorker : ICommandWorker
{
    public ConcurrentQueue<string> Parsed { get; } = new();
    public ConcurrentQueue<CommandSpec> Runs { get; } = new();
    public Func<CommandSpec, CancellationToken, Task<CommandRunResult>> Run { get; set; } =
        (_, _) => Task.FromResult(new CommandRunResult(CommandRunState.Done, 0, "DeviceId Temperature\n0        41", false, null));
    public volatile bool Disposed;
    public IReadOnlySet<string> Offered { get; set; } = new HashSet<string>(
        CommandManifest.Default.Cmdlets.Values.Select(c => c.Name).Concat(CommandManifest.Default.Natives.Keys), StringComparer.OrdinalIgnoreCase);

    public Task<PsParse> ParseAsync(string text, CancellationToken ct)
    {
        Parsed.Enqueue(text);
        return Task.FromResult(CommandFixtures.Parse(text));
    }

    public Task<CommandRunResult> RunAsync(CommandSpec spec, CommandRunLimits limits, IProgress<string>? lines, CancellationToken ct)
    {
        Runs.Enqueue(spec);
        return Run(spec, ct);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Starts <see cref="FakeCommandWorker"/>s; <see cref="Available"/> false = the worker can't start on this PC.</summary>
internal sealed class FakeCommandWorkers : ICommandWorkerFactory
{
    public bool Available { get; set; } = true;
    public Action<FakeCommandWorker>? Setup { get; set; }
    public ConcurrentQueue<FakeCommandWorker> Started { get; } = new();

    public ICommandWorker? Start(string taskId)
    {
        if (!Available) return null;
        var w = new FakeCommandWorker();
        Setup?.Invoke(w);
        Started.Enqueue(w);
        return w;
    }

    /// <summary>Every spec any worker ran, in order.</summary>
    public IReadOnlyList<CommandSpec> Runs => [.. Started.SelectMany(w => w.Runs)];

    /// <summary>Every text any worker parsed, in order.</summary>
    public IReadOnlyList<string> Parsed => [.. Started.SelectMany(w => w.Parsed)];
}

/// <summary>The captured 5.1 parses the classifier tests use (parse only, never run).</summary>
internal static class CommandFixtures
{
    public const string SecurityLog = "Get-WinEvent -LogName Security -MaxEvents 5";
    public const string UserRead = "ipconfig /all";
    public const string Change = "Stop-Service -Name Spooler";

    private static readonly Lazy<Dictionary<string, string>> Fixtures = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OptimizationTool.slnx"))) dir = dir.Parent;
        var path = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repo root not found"), "tests", "OptimizationTool.Tests", "Commands", "Fixtures", "ast-fixtures.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.EnumerateArray()) map[item.GetProperty("text").GetString()!] = item.GetProperty("ast").GetRawText();
        return map;
    });

    public static PsParse Parse(string text) => Fixtures.Value.TryGetValue(text, out var json) ? PsParse.FromJson(json) : PsParse.Unavailable;

    /// <summary>What the classifier makes of a captured text (the same code and manifest the helper uses).</summary>
    public static Classification Classify(string text) =>
        new CommandClassifier().Classify(text, Parse(text), new ClassifyContext(CommandManifest.Default, null, () => DateTimeOffset.UnixEpoch));
}
