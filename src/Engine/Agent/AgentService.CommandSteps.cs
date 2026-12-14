using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Engine.Agent;

// m9 §21.3, §21.11 (phase 2 part P): propose_fix's command steps on the agent side. A command's placeholders are turned back
// into real values with the same filter run_command uses, BEFORE the guard, the display and the hash (commands are shown
// exactly as they will run); then the task's own worker parses it with the real parser (never runs it). The action service
// assesses it with the guard and builds the plan. Nothing here runs a command.
public sealed partial class AgentService
{
    /// <summary>A command step as validated (its text still as the AI wrote it: placeholders, not yet parsed).</summary>
    private static CommandStepInput CommandStepDraft(JsonObject s) =>
        new(s.Text("title"), s.Text("what"), s.Text("command"), s["undoCommand"]?.GetValue<string>(), s.Text("undo"),
            s["admin"]?.GetValue<bool>() == true, PsParse.Unavailable, null, null, null);

    private static IReadOnlyList<int> NeedsOf(JsonObject s) =>
        (s["needs"] as JsonArray ?? []).Select(x => x!.GetValue<int>()).ToList();

    /// <summary>
    /// Each command step: placeholders expanded (a mask, an unknown placeholder or an unsafe value refuses the step with the
    /// expansion's code), control and format characters refused, then both texts parsed by the task's worker. No worker on
    /// this PC: the step keeps no parse and the plan refuses it (fail closed).
    /// </summary>
    private async Task<List<FixStepRequest>> PrepareCommandStepsAsync(string taskId, List<FixStepRequest> steps, CancellationToken ct)
    {
        if (!steps.Any(s => s.Command is not null)) return steps;
        var session = SessionOf(taskId);
        var map = MapOf(session);
        var result = new List<FixStepRequest>(steps.Count);
        await session.One.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool ended;
            lock (_gate) ended = session.Ended;
            var worker = ended ? null : StartWorker(session, taskId);
            foreach (var step in steps)
            {
                if (step.Command is not { } draft)
                {
                    result.Add(step);
                    continue;
                }
                string? refusal = null;
                var text = draft.Command;
                var undo = draft.UndoCommand;
                try
                {
                    text = CommandOutputFilter.Instance.Expand(draft.Command, map);
                    if (undo is not null) undo = CommandOutputFilter.Instance.Expand(undo, map);
                }
                catch (PlaceholderExpansionException e) { refusal = e.Code; }
                if (refusal is null && (CommandClassifier.ForbiddenCharacter(text) is not null || undo is not null && CommandClassifier.ForbiddenCharacter(undo) is not null))
                    refusal = CommandReasons.ForbiddenCharacter;
                // S-8: the length limit is checked again on the text as it will run; a placeholder can expand to a longer
                // value, and a window that shows the command must never have to cut it.
                if (refusal is null && (text.Length > Diagnostics.MaxStepCommand || undo is not null && undo.Length > Diagnostics.MaxStepCommand))
                    refusal = CommandReasons.TooLarge;
                var parse = PsParse.Unavailable;
                PsParse? undoParse = null;
                ClassifyContext? context = null;
                if (refusal is null && worker is not null)
                {
                    parse = await ParseAsync(worker, text, session, ct).ConfigureAwait(false);
                    if (undo is not null) undoParse = await ParseAsync(worker, undo, session, ct).ConfigureAwait(false);
                    context = new ClassifyContext(CommandManifest.Default, worker.Offered, Now) { ItemExists = GuardDisk.Exists };
                }
                result.Add(step with
                {
                    Command = draft with { Command = text, UndoCommand = undo, Parse = parse, UndoParse = undoParse, Context = context, Refusal = refusal },
                });
            }
        }
        finally { session.One.Release(); }
        return result;
    }
}
