# Bivrotha .NET SDK

Server-side .NET client for Bivrotha: consent-gated events, identify with contact tokenisation, and profile reads. Targets netstandard2.0 and net8.0.

## Install

Not on NuGet yet. Clone the mirror and reference the project:

```
git clone https://github.com/bivrotha-dev/bivrotha-dotnet
dotnet add reference bivrotha-dotnet/src/Bivrotha/Bivrotha.csproj
```

## Usage

```csharp
using Bivrotha;

var bv = new BivrothaClient(new BivrothaOptions
{
    BaseUrl = "https://edge.bivrotha.com",
    ApiKey = Environment.GetEnvironmentVariable("BV_SECRET"),
    PropertyId = Environment.GetEnvironmentVariable("BV_PROPERTY"),
});

bv.SetConsent("analytics"); // nothing is sent until consent is set
await bv.TrackAsync(new Event { Name = "purchase", Props = new Dictionary<string, object?> { ["total"] = 42 }, Subject = new Subject { AccountId = "u1" } });
await bv.IdentifyAsync(new Subject { AccountId = "u1" }, new Contact { Email = "a@b.com" });
await bv.BatchAsync(new[] { new Event { Name = "a" }, new Event { Name = "b", Purpose = "advertising" } }); // sends only "a"
var features = await bv.FeaturesAsync("u1", new[] { "intent" }, "personalization");
```

Failures throw `BivrothaException` with `Status`, `Body`, `Code`, `Fields`, `RequestId`, `Docs` and `Retryable`.

Errors follow the API shape `{error, message, fields:[{path, rule}], requestId, docs}`; 429 and 5xx are
retried (3 times, jittered backoff, same idempotency key) before the error is raised. A 429 `quota_exceeded`
is never retried: it throws `QuotaExceededException` (`Meter`, `Scope`, `Limit`, `Used`, `ResetsAt`, `UpgradeUrl`).

## API

