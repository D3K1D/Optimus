using System.Text.Json.Nodes;

namespace OptimizationTool.Engine;

/// <summary>
/// The review queue for one report (protocol §6 followup.*, §9 dispositions). Stored as one JSON row per report
/// with a revision:
///   cards     – card content fixed when the report was built, plus internal ordering fields (stripped on read)
///   queue     – pending card IDs, front first
///   decisions – [{cardId, status, via?}] in the order first decided; via "disposition" marks a cross-scan one
///   replies   – cardId → template answer to the last card question
/// Fixture reports keep the M1 order (the prototype's buildQueue / focusFor). Module reports use the M2 order.
/// </summary>
internal sealed class Followups(Store store, Fixture fixture)
{
    public static readonly string[] Scopes = ["card", "report"];
    public static readonly string[] Options = ["ignore", "later", "done", "decline", "restore", "intended", "resolved"];

    /// <summary>Cards shown at once (v1.4): the card plus up to two upcoming; any of them can be answered.</summary>
    public const int VisibleCards = 3;

    /// <summary>Reviewed rules whose cards offer "Intended" (protocol §10): settings people often choose on purpose.</summary>
    public static readonly IReadOnlySet<string> IntendedRules = new HashSet<string>
    {
        "net.wildcard_listener_public", "fw.public_off", "fw.profile_off", "startup.many_entries", "uac.disabled", "secureboot.off",
        "display.below_max_refresh", "start.suggestions_on", "privacy.optional_diag", "power.high_perf_on_battery",
    };

    /// <summary>Adds the "Intended" option (before "Ignore", or last) to cards of the reviewed rules.</summary>
    private static void OfferIntended(JsonObject card, string ruleId)
    {
        if (!IntendedRules.Contains(ruleId) || card["options"] is not JsonArray options) return;
        var labels = Json.Strings(options);
        if (labels.Contains("Intended")) return;
        var at = labels.IndexOf("Ignore");
        labels.Insert(at < 0 ? labels.Count : at, "Intended");
        card["options"] = Json.Array(labels);
    }
    /// <summary>Stored card fields the renderer never gets (m9 §5.5 taint marks included): removed from every card view.</summary>
    internal static readonly string[] Internal = ["key", "ruleId", "fingerprint", "severity", "subject", "ruleOrder", "noteTaskId", "aiTaskId", "noteTainted", "aiTainted", "checkupKey", "suggests"];

    public static JsonObject CardFromFixture(RuleDef rule, string reportId, JsonObject finding)
    {
        var c = rule.Card;
        var card = Base(reportId, finding, rule.Title, c["text"]!.GetValue<string>(), c["options"]!.DeepClone(), c["guide"]?.DeepClone(), null);
        card["preview"] = c["preview"]?.DeepClone();
        card["actionId"] = c["actionId"]?.DeepClone();
        card["key"] = rule.CardKey;
        OfferIntended(card, rule.RuleId);
        return card;
    }

    public static JsonObject CardFromDraft(string reportId, JsonObject finding, FindingDraft draft, CardWay? way = null)
    {
        var card = Base(reportId, finding, draft.Title, draft.Card.Text, Json.Array(draft.Card.Options),
            draft.Card.Guide is null ? null : Json.Array(draft.Card.Guide), draft.Card.SettingsUri);
        // M4: a catalog action the card can preview, with the parameters the rule chose.
        card["actionId"] = draft.Card.ActionId;
        card["actionParameters"] = draft.Card.ActionParameters?.DeepClone();
        // m9 §20.2: the changes that usually fit this card (a hint for the fix turn; never shown to the renderer).
        if ((draft.Card.Suggests ?? way?.Suggests) is { Count: > 0 } suggests) card["suggests"] = Json.Array(suggests);
        // The facts behind the card text (counts with the items they count, error meanings, device names): shown as data.
        if (draft.Card.Details is { Count: > 0 } details) card["details"] = details.DeepClone();
        // Design v113 (D, L): the rule's own extra fact as the card body; never the title or the text repeated.
        if (ObservationOf(draft) is { } observation) card["observation"] = observation;
        OfferIntended(card, finding.Text("ruleId"));
        return card;
    }

    /// <summary>The draft's observation, trimmed; null when empty or when it only repeats the card's title or text.</summary>
    internal static string? ObservationOf(FindingDraft draft)
    {
        var o = draft.Card.Observation?.Trim();
        if (string.IsNullOrEmpty(o)) return null;
        static string Plain(string s) => s.Trim().TrimEnd('.', '?', '!', '…').Trim();
        var plain = Plain(o);
        return plain.Length == 0 || string.Equals(plain, Plain(draft.Title), StringComparison.OrdinalIgnoreCase)
            || string.Equals(plain, Plain(draft.Card.Text), StringComparison.OrdinalIgnoreCase) ? null : o;
    }

    private static JsonObject Base(string reportId, JsonObject finding, string title, string text, JsonNode options, JsonNode? guide, string? settingsUri) => new()
    {
        ["id"] = Ids.Card(reportId, finding.Text("id")),
        ["findingId"] = finding.Text("id"),
        ["category"] = finding.Text("category"),
        ["title"] = title,
        ["text"] = text,
        ["evidenceIds"] = finding["evidenceIds"]!.DeepClone(),
        ["options"] = options,
        ["guide"] = guide,
        ["preview"] = null,
        ["actionId"] = null,
        ["settingsUri"] = settingsUri,
        ["ruleId"] = finding.Text("ruleId"),
        ["fingerprint"] = finding.Text("fingerprint"),
        ["severity"] = finding.Text("severity"),
        ["subject"] = finding.Text("subject"),
    };

    public static void Create(Db db, Fixture fixture, AuditCatalog catalog, string reportId, JsonArray cards, Profile profile, string intent, string text)
    {
        var all = cards.Select(c => c!.AsObject()).ToList();
        var ordered = catalog.IsFixture ? FixtureOrder(fixture, all, profile, intent, text) : M2Order(catalog, all, profile);

        var queue = new List<string>();
        var decisions = new JsonArray();
        foreach (var card in ordered)
        {
            var disposition = Dispositions.Active(db, card.Text("fingerprint"), card.Text("ruleId"), card.Text("severity"));
            if (disposition is null) queue.Add(card.Text("id"));
            // carried: hidden by an earlier decision when the deck was built (never on screen in this report; see Counts).
            else decisions.Add(new JsonObject { ["cardId"] = card.Text("id"), ["status"] = disposition.Text("status"), ["via"] = "disposition", ["carried"] = true });
        }

        var state = new JsonObject
        {
            ["cards"] = cards,
            ["queue"] = Json.Array(queue),
            ["decisions"] = decisions,
            ["replies"] = new JsonObject(),
        };
        db.Exec("INSERT INTO followups (report_id, revision, state) VALUES ($r, 1, $s)", ("$r", reportId), ("$s", Json.Write(state)));
    }

    /// <summary>M1: a targeted intent's categories (or a typed request's focus) first, then the prototype's buildQueue.</summary>
    private static List<JsonObject> FixtureOrder(Fixture fixture, List<JsonObject> cards, Profile profile, string intent, string text)
    {
        var keyOrder = cards.Select(c => c.Text("key")).ToList(); // rule catalog order: c1…c8
        var frontCats = intent != "audit.full" && fixture.IntentCategories.TryGetValue(intent, out var cats)
            ? cats : fixture.FocusCategories(text);
        var front = cards.Where(c => frontCats.Contains(c.Text("category"))).Select(c => c.Text("key"));
        return front.Concat(BaseQueue(fixture, profile)).Concat(keyOrder).Distinct()
            .Select(k => cards.FirstOrDefault(c => c.Text("key") == k)).OfType<JsonObject>().ToList();
    }

