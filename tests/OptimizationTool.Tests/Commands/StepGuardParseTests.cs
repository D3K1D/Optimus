using OptimizationTool.Engine.Commands;
using K = OptimizationTool.Tests.Commands.CommandTestKit;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>sg-3 fails closed, reads the emitter's bodies, and never lets an unseen part be Allowed.</summary>
public class StepGuardParseTests
{
    private static StepAssessment Json(string json) => AssessJson("x", json);

    [Fact]
    public void TheVersionIsAConstantTheApprovalHashCovers()
    {
        Assert.Equal("sg-3.5", new StepGuard().Version);
        Assert.Equal(StepGuard.CurrentVersion, ((IStepGuard)new StepGuard()).Version);
    }

    [Fact]
    public void EveryStepGuardFixtureReadsWithoutError()
    {
        Assert.True(StepGuardTestKit.AllFixtures.Count > 300);
        foreach (var (text, json) in StepGuardTestKit.AllFixtures) Assert.True(PsAst.Read(json) is not null, text);
    }

    [Fact]
    public void NoParseOrABrokenParseIsBlocked()
    {
        var guard = new StepGuard();
        Assert.Equal(StepReasons.ParserUnavailable, guard.Assess("Get-Date", PsParse.Unavailable, Context()).Reason);
        Assert.Equal(StepTier.Blocked, guard.Assess("Get-Date", PsParse.Unavailable, Context()).Tier);
        Expect("Get-Process |", "blocked", "parse_error");
        Expect("#requires -Version 5\nGet-Date", "blocked", "language");
        Assert.Equal(StepReasons.Empty, guard.Assess("  ", PsParse.Unavailable, Context()).Reason);
        Assert.Equal(StepReasons.TooLarge, guard.Assess(new string('a', StepGuard.MaxTextLength + 1), PsParse.Unavailable, Context()).Reason);
        Assert.Equal(StepReasons.TooLarge, Json(K.Root(K.Pipe(K.Cmd("Get-Date"))).Replace("\"truncated\":false", "\"truncated\":true", StringComparison.Ordinal)).Reason);
        Assert.Equal(StepReasons.Empty, Json(K.Root()).Reason);
    }

    [Theory]
    [InlineData("Get-Date\u0007")]
    [InlineData("Get\u200BDate")]
    [InlineData("Get-Date\u202E")]
    [InlineData("Get-Date\u0000")]
    public void ControlAndFormatCharactersAreBlocked(string text)
    {
        var a = new StepGuard().Assess(text, K.Parse("Get-Process"), Context());
        Assert.Equal(StepTier.Blocked, a.Tier);
        Assert.Equal(StepReasons.ForbiddenCharacter, a.Reason);
    }

    [Fact]
    public void TabsAndNewLinesAndOtherScriptsAreFine()
    {
        Expect("Disable-NetAdapter -Name 'Wi-Fi' -Confirm:$false\nStart-Sleep 5\nEnable-NetAdapter -Name 'Wi-Fi' -Confirm:$false", "allowed", null);
        var a = new StepGuard().Assess("Restart-NetAdapter -Name 'WLAN-Verbindung'\t# Ä", Parse("Restart-NetAdapter -Name 'Wi-Fi' -Confirm:$false"), Context());
        Assert.Equal(StepTier.Allowed, a.Tier);
    }

    // Parses without bodies (the format before part G): never Allowed.
    private const string OldAssign = "{\"t\":\"assign\",\"op\":\"Equals\"}";
    private const string OldStatement = "{\"t\":\"statement\",\"kind\":\"IfStatementAst\"}";
    private const string OldBlock = "{\"t\":\"scriptBlock\"}";
    private const string OldUnknown = "{\"t\":\"unknown\",\"kind\":\"IndexExpressionAst\"}";

    [Theory]
    [InlineData(OldAssign)]
    [InlineData(OldStatement)]
    public void AStatementWhoseBodyIsNotShownIsDanger(string stmt) =>
        Assert.Equal((StepTier.Danger, StepReasons.NotShown), (Json(K.Root(stmt)).Tier, Json(K.Root(stmt)).Reason));

    [Theory]
    [InlineData(OldBlock)]
    [InlineData(OldUnknown)]
    public void AnExpressionWhoseBodyIsNotShownIsDanger(string expr)
    {
        var a = Json(K.Root(K.Pipe("{\"t\":\"expression\",\"expr\":" + expr + ",\"redirections\":[]}")));
        Assert.Equal((StepTier.Danger, StepReasons.NotShown), (a.Tier, a.Reason));
    }

    [Fact]
    public void ARedirectionWithoutItsTargetIsDanger()
    {
        var a = Json(K.Root(K.Pipe("{\"t\":\"expression\",\"expr\":" + K.Quoted("x") + ",\"redirections\":[{\"t\":\"fileRedirection\",\"from\":\"Output\",\"append\":false}]}")));
        Assert.Equal((StepTier.Danger, StepReasons.NotShown), (a.Tier, a.Reason));
    }