| Method                                                                                 | Edge route                                 | Notes                                                                                                                                                                         |
| -------------------------------------------------------------------------------------- | ------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `new BivrothaClient(new BivrothaOptions { BaseUrl, ApiKey, PropertyId })`              |                                            | `PropertyId` set: `ApiKey` is the property secret, sent as `X-Bivrotha-Property` / `X-Bivrotha-Secret`; or `ClientId` + `ClientSecret` for OAuth                              |
| `SetConsent(params string[])`                                                          |                                            | Granted purposes; nothing is sent before this                                                                                                                                 |
| `TrackAsync(Event)`                                                                    | `POST /v1/events`                          | `true` if sent                                                                                                                                                                |
| `BatchAsync(IEnumerable<Event>)`                                                       | `POST /v1/batch`                           | Returns the number sent                                                                                                                                                       |
| `TrackAsync(Event, BivrothaClient.WaitProcessed(timeoutMs))`                           | `POST /v1/events?wait=processed`           | Sends now and returns a `WaitedWrite` (`Reached`, `WaitedMs`, `Fate`); `Reached` false means the wait ran out. Keep the `HttpClient` timeout above `timeoutMs` (100 to 10000) |
| `BatchAsync(IEnumerable<Event>, BatchOptions)`                                         | `POST /v1/batch`                           | Returns `Receipts` (`Replayed`, `PayloadMismatches`, per-event duplicate details); `Atomic`, and `Defaults` (`BatchDefaults`) sent once                                       |
| `ImportAsync(IEnumerable<ImportEvent>, BatchOptions)`                                  | `POST /v1/import`                          | Historical events in chunks of 1000; returns `ImportResult` with `Replayed` and `PayloadMismatches`; rows without an `EventId` get a derived one                              |
| `AliasAsync`, `AliasBatchAsync(IEnumerable<AliasPair>, dryRun)`                        | `POST /v1/alias`, `/v1/alias/batch`        | Need `personalization` (null without it); the batch sends 1000 pairs per request and returns a typed row per pair                                                             |
| `EventIdFrom(namespace, parts)`                                                        |                                            | Deterministic UUIDv5 event id: every system reporting the same fact derives the same id (a duplicate is dropped)                                                              |
| `Event.Traceparent`, `BivrothaOptions.Traceparent`, `ValidTraceparent`                 |                                            | A valid W3C `traceparent` is sent on the event; an invalid one is not sent. The option is a function, e.g. reading the request header; the event's own value wins             |
| `IdentifyAsync(Subject, Contact?, traits, purpose)`                                    | `POST /v1/identify`                        | Email and phone are normalised; the edge tokenises them                                                                                                                       |
| `FeaturesAsync(subject, patterns, purpose)`                                            | `GET /v1/profiles/{subject}/features`      |                                                                                                                                                                               |
| `RecommendAsync(slot, catalog, subject, limit, purpose, extra)`                        | `POST /v1/recommend`                       | The one recommend body; `extra` carries `strategy`, `itemId`, `candidateIds`, `filters`, `rules`, ...                                                                         |
| `FlagAsync(key, subject, ...)`, `FlagDecisionAsync`, `RefreshFlagsAsync`               | `GET /v1/flags`                            | Local evaluation (ruleset v2), ETag re-read every `FlagsTtl`; needs the `personalization` purpose                                                                             |
| `RevokeAsync(subject, purposes, erase)`                                                | `POST /v1/consent/revoke`                  | Withdraws purposes (all when null)                                                                                                                                            |
| `FlushOfflineAsync()`                                                                  |                                            | With `OfflineDir`, transiently failed sends wait in an outbox and replay in order                                                                                             |
| `TokenUrl`                                                                             |                                            | Client-credentials endpoint, default `https://app.bivrotha.com/api/oauth/token`                                                                                               |
| `LookalikeAsync(context, options)`, `LookalikeScoreAsync(seed, options)`               | `POST /v1/lookalike`, `/score`             | A known user needs a secret key (else `ForbiddenException`, code `server_only`)                                                                                               |
| `Aspects.ListAsync/AllAsync/GetAsync/DomainsAsync/SetOverrideAsync/ClearOverrideAsync` | `/api/v1/aspects`                          | Aspect catalogue (management API); `AllAsync` is a lazy `IAsyncEnumerable`                                                                                                    |
| `GetConsentAsync(subject)`                                                             | `GET /v1/consent/{subject}`                | Stored consent of the person the subject belongs to (all linked ids)                                                                                                          |
| `Jobs.ListAsync/GetAsync/CancelAsync/WaitAsync`                                        | `/api/v1/jobs`                             | Management jobs; `WaitAsync` polls until the job has ended                                                                                                                    |
| `PaginateAsync(path, query)`                                                           | any management list                        | `await foreach` over every item; follows `nextCursor`, keeps your sort                                                                                                        |
| `BillingAsync()`, `InstallVocabularyAsync(version, merge)`                             | `GET /billing`, `POST /schemas/vocabulary` | Billing includes `devLookups`                                                                                                                                                 |
| `DsrExportLinkAsync(id, params)`, `LogDrainsCreateAsync(params)`, `OperatorAccessApproveAsync(id)`, ... | `/api/v1/...`                  | Every other management operation (about 100: `Dsr*`, `Rights*`, `Limits*`, `LogDrains*`, `Properties*`, `Connectors*`, `Interests*`, `RecommendBulk*`, ...), named for the Node call. Path ids are arguments; `params` carries the query fields or the JSON body; the result is the decoded `JsonElement`. `AspectsAllChangesAsync` and `ProfilesExportAsync` are lazy `IAsyncEnumerable`s; `RecommendBulkDownloadAsync(id)` returns the run's rows. Generated from `sdk/go/gen/mgmt_ops.json` into `BivrothaClient.Admin.g.cs` |
| `NormalizeContact`, `NewUuidV7`                                                        |                                            | Helpers                                                                                                                                                                       |

## Signed envelopes

```csharp
var results = await Envelopes.SendEnvelopesAsync(ingestUrl, sourceSecret, new[] {
    new SignedEnvelope { Id = "e1", Type = "acme.form.submitted", OccurredAt = "2026-12-19T10:00:00Z", Person = new EnvelopePerson { Id = "acc_1" } } });
```

Sends 1 to 100 envelopes (`Envelopes.MaxBatch`) to a connector source (the `ingestUrl` of `POST /integrations`), signed with its secret in `X-Bivrotha-Signature`. A batch is not atomic: read the per-item results (`Status` accepted, ignored or invalid), one per envelope in request order. A refused request throws `BivrothaException`. `Webhook.Sign` and `Webhook.Verify(secret, rawBody, header)` sign and check the same header (any `v1` may match while a secret is rotated).

## Compatibility and support

- Feature support across every SDK: [SDK support matrix](SUPPORT-MATRIX.md). Every SDK runs the one shared conformance file (`sdk/conformance.json`, `testdata/conformance.json` in this repo): consent gating, batching, retries, UUIDv7 ids, purposes.
- Versioning: semver. Before 1.0 a minor release may change the API and says so in `CHANGELOG.md`; see the [stability promise](STABILITY.md).
- This repository is a read-only mirror of the SDK in the Bivrotha monorepo. Open issues [here](https://github.com/bivrotha-dev/bivrotha-dotnet/issues/new?template=sdk.yml); changes land upstream and sync automatically.