    /// <summary>The prototype's buildQueue: security first; goals and usage order the rest.</summary>
    internal static List<string> BaseQueue(Fixture fixture, Profile profile)
    {
        var perf = OnboardingService.HasWord(profile.Goals, "performance") || OnboardingService.HasWord(profile.Goals, "optimi")
            || OnboardingService.HasWord(profile.Uses, "gam");
        var custom = OnboardingService.HasWord(profile.Goals, "custom") || OnboardingService.HasWord(profile.Uses, "gam");
        bool Holds(string cond) => cond switch
        {
            "perf" => perf, "!perf" => !perf, "custom" => custom, "!custom" => !custom, _ => false,
        };

        var keys = new List<string>();
        foreach (var item in fixture.QueueOrder)
        {
            if (item is JsonValue v) keys.Add(v.GetValue<string>());
            else if (item is JsonObject o && Holds(o["if"]!.GetValue<string>())) keys.AddRange(Json.Strings(o["then"]));
        }
        return keys.Distinct().ToList();
    }

    /// <summary>
    /// Protocol §9 "Queue order (M2)": active threats → other security by severity → the rest by severity, with the
    /// user's goal/usage categories first within a severity → info last. Ties: rule catalog order, then subject.
    /// </summary>
    internal static List<JsonObject> M2Order(AuditCatalog catalog, List<JsonObject> cards, Profile profile)
    {
        var preferred = new HashSet<string>();
        if (OnboardingService.HasWord(profile.Goals, "performance") || OnboardingService.HasWord(profile.Goals, "optimi")
            || OnboardingService.HasWord(profile.Uses, "gam")) preferred.Add("performance");
        if (OnboardingService.HasWord(profile.Goals, "custom")) preferred.Add("customization");
        if (OnboardingService.HasWord(profile.Goals, "secur")) preferred.Add("security");

        static int Band(JsonObject c) =>
            c.Text("ruleId") == "av.active_threat" ? 0
            : c.Text("severity") == "info" ? 3
            : c.Text("category") == "security" ? 1 : 2;

        return cards
            .OrderBy(Band)
            .ThenByDescending(c => ReportBuilder.SeverityRank(c.Text("severity")))
            .ThenBy(c => preferred.Contains(c.Text("category")) ? 0 : 1)
            .ThenBy(c => catalog.RuleOrder(c.Text("ruleId")))
            .ThenBy(c => c.Text("subject"), StringComparer.Ordinal)
            .ToList();
    }

    public JsonNode Get(string reportId) => store.Read(db => View(db, reportId, Load(db, reportId)));

    public JsonNode Respond(JsonObject p)
    {
        var key = P.IdempotencyKey(p);
        var reportId = P.Req(p, "reportId", 64);
        var expected = P.Int(p, "expectedRevision")!.Value;
        var scope = P.OneOf(p, "scope", Scopes);
        var cardId = P.Str(p, "cardId", required: false, maxLength: 64);
        var option = P.Str(p, "option", required: false, maxLength: 16);
        var text = P.Str(p, "text", required: false, maxLength: 500);
        if (option is not null && !Options.Contains(option))
            throw RpcError.Params("option", $"option must be one of: {string.Join(", ", Options)}.");
        if (scope == "card")
        {
            if (cardId is null) throw RpcError.Params("cardId", "cardId is required for scope card.");
            if ((option is null) == (text is null)) throw RpcError.Params("option", "Send exactly one of option or text.");
        }
        else if (string.IsNullOrWhiteSpace(text) || option is not null || cardId is not null)
        {
            throw RpcError.Params("text", "scope report takes text only.");
        }

        var (result, _) = store.Write(db => Idempotency.Run(db, "followup.respond", key, p, () =>
        {
            var (revision, state) = Load(db, reportId);
            if (expected != revision)
                throw new RpcError(ErrorCodes.StaleRevision, "The follow-up queue changed.", new JsonObject { ["current"] = View(db, reportId, (revision, state)) });

            if (scope == "report") Rerank(state, text!);
            else if (option == "intended") Intend(db, state, reportId, cardId!);
            else if (option == "resolved") Resolve(db, state, reportId, cardId!);
            else if (option is not null) Decide(state, cardId!, option);
            else Ask(db, state, reportId, cardId!, text!);

            return Save(db, reportId, revision, state);
        }));
        return result;
    }

    /// <summary>Most cards followup.front moves at once (the check-up keeps at most 8 per report).</summary>
    public const int MaxFront = 8;

