# Changelog

All notable changes to this SDK. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions follow [semver](https://semver.org/) (see STABILITY.md).

## [Unreleased]

### Removed

- **Breaking:** feature flags and experiments: `Flags`, `FlagDecision`, `FlagAsync`, `FlagDecisionAsync`, `RefreshFlagsAsync` and `BivrothaOptions.FlagsTtl`. The SDK no longer calls `GET /v1/flags` or sends `$exposure` by itself.

### Migration

- Read flags with your flag service's SDK or OpenFeature, using the account id (else the anonymous id) as the distinct id. `track` still accepts `$exposure`.

## [0.5.0] - 2026-12-22

The deprecation-notice period and the release-candidate week were waived for this pre-1.0 release; see Migration.

### Added

- Identifier helpers (shared vectors, `identifierHelpers`): `Bivrotha.Identifiers`: `NormalizeEmail`, `NormalizePhone`, `HashIdentifier`, `ScrubPii`.
- `Envelopes.SendEnvelopesAsync(ingestUrl, secret, envelopes, client, now, ct)` with `SignedEnvelope` and `EnvelopeResult` (IN-41, IN-P22): sends 1 to `Envelopes.MaxBatch` (100) signed envelopes to a connector source and returns one result per envelope in order; a single envelope the consent lane did not keep has `Lane` `anonymous`. With `Webhook.Sign(secret, body, unixSeconds)` and `Webhook.Verify(secret, body, header, tolerance, now)` (constant-time, any `v1` may match during a secret rotation).
- Management methods for the rest of the ops the shared conformance file names: region moves (`RegionMovesPlanAsync`, `RegionMovesCancelAsync`), sandbox seed and clear, network agreement and reports, market licenses, ledger and statements, billing profile, portal, plan change, estimate and usage export, org get and update, `PropertiesPromoteAsync`, interest settings and aspect coverage. `BivrothaOptions.Environment` (`dev` or `staging`) now also picks the data space of management calls, sent as `?environment=` (OP-12).

### Fixed

- A track with no properties sends `attributes: {}` like the other SDKs; `AliasAsync` needs personalization consent (it sent on analytics consent) like `AliasBatchAsync` and the other SDKs.
- Flag rules: the `known` and `unknown` condition operators (MK-20) match like `exists` and `not_exists`; the shared vectors pin them.

- Exposure epoch (AJ-83): a flag's `epoch` (raised each time an experiment on it starts or resumes) is part of the exposure memory's key, so a new epoch sends each `$exposure` again.
- `SizeEntry` and `SetSizesAsync(sizes, subject)` write the `sizes` preference (PF-72, PF-P40): an entry per garment domain and sizing system; unset `System`, `Scale`, `Width` and `Length` are left out.
- `CatalogChangesAsync(catalog, kind, after, limit)` (`GET /v1/catalogs/changes`), `CatalogImportAsync(url, options)`, `CatalogDeleteAsync(ids, catalog, reason)` and an `effects` argument on `CatalogUpsertAsync` (`profile_only` or `none` for a history load; `all` sends nothing); reason `sold` logs a delete as a sale (MK-44).
- Every management operation of the shared conformance file as a client method (about 100: `Dsr*`, `Rights*`, `Limits*`, `LogDrains*`, `Properties*`, `PropertyGroups*`, `OperatorAccess*`, `Connectors*`, `Interests*`, `Requests*`, `Members*`, `RecommendBulk*`, `ProfilesExportAsync`, `ProfilesAtAsync`, ...), generated from `sdk/go/gen/mgmt_ops.json` into `BivrothaClient.Admin.g.cs` (`BivrothaClient` is now `partial`); `RecommendBulkDownloadAsync`, `InstallVocabularyAsync(version, merge, pack)`, `Aspects.GetAsync(key, depth, types, minWeight)`.
- `QuotaExceededException` (429 `quota_exceeded`, OP-45): never retried, even when the body lacks
  `retryable:false`; exposes `Meter`, `Scope`, `Limit`, `Used`, `ResetsAt` and `UpgradeUrl`.
- `Jobs`: `ListAsync`, `GetAsync`, `CancelAsync` and `WaitAsync(id, timeout, interval)` for the
  management jobs routes; `WaitAsync` throws code `job_wait_timeout` (status 0) when the time is up.
- `GetConsentAsync(subject)`: `GET /v1/consent/{subject}`, the stored consent of the person the
  subject belongs to (all linked ids).
- `GetTombstoneAsync(subject)` and `LiftTombstoneAsync(subject, reason)`.
- `BivrothaException.RetryAfter`: the Retry-After seconds of a 429. `erase_rate_limited` (the key's
  hourly cap on erasures) is thrown at once and is not `Retryable`.
- `AliasBatchAsync(pairs, dryRun)` (`POST /v1/alias/batch`): 1000 pairs per request, a typed row per pair
  (`Status`, `ProfileId`, `Error`), `Counts`, `ObservedAt` per pair; needs personalization consent like
  `AliasAsync` (null, nothing sent, without it).
- `BivrothaClient.EventIdFrom(namespace, parts)`: the deterministic UUIDv5 event id (EV-18), the same in every SDK.
- Receipts: `BatchAsync(events, BatchOptions)` returns typed `Receipts` (`Replayed`, `PayloadMismatches`, per event
  `PayloadMatches`, `DuplicateOf`, `FirstReceivedAt`), and the new `ImportAsync` (`POST /v1/import`, rows without an
  `EventId` get a derived one) returns `ImportResult` with `Replayed` and `PayloadMismatches`. `BatchAsync(events)` still returns the count.
- `TrackAsync(event, BivrothaClient.WaitProcessed(timeoutMs))`: `?wait=processed`, resolves a `WaitedWrite` with
  `Reached`, `WaitedMs` and the event's `Fate`.
- `BatchOptions.Defaults` (`BatchDefaults`): fields the events of a batch or import share, sent once in `defaults`;
  `BatchOptions.Atomic` (`?atomic=1`) and `BatchOptions.Effects` (import).
- W3C trace context (DX-107): `Event.Traceparent` and `BivrothaOptions.Traceparent` (a function, e.g. the incoming
  request's header) are sent as the event's `traceparent` when valid (`BivrothaClient.ValidTraceparent`); an invalid
  value is dropped, the event is still sent.

### Changed

- The default `HttpClient` timeout is 15 s (was 10 s), so a wait of up to 10 s fits.
- Warns once when the `ApiKey` does not start with `bvk_` (`expected a bvk_ secret key`). The key is never printed.
- A server event with only an account id sends `subject {accountId}` and no `propertyIdScoped`; the
  event id never stands in for a subject.

### Migration

- The default `HttpClient` timeout is 15 s (was 10 s); set your own `HttpClient.Timeout` to keep 10 s.
- A new one-time warning appears if the API key does not start with `bvk_`; use a secret key to silence it.
- A server event with only an account id now sends `subject {accountId}`; nothing to change unless you relied on the event id as the subject.

## [0.4.1] - 2026-12-19

### Added

- `BivrothaOptions.Org` (default `BIVROTHA_ORG`) sent as `?orgId` on management calls.

## [0.4.0] - 2026-12-18

### Added

- Aspects (management API): `Aspects.ListAsync`, `Aspects.AllAsync` (lazy `IAsyncEnumerable`),
  `Aspects.GetAsync(key, depth)`, `Aspects.DomainsAsync`, `Aspects.SetOverrideAsync`, `Aspects.ClearOverrideAsync`.
- `PaginateAsync(path, query)`: an `IAsyncEnumerable<JsonElement>` over any management list; pages are
  fetched as you enumerate, following `nextCursor` with the caller's sort kept.
- `BillingAsync()` (includes `devLookups {used, limit}`) and `InstallVocabularyAsync(version, merge)`.
- Typed errors extending `BivrothaException`: `PlanUpgradeRequiredException` (402; `RequiredPlan`,
  `Feature`), `InvalidCursorException` (code `invalid_cursor`), `ForbiddenException` (403, code kept,
  e.g. `server_only`). `BivrothaException` is no longer `sealed`; `BivrothaException.From(status, body)` builds the typed one.
- Lookalikes: `lookalike(context, options)` (`POST /v1/lookalike`) and `lookalikeScore(seed)`
  (`POST /v1/lookalike/score`). Answers are aggregates over at least 50 neighbours; see
  docs/lookalikes.md. Scoring a known user (`accountId`/`userId`) needs a server secret key.

## [0.3.0] - 2026-12-18

### Added

- `BivrothaOptions` and `BivrothaClient` read `BIVROTHA_EDGE_URL`, `BIVROTHA_API_KEY` and
  `BIVROTHA_PROPERTY_ID` when unset (`NET_*` still work); `BivrothaClient.EnvDefault(name)`.
- `ProfileAsync` (include, keys, explain), `Get/Set/ClearPreferencesAsync`, `AliasAsync`
  (merge result), `EventFateAsync`, `RecentEventsAsync`, `ChangesAsync` and `ChangeStreamAsync`.
- `FeaturesAsync` sends `keys=`; routes come from the generated `Routes` class.
- Local flag evaluation (`FlagAsync`, `FlagDecisionAsync`, `RefreshFlagsAsync`, `Flags`; ruleset v2, ETag re-reads), `RevokeAsync`, an offline outbox (`OfflineDir`, `FlushOfflineAsync`).
- `BivrothaException` parses the API error shape: `Code`, `Fields`, `RequestId`, `Docs`, `Retryable`. `RecommendAsync` takes every field of the one recommend body (`extra`), and `slot`/`catalog` are optional.
- README documents every method, its edge route, retries and errors; links to the SDK support matrix and stability promise.
- Release workflow publishes to the registry when enabled (see the monorepo `docs/runbooks/sdk-releasing.md`).

### Fixed

- Client credentials go to `TokenUrl` (default `https://app.bivrotha.com/api/oauth/token`), not the edge.

## [0.1.0]

First release.
