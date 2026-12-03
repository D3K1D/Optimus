using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.CommandTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>The strict reader of the parse emitter's JSON (ParseEmitter's format): fail closed on anything missing.</summary>
public class PsAstReaderTests
{
    [Fact]
    public void EveryCapturedParseReads()
    {
        Assert.True(AllFixtures.Count > 300);
        foreach (var (text, json) in AllFixtures) Assert.True(PsAst.Read(json) is not null, text);
    }

    [Fact]
    public void ARootOrNodeMissingARequiredFieldIsUnreadable()
    {
        Assert.Null(PsAst.Read(null));
        Assert.Null(PsAst.Read("not json"));
        Assert.Null(PsAst.Read("{\"v\":1}"));
        Assert.Null(PsAst.Read(Root().Replace("\"v\":1", "\"v\":2", StringComparison.Ordinal)));
        Assert.Null(PsAst.Read(Root("{\"t\":\"pipeline\"}")));
        Assert.Null(PsAst.Read(Root(Pipe("{\"t\":\"command\",\"op\":\"Unknown\",\"elements\":[],\"redirections\":[]}"))));
        Assert.Null(PsAst.Read(Root(Pipe("{\"t\":\"string\",\"kind\":\"BareWord\",\"value\":5}"))));
        Assert.Equal(PsParse.Unavailable, PsParse.FromJson("{}"));
    }

    [Fact]
    public void UnknownFieldsAreIgnoredAndUnknownTagsBecomeUnknownNodes()
    {
        var ast = PsAst.Read(Root(Pipe(Cmd("Get-Process", "{\"t\":\"brandNew\",\"x\":1}"))).Replace("\"v\":1", "\"v\":1,\"extra\":true", StringComparison.Ordinal));
        var cmd = Assert.IsType<PsCommand>(Assert.IsType<PsPipeline>(Assert.Single(ast!.Statements)).Elements[0]);
        Assert.Equal(new PsUnknown("t:brandNew"), cmd.Elements[0]);
    }

    [Fact]
    public void ParseErrorsAreCarried()
    {
        var parse = Parse("Get-Process |");
        Assert.Equal("EmptyPipeElement", Assert.Single(parse.Errors).Code);
    }
}