    /// <summary>
    /// followup.front {reportId, cardIds:[≤ 8]} (design v55: "Show" on the new check-up cards chip): moves those cards, in the
    /// given order, to the front of the report's undecided queue. Unknown, repeated and already-decided IDs are ignored;
    /// nothing else changes. Returns the followup.get view (its revision moves only when the order changed).
    /// </summary>
    public JsonNode Front(JsonObject p)
    {
        var reportId = P.Req(p, "reportId", 64);
        if (p["cardIds"] is not JsonArray raw || raw.Count is 0 or > MaxFront || raw.Any(x => x is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Length is 0 or > 64))
            throw RpcError.Params("cardIds", $"cardIds must be 1 to {MaxFront} card IDs.");
        var ids = raw.Select(x => x!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToList();
        return store.Write(db =>
        {
            var (revision, state) = Load(db, reportId);
            var queue = IdList(Queue(state));
            var front = ids.Where(queue.Contains).ToList();
            var reordered = front.Concat(queue.Where(id => !front.Contains(id))).ToList();
            if (reordered.SequenceEqual(queue)) return (JsonNode)View(db, reportId, (revision, state));
            SetQueue(state, reordered);
            return Save(db, reportId, revision, state);
        });
    }

    /// <summary>finding.setDisposition: stores the disposition and takes the affected cards out of this report's queue.</summary>
    public JsonNode SetDisposition(JsonObject p)
    {
        var key = P.IdempotencyKey(p);
        var reportId = P.Req(p, "reportId", 64);
        var findingId = P.Req(p, "findingId", 64);
        var status = P.OneOf(p, "status", Dispositions.Statuses);
        var scope = P.OneOf(p, "scope", Dispositions.Scopes);
        var expiresText = P.Str(p, "expiresAt", required: false, maxLength: 40);
        if (status == "intended" && scope != "finding") throw RpcError.Params("scope", "intended applies to one finding.");
        if (status == "intended" && expiresText is not null) throw RpcError.Params("expiresAt", "intended has no expiry.");

        var (result, _) = store.Write(db => Idempotency.Run(db, "finding.setDisposition", key, p, () =>
        {
            var expiresAt = Dispositions.ParseExpiry(expiresText, status, db.Now());
            var finding = FindFinding(db, reportId, findingId);
            Dispositions.Set(db, finding, status, scope, expiresAt);

            var (revision, state) = Load(db, reportId);
            var affected = state["cards"]!.AsArray().Select(c => c!.AsObject())
                .Where(c => scope == "rule" ? c.Text("ruleId") == finding.Text("ruleId") : c.Text("findingId") == findingId)
                .Select(c => c.Text("id")).ToList();
            SetQueue(state, IdList(Queue(state)).Where(id => !affected.Contains(id)));
            foreach (var cardId in affected) SetDecision(state, cardId, status, via: "disposition");
            return Save(db, reportId, revision, state);
        }));
        return result;
    }

    /// <summary>finding.clearDisposition: removes it; the card (and any other card it hid) re-enters the queue, its card first.</summary>
    public JsonNode ClearDisposition(JsonObject p)
    {
        var key = P.IdempotencyKey(p);
        var reportId = P.Req(p, "reportId", 64);
        var findingId = P.Req(p, "findingId", 64);

        var (result, _) = store.Write(db => Idempotency.Run(db, "finding.clearDisposition", key, p, () =>
        {
            var finding = FindFinding(db, reportId, findingId);
            Dispositions.Clear(db, finding);

            var (revision, state) = Load(db, reportId);
            Reenter(db, state, findingId);
            return Save(db, reportId, revision, state);
        }));
        return result;
    }

    /// <summary>A decision that set the card aside to come back: Later in this report, or the finding's Snooze (a disposition).</summary>
    private static bool IsSnoozed(JsonNode? decision) => decision.Text("status") is "later" or "snoozed";

    /// <summary>
    /// UI review E/P: followup.snoozed {reportId} → {reportId, revision, cards: [{cardId, findingId, title, category, status, until}]}:
    /// the report's cards set aside with Later (status later, until null) or whose finding is snoozed (status snoozed, until the
    /// disposition's end, null once it has ended), in the order they were set aside.
    /// </summary>
    public JsonNode Snoozed(JsonObject p)
    {
        var reportId = P.Req(p, "reportId", 64);
        return store.Read(db =>
        {
            var (revision, state) = Load(db, reportId);
            var queue = IdList(Queue(state)).ToHashSet(StringComparer.Ordinal);
            var cards = new JsonArray();
            foreach (var d in Decisions(state).Where(d => IsSnoozed(d) && !queue.Contains(d.Text("cardId"))))
            {
                var card = Card(state, d.Text("cardId"));
                var status = d.Text("status");
                cards.Add(new JsonObject
                {
                    ["cardId"] = card.Text("id"),
                    ["findingId"] = card.Text("origin") != "ai" && card.Text("findingId") is { Length: > 0 } fid ? fid : null,
                    ["title"] = card.Text("title"), ["category"] = card.Text("category"), ["status"] = status,
                    ["until"] = status == "snoozed"
                        ? Dispositions.Active(db, card.Text("fingerprint"), card.Text("ruleId"), card.Text("severity")) is { } active && active.Text("status") == "snoozed"
                            ? active["expiresAt"]?.DeepClone() : null
                        : null,
                });
            }
            return (JsonNode)new JsonObject { ["reportId"] = reportId, ["revision"] = revision, ["cards"] = cards };
        });
    }

    /// <summary>
    /// UI review E/P: followup.unsnooze {idempotencyKey, reportId, cardId} → the followup.get view. A card put off with Later
    /// comes back to the front of the queue (as followup.respond restore); a card whose finding is snoozed has that
    /// disposition cleared and re-enters as finding.clearDisposition does (its card first). Any other card: -32013 not_snoozed.
    /// </summary>
    public JsonNode Unsnooze(JsonObject p)
    {
        var key = P.IdempotencyKey(p);
        var reportId = P.Req(p, "reportId", 64);
        var cardId = P.Req(p, "cardId", 64);
        var (result, _) = store.Write(db => Idempotency.Run(db, "followup.unsnooze", key, p, () =>
        {
            var (revision, state) = Load(db, reportId);
            var card = Card(state, cardId);
            var decision = Decisions(state).FirstOrDefault(d => d.Text("cardId") == cardId)?.AsObject();
            if (decision is null || !IsSnoozed(decision) || IdList(Queue(state)).Contains(cardId))
                throw RpcError.State("not_snoozed", "That card is not snoozed.");
            if (decision.Text("status") == "snoozed")
            {
                var findingId = card.Text("findingId");
                Dispositions.Clear(db, FindFinding(db, reportId, findingId));
                Reenter(db, state, findingId);
            }
            else
            {
                SetDecision(state, cardId, "restored", via: null);
                SetQueue(state, new[] { cardId }.Concat(IdList(Queue(state)).Where(x => x != cardId)));
            }
            return Save(db, reportId, revision, state);
        }));
        return result;
    }

    /// <summary>After a disposition is cleared: every card it hid re-enters the queue (the finding's card first), restored.</summary>
    private static void Reenter(Db db, JsonObject state, string findingId)
    {
        var cards = state["cards"]!.AsArray().Select(c => c!.AsObject()).ToList();
        var reentering = Decisions(state).Select(d => d!.AsObject())
            .Where(d => d.Text("via") == "disposition")
            .Select(d => cards.First(c => c.Text("id") == d.Text("cardId")))
            .Where(c => Dispositions.Active(db, c.Text("fingerprint"), c.Text("ruleId"), c.Text("severity")) is null)
            .OrderBy(c => c.Text("findingId") == findingId ? 0 : 1)
            .Select(c => c.Text("id")).ToList();
        // Design v96: a card that comes back from "resolved" is a plain card: its fix attempt ends and its opinion and note go
        // (as fix.dismiss), so Resolved is not offered again until the AI looks again. An attempt still in progress is kept.
        var wasResolved = Decisions(state).Where(d => d.Text("via") == "disposition" && d.Text("status") == Dispositions.Resolved)
            .Select(d => d.Text("cardId")).ToHashSet();
        foreach (var cardId in reentering.Where(wasResolved.Contains))
        {
            if (FixAttempts.Current(db, cardId) is { } attempt && !FixAttempts.Active(db, cardId) && FixAttempts.CheckRequestOf(db, attempt.Id) is null)
                FixAttempts.Dismiss(db, attempt);
            var card = cards.First(c => c.Text("id") == cardId);
            foreach (var field in new[] { "note", "noteBy", "noteTaskId", "noteTainted" }) card.Remove(field);
        }
        foreach (var cardId in reentering) SetDecision(state, cardId, "restored", via: null);
        var queue = IdList(Queue(state));
        SetQueue(state, reentering.Concat(queue.Where(id => !reentering.Contains(id))));
    }

    private static JsonObject FindFinding(Db db, string reportId, string findingId) =>
        ReportService.Load(db, reportId)["findings"]!.AsArray().FirstOrDefault(f => f.Text("id") == findingId)?.AsObject()
        ?? throw RpcError.NotFound("finding", findingId);

    /// <summary>
    /// M4: a verified change (or a manual task verified by re-scan) closes the finding's card: decision "verified",
    /// linked to its operation and whether it can be undone. The card leaves the queue; review state only.
    /// </summary>
    internal static void MarkVerified(Db db, string reportId, string findingId, string? operationId, bool undoAvailable) =>
        MarkVerifiedWhere(db, reportId, c => c.Text("findingId") == findingId, operationId, undoAvailable);

    /// <summary>m9 §17.3: a verified, not reduced fix of a card-bound plan closes that card (report, AI-added or check-up).</summary>
    internal static void MarkVerifiedCard(Db db, string reportId, string cardId, string operationId, bool undoAvailable) =>
        MarkVerifiedWhere(db, reportId, c => c.Text("id") == cardId, operationId, undoAvailable);

    private static void MarkVerifiedWhere(Db db, string reportId, Func<JsonNode?, bool> match, string? operationId, bool undoAvailable)
    {
        if (db.Scalar("SELECT 1 FROM followups WHERE report_id = $r", ("$r", reportId)) is null) return;
        var (revision, state) = Load(db, reportId);
        var card = state["cards"]!.AsArray().FirstOrDefault(match)?.AsObject();
        if (card is null) return;
        var cardId = card.Text("id");
        SetDecision(state, cardId, "verified", via: operationId is null ? "rescan" : "action");
        var decision = Decisions(state).First(d => d.Text("cardId") == cardId)!.AsObject();
        decision["operationId"] = operationId;
        decision["undoAvailable"] = operationId is null ? null : undoAvailable;
        SetQueue(state, IdList(Queue(state)).Where(id => id != cardId));
        Save(db, reportId, revision, state);
    }

    /// <summary>The card's catalog action parameters for a finding (M4 preview from a card), or null.</summary>
    /// <summary>Whether the finding's card has a non-blank guide line (design v60: a guided task with no Windows page).</summary>
    internal static bool HasGuide(Db db, string reportId, string findingId)
    {
        if (db.Scalar("SELECT state FROM followups WHERE report_id = $r", ("$r", reportId)) is not string text) return false;
        var card = (Json.Parse(text)?["cards"] as JsonArray)?.FirstOrDefault(c => c.Text("findingId") == findingId);
        return card?["guide"] is JsonArray lines
            && lines.Any(l => l is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s));
    }

