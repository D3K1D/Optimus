using System.Text.Json.Nodes;

namespace OptimizationTool.Transport;

/// <summary>
/// m9 §21.11 item 12 (Design System Version 100, phase 6): the argument shapes of the AI card tools (add_card's found,
/// explain_card, guide_card), one copy for the host's tool specs and the MCP catalog. The host re-validates everything.
/// Caps: a fact tile wraps near 30 characters; free text is plain (the host strips control and format characters).
/// </summary>
public static class AiCardSchemas
{
    public const int MaxSummary = 400, MaxFacts = 6, MaxFactLabel = 40, MaxFactValue = 80, MaxMeterLabel = 60, MaxMeterUnit = 12,
        MaxMeterNote = 120, MaxEventsTitle = 40, MaxEvents = 12, MaxEventAt = 24, MaxEventText = 120, MaxSources = 12, MaxSourceLabel = 80,
        MaxExplain = 1200, MaxGuideTitle = 80, MaxGuideIntro = 200, MaxGuideSteps = 8, MaxGuideStepText = 200, MaxGuideStepDetail = 300;

    public const double MaxMeterNumber = 1e12;

    public static readonly string[] FactTones = ["bad", "good"], EventTones = ["bad"], Next = ["explain", "guide", "fix"];
    public static readonly string[] SourceKinds = ["command", "log", "scan", "reading", "file"];

    /// <summary>note_card outcomes after Check again on a guide: opinions that change no status.</summary>
    public static readonly string[] RecheckOutcomes = ["looks_fixed", "still_happening"];

    private static JsonArray Enum(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);
    private static JsonObject Str(int max, string? description = null)
    {
        var o = new JsonObject { ["type"] = "string", ["maxLength"] = max };
        if (description is not null) o["description"] = description;
        return o;
    }
    private static JsonObject Obj(JsonObject properties, params string[] required) => new()
    {
        ["type"] = "object", ["properties"] = properties, ["required"] = Enum(required), ["additionalProperties"] = false,
    };

    /// <summary>add_card's found: what the AI found, shown in Optimus's own layout (every part optional).</summary>
    public static JsonObject Found() => new()
    {
        ["type"] = "object",
        ["description"] = "What you found, in plain text: Optimus draws it the same way every time.",
        ["properties"] = new JsonObject
        {
            ["summary"] = Str(MaxSummary, "One or two plain sentences with the cause."),
            ["facts"] = new JsonObject
            {
                ["type"] = "array", ["maxItems"] = MaxFacts, ["description"] = "Label and value tiles; tone marks the one or two that matter.",
                ["items"] = Obj(new JsonObject { ["label"] = Str(MaxFactLabel), ["value"] = Str(MaxFactValue), ["tone"] = new JsonObject { ["type"] = "string", ["enum"] = Enum(FactTones) } }, "label", "value"),
            },
            ["meter"] = Obj(new JsonObject
            {
                ["label"] = Str(MaxMeterLabel), ["value"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = MaxMeterNumber },
                ["max"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = MaxMeterNumber }, ["unit"] = Str(MaxMeterUnit),
                ["mark"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = MaxMeterNumber }, ["markLabel"] = Str(MaxMeterLabel), ["note"] = Str(MaxMeterNote),
            }, "label", "value", "max"),
            ["eventsTitle"] = Str(MaxEventsTitle),
            ["events"] = new JsonObject
            {
                ["type"] = "array", ["maxItems"] = MaxEvents, ["description"] = "When it happened, newest first.",
                ["items"] = Obj(new JsonObject { ["at"] = Str(MaxEventAt), ["text"] = Str(MaxEventText), ["tone"] = new JsonObject { ["type"] = "string", ["enum"] = Enum(EventTones) } }, "at", "text"),
            },
            ["sources"] = new JsonObject
            {
                ["type"] = "array", ["maxItems"] = MaxSources,
                ["description"] = "What you looked at, each by exactly one reference Optimus holds: a run_command commandId, a run_diagnostic operationId or an evidence ID. Optimus shows its own copy; a reference it does not hold for this task is dropped.",
                ["items"] = Obj(new JsonObject
                {
                    ["label"] = Str(MaxSourceLabel),
                    ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = Enum(SourceKinds) },
                    ["commandId"] = new JsonObject { ["type"] = "string", ["pattern"] = "^cmd-[A-Za-z0-9-]{1,80}$" },
                    ["operationId"] = new JsonObject { ["type"] = "string", ["pattern"] = "^op-[A-Za-z0-9-]{1,80}$" },
                    ["evidenceId"] = new JsonObject { ["type"] = "string", ["pattern"] = "^ev-[A-Za-z0-9-]{1,80}$" },
                }, "label"),
            },
            ["next"] = new JsonObject { ["type"] = "string", ["enum"] = Enum(Next), ["description"] = "The way on you think fits best: explain, guide (steps the user does) or fix." },
        },
        ["additionalProperties"] = false,
    };

    private static JsonObject CardRef() => Obj(new JsonObject { ["cardId"] = new JsonObject { ["type"] = "string", ["pattern"] = "^card-[A-Za-z0-9-]{1,80}$" } }, "cardId");

    /// <summary>explain_card {cardRef, text}.</summary>
    public static JsonObject Explain() => Obj(new JsonObject
    {
        ["cardRef"] = CardRef(),
        ["text"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = MaxExplain, ["description"] = "Plain text; a blank line between paragraphs." },
    }, "cardRef", "text");

    /// <summary>guide_card {cardRef, title, intro, steps}: steps the user does; open names a place from <paramref name="places"/>.</summary>
    public static JsonObject Guide(IEnumerable<string> places) => Obj(new JsonObject
    {
        ["cardRef"] = CardRef(),
        ["title"] = Str(MaxGuideTitle),
        ["intro"] = Str(MaxGuideIntro),
        ["steps"] = new JsonObject
        {
            ["type"] = "array", ["minItems"] = 1, ["maxItems"] = MaxGuideSteps,
            ["items"] = Obj(new JsonObject
            {
                ["text"] = Str(MaxGuideStepText),
                ["detail"] = Str(MaxGuideStepDetail),
                ["open"] = new JsonObject { ["type"] = "string", ["enum"] = Enum(places), ["description"] = "A place Optimus opens for this step: a Settings page or a built-in Windows tool." },
            }, "text"),
        },
    }, "cardRef", "title", "intro", "steps");
}
