using System.Text.Json.Nodes;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Engine.Agent;

/// <summary>
/// The user's AI permissions (contracts/m9-ai-powers.md §1.1, the permissions model <c>commands</c> of §21.11 item 11), one
/// record per user in <c>settings</c> under <see cref="Key"/>. They are the defaults every new task's grant is built from;
/// a task's tools read that task's grant.
/// <list type="bullet">
/// <item><c>do.checks</c>: "Look around with read-only commands" (run_command and run_diagnostic).</item>
/// <item><c>do.change</c>: "Make changes you approve" (request_action, propose_fix). It replaces the
/// version 1 fields <c>changes</c> (off | ask | fix) and <c>scripts</c>.</item>
/// <item><c>do.admin</c>: "Use administrator rights" (m9 §17.1), never pre-selected.</item>
/// <item><c>do.web</c>: "Look things up online", unchanged.</item>
/// </list>
/// "Names and secrets · Never" is a display row, not a setting.
/// </summary>
public sealed record Permissions(long Revision, bool Set, bool Specs, bool History, bool Names, bool Checks, bool Change, bool Web, bool Admin = false)
{
    public const string Key = "ai.permissions";

    /// <summary>The record's version: 2 is the model <c>commands</c>. A stored version 1 record is migrated on read.</summary>
    public const int Version = 2;

    /// <summary>Version 1's <c>do.changes</c> values (read only to migrate a stored record or a legacy grant).</summary>
    public static readonly string[] LegacyChangeLevels = ["off", "ask", "fix"];

    /// <summary>Before the user answers: specs, history and checks on; names off; no changes, web or administrator rights.</summary>
    public static Permissions Default { get; } = new(0, false, true, true, false, true, false, false);

    /// <summary>
    /// A stored record that cannot be read (corrupt, or a version this host does not know): everything off, and not set, so
    /// the page asks the user again. Nothing is granted that the user cannot see on the page.
    /// </summary>
    public static Permissions Closed(long revision) => new(revision, false, false, false, false, false, false, false);

    public JsonObject ToJson() => new()
    {
        ["version"] = Version, ["revision"] = Revision, ["set"] = Set,
        ["see"] = new JsonObject { ["specs"] = Specs, ["history"] = History, ["names"] = Names },
        ["do"] = new JsonObject { ["checks"] = Checks, ["change"] = Change, ["admin"] = Admin, ["web"] = Web },
    };

