# Refactor Notes

## Scope
This refactor focused on the challenge constraints:
- Preserve `GetRate` correctness
- Keep tests passing
- Reduce provider/API calls where possible
- Support corrected-rate overwrites without manual cache clears

## Key Changes

### 1) Corrected rates now overwrite existing values
- In-memory cache now updates existing `(source, frequency, currency, date)` rates when values differ.
- In-memory data store now upserts existing records instead of ignoring duplicates.

Files:
- `src/ExchangeRate.Core/ExchangeRateRepository.cs`
- `src/ExchangeRate.Api/Program.cs`

### 2) Month-first fetch strategy for missing daily rates
- `GetRate` now loads a requested month from the data store first.
- If rate is still missing, it fetches the requested month once from the provider.
- Added source/frequency/month tracking to avoid repeated same-month fetches.

Files:
- `src/ExchangeRate.Core/ExchangeRateRepository.cs`

### 3) Token caching for external API provider
- Added token cache with expiry and lock-based refresh coordination.
- Prevents repeated token requests across close-range API calls.

Files:
- `src/ExchangeRate.Core/Providers/ExternalApiExchangeRateProvider.cs`

### 4) Concurrency hardening
- Repository and in-memory data store access paths are synchronized to avoid races under concurrent requests.

Files:
- `src/ExchangeRate.Core/ExchangeRateRepository.cs`
- `src/ExchangeRate.Api/Program.cs`

### 5) Maintainability improvements
- Extracted provider latest-rate collection and historical-rate dispatch into dedicated private methods.
- Kept existing interfaces intact while reducing method complexity.

Files:
- `src/ExchangeRate.Core/ExchangeRateRepository.cs`

### 6) API error handling hardening
- Added explicit exception handling in `/api/rates` endpoint with error logging and controlled `500` response.

Files:
- `src/ExchangeRate.Api/Program.cs`

## Test Coverage Added
Three integration guard tests were added:
1. Missing daily rate fetches only requested month range
2. Corrected provider value overwrites previously stored value
3. Two-month query flow reuses a single token request

File:
- `tests/ExchangeRate.Tests/ExchangeRateIntegrationTests.cs`

## Validation
Executed:
- `dotnet test ExchangeRateRefactoring.sln -c Debug`

Result:
- Passed: 44
- Failed: 0
- Skipped: 0
- Total: 44

## Notes
- Existing nullable warnings are still present in the baseline project and were not part of this functional refactor.
