using OptimizationTool.Engine.Actions.Scripts;

namespace OptimizationTool.Tests.Scripts;

/// <summary>The restore-point pre-step, faked (checklists and administrator plans).</summary>
public sealed class FakeRestorePoint : IRestorePointStep
{
    public bool Available { get; set; } = true;
    public string? Reason { get; set; }
    public string Result { get; set; } = "created";
    public DateTimeOffset? At { get; set; }
    public int Calls;

    public RestorePointAvailability Availability() => new(Available, Available ? null : Reason ?? "protection_off");

    public Task<RestorePointOutcome> CreateAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(new RestorePointOutcome(Result, Result is "created" or "reused" ? At ?? DateTimeOffset.UtcNow : null));
    }
}