    /// <summary>
    /// The stored record. Absent: <see cref="Default"/>. Version 2: read as saved. Version 1 (or no version): migrated, see
    /// <see cref="Migrate"/>. Anything else, or any field that cannot be read: <see cref="Closed"/> (fail closed, all off),
    /// with the stored revision when it has one. Reading is idempotent: the result's own JSON reads back the same.
    /// </summary>
    public static Permissions FromStored(JsonNode? node)
    {
        if (node is null) return Default;
        if (node is not JsonObject o) return FailClosed("not_object", "none", 0);
        // A record parsed from the store holds a JSON element (read as long); one built in memory may hold an int.
        var revision = o["revision"] is JsonValue rv && (rv.TryGetValue<long>(out var r) || (rv.TryGetValue<int>(out var ri) && (r = ri) == ri)) && r >= 0 ? r : 0;
        var set = o["set"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s;
        try
        {
            return o["version"] switch
            {
                null => Migrate(o, revision, set),
                JsonValue v when v.TryGetValue<int>(out var n) && n == 1 => Migrate(o, revision, set),
                JsonValue v when v.TryGetValue<int>(out var n) && n == Version => Parse(o, revision, set),
                _ => FailClosed("unknown_version", o["version"] is JsonValue uv && uv.TryGetValue<int>(out var un) ? un.ToString(System.Globalization.CultureInfo.InvariantCulture) : "other", revision),
            };
        }
        catch (RpcError e)
        {
            // The field the record failed on is one of the schema's own names (permissions.do.changes …), never a value.
            var field = e.ErrorData?["field"] is JsonValue fv && fv.TryGetValue<string>(out var f) && f.Split('.').All(LogFieldNames.Contains) ? f : "unknown_field";
            return FailClosed("invalid_field field=" + field, o["version"] is JsonValue ev && ev.TryGetValue<int>(out var en) ? en.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none", revision);
        }
    }

    /// <summary>The record's own field names: a failing field is logged only when every part of its path is one of these.</summary>
    private static readonly HashSet<string> LogFieldNames = new(StringComparer.Ordinal)
        { "permissions", "version", "revision", "set", "see", "do", "specs", "history", "names", "checks", "change", "changes", "scripts", "web", "admin" };

    /// <summary>The stored record could not be read: everything off (fail closed), and why in the developer log.</summary>
    private static Permissions FailClosed(string reason, string version, long revision)
    {
        AppLog.Current.Warn($"agent: permissions unreadable, all off reason={reason} version={version} revision={revision}", ErrorSites.PermissionsFailClosed);
        return Closed(revision);
    }

    /// <summary>
    /// Version 1 → 2 (m9 §21.11 item 11). <c>do.checks</c> → <c>do.checks</c> (the read-only commands row);
    /// <c>do.changes</c> ask or fix → <c>do.change</c> on, off → off; <c>do.scripts</c> is dropped (it needed fix, so change is
    /// already on); <c>do.admin</c> (absent = false), <c>do.web</c> and every <c>see</c> field are kept. Nothing the user
    /// granted is lowered. A record version 1 itself refused (an unknown field, a non-boolean, an unknown changes value,
    /// scripts without fix) throws, and the caller fails closed.
    /// </summary>
    private static Permissions Migrate(JsonObject o, long revision, bool set)
    {
        Only(o, "permissions", "version", "revision", "set", "see", "do");
        if (o["see"] is not JsonObject see) throw RpcError.Params("permissions.see", "see must be an object.");
        if (o["do"] is not JsonObject @do) throw RpcError.Params("permissions.do", "do must be an object.");
        Only(see, "permissions.see", "specs", "history", "names");
        Only(@do, "permissions.do", "checks", "changes", "scripts", "web", "admin");
        var changes = @do["changes"] is JsonValue cv && cv.TryGetValue<string>(out var c) && LegacyChangeLevels.Contains(c) ? c
            : throw RpcError.Params("permissions.do.changes", "changes must be off, ask or fix.");
        if (Bool(@do, "permissions.do", "scripts") && changes != "fix") throw RpcError.Params("permissions.do.scripts", "scripts needs changes set to fix.");
        return new Permissions(revision, set, Bool(see, "permissions.see", "specs"), Bool(see, "permissions.see", "history"), Bool(see, "permissions.see", "names"),
            Bool(@do, "permissions.do", "checks"), changes != "off", Bool(@do, "permissions.do", "web"),
            @do["admin"] is null ? false : Bool(@do, "permissions.do", "admin"));
    }

    /// <summary>
    /// Validates a client's record (version 2): <c>see</c> {specs, history, names} and <c>do</c> {checks, change, admin, web},
    /// every field a boolean and required; unknown fields are refused (the version 1 fields <c>changes</c> and <c>scripts</c>
    /// included). <c>version</c> (2), <c>revision</c> and <c>set</c> may be echoed back and are ignored (the host owns them).
    /// </summary>
    public static Permissions Parse(JsonNode? node, long revision, bool set)
    {
        if (node is not JsonObject o) throw RpcError.Params("permissions", "permissions must be an object.");
        Only(o, "permissions", "version", "revision", "set", "see", "do");
        if (o["version"] is { } v && !(v is JsonValue vv && vv.TryGetValue<int>(out var n) && n == Version))
            throw RpcError.Params("permissions.version", $"version must be {Version}.");
        if (o["see"] is not JsonObject see) throw RpcError.Params("permissions.see", "see must be an object.");
        if (o["do"] is not JsonObject @do) throw RpcError.Params("permissions.do", "do must be an object.");
        Only(see, "permissions.see", "specs", "history", "names");
        Only(@do, "permissions.do", "checks", "change", "admin", "web");
        return new Permissions(revision, set, Bool(see, "permissions.see", "specs"), Bool(see, "permissions.see", "history"), Bool(see, "permissions.see", "names"),
            Bool(@do, "permissions.do", "checks"), Bool(@do, "permissions.do", "change"), Bool(@do, "permissions.do", "web"), Bool(@do, "permissions.do", "admin"));
    }

    private static void Only(JsonObject o, string path, params string[] allowed)
    {
        var extra = o.Select(kv => kv.Key).FirstOrDefault(k => !allowed.Contains(k));
        if (extra is not null) throw RpcError.Params($"{path}.{extra}", $"Unknown field {extra}.");
    }

    private static bool Bool(JsonObject o, string path, string key) =>
        o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : throw RpcError.Params($"{path}.{key}", $"{key} must be true or false.");

    /// <summary>True when <paramref name="next"/> takes anything away (a see/do field goes from on to off).</summary>
    public bool NarrowedBy(Permissions next) =>
        (Specs && !next.Specs) || (History && !next.History) || (Names && !next.Names) || (Checks && !next.Checks)
        || (Change && !next.Change) || (Web && !next.Web) || (Admin && !next.Admin);

    /// <summary>True when <paramref name="next"/> adds anything.</summary>
    public bool WidenedBy(Permissions next) => next.NarrowedBy(this);
}