    [Fact]
    public void TheReaderKeepsTheBodies()
    {
        var ast = Parse("$x = Format-Volume -DriveLetter D").Ast!;
        var assign = Assert.IsType<PsAssignment>(Assert.Single(ast.Statements));
        Assert.IsType<PsVariable>(assign.Left);
        Assert.IsType<PsPipeline>(assign.Right);

        var ifs = Assert.IsType<PsStatement>(Assert.Single(Parse(@"if (Test-Path C:\temp) { Remove-Item C:\Windows -Recurse }").Ast!.Statements));
        Assert.Equal(2, ifs.Statements!.Count); // the condition and the body

        var block = Parse(@"Invoke-Command -ScriptBlock { bootrec /fixmbr }").Ast!.Statements[0];
        var sb = Assert.IsType<PsScriptBlock>(((PsCommand)((PsPipeline)block).Elements[0]).Elements[1]);
        Assert.Single(sb.Statements!);

        var index = Parse("(Clear-Tpm)[0]").Ast!.Statements[0];
        var unknown = Assert.IsType<PsUnknown>(((PsCommandExpression)((PsPipeline)index).Elements[0]).Expression);
        Assert.Equal("IndexExpressionAst", unknown.Kind);
        Assert.Equal(2, unknown.Children!.Count);

        var redirect = Parse(@"'x' > \\server\share\out.txt").Ast!.Statements[0];
        var r = Assert.IsType<PsFileRedirection>(Assert.Single(((PsCommandExpression)((PsPipeline)redirect).Elements[0]).Redirections));
        Assert.IsType<PsString>(r.Location);
    }

    [Fact]
    public void OlderJsonStillReadsWithTheBodiesAbsent()
    {
        var ast = PsAst.Read(K.Root(OldAssign, OldStatement, K.Pipe("{\"t\":\"expression\",\"expr\":" + OldBlock + ",\"redirections\":[]}")))!;
        Assert.Null(((PsAssignment)ast.Statements[0]).Left);
        Assert.Null(((PsStatement)ast.Statements[1]).Statements);
        Assert.Null(((PsScriptBlock)((PsCommandExpression)((PsPipeline)ast.Statements[2]).Elements[0]).Expression).Statements);
        Assert.Null(PsAst.Read(K.Root("{\"t\":\"statement\",\"kind\":\"IfStatementAst\",\"statements\":5}")));
    }

    [Fact]
    public void TheClassifierStillRefusesWhatItRefusedWithBodiesShown()
    {
        Assert.Equal(CommandVerdict.Change, new CommandClassifier().Classify("$x = Format-Volume -DriveLetter D", StepGuardTestKit.Parse("$x = Format-Volume -DriveLetter D"), CommandTestKit.Context()).Verdict);
        Assert.Equal(CommandReasons.Assignment, new CommandClassifier().Classify("$x = Format-Volume -DriveLetter D", StepGuardTestKit.Parse("$x = Format-Volume -DriveLetter D"), CommandTestKit.Context()).Reason);
        Assert.Equal(CommandReasons.Language, new CommandClassifier().Classify("try { Get-Date } catch { Clear-Disk 1 }", StepGuardTestKit.Parse("try { Get-Date } catch { Clear-Disk 1 }"), CommandTestKit.Context()).Reason);
        Assert.Equal(CommandReasons.UnknownNode, new CommandClassifier().Classify("(Clear-Tpm)[0]", StepGuardTestKit.Parse("(Clear-Tpm)[0]"), CommandTestKit.Context()).Reason);
    }

    [Fact]
    public void ADefaultAssessmentListsItsOneProgram()
    {
        var a = new StepAssessment(StepTier.Allowed, null, null, [], false, @"C:\x.exe");
        Assert.Equal([@"C:\x.exe"], a.Programs);
        Assert.Empty(new StepAssessment(StepTier.Allowed, null, null, [], false, null).Programs);
    }

    [Fact]
    public void EveryCapturedTextGetsAnAnswerWithoutThrowing()
    {
        foreach (var text in StepGuardTestKit.AllFixtures.Keys)
        {
            var a = Assess(text);
            Assert.NotEqual(StepReasons.Internal, a.Reason);
            Assert.Equal(a.Tags.Distinct().Count(), a.Tags.Count);
            Assert.All(a.Tags, t => Assert.Contains(t, StepTags.All));
            if (a.Tier == StepTier.Allowed) Assert.Null(a.Reason);
            else Assert.NotNull(a.Reason);
        }
    }

    [Fact]
    public void PartAsFixturesNeverThrowInTheGuard()
    {
        foreach (var (text, json) in CommandTestKit.AllFixtures)
        {
            var a = new StepGuard().Assess(text, PsParse.FromJson(json), StepGuardTestKit.Context());
            Assert.NotEqual(StepReasons.Internal, a.Reason);
        }
    }
}
