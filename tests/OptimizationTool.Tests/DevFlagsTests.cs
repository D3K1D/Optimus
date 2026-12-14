using OptimizationTool.Host;

namespace OptimizationTool.Tests;

/// <summary>S-11: the host's development flags are refused in a Release build (checked through the injectable flag).</summary>
public class DevFlagsTests
{
    [Theory]
    [InlineData("--dev-allow-any-client")]
    [InlineData("--dev-allow-any-agent")]
    public void TheAnyClientFlagIsRefusedInRelease_AndAllowedInDebug(string flag)
    {
        Assert.Contains("development flag", DevFlags.Refusal(flag, release: true));
        Assert.Null(DevFlags.Refusal(flag, release: false));
    }

    [Theory]
    [InlineData("--enable-firewall-handler")]
    [InlineData("--dev-log")]
    [InlineData("--source")]
    public void OtherArgumentsAreNotDevelopmentFlags(string argument) => Assert.Null(DevFlags.Refusal(argument, release: true));

    [Fact]
    public void TheBuildFlagFollowsTheConfiguration()
    {
#if DEBUG
        Assert.False(DevFlags.ReleaseBuild);
#else
        Assert.True(DevFlags.ReleaseBuild);
#endif
    }
}
