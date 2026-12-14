using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Tests;

/// <summary>S-7: "Nothing to undo" is the AI's claim; the host never keeps it on a step the guard tags as changing something.</summary>
public class UndoClaimTests
{
    [Theory]
    [InlineData(StepTags.Deletes)]
    [InlineData(StepTags.DeletesForGood)]
    [InlineData(StepTags.Program)]
    [InlineData(StepTags.Download)]
    [InlineData(StepTags.Registry)]
    [InlineData(StepTags.Service)]
    [InlineData(StepTags.Security)]
    [InlineData(StepTags.Danger)]
    public void NothingToUndo_OnAStepThatChangesSomething_BecomesCantUndo(string tag)
    {
        Assert.Equal("no", ActionService.UndoClaim("none", [tag]));
        Assert.Equal("no", ActionService.UndoClaim("none", [StepTags.Slow, tag]));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("none", StepTags.Slow)]
    [InlineData("none", StepTags.RestartsNow, StepTags.Unsaved, StepTags.SignOut, StepTags.Detached)]
    [InlineData("yes", StepTags.Registry)]
    [InlineData("no", StepTags.Program)]
    public void OtherwiseTheClaimIsKept(string undo, params string[] tags) => Assert.Equal(undo, ActionService.UndoClaim(undo, tags));
}
