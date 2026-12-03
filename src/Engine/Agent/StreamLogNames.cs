namespace OptimizationTool.Engine.Agent;

/// <summary>
/// The words a headless stream guard may put in a log line (docs/error-logging.md, never-log rules). A rejected event,
/// block, key, tool or MCP server is logged by name only when that name is on a fixed list: the stream's own protocol
/// words, the client's built-in tools and Optimus's own MCP tools. Anything else (a stream could name a tool or server
/// after an address, an account, a PC or a path) becomes <c>other</c>. Shape checks are not enough: <c>192.168.1.23</c>
/// and <c>jamie-backup</c> are plain identifiers.
/// </summary>
public static class StreamLogNames
{
    public const string Other = "other";

    /// <summary>Stream-json event types, system subtypes, content block types and message keys the guards name.</summary>
    public static readonly IReadOnlySet<string> Words = new HashSet<string>(StringComparer.Ordinal)
    {
        // event types
        "system", "assistant", "user", "result", "rate_limit_event", "stream_event", "control_request", "control_response",
        "control_cancel_request", "keep_alive", "tool_progress", "auth_status", "error",
        // system subtypes
        "init", "compact_boundary", "status", "thinking_tokens", "hook_started", "hook_progress", "hook_response", "api_retry",
        "informational", "local_command_output", "task_notification", "task_started", "task_progress", "files_persisted",
        // content block types
        "text", "thinking", "redacted_thinking", "tool_use", "tool_result", "server_tool_use", "web_search_tool_result",
        "web_fetch_tool_result", "mcp_tool_use", "mcp_tool_result", "image", "document", "search_result", "container_upload",
        "code_execution_tool_result", "bash_code_execution_tool_result", "text_editor_code_execution_tool_result",
        // message and event keys
        "id", "type", "role", "model", "content", "stop_reason", "stop_sequence", "usage", "container", "context_management",
        "message", "parent_tool_use_id", "session_id", "uuid", "tool_use_result", "tool_result_meta", "wire_tool_inputs",
        "is_error", "subtype", "name", "input", "tool_use_id", "citations", "signature", "data",
    };

    /// <summary>Claude Code's built-in tools.</summary>
    public static readonly IReadOnlySet<string> BuiltInTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "Agent", "Task", "TaskOutput", "TaskStop", "Bash", "BashOutput", "KillShell", "KillBash", "Monitor", "PowerShell",
        "Read", "Write", "Edit", "MultiEdit", "Glob", "Grep", "LS", "NotebookRead", "NotebookEdit", "WebFetch", "WebSearch",
        "TodoRead", "TodoWrite", "ExitPlanMode", "EnterPlanMode", "SlashCommand", "Skill", "ToolSearch", "AskUserQuestion",
        "ListMcpResourcesTool", "ReadMcpResourceTool",
    };

    /// <summary>Optimus's own MCP tools (src/Mcp/ToolCatalog.cs; a test keeps the two lists equal).</summary>
    public static readonly IReadOnlySet<string> OwnTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "list_capabilities", "get_findings", "run_diagnostic", "get_benchmarks", "get_fan_guidance", "get_operation",
        "request_action", "propose_fix", "web_lookup", "get_cards", "get_pc_specs", "get_report_history",
        "note_card", "add_card", "explain_card", "guide_card", "get_app_guide", "run_command",
    };

    /// <summary>A protocol word from <see cref="Words"/>, else "other".</summary>
    public static string Word(string? s) => s is not null && Words.Contains(s) ? s : Other;

    /// <summary>
    /// A tool name: a built-in tool, an own MCP tool by its bare name or as <c>mcp__optimization-tool__&lt;name&gt;</c>, else
    /// "other". Another server's tool logs as <c>mcp__other</c>, so the line still says it was an MCP tool.
    /// </summary>
    public static string Tool(string? s)
    {
        if (s is null) return Other;
        if (BuiltInTools.Contains(s) || OwnTools.Contains(s)) return s;
        if (!s.StartsWith("mcp__", StringComparison.Ordinal)) return Other;
        var own = "mcp__" + HeadlessCommand.ServerName + "__";
        return s.StartsWith(own, StringComparison.Ordinal) && OwnTools.Contains(s[own.Length..]) ? s : "mcp__" + Other;
    }

    /// <summary>An MCP server name: Optimus's own, else "other".</summary>
    public static string Server(string? s) => s == HeadlessCommand.ServerName ? s : Other;
}
