namespace OptimizationTool.Engine.Commands;

/// <summary>
/// §21 phase 1: the factory for a host without a command worker. Every start answers "unavailable on this PC" (null), so
/// run_command fails closed with a clear result and nothing runs. The production composition uses it until the real
/// worker (part B, src/Windows/Commands) is wired in its place.
/// </summary>
public sealed class UnavailableCommandWorkerFactory : ICommandWorkerFactory
{
    public static UnavailableCommandWorkerFactory Instance { get; } = new();

    public ICommandWorker? Start(string taskId) => null;
}