    /// <summary>m9 §20.2: a card's linked change and the changes that usually fit it (by card id), or (null, []).</summary>
    internal static (string? ActionId, IReadOnlyList<string> Suggests) CardHints(Db db, string reportId, string cardId)
    {
        if (db.Scalar("SELECT state FROM followups WHERE report_id = $r", ("$r", reportId)) is not string text) return (null, []);
        var card = (Json.Parse(text)?["cards"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c => c.Text("id") == cardId);
        return (card?["actionId"]?.GetValue<string>(), card?["suggests"] is JsonArray s ? Json.Strings(s) : []);
    }

    internal static (string? ActionId, JsonObject? Parameters) CardAction(Db db, string reportId, string findingId)
    {
        if (db.Scalar("SELECT state FROM followups WHERE report_id = $r", ("$r", reportId)) is not string text) return (null, null);
        var card = (Json.Parse(text)?["cards"] as JsonArray)?.FirstOrDefault(c => c.Text("findingId") == findingId);
        return (card?["actionId"]?.GetValue<string>(), card?["actionParameters"]?.DeepClone() as JsonObject);
    }


    // ---------------------------------------------------------------- M5: the deck as the AI sees and improves it

    /// <summary>The title get_cards shows for an AI card whose own title is withheld from the asking task.</summary>
    public const string AiTitleFallback = "A suggestion from the assistant";

    /// <summary>AI cards a task may add to a deck (m5-chat §5).</summary>
    public const int MaxAiCards = 5;

    /// <summary>
    /// get_cards: the deck in the order the user sees it (queued cards first, then decided ones), each with a status
    /// open | done | ignored | later | intended, its origin and AI note. Titles of report cards follow the names
    /// rule (generic phrase unless names are shared); card text and options never leave. AI titles and notes written by
    /// another task reach a task without share.names only when that task did not share names either. Any AI text that
    /// fails the sensitive-string check is withheld for every reader (the note is left out, the title is <see cref="AiTitleFallback"/>). Null when the
    /// report has no deck.
    /// </summary>
    internal static JsonArray? AgentCards(Db db, string reportId, bool shareNames, string? taskId) => AgentCards(db, reportId, shareNames, taskId, out _);

    /// <summary>
    /// <see cref="AgentCards(Db, string, bool, string?)"/>, also saying whether any AI text it lets through came from a
    /// web-tainted writer (m9 §5.5: the writer's mark stored at write time; an AI title or note without a mark, written
    /// before marks existed, counts as tainted). The caller marks the reading task when it releases the list.
    /// </summary>
    internal static JsonArray? AgentCards(Db db, string reportId, bool shareNames, string? taskId, out bool webTainted)
    {
        webTainted = false;
        if (db.Scalar("SELECT 1 FROM followups WHERE report_id = $r", ("$r", reportId)) is null) return null;
        var (_, state) = Load(db, reportId);
        var queue = IdList(Queue(state));
        var decided = Decisions(state).Select(d => (Id: d.Text("cardId"), Status: d.Text("status"))).Where(d => !queue.Contains(d.Id)).ToList();
        var listed = queue.Select(id => (Id: id, Status: "open")).Concat(decided).ToList();
        var seen = listed.Select(x => x.Id).ToHashSet();
        listed.AddRange(state["cards"]!.AsArray().Select(c => c.Text("id")).Where(id => !seen.Contains(id)).Select(id => (Id: id, Status: "open")));
        // Free text a model wrote leaves as is for the task that wrote it or one that shares names. To another task it
        // leaves only when its writer never saw names (everSharedNames, m9 §1.2) and it passes the sensitive-string check.
        var writerShared = new Dictionary<string, bool>();
        bool WriterSharedNames(string? from)
        {
            if (from is null) return false;
            if (writerShared.TryGetValue(from, out var known)) return known;
            var shared = true; // an unknown or unreadable writer counts as one that saw names
            if (db.Scalar("SELECT body FROM agent_tasks WHERE task_id = $t", ("$t", from)) is string body)
            {
                try { shared = Json.Parse(body) is not JsonObject writer || Agent.AgentService.EverSharedNames(writer); } // the sticky mark (m9 §1.2)
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException) { }
            }
            return writerShared[from] = shared;
        }
        string? AiText(string text, string? from)
        {
            if (Agent.Sanitize.LooksSensitive(text)) return null; // a path, address or credential never leaves, whoever wrote it
            if (shareNames || (from is not null && from == taskId)) return Agent.AgentService.Clean(text);
            return WriterSharedNames(from) ? null : Agent.AgentService.Clean(text);
        }
        var tainted = false;
        string AiTitle(JsonObject card)
        {
            // m9 §6.8: a check-up card was written from real names and versions by a web-tainted run (no task): it reads
            // like an AI card from a writer that saw names, so a task without share.names gets the fallback title.
            if (card["checkup"] is JsonObject && !shareNames) return AiTitleFallback;
            if (AiText(card.Text("title"), card["aiTaskId"]?.GetValue<string>()) is not { } shown) return AiTitleFallback;
            if (Tainted(card["aiTainted"])) tainted = true;
            return shown;
        }
        var cards = new JsonArray();
        foreach (var (id, status) in listed)
        {
            var card = state["cards"]!.AsArray().FirstOrDefault(c => c.Text("id") == id)?.AsObject();
            if (card is null) continue;
            var ai = card.Text("origin") == "ai";
            var view = new JsonObject
            {
                ["cardId"] = id,
                ["findingId"] = card["findingId"]?.GetValue<string>() is { Length: > 0 } f ? f : null,
                ["title"] = ai ? AiTitle(card) : Agent.FindingTitles.For(card.Text("ruleId"), card.Text("category"), card.Text("title"), shareNames),
                ["category"] = card.Text("category"),
                ["status"] = status switch
                {
                    "ignored" or "declined" => "ignored", "done" or "verified" => "done", "intended" => "intended", Dispositions.Resolved => "resolved",
                    "snoozed" or "later" => "later", _ => "open",
                },
                ["origin"] = ai ? "ai" : "report",
            };
            if (card["note"]?.GetValue<string>() is { Length: > 0 } note && AiText(note, card["noteTaskId"]?.GetValue<string>()) is { } shown)
            {
                view["note"] = shown; // withheld: no note
                if (Tainted(card["noteTainted"])) webTainted = true;
            }
            cards.Add(view);
        }
        if (tainted) webTainted = true;
        return cards;
    }

    /// <summary>A writer's web-taint mark on an AI artefact; missing (unknown provenance) counts as tainted.</summary>
    private static bool Tainted(JsonNode? mark) => mark is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;

    /// <summary>True when the card is an AI card whose writer was web-tainted (or unmarked): its title is web-derived text.</summary>
    internal static bool AiTitleTainted(Db db, string reportId, string cardId)
    {
        if (db.Scalar("SELECT 1 FROM followups WHERE report_id = $r", ("$r", reportId)) is null) return false;
        var card = Load(db, reportId).State["cards"]!.AsArray().FirstOrDefault(c => c.Text("id") == cardId);
        return card?["origin"]?.GetValue<string>() == "ai" && Tainted(card["aiTainted"]);
    }

