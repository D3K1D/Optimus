using OptimizationTool.Windows.Actions.Apps;

namespace OptimizationTool.Windows.Tests.Actions.Apps;

/// <summary>
/// m9 §20.7 program.uninstall, following the started uninstaller (second-delivery answers E2-3): Inno Setup and NSIS start a
/// copy of themselves and exit; a copy elevated through Windows' prompt is created by the UAC service (never in a job object
/// of ours) and may refuse to give its start time. A fake process table only: no test looks at a real process.
/// </summary>
public class ProcessTreeRunTests
{
    /// <summary>The processes "running now": id → (parent id, start time or null when Windows won't say).</summary>
    private sealed class FakeTable : IProcessTable
    {
        public readonly Dictionary<uint, (uint Parent, long? Created)> Running = [];
        public bool Broken;
        public int Snapshots;

        public IReadOnlyList<ProcessLink>? Snapshot()
        {
            Snapshots++;
            return Broken ? null : [.. Running.Select(p => new ProcessLink(p.Key, p.Value.Parent))];
        }

        public long? Created(uint pid) => Running.TryGetValue(pid, out var p) ? p.Created : null;
    }

    private const uint Optimus = 10, Uninstaller = 100, Copy = 200;

    private static (FakeTable Table, ProcessTreeRun Run) Started()
    {
        var table = new FakeTable();
        table.Running[Optimus] = (1, 500);
        table.Running[Uninstaller] = (Optimus, 1000);
        return (table, new ProcessTreeRun(table, Uninstaller, 1000));
    }

    [Fact]
    public void An_uninstaller_that_relaunches_a_copy_and_exits_is_followed_until_the_copy_closes()
    {
        var (table, run) = Started();
        Assert.True(run.StillOpen());
        table.Running[Copy] = (Uninstaller, 1100);        // the temp copy, started by the uninstaller
        table.Running.Remove(Uninstaller);                // which exits at once
        Assert.True(run.StillOpen());
        table.Running[300] = (Copy, 1200);                // the copy starts a helper of its own
        table.Running.Remove(Copy);
        Assert.True(run.StillOpen());
        table.Running.Remove(300);
        Assert.False(run.StillOpen());
    }

    [Fact]
    public void An_elevated_copy_that_wont_give_its_start_time_is_followed_by_its_id_and_parent()
    {
        var (table, run) = Started();
        table.Running[Copy] = (Uninstaller, null);        // created by the UAC service, its start time refused
        table.Running.Remove(Uninstaller);
        Assert.True(run.StillOpen());
        table.Running[Copy] = (999, null);                // the id now belongs to another process (another parent)
        Assert.False(run.StillOpen());
    }

    [Fact]
    public void A_process_older_than_its_parent_is_a_reused_id_not_a_child()
    {
        var (table, run) = Started();
        table.Running[Copy] = (Uninstaller, 900);         // started before the uninstaller: not its child
        table.Running.Remove(Uninstaller);
        Assert.False(run.StillOpen());
    }

    [Fact]
    public void A_reused_id_of_the_uninstaller_itself_is_not_it()
    {
        var (table, run) = Started();
        table.Running[Uninstaller] = (Optimus, 5000);     // a new process under the same id
        Assert.False(run.StillOpen());
    }

    [Fact]
    public void When_it_cannot_tell_it_keeps_waiting_and_it_never_holds_or_ends_anything()
    {
        var (table, run) = Started();
        table.Broken = true;
        Assert.True(run.StillOpen());
        Assert.True(new ProcessTreeRun(table, 0, null).StillOpen());
        run.Dispose();
        Assert.True(run.StillOpen());                     // nothing followed any more: still can't tell
        Assert.DoesNotContain(typeof(IProcessTable).GetMethods(), m => m.Name is "Kill" or "Terminate" or "Open" or "Wait");
    }
}
