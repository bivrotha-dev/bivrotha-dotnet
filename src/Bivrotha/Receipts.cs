// Typed answers of the write routes (the edge OpenAPI schema Receipts), of ?wait=processed and of
// POST /v1/alias/batch. Hand-written; the routes file is generated.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Bivrotha
{
    static class J
    {
        internal static int Int(JsonElement j, string n) =>
            j.ValueKind == JsonValueKind.Object && j.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

        internal static string? Str(JsonElement j, string n) =>
            j.ValueKind == JsonValueKind.Object && j.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        internal static bool? Bool(JsonElement j, string n) =>
            j.ValueKind == JsonValueKind.Object && j.TryGetProperty(n, out var v) &&
            (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : (bool?)null;

        internal static JsonElement? Obj(JsonElement j, string n) =>
            j.ValueKind == JsonValueKind.Object && j.TryGetProperty(n, out var v) && v.ValueKind != JsonValueKind.Null ? v.Clone() : (JsonElement?)null;
    }

    /// <summary>The nine counters of a 202; every one is always present.</summary>
    public class ReceiptCounters
    {
        public int Accepted { get; set; }
        public int Quarantined { get; set; }
        public int Duplicate { get; set; }
        public int Test { get; set; }
        public int Rejected { get; set; }
        public int Valid { get; set; }
        public int Anonymous { get; set; }
        public int Sampled { get; set; }
        public int OverBudget { get; set; }

        // Adds, so an import can total its chunks.
        internal void Add(JsonElement j)
        {
            Accepted += J.Int(j, "accepted"); Quarantined += J.Int(j, "quarantined"); Duplicate += J.Int(j, "duplicate");
            Test += J.Int(j, "test"); Rejected += J.Int(j, "rejected"); Valid += J.Int(j, "valid");
            Anonymous += J.Int(j, "anonymous"); Sampled += J.Int(j, "sampled"); OverBudget += J.Int(j, "overBudget");
        }
    }

    /// <summary>What happened to one event of a write.</summary>
    public sealed class Receipt
    {
        public int Index { get; private set; }
        public string? Id { get; private set; }
        public string? ClientId { get; private set; }
        /// <summary>accepted, quarantined, duplicate, test, rejected, valid, anonymous, sampled or overBudget.</summary>
        public string Status { get; private set; } = "";
        public string? Reason { get; private set; }
        /// <summary>duplicate: the id of the first event it repeats (its own id when the same eventId came before).</summary>
        public string? DuplicateOf { get; private set; }
        /// <summary>duplicate: when the edge first received the event it repeats (RFC 3339).</summary>
        public string? FirstReceivedAt { get; private set; }
        /// <summary>
        /// duplicate: whether the body equals the first one's (eventId, sentAt and test are not compared).
        /// false means the first body stays and yours is ignored; null when the first body is unknown.
        /// </summary>
        public bool? PayloadMatches { get; private set; }
        /// <summary>Present on a write that waited: the event's fate ({status, ...}).</summary>
        public JsonElement? Fate { get; private set; }
        /// <summary>The receipt as the edge sent it, for fields this class does not name.</summary>
        public JsonElement Raw { get; private set; }

        internal static Receipt From(JsonElement j) => new Receipt
        {
            Index = J.Int(j, "index"), Id = J.Str(j, "id"), ClientId = J.Str(j, "clientId"), Status = J.Str(j, "status") ?? "",
            Reason = J.Str(j, "reason"), DuplicateOf = J.Str(j, "duplicateOf"), FirstReceivedAt = J.Str(j, "firstReceivedAt"),
            PayloadMatches = J.Bool(j, "payloadMatches"), Fate = J.Obj(j, "fate"), Raw = j.Clone(),
        };
    }

    /// <summary>The outcome of ?wait=processed.</summary>
    public sealed class WaitOutcome
    {
        /// <summary>true: every waited event left the queue and the answer was a 200.</summary>
        public bool Reached { get; private set; }
        public int WaitedMs { get; private set; }
        /// <summary>"busy": the edge was holding its maximum number of waiting requests and did not wait.</summary>
        public string? Skipped { get; private set; }

        internal static WaitOutcome From(JsonElement j) =>
            new WaitOutcome { Reached = J.Bool(j, "reached") ?? false, WaitedMs = J.Int(j, "waitedMs"), Skipped = J.Str(j, "skipped") };
    }

    /// <summary>The 202 body of a write route: the counters plus replay and mismatch information.</summary>
    public sealed class Receipts : ReceiptCounters
    {
        public bool DryRun { get; private set; }
        /// <summary>The version of the property's event policy the edge judged these events by (0 = none saved).</summary>
        public int PolicyVersion { get; private set; }
        /// <summary>true when every event of the request was a duplicate: a retry of a request that already landed. Never true for a dry run.</summary>
        public bool Replayed { get; private set; }
        /// <summary>How many duplicates carry a body that differs from the first one; 0 when none.</summary>
        public int PayloadMismatches { get; private set; }
        public IReadOnlyList<Receipt> Events { get; private set; } = new Receipt[0];
        public string? RequestId { get; private set; }
        /// <summary>Present on a write that waited.</summary>
        public WaitOutcome? Wait { get; private set; }
        public JsonElement Raw { get; private set; }

        // An empty answer (a send kept in the offline outbox) gives zero counters.
        internal static Receipts From(JsonElement j)
        {
            var r = new Receipts
            {
                DryRun = J.Bool(j, "dryRun") ?? false, PolicyVersion = J.Int(j, "policyVersion"),
                Replayed = J.Bool(j, "replayed") ?? false, PayloadMismatches = J.Int(j, "payloadMismatches"),
                RequestId = J.Str(j, "requestId"), Raw = j.ValueKind == JsonValueKind.Undefined ? j : j.Clone(),
            };
            r.Add(j);
            if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("events", out var es) && es.ValueKind == JsonValueKind.Array)
                r.Events = es.EnumerateArray().Select(Receipt.From).ToList();
            if (J.Obj(j, "wait") is { } w) r.Wait = WaitOutcome.From(w);
            return r;
        }
    }

    /// <summary>Options of a write that waits for the event to be processed (POST /v1/events?wait=processed).</summary>
    public sealed class WaitOptions
    {
        /// <summary>How long the edge may wait, 100 to 10000 ms; 0 leaves the edge's default (2000).</summary>
        public int TimeoutMs { get; }
        internal WaitOptions(int timeoutMs) { TimeoutMs = timeoutMs; }
        internal string Query => "?wait=processed" + (TimeoutMs > 0 ? "&timeoutMs=" + TimeoutMs : "");
    }

    /// <summary>What a write that waited resolves: the event's fate and the full receipts.</summary>
    public sealed class WaitedWrite
    {
        /// <summary>true: the event left the queue within the timeout.</summary>
        public bool Reached { get; }
        public int WaitedMs { get; }
        public string? Skipped { get; }
        /// <summary>The fate of the event ({status: queued|processed|...}); null when the edge did not accept it (read Receipts.Events).</summary>
        public JsonElement? Fate { get; }
        public Receipts Receipts { get; }

        internal WaitedWrite(Receipts r)
        {
            Receipts = r;
            Reached = r.Wait?.Reached ?? false;
            WaitedMs = r.Wait?.WaitedMs ?? 0;
            Skipped = r.Wait?.Skipped;
            Fate = r.Events.FirstOrDefault()?.Fate;
        }
    }

    /// <summary>
    /// Fields shared by the events of one batch or import, sent once in the body's "defaults" and applied by
    /// the edge to each event that lacks them. Subject, Context and Provenance merge one level deep (the event's
    /// keys win); the rest are whole values (the event's wins). This client always sends its own purposes and
    /// provenance on each event, so use defaults for Context, ConsentRef and SentAt.
    /// </summary>
    public sealed class BatchDefaults
    {
        public Subject? Subject { get; set; }
        /// <summary>Short purpose names, like Event.Purpose.</summary>
        public IEnumerable<string>? Purposes { get; set; }
        public IDictionary<string, object?>? Context { get; set; }
        /// <summary>Client clock at send time (RFC 3339); the edge removes the clock skew from every occurredAt.</summary>
        public string? SentAt { get; set; }
        public string? ConsentRef { get; set; }
        public IDictionary<string, string>? Provenance { get; set; }
        public bool? Test { get; set; }
    }

    /// <summary>Options of the explicit batch and import calls.</summary>
    public sealed class BatchOptions
    {
        /// <summary>All or nothing (?atomic=1): one rejected event fails the call with a 400 and nothing is stored.</summary>
        public bool Atomic { get; set; }
        /// <summary>ImportAsync only: all, profile_only or none for every event; null leaves the edge default (profile_only).</summary>
        public string? Effects { get; set; }
        public BatchDefaults? Defaults { get; set; }
    }

    /// <summary>One historical event for <see cref="BivrothaClient.ImportAsync"/>.</summary>
    public sealed class ImportEvent
    {
        public string Name { get; set; } = "";
        public DateTimeOffset OccurredAt { get; set; }
        public IDictionary<string, object?>? Props { get; set; }
        public Subject? Subject { get; set; }
        public string? Purpose { get; set; }
        /// <summary>Without one the id is derived from name, time, subject and props, so a re-run is all duplicates.</summary>
        public string? EventId { get; set; }
    }

    /// <summary>Result of ImportAsync: the counters of every chunk added up.</summary>
    public sealed class ImportResult : ReceiptCounters
    {
        /// <summary>Events whose purpose is not in this client's consent (not sent).</summary>
        public int Skipped { get; internal set; }
        /// <summary>true when at least one chunk was sent and every chunk was entirely duplicates: a re-run of an import that already landed.</summary>
        public bool Replayed { get; internal set; }
        /// <summary>Duplicates whose body differs from the first one, added up over the chunks.</summary>
        public int PayloadMismatches { get; internal set; }
    }

    /// <summary>One pair of AliasBatchAsync: the anonymous id and the account it belongs to.</summary>
    public sealed class AliasPair
    {
        public string AnonymousId { get; set; } = "";
        public string AccountId { get; set; } = "";
        /// <summary>When the link was seen (RFC 3339, not in the future); default now. History is back-filled with it.</summary>
        public string? ObservedAt { get; set; }
    }

    /// <summary>The error of a pair that was not linked.</summary>
    public sealed class AliasBatchError
    {
        public string Code { get; private set; } = "";
        public string? Message { get; private set; }
        /// <summary>For identity_conflict: conflictId, reason, accounts, profiles.</summary>
        public JsonElement? Details { get; private set; }
        internal static AliasBatchError From(JsonElement j) =>
            new AliasBatchError { Code = J.Str(j, "code") ?? "", Message = J.Str(j, "message"), Details = J.Obj(j, "details") };
    }

    /// <summary>The outcome of one pair.</summary>
    public sealed class AliasBatchRow
    {
        /// <summary>Position of the pair in the list you sent.</summary>
        public int Index { get; internal set; }
        /// <summary>merged, linked, noop, denied, conflict, frozen or invalid.</summary>
        public string Status { get; private set; } = "";
        public string? ProfileId { get; private set; }
        public bool? Merged { get; private set; }
        public bool? AccountWasKnown { get; private set; }
        public int? EventsMoved { get; private set; }
        public AliasBatchError? Error { get; private set; }

        internal static AliasBatchRow From(JsonElement j, int offset) => new AliasBatchRow
        {
            Index = J.Int(j, "index") + offset, Status = J.Str(j, "status") ?? "", ProfileId = J.Str(j, "profileId"),
            Merged = J.Bool(j, "merged"), AccountWasKnown = J.Bool(j, "accountWasKnown"),
            EventsMoved = j.ValueKind == JsonValueKind.Object && j.TryGetProperty("eventsMoved", out _) ? J.Int(j, "eventsMoved") : (int?)null,
            Error = J.Obj(j, "error") is { } e ? AliasBatchError.From(e) : null,
        };
    }

    /// <summary>What AliasBatchAsync returns: one row per pair, in order, and the count of each status.</summary>
    public sealed class AliasBatchResult
    {
        public List<AliasBatchRow> Results { get; } = new List<AliasBatchRow>();
        /// <summary>merged, linked, noop, denied, conflict, frozen, invalid; every key present.</summary>
        public Dictionary<string, int> Counts { get; } = new[] { "merged", "linked", "noop", "denied", "conflict", "frozen", "invalid" }.ToDictionary(k => k, k => 0);
        /// <summary>true when the call was a dry run: nothing was changed.</summary>
        public bool DryRun { get; internal set; }
    }
}
