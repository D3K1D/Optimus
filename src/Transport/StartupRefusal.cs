using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OptimizationTool.Transport;

/// <summary>
/// Why a host refused to start, for the shell: <c>&lt;data&gt;\logs\startup-refusal.json</c>, written by the host just
/// before it exits with a refusal code (today only <see cref="HostExitCodes.NeedsUpdate"/> with code
/// <c>data_newer_than_app</c>). The shell reads it when that launch ends and passes it to the page as the backend
/// message's <c>reason {code, fileVersion, appVersion}</c>. The host removes it after a successful start. Never throws.
/// </summary>
public static partial class StartupRefusal
{
    public static string PathFor(string dataDir) => Path.Combine(dataDir, "logs", "startup-refusal.json");

    public static void Write(string dataDir, string code, int fileVersion, int appVersion)
    {
        try
        {
            var path = PathFor(dataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, new JsonObject
            {
                ["code"] = code,
                ["fileVersion"] = fileVersion,
                ["appVersion"] = appVersion,
                ["at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            }.ToJsonString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    /// <summary>
    /// The refusal written at or after <paramref name="since"/> (UTC) as <c>{code, fileVersion, appVersion}</c>, or null
    /// when there is none, it is older, or it doesn't read as one.
    /// </summary>
    public static JsonObject? Read(string dataDir, DateTime since)
    {
        try
        {
            var path = PathFor(dataDir);
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return null;
            if (o["code"] is not JsonValue c || !c.TryGetValue<string>(out var code) || !CodePattern().IsMatch(code)) return null;
            if (o["fileVersion"] is not JsonValue f || !f.TryGetValue<int>(out var fileVersion)) return null;
            if (o["appVersion"] is not JsonValue a || !a.TryGetValue<int>(out var appVersion)) return null;
            if (o["at"] is not JsonValue t || !t.TryGetValue<string>(out var at)
                || !DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when)
                || when < since.ToUniversalTime()) return null;
            return new JsonObject { ["code"] = code, ["fileVersion"] = fileVersion, ["appVersion"] = appVersion };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                      or JsonException or InvalidOperationException or FormatException) { return null; }
    }

    public static void Clear(string dataDir)
    {
        try { File.Delete(PathFor(dataDir)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,63}$")]
    private static partial Regex CodePattern();
}
