# Architecture Plan

## Goal
Refactor the exchange-rate system to improve maintainability and extensibility while preserving `GetRate` correctness and minimizing provider calls.

## Core Design Decisions

1. Month-first retrieval strategy
- For a requested `(source, frequency, date)`, load cache from persistence for that month first.
- If rate is still missing, fetch the whole month once from provider.
- Track fetched months to avoid repeated provider calls.

2. Correction-safe storage
- Treat `(source, frequency, currency, date)` as an upsert key.
- If a newer/corrected value arrives for an existing key, overwrite in both cache and store.

3. Explicit external-call reduction
- Cache OAuth token in provider with expiry.
- Reuse one token across multiple provider requests.

4. Concurrency safety
- Protect mutable singleton repository/store state with synchronization.
- Keep behavior deterministic under concurrent API requests.

5. Keep business behavior stable
- Preserve same-currency = 1, cross-currency triangulation, pegged currencies, inverse/direct quote handling, and fallback to last available rate.

## Runtime Flow (GetRate)
1. Normalize/validate currencies and date.
2. Load requested month from store into memory (once per month key).
3. Attempt rate resolution from in-memory cache.
4. If missing: fetch entire month from provider (once per month key), persist/upsert, retry resolution.
5. Return resolved rate or `null` if still unavailable.

## Key Components
- `ExchangeRateRepository`: orchestration, cache usage, rate calculation path.
- `ExternalApiExchangeRateProvider`: provider HTTP calls + token caching.
- `InMemoryExchangeRateDataStore`: persistence abstraction implementation with upsert semantics.
- Integration tests with WireMock: behavior validation via API endpoint.

## Quality Gates
- `dotnet build` succeeds
- `dotnet test` succeeds
- Guard tests verify:
  - month-scoped provider fetch behavior
  - corrected-rate overwrite behavior
  - token reuse behavior
  - no repeated same-month provider fetches
