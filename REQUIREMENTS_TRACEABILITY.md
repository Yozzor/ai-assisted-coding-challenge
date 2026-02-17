# Requirements Traceability

This document compares challenge requirements against implemented work.

## Functional Requirements

1. `GetRate must work`
- Status: Completed
- Evidence:
  - Existing integration tests still pass
  - `src/ExchangeRate.Core/ExchangeRateRepository.cs`

2. `All tests must pass`
- Status: Completed
- Evidence:
  - `dotnet test ExchangeRateRefactoring.sln -c Debug`
  - Result: Passed 44, Failed 0, Skipped 0, Total 44

3. `Interface can change`
- Status: Completed (not required, but allowed)
- Evidence:
  - No breaking API change required to satisfy scope; internals refactored safely.

4. `AI assistance is required`
- Status: Completed in process
- Evidence:
  - AI-assisted implementation used throughout.
  - `AI_USAGE_NOTE.md` added as submission reminder.

## Additional Business Requirements

1. `Missing rate should be fetched on-demand`
- Status: Completed
- Evidence:
  - Month-first load/fetch behavior in `src/ExchangeRate.Core/ExchangeRateRepository.cs`
  - Guard test: `GetRate_WhenDailyRateMissing_FetchesRequestedMonthRangeOnly`

2. `Corrected rates must overwrite existing rates`
- Status: Completed
- Evidence:
  - Cache overwrite logic in `src/ExchangeRate.Core/ExchangeRateRepository.cs`
  - Data-store upsert in `src/ExchangeRate.Api/Program.cs`
  - Guard test: `GetRate_WhenProviderSendsCorrectedRate_OverwritesExistingValue`

3. `System processes serially (one-by-one)`
- Status: Compatible
- Evidence:
  - Design optimized for serial requests with month-level cache warmup.

4. `Process data mostly within same month`
- Status: Completed
- Evidence:
  - Month-tracked load/fetch sets in repository
  - Guard tests for same-month no-repeat fetches:
    - `GetRate_WhenQueryingTwoDatesInSameMonth_FetchesDailyMonthOnce`
    - `GetRate_WhenQueryingTwoDatesInSameMonth_FetchesMonthlyMonthOnce`

5. `Provider is rate-limited and slow; minimize calls`
- Status: Completed
- Evidence:
  - Month-range fetch-on-miss and month tracking
  - Token caching in `src/ExchangeRate.Core/Providers/ExternalApiExchangeRateProvider.cs`
  - Guard test: `GetRate_WhenQueryingTwoMonths_UsesSingleTokenRequest`

## Delivery Requirements

1. `Refactored code with tests passing`
- Status: Completed
- Evidence:
  - Refactored repository/provider/store code and passing test run.

2. `Brief explanation of changes`
- Status: Completed
- Evidence:
  - `REFRACTOR_NOTES.md`

3. `Complete AI interaction history`
- Status: Pending manual export by applicant
- Evidence:
  - `AI_USAGE_NOTE.md` documents what to attach.

## Application Package Requirements (non-code)

1. `Side project links + short descriptions`
- Status: Pending manual input by applicant

2. `Architecture plan + AI conversation history`
- Status: Partially completed
- Evidence:
  - `ARCHITECTURE_PLAN.md` created
  - AI conversation history still needs manual export/attachment

3. `Refactored code`
- Status: Completed

## Current Gap Summary

Open items to finish before submission:
1. Export and attach complete AI chat/session history used during planning and implementation.
2. Attach your side-project links and short descriptions.
3. Optionally include this traceability file in submission to make evaluation easier.
