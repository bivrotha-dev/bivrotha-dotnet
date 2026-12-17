# Changelog

All notable changes to this SDK. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions follow [semver](https://semver.org/) (see STABILITY.md).

## [Unreleased]

### Added

- `BivrothaException` parses the API error shape: `Code`, `Fields`, `RequestId`, `Docs`, `Retryable`. `RecommendAsync` takes every field of the one recommend body (`extra`), and `slot`/`catalog` are optional.
- README documents every method, its edge route, retries and errors; links to the SDK support matrix and stability promise.
- Release workflow publishes to the registry when enabled (see the monorepo `docs/sdk-releasing.md`).

## [0.1.0]

First release.