    /// <summary>note_card: sets the card's AI note (one per card; a later note replaces it). False when the card is not in the deck.</summary>
    internal static bool NoteCard(Db db, string reportId, string cardId, string text, string taskId, string by, bool writerTainted = true)
    {
        if (db.Scalar("SELECT 1 FROM followups WHERE report_id = $r", ("$r", reportId)) is null) return false;
        var (revision, state) = Load(db, reportId);
        var card = state["cards"]!.AsArray().FirstOrDefault(c => c.Text("id") == cardId)?.AsObject();
        if (card is null) return false;
        card["note"] = text;
        card["noteBy"] = by;
        card["noteTaskId"] = taskId;
        card["noteTainted"] = writerTainted; // m9 §5.5: the writer's web-taint mark at write time
        Save(db, reportId, revision, state);
        return true;
    }

    /// <summary>add_card: appends an origin "ai" card (no action) to the end of the queue. Null when the task already added <see cref="MaxAiCards"/>.</summary>
    internal static string? AddAiCard(Db db, string reportId, string taskId, string title, string why, string category,
        IReadOnlyList<string> findingIds, IReadOnlyList<string> evidenceIds, string by, bool writerTainted = true, JsonObject? found = null)
    {
        if (db.Scalar("SELECT 1 FROM followups WHERE report_id = $r", ("$r", reportId)) is null) return null;
        var (revision, state) = Load(db, reportId);
        var cards = state["cards"]!.AsArray();
        var mine = cards.Count(c => c.Text("aiTaskId") == taskId);
        if (mine >= MaxAiCards) return null;
        var cardId = "card-" + Ids.Hash16(reportId, "ai", taskId, mine.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cards.Add(new JsonObject
        {
            ["id"] = cardId, ["findingId"] = findingIds.Count > 0 ? findingIds[0] : null, ["category"] = category,
            ["title"] = title, ["text"] = why, ["why"] = why, ["evidenceIds"] = Json.Array(evidenceIds), ["options"] = Json.Array(["Ask about this", "Ignore"]),
            ["guide"] = null, ["preview"] = null, ["actionId"] = null, ["settingsUri"] = null,
            ["origin"] = "ai", ["findingIds"] = Json.Array(findingIds), ["addedBy"] = by,
            ["aiTaskId"] = taskId, ["ruleId"] = "", ["fingerprint"] = "", ["severity"] = "info", ["subject"] = "",
            ["aiTainted"] = writerTainted, // m9 §5.5: the writer's web-taint mark at write time
            ["found"] = found?.DeepClone(), // m9 §21 phase 6: sources hold references only; the view resolves them
        });
        SetQueue(state, IdList(Queue(state)).Append(cardId));
        Save(db, reportId, revision, state);
        return cardId;
    }

    /// <summary>m9 §21 phase 6: the AI's explanation on a card (one per card; a later one replaces it). False when the card is not in the deck.</summary>
    internal static bool SetExplanation(Db db, string reportId, string cardId, JsonObject explanation, string by, string taskId, bool writerTainted) =>
        SetAiPart(db, reportId, cardId, "explanation", explanation, by, taskId, writerTainted, clearRecheck: false);

    /// <summary>m9 §21 phase 6: the AI's how-to guide on a card (a later one replaces it and clears the last Check again opinion).</summary>
    internal static bool SetGuide(Db db, string reportId, string cardId, JsonObject guide, string by, string taskId, bool writerTainted) =>
        SetAiPart(db, reportId, cardId, "aiGuide", guide, by, taskId, writerTainted, clearRecheck: true);

    private static bool SetAiPart(Db db, string reportId, string cardId, string key, JsonObject part, string by, string taskId, bool writerTainted, bool clearRecheck)
    {
        if (db.Scalar("SELECT 1 FROM followups WHERE report_id = $r", ("$r", reportId)) is null) return false;
        var (revision, state) = Load(db, reportId);
        var card = state["cards"]!.AsArray().FirstOrDefault(c => c.Text("id") == cardId)?.AsObject();
        if (card is null) return false;
        var stored = (JsonObject)part.DeepClone();
        stored["by"] = by;
        stored["at"] = db.Now();
        stored["taskId"] = taskId; // internal: removed from every view
        stored["tainted"] = writerTainted; // m9 §5.5: the writer's web-taint mark at write time (internal)
        card[key] = stored;
        if (clearRecheck) card.Remove("recheck");
        Save(db, reportId, revision, state);
        return true;
    }

    /// <summary>
    /// m9 §21 phase 6: the AI's opinion after Check again on a guide (looks_fixed | still_happening, with who and when). It
    /// changes no status: not the card's, not its fix attempt's. False when the card is not in the deck.
    /// </summary>
    internal static bool SetRecheck(Db db, string reportId, string cardId, string outcome, string by)
    {
        if (db.Scalar("SELECT 1 FROM followups WHERE report_id = $r", ("$r", reportId)) is null) return false;
        var (revision, state) = Load(db, reportId);
        var card = state["cards"]!.AsArray().FirstOrDefault(c => c.Text("id") == cardId)?.AsObject();
        if (card is null) return false;
        card["recheck"] = new JsonObject { ["outcome"] = outcome, ["by"] = by, ["at"] = db.Now() };
        Save(db, reportId, revision, state);
        return true;
    }

    /// <summary>The longest command or reading output a source shows in the card (the full output stays in the task's trail).</summary>
    internal const int MaxSourceOutputChars = 16 * 1024;

    /// <summary>
    /// m9 §21 phase 6: a card's found block for the renderer. Each source is resolved now from Optimus's own copy for the task
    /// that added the card: a command (its exact text and the filtered output the AI got; an administrator read's item too),
    /// a diagnostic (its evidence lines) or evidence (Open in report by id). A reference that no longer resolves is left out.
    /// §21 review D7: each source's kind comes from the host's own record (command, reading, scan); a kind the AI sent is ignored.
    /// </summary>
    private static JsonObject? FoundView(Db db, JsonObject stored)
    {
        if (stored["found"] is not JsonObject f) return null;
        var view = (JsonObject)f.DeepClone();
        view["by"] = stored["addedBy"]?.DeepClone();
        var taskId = stored["aiTaskId"]?.GetValue<string>();
        if (view["sources"] is not JsonArray sources) return view;
        static string Cap(string s) => s.Length <= MaxSourceOutputChars ? s : s[..(s.LastIndexOf('\n', MaxSourceOutputChars - 1) is var i and > 0 ? i : MaxSourceOutputChars)];
        var shown = new JsonArray();
        foreach (var s in sources.OfType<JsonObject>())
        {
            var label = s.Text("label");
            if (s["evidenceId"] is JsonValue e)
            {
                shown.Add(new JsonObject { ["kind"] = "scan", ["label"] = label, ["evidenceId"] = e.GetValue<string>() });
                continue;
            }
            if (taskId is null) continue;
            JsonObject? item = null;
            var kind = "command";
            if (s["commandId"] is JsonValue c)
                item = db.Query("SELECT body FROM agent_commands WHERE command_id = $c AND task_id = $t", r => Json.Parse(r.GetString(0)) as JsonObject, ("$c", c.GetValue<string>()), ("$t", taskId)).FirstOrDefault();
            else if (s["operationId"] is JsonValue o)
            {
                var opId = o.GetValue<string>();
                // An administrator read: its trail item. A diagnostic: the display lines of its evidence.
                var trailId = db.Scalar("SELECT i.trail_id FROM admin_read_items i JOIN agent_operations p ON p.operation_id = i.operation_id WHERE i.operation_id = $o AND p.task_id = $t",
                    ("$o", opId), ("$t", taskId)) as string;
                if (trailId is not null)
                    item = db.Query("SELECT body FROM agent_commands WHERE command_id = $c AND task_id = $t", r => Json.Parse(r.GetString(0)) as JsonObject, ("$c", trailId), ("$t", taskId)).FirstOrDefault();
                else if (db.Scalar("SELECT result FROM agent_operations WHERE operation_id = $o AND task_id = $t", ("$o", opId), ("$t", taskId)) is string result
                    && Json.Parse(result) is JsonObject meta)
                {
                    var ids = Json.Strings(meta["evidenceIds"]);
                    var lines = db.Query("SELECT evidence_id, body FROM agent_evidence WHERE task_id = $t", r => (Id: r.GetString(0), Body: Json.Parse(r.GetString(1)) as JsonObject), ("$t", taskId))
                        .Where(x => ids.Contains(x.Id)).OrderBy(x => ids.IndexOf(x.Id)).Select(x => x.Body?["display"]?.GetValue<string>()).OfType<string>();
                    shown.Add(new JsonObject { ["kind"] = "reading", ["label"] = label, ["output"] = Cap(string.Join("\n", lines)) });
                    continue;
                }
                else if (db.Scalar("SELECT 1 FROM agent_operations WHERE operation_id = $o AND task_id = $t", ("$o", opId), ("$t", taskId)) is not null)
                {
                    shown.Add(new JsonObject { ["kind"] = "reading", ["label"] = label });
                    continue;
                }
            }
            if (item is null) continue;
            var src = new JsonObject { ["kind"] = kind, ["label"] = label, ["command"] = item.Text("command") };
            if (item.Text("state") is not "running") src["output"] = Cap(item["output"]?.GetValue<string>() ?? "");
            shown.Add(src);
        }
        if (shown.Count > 0) view["sources"] = shown; else view.Remove("sources");
        return view;
    }

    /// <summary>m9 §21 phase 6: an explanation or guide for the renderer: its content and who wrote it (never the task or its mark).</summary>
    private static JsonObject? AiPartView(JsonNode? part, JsonNode? recheck = null)
    {
        if (part is not JsonObject p) return null;
        var view = (JsonObject)p.DeepClone();
        view.Remove("taskId");
        view.Remove("tainted");
        if (recheck is JsonObject r) view["recheck"] = r.DeepClone();
        return view;
    }
    /// <summary>
    /// m9 §6.8: stores one check-up result as an origin "ai" card with no action, marked web-tainted, after the report's
    /// own cards. A card with the same <paramref name="key"/> (area, entry name, kind) on this report is replaced in
    /// place (its place in the deck and any decision stay); a new one is refused once the report holds
    /// <paramref name="maxCards"/> check-up cards. Returns the card ID, or null when nothing was stored.
    /// </summary>
    internal static string? UpsertCheckupCard(Db db, string reportId, string key, string kind, string title, string what, string category,
        JsonArray sources, string by, int maxCards, string checkedAt)
    {
        if (db.Scalar("SELECT 1 FROM followups WHERE report_id = $r", ("$r", reportId)) is null) return null;
        var (revision, state) = Load(db, reportId);
        var cards = state["cards"]!.AsArray();
        var card = cards.OfType<JsonObject>().FirstOrDefault(c => c["checkupKey"]?.GetValue<string>() == key);
        if (card is null)
        {
            if (cards.Count(c => c?["checkup"] is JsonObject) >= maxCards) return null;
            card = new JsonObject
            {
                ["id"] = "card-" + Ids.Hash16(reportId, "checkup", key), ["findingId"] = null, ["evidenceIds"] = new JsonArray(),
                ["options"] = Json.Array(["Ask about this", "Ignore"]), ["guide"] = null, ["preview"] = null, ["actionId"] = null, ["settingsUri"] = null,
                ["origin"] = "ai", ["findingIds"] = new JsonArray(), ["aiTaskId"] = null, ["checkupKey"] = key,
                ["ruleId"] = "", ["fingerprint"] = "", ["severity"] = "info", ["subject"] = "",
            };
            cards.Add(card);
            SetQueue(state, IdList(Queue(state)).Append(card.Text("id")));
        }
        card["category"] = category;
        card["title"] = title;
        card["text"] = what;
        card["why"] = what;
        card["checkup"] = new JsonObject { ["kind"] = kind, ["sources"] = sources.DeepClone(), ["checkedAt"] = checkedAt }; // when it was found (a replacement: found again)
        card["addedBy"] = by;
        card["aiTainted"] = true; // m9 §5.5/§6.8: web-derived, always
        Save(db, reportId, revision, state);
        return card.Text("id");
    }

    /// <summary>m9 §6.8 read side: the report's check-up card IDs in deck order (queued, then decided, then the rest).</summary>
    internal static JsonArray CheckupCardIds(Db db, string reportId)
    {
        if (db.Scalar("SELECT 1 FROM followups WHERE report_id = $r", ("$r", reportId)) is null) return [];
        var (_, state) = Load(db, reportId);
        var checkup = state["cards"]!.AsArray().OfType<JsonObject>().Where(c => c["checkup"] is JsonObject).Select(c => c.Text("id")).ToHashSet(StringComparer.Ordinal);
        var order = IdList(Queue(state)).Concat(Decisions(state).Select(d => d.Text("cardId"))).Concat(checkup).Distinct().Where(checkup.Contains);
        return Json.Array(order.ToList());
    }

    private static JsonObject Save(Db db, string reportId, long revision, JsonObject state)
    {
        db.Exec("UPDATE followups SET revision = $v, state = $s WHERE report_id = $r",
            ("$v", revision + 1), ("$s", Json.Write(state)), ("$r", reportId));
        return View(db, reportId, (revision + 1, state));
    }

    private static (long Revision, JsonObject State) Load(Db db, string reportId)
    {
        var row = db.Query("SELECT revision, state FROM followups WHERE report_id = $r", r => (r.GetInt64(0), r.GetString(1)), ("$r", reportId)).FirstOrDefault();
        if (row.Item2 is null) throw RpcError.NotFound("report", reportId);
        try
        {
            if (Json.Parse(row.Item2) is JsonObject s && s["cards"] is JsonArray && s["queue"] is JsonArray && s["decisions"] is JsonArray && s["replies"] is JsonObject)
                return (row.Item1, s);
        }
        catch (System.Text.Json.JsonException) { }
        throw RpcError.Corrupt("followup", reportId);
    }

    private static JsonArray Queue(JsonObject state) => state["queue"]!.AsArray();
    private static JsonArray Decisions(JsonObject state) => state["decisions"]!.AsArray();

    private static JsonObject Card(JsonObject state, string cardId) =>
        state["cards"]!.AsArray().FirstOrDefault(c => c!["id"]!.GetValue<string>() == cardId)?.AsObject()
        ?? throw RpcError.NotFound("card", cardId);

    private static List<string> IdList(JsonArray a) => a.Select(x => x!.GetValue<string>()).ToList();

    private static void SetQueue(JsonObject state, IEnumerable<string> ids) => state["queue"] = Json.Array(ids.ToList());

    private static void SetDecision(JsonObject state, string cardId, string status, string? via)
    {
        var existing = Decisions(state).FirstOrDefault(d => d.Text("cardId") == cardId)?.AsObject();
        if (existing is null) Decisions(state).Add(existing = new JsonObject { ["cardId"] = cardId });
        existing["status"] = status;
        existing.Remove("carried"); // decided in this report
        if (via is null) existing.Remove("via"); else existing["via"] = via;
    }

    /// <summary>followup.respond option "intended": the same cross-scan disposition finding.setDisposition records.</summary>
    private static void Intend(Db db, JsonObject state, string reportId, string cardId)
    {
        var card = Card(state, cardId);
        if (!IdList(Queue(state)).Take(VisibleCards).Contains(cardId))
            throw RpcError.State("card_not_visible", "That card is not one of the visible cards.");
        Dispositions.Set(db, FindFinding(db, reportId, card.Text("findingId")), "intended", "finding", null);
        SetQueue(state, IdList(Queue(state)).Where(x => x != cardId));
        SetDecision(state, cardId, "intended", via: "disposition");
    }

    /// <summary>Highest severity: a security finding of it is never Resolved (m9 §20.4).</summary>
    private static readonly string HighestSeverity = ReportBuilder.Severities[^1];

    /// <summary>CheckResolve's marker for a card whose finding is not in the report (its message is the finding ID).</summary>
    private const string NotFound = "not_found";

    /// <summary>
    /// m9 §20.4 followup.respond option "resolved": the user accepts the AI's conclusion (the opinion nothing_to_fix on the
    /// card's current fix attempt; none → -32013 no_opinion). A card without a finding (AI-added, check-up) just leaves, as
    /// Ignore does. A report card's finding gets the cross-scan disposition resolved (finding scope, no expiry, ends on a
    /// severity rise, by = the AI's label) unless the host treats it as a threat (-32013 threat) or it is a security finding
    /// of the highest severity (-32013 highest_severity): a misled AI must not get a real problem hidden for good.
    /// </summary>
    private static void Resolve(Db db, JsonObject state, string reportId, string cardId)
    {
        var card = Card(state, cardId);
        if (!IdList(Queue(state)).Take(VisibleCards).Contains(cardId))
            throw RpcError.State("card_not_visible", "That card is not one of the visible cards.");
        JsonObject? report = null;
        var check = CheckResolve(db, card, () => report ??= ReportService.Load(db, reportId));
        if (check.Refusal is { } refusal)
            throw refusal.Reason == NotFound ? RpcError.NotFound("finding", refusal.Message) : RpcError.State(refusal.Reason, refusal.Message);
        if (check.Finding is not { } finding)
        {
            Decide(state, cardId, "ignore"); // a card without a finding just leaves
            return;
        }
        Dispositions.Set(db, finding, Dispositions.Resolved, "finding", null, check.By);
        SetQueue(state, IdList(Queue(state)).Where(x => x != cardId));
        SetDecision(state, cardId, Dispositions.Resolved, via: "disposition");
    }

    /// <summary>
    /// Whether the card may be marked resolved (m9 §20.4), read without writing: the refusal (reason, message) or null; the
    /// finding to dispose (null: a card without a finding, which just leaves); who concluded it (the opinion's by).
    /// </summary>
    private static ((string Reason, string Message)? Refusal, JsonObject? Finding, string? By) CheckResolve(Db db, JsonObject card, Func<JsonObject> report)
    {
        var opinion = FixAttempts.Current(db, card.Text("id"))?.Opinion;
        if (opinion?["outcome"]?.GetValue<string>() != "nothing_to_fix")
            return (("no_opinion", "Resolved needs the AI's conclusion that there is nothing to fix on this card."), null, null);
        var by = opinion["by"]?.GetValue<string>();
        var findingId = card.Text("findingId");
        // Every finding the card refers to (findingId and findingIds) is vetoed first, AI-added cards included: an AI card
        // pointing at a threat must not leave as "resolved" either. Only a card with no finding reference just leaves.
        var refs = (findingId.Length > 0 ? [findingId] : Array.Empty<string>()).Concat(Json.Strings(card["findingIds"])).Where(x => x.Length > 0).Distinct().ToList();
        JsonObject? first = null;
        foreach (var id in refs)
        {
            var finding = report()["findings"]!.AsArray().FirstOrDefault(f => f.Text("id") == id)?.AsObject();
            if (finding is null) return ((NotFound, id), null, by);
            if (Agent.ResearchPolicy.IsThreat(report(), finding))
                return (("threat", "A threat cannot be marked resolved."), finding, by);
            if (finding.Text("category") == "security" && finding.Text("severity") == HighestSeverity)
                return (("highest_severity", "A security finding of the highest severity cannot be marked resolved."), finding, by);
            if (id == findingId) first = finding;
        }
        if (card.Text("origin") == "ai" || findingId.Length == 0) return (null, null, by);
        return (null, first, by);
    }

    private static void Decide(JsonObject state, string cardId, string option)
    {
        Card(state, cardId);
        var queue = IdList(Queue(state));
        var existing = Decisions(state).FirstOrDefault(d => d.Text("cardId") == cardId)?.AsObject();

        if (option == "restore")
        {
            // A card ignored or put off ("later") in this report comes back to the front; cross-scan ones use clearDisposition.
            if (existing?["status"]?.GetValue<string>() is not ("ignored" or "later") || existing.Text("via") == "disposition")
                throw RpcError.State("not_ignored", "Only a card ignored or put off in this report can be restored here.");
            existing["status"] = "restored";
            SetQueue(state, new[] { cardId }.Concat(queue.Where(x => x != cardId)));
            return;
        }

        if (!queue.Take(VisibleCards).Contains(cardId))
            throw RpcError.State("card_not_visible", "That card is not the visible card.");

        // "later" leaves the deck for this report (decision "later", restorable); the next scan builds a fresh deck, so it returns there.
        SetDecision(state, cardId, option switch { "ignore" => "ignored", "decline" => "declined", "later" => "later", _ => "done" }, via: null);
        SetQueue(state, queue.Where(x => x != cardId));
    }

    /// <summary>Report-wide reply: pending cards in the focused categories move to the front, current order kept.</summary>
    private void Rerank(JsonObject state, string text)
    {
        var cats = fixture.FocusCategories(text);
        var queue = IdList(Queue(state));
        var cards = state["cards"]!.AsArray().Select(c => c!.AsObject()).ToList();
        var focused = cards.Any(c => c["key"] is not null)
            ? cards.Where(c => cats.Contains(c.Text("category"))).Select(c => c.Text("id")).Where(queue.Contains).ToList() // M1: catalog order
            : queue.Where(id => cats.Contains(Card(state, id).Text("category"))).ToList();
        SetQueue(state, focused.Concat(queue.Where(x => !focused.Contains(x))));
    }

    /// <summary>A card question gets the first matching fixture template (fixture cards) or "From the report: {display}".</summary>
    private void Ask(Db db, JsonObject state, string reportId, string cardId, string text)
    {
        var card = Card(state, cardId);
        var queue = IdList(Queue(state));
        if (!queue.Take(VisibleCards).Contains(cardId))
            throw RpcError.State("card_not_visible", "That card is not the visible card.");

        var key = card["key"]?.GetValue<string>();
        var evidenceIds = Json.Strings(card["evidenceIds"]);
        var report = ReportService.Load(db, reportId);
        var display = report["evidence"]!.AsArray().FirstOrDefault(e => e.Text("id") == evidenceIds.FirstOrDefault())?["display"]?.GetValue<string>() ?? "";
        var template = key is null ? "From the report: {display}"
            : fixture.AskTemplates.First(t => (t.Card == key || t.Card == "*") && t.Pattern.IsMatch(text)).Reply;
        state["replies"]![cardId] = new JsonObject
        {
            ["question"] = text,
            ["text"] = template.Replace("{display}", display, StringComparison.Ordinal),
            ["evidenceIds"] = Json.Array(evidenceIds),
        };
    }

    /// <summary>
    /// m9 §20.3: whether a card asks the user a question (the UI offers Yes and No). A report card asks in its text; an
    /// AI-added or check-up card in its title or its reason (why, else text).
    /// </summary>
    internal static bool IsQuestion(JsonObject card) =>
        card["origin"]?.GetValue<string>() == "ai"
            ? EndsInQuestion(card["title"]?.GetValue<string>()) || EndsInQuestion(card["why"]?.GetValue<string>() ?? card["text"]?.GetValue<string>())
            : EndsInQuestion(card["text"]?.GetValue<string>());

    /// <summary>Question marks of any script: ASCII, full-width, small and vertical forms, Arabic, Greek, Ethiopic, reversed, interrobangs, the emoji.</summary>
    private const string QuestionMarks = "?？﹖︖؟;፧⸮‽⁇⁈⁉❓❔";

    /// <summary>
    /// m9 §20.3: true when the text's last meaningful character is a question mark. Trailing whitespace, exclamation marks, quotes (straight,
    /// curly, guillemets), closing brackets of any script, invisible format characters and combining marks (an emoji's
    /// variation selector) are skipped first; the mark may be
    /// any script's (<see cref="QuestionMarks"/>). Null, empty or only those characters: false.
    /// </summary>
    internal static bool EndsInQuestion(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch) || ch is '"' or '\'' or '`' or '!' or '！') continue; // "?!" still asks
            var cat = char.GetUnicodeCategory(ch);
            if (cat is System.Globalization.UnicodeCategory.ClosePunctuation or System.Globalization.UnicodeCategory.FinalQuotePunctuation
                or System.Globalization.UnicodeCategory.InitialQuotePunctuation or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.EnclosingMark) continue;
            return QuestionMarks.Contains(ch);
        }
        return false;
    }

    /// <summary>
    /// UI review E/P: the deck's counts. shown: the cards on screen (the queue's first three); newFromCheckup: check-up cards
    /// queued behind them that were never decided (arrived from the online check-up, not yet on screen); waiting: the other
    /// queued cards behind the shown ones; snoozed: cards set aside with Later or a finding's Snooze; reviewed: cards decided
    /// in this report (not snoozed, not hidden by an earlier decision when the deck was built); toReview (Design v113 6.2, the
    /// "n to review"): shown + waiting + snoozed. New check-up cards are not counted until +N new brings them on screen.
    /// </summary>
    internal static JsonObject Counts(JsonObject state, IReadOnlyList<string> queue)
    {
        var byId = state["cards"]!.AsArray().OfType<JsonObject>().ToDictionary(c => c.Text("id"), StringComparer.Ordinal);
        var decided = Decisions(state).OfType<JsonObject>().ToDictionary(d => d.Text("cardId"), StringComparer.Ordinal);
        var queued = queue.ToHashSet(StringComparer.Ordinal);
        var shown = Math.Min(VisibleCards, queue.Count);
        var fresh = queue.Skip(VisibleCards).Count(id => byId.TryGetValue(id, out var c) && c["checkup"] is JsonObject && !decided.ContainsKey(id));
        var off = decided.Values.Where(d => !queued.Contains(d.Text("cardId"))).ToList();
        var snoozed = off.Count(IsSnoozed);
        return new JsonObject
        {
            ["shown"] = shown,
            ["waiting"] = queue.Count - shown - fresh,
            ["newFromCheckup"] = fresh,
            ["snoozed"] = snoozed,
            ["reviewed"] = off.Count(d => !IsSnoozed(d) && d["carried"]?.GetValue<bool>() != true),
            ["toReview"] = queue.Count - fresh + snoozed,
        };
    }

    private static JsonObject View(Db db, string reportId, (long Revision, JsonObject State) loaded)
    {
        var (revision, state) = loaded;
        var cards = state["cards"]!.AsArray();
        var queue = IdList(Queue(state));
        JsonObject? report = null;
        JsonObject? CardView(string id)
        {
            var stored = Card(state, id);
            var view = (JsonObject)stored.DeepClone();
            var sourceTaskId = view["aiTaskId"]?.GetValue<string>(); // m5 §5: the task that added an AI card (its evidence lives there)
            // UI review M: Fix for me only where Optimus has a way to fix it (derived on read from the stored card, before
            // the check-up key is removed).
            view["fixRoute"] = Agent.FixRoute.Has(stored);
            foreach (var field in Internal) view.Remove(field);
            // UI review N: a check-up source's title is cleaned when read too (cards stored before the rules).
            if (view["checkup"] is JsonObject ck && ck["sources"] is JsonArray cks)
                foreach (var src in cks.OfType<JsonObject>())
                    if (src["domain"] is JsonValue dv && dv.TryGetValue<string>(out var dom) && dom.Length > 0)
                        src["title"] = Agent.ResearchPolicy.DisplayTitle(src["title"] is JsonValue tv && tv.TryGetValue<string>(out var t) ? t : null, dom);
            view["settingsUri"] ??= null;
            // M5: every card says where it came from; an AI note (plain, untrusted text) and the label of who wrote it.
            view["origin"] ??= "report";
            view["sourceTaskId"] = view.Text("origin") == "ai" ? sourceTaskId : null;
            view["note"] ??= null;
            view["noteBy"] = view["note"] is null ? null : view["noteBy"]?.DeepClone();
            view["reply"] = state["replies"]![id]?.DeepClone();
            view["fix"] = FixAttempts.Derive(db, id); // m9 §17.3: derived on read, never stored (null: no fix on this card)
            view["question"] = IsQuestion(view); // m9 §20.3: derived on read from the card's own text
            // m9 §20.4: the card offers Resolved (the AI concluded nothing_to_fix and the host does not veto it).
            view["resolvable"] = CheckResolve(db, stored, () => report ??= ReportService.Load(db, reportId)).Refusal is null;
            // m9 §21 phase 6: what the AI found (sources from Optimus's own copy), its explanation and its guide (with the
            // last Check again opinion, which changes no status). Absent: null.
            view["found"] = FoundView(db, stored);
            view["explanation"] = AiPartView(stored["explanation"]);
            view["aiGuide"] = AiPartView(stored["aiGuide"], stored["recheck"]);
            view.Remove("recheck");
            return view;
        }
        var card = queue.Count > 0 ? CardView(queue[0]) : null;
        // v1.4: the next ≤ 2 queued cards; respond and dispositions accept any of the three.
        var upcoming = new JsonArray(queue.Skip(1).Take(VisibleCards - 1).Select(id => (JsonNode?)CardView(id)).ToArray());
        var counts = Counts(state, queue);
        return new JsonObject
        {
            ["reportId"] = reportId,
            ["revision"] = revision,
            ["total"] = cards.Count,
            ["pendingCount"] = queue.Count,
            ["counts"] = counts,
            // UI review E/P: the first shown card's number and the total its "n / N" counts to (cards reviewed in this
            // report, shown and waiting; snoozed and new check-up cards are not in it, so it holds still while they arrive).
            ["position"] = new JsonObject
            {
                ["first"] = counts["reviewed"]!.GetValue<int>() + 1,
                ["total"] = counts["reviewed"]!.GetValue<int>() + counts["shown"]!.GetValue<int>() + counts["waiting"]!.GetValue<int>(),
            },
            ["card"] = card,
            ["upcoming"] = upcoming,
            ["decisions"] = new JsonArray(Decisions(state).Select(d => (JsonNode?)new JsonObject
            {
                ["cardId"] = d.Text("cardId"),
                // An AI card is not a finding's card: its decision has no finding, so Restore goes through followup.respond.
                ["findingId"] = Card(state, d.Text("cardId")) is var dc && dc.Text("origin") != "ai" && dc.Text("findingId") is { Length: > 0 } fid ? fid : null,
                ["status"] = d.Text("status"),
                ["title"] = Card(state, d.Text("cardId")).Text("title"),
                ["operationId"] = d!["operationId"]?.DeepClone(),
                ["undo"] = d!["undoAvailable"] is null ? null : new JsonObject { ["available"] = d["undoAvailable"]!.DeepClone() },
            }).ToArray()),
        };
    }
}
