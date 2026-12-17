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

Failures throw `BivrothaException` with `Status` and `Body`.

## API

## Compatibility and support

- Feature support across every SDK: [SDK support matrix](SUPPORT-MATRIX.md). Every mobile SDK passes the same conformance suite (`mobile-conformance.json`: consent gating, batching, retries, UUIDv7 ids, purposes); every server SDK passes `conformance.json`.
- Versioning: semver. Before 1.0 a minor release may change the API and says so in `CHANGELOG.md`; see the [stability promise](STABILITY.md).
- This repository is a read-only mirror of the SDK in the Bivrotha monorepo. Open issues here; changes land upstream and sync automatically.
