# Bivrotha .NET SDK

Server-side .NET client for sending consented first-party events to Bivrotha.

## Install

```
dotnet add package Bivrotha
```

Targets netstandard2.0 and net8.0.

## Usage

```csharp
using Bivrotha;

var bv = new BivrothaClient(new BivrothaOptions
{
    ApiKey = Environment.GetEnvironmentVariable("BIVROTHA_API_KEY"),
    // or ClientId + ClientSecret (OAuth client credentials),
    // or PropertyId + ApiKey (property secret)
});

// Consent is fail-closed: nothing is sent until SetConsent, and only granted purposes leave.
bv.SetConsent("analytics");

await bv.TrackAsync(new Event { Name = "purchase", Props = new Dictionary<string, object?> { ["total"] = 42 }, Subject = new Subject { AccountId = "u1" } });
await bv.IdentifyAsync(new Subject { AccountId = "u1" }, new Contact { Email = "a@b.com" });
await bv.BatchAsync(new[] { new Event { Name = "a" }, new Event { Name = "b", Purpose = "advertising" } }); // sends only "a"
```

5xx and 429 responses are retried with the same idempotency key; other failures throw `BivrothaException` with the HTTP status.

Docs: https://bivrotha.com/docs

This repository is a read-only mirror of the SDK in the Bivrotha monorepo. Open issues here; changes land upstream and sync automatically.
