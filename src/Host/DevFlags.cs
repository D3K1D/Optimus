namespace OptimizationTool.Host;

/// <summary>
/// S-11: the host's development flags (<c>--dev-allow-any-client</c> and its old name <c>--dev-allow-any-agent</c>) let
/// any program on the pipe in as the "test" client kind. They work only in a Debug build; a Release build refuses them
/// and does not start.
/// </summary>
public static class DevFlags
{
    /// <summary>A Release build: the development flags are off.</summary>
    public const bool ReleaseBuild =
#if DEBUG
        false;
#else
        true;
#endif

    /// <summary>Why <paramref name="argument"/> is refused in this build, or null when it may be used.</summary>
    /// <param name="release">Check as a Release build (default: this build); tests pass it.</param>
    public static string? Refusal(string argument, bool release = ReleaseBuild) =>
        release && argument is "--dev-allow-any-client" or "--dev-allow-any-agent"
            ? $"{argument} is a development flag; it is off in release builds."
            : null;
}
