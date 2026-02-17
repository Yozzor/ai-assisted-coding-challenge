using Microsoft.Extensions.Logging;
using FluentResults;
using ExchangeRate.Core.Exceptions;
using ExchangeRate.Core.Helpers;
using ExchangeRate.Core.Interfaces;
using ExchangeRate.Core.Interfaces.Providers;
using ExchangeRate.Core.Entities;
using ExchangeRate.Core.Enums;
using ExchangeRate.Core.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeRate.Core
{
    class ExchangeRateRepository : IExchangeRateRepository
    {
        private static readonly IEnumerable<ExchangeRateSources> SupportedSources = System.Enum.GetValues(typeof(ExchangeRateSources)).Cast<ExchangeRateSources>().ToList();

        /// <summary>
        /// Maps currecy code string to currency type.
        /// </summary>
        private static readonly Dictionary<string, CurrencyTypes> CurrencyMapping;

        private readonly Dictionary<(ExchangeRateSources, ExchangeRateFrequencies), Dictionary<CurrencyTypes, Dictionary<DateTime, decimal>>> _fxRatesBySourceFrequencyAndCurrency;
        private Dictionary<(ExchangeRateSources, ExchangeRateFrequencies), DateTime> _minFxDateBySourceAndFrequency;
        private readonly HashSet<(ExchangeRateSources Source, ExchangeRateFrequencies Frequency, DateTime MonthStart)> _monthsLoadedFromDb;
        private readonly HashSet<(ExchangeRateSources Source, ExchangeRateFrequencies Frequency, DateTime MonthStart)> _monthsFetchedFromProvider;
        private readonly Dictionary<CurrencyTypes, PeggedCurrency> _peggedCurrencies;
        private readonly object _syncRoot = new();

        private readonly IExchangeRateDataStore _dataStore;

        private readonly ILogger<ExchangeRateRepository> _logger;
        private readonly IExchangeRateProviderFactory _exchangeRateSourceFactory;

        static ExchangeRateRepository()
        {
            var currencies = System.Enum.GetValues(typeof(CurrencyTypes)).Cast<CurrencyTypes>().ToList();
            CurrencyMapping = currencies.ToDictionary(x => x.ToString().ToUpperInvariant());
        }

        private void ResetMinFxDates()
        {
            _minFxDateBySourceAndFrequency = SupportedSources.SelectMany(x => new List<(ExchangeRateSources, ExchangeRateFrequencies)>
            {
                new (x, ExchangeRateFrequencies.Daily),
                new (x, ExchangeRateFrequencies.Monthly),
                new (x, ExchangeRateFrequencies.Weekly),
                new (x, ExchangeRateFrequencies.BiWeekly),
            }).ToDictionary(x => x, _ => DateTime.MaxValue);
        }

        public ExchangeRateRepository(IExchangeRateDataStore dataStore, ILogger<ExchangeRateRepository> logger, IExchangeRateProviderFactory exchangeRateSourceFactory)
        {
            _dataStore = dataStore ?? throw new ArgumentNullException(nameof(dataStore));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _exchangeRateSourceFactory = exchangeRateSourceFactory ?? throw new ArgumentNullException(nameof(exchangeRateSourceFactory));

            _fxRatesBySourceFrequencyAndCurrency = new Dictionary<(ExchangeRateSources, ExchangeRateFrequencies), Dictionary<CurrencyTypes, Dictionary<DateTime, decimal>>>();
            ResetMinFxDates();
            _monthsLoadedFromDb = new HashSet<(ExchangeRateSources, ExchangeRateFrequencies, DateTime)>();
            _monthsFetchedFromProvider = new HashSet<(ExchangeRateSources, ExchangeRateFrequencies, DateTime)>();

            _peggedCurrencies = _dataStore.GetPeggedCurrencies()
                .ToDictionary(x => x.CurrencyId!.Value);
        }

        internal ExchangeRateRepository(IEnumerable<Entities.ExchangeRate> rates, IExchangeRateProviderFactory exchangeRateSourceFactory)
        {
            _fxRatesBySourceFrequencyAndCurrency = new Dictionary<(ExchangeRateSources, ExchangeRateFrequencies), Dictionary<CurrencyTypes, Dictionary<DateTime, decimal>>>();
            ResetMinFxDates();
            _monthsLoadedFromDb = new HashSet<(ExchangeRateSources, ExchangeRateFrequencies, DateTime)>();
            _monthsFetchedFromProvider = new HashSet<(ExchangeRateSources, ExchangeRateFrequencies, DateTime)>();

            LoadRates(rates);

            _exchangeRateSourceFactory = exchangeRateSourceFactory ?? throw new ArgumentNullException(nameof(exchangeRateSourceFactory));
            _logger = NullLogger<ExchangeRateRepository>.Instance;
            _dataStore = new NoOpExchangeRateDataStore();
            _peggedCurrencies = new Dictionary<CurrencyTypes, PeggedCurrency>();
        }

        /// <summary>
        /// Returns the exchange rate for the <paramref name="toCurrency"/> on the given <paramref name="date"/>.
        /// It will return a previously valid rate, if the database does not contain rate for the specified <paramref name="date"/>.
        /// It will return NULL if there is no rate at all for the <paramref name="toCurrency"/>.
        /// </summary>
        public decimal? GetRate(CurrencyTypes fromCurrency, CurrencyTypes toCurrency, DateTime date, ExchangeRateSources source, ExchangeRateFrequencies frequency)
        {
            lock (_syncRoot)
            {
                var provider = _exchangeRateSourceFactory.GetExchangeRateProvider(source);

                if (toCurrency == fromCurrency)
                    return 1m;

                date = date.Date;
                EnsureMonthLoadedFromDb(source, frequency, date);

                // If neither fromCurrency, nor toCurrency matches the provider's currency, we need to calculate cross rates
                if (fromCurrency != provider.Currency && toCurrency != provider.Currency)
                {
                    return GetRate(fromCurrency, provider.Currency, date, source, frequency) * GetRate(provider.Currency, toCurrency, date, source, frequency);
                }

                var minFxDate = GetMinFxDate(date, source, frequency);

                CurrencyTypes lookupCurrency = default;
                var result = GetFxRate(GetRatesByCurrency(source, frequency), date, minFxDate, provider, fromCurrency, toCurrency, out _);

                if (result.IsSuccess)
                    return result.Value;

                // If no fx rate was found for this date, fetch the whole month once from provider.
                if (result.Errors.FirstOrDefault() is NoFxRateFoundError)
                {
                    EnsureMonthFetchedFromProvider(provider, source, frequency, date);
                    minFxDate = GetMinFxDate(date, source, frequency);

                    result = GetFxRate(GetRatesByCurrency(source, frequency), date, minFxDate, provider, fromCurrency,
                        toCurrency, out var currency);

                    if (result.IsSuccess)
                        return result.Value;

                    lookupCurrency = currency;
                }

                _logger.LogError("No {source} {frequency} exchange rate found for {lookupCurrency} on {date:yyyy-MM-dd}. Earliest available date: {minFxDate:yyyy-MM-dd}. FromCurrency: {fromCurrency}, ToCurrency: {toCurrency}", source, frequency, lookupCurrency, date, minFxDate, fromCurrency, toCurrency);
                return null;
            }
        }

        /// <summary>
        /// Returns the exchange rate for the <paramref name="currencyCode"/> on the given <paramref name="date"/>.
        /// It will return a previously valid rate, if the database does not contain rate for the specified <paramref name="date"/>.
        /// It will return NULL if there is no rate at all for the <paramref name="currencyCode"/>.
        /// </summary>
        public decimal? GetRate(string fromCurrencyCode, string toCurrencyCode, DateTime date, ExchangeRateSources source, ExchangeRateFrequencies frequency)
        {
            var fromCurrency = GetCurrencyType(fromCurrencyCode);

            var toCurrency = GetCurrencyType(toCurrencyCode);

            return GetRate(fromCurrency, toCurrency, date, source, frequency);
        }

        /// <summary>
        /// Updates the exchange rates for the last available day/month.
        /// </summary>
        public void UpdateRates()
        {
            lock (_syncRoot)
            {
                foreach (var source in _exchangeRateSourceFactory.ListExchangeRateSources())
                {
                    try
                    {
                        var provider = _exchangeRateSourceFactory.GetExchangeRateProvider(source);
                        var rates = CollectLatestRates(provider, source);

                        if (rates.Any())
                        {
                            var minMonth = PeriodHelper.GetStartOfMonth(rates.Min(x => x.Date!.Value));
                            var maxMonthExclusive = PeriodHelper.GetStartOfMonth(rates.Max(x => x.Date!.Value)).AddMonths(1);

                            LoadRatesFromDb(minMonth, maxMonthExclusive);

                            var itemsToSave = new List<Entities.ExchangeRate>();
                            foreach (var rate in rates)
                            {
                                if (AddRateToDictionaries(rate))
                                    itemsToSave.Add(rate);
                            }

                            SaveRatesToStore(itemsToSave);

                            TrackMonthsAsLoaded(itemsToSave, fromProvider: true);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to update rates for {source}", source.ToString());
                    }
                }
            }
        }

        /// <summary>
        /// Ensures that the database contains all exchange rates after <paramref name="minDate"/>.
        /// </summary>
        public bool EnsureMinimumDateRange(DateTime minDate, IEnumerable<ExchangeRateSources> exchangeRateSources = null)
        {
            lock (_syncRoot)
            {
                var result = true;
                foreach (var source in exchangeRateSources ?? _exchangeRateSourceFactory.ListExchangeRateSources())
                {
                    var provider = _exchangeRateSourceFactory.GetExchangeRateProvider(source);
                    if (provider is IDailyExchangeRateProvider &&
                        !EnsureMinimumDateRange(minDate, source, ExchangeRateFrequencies.Daily))
                    {
                        result = false;
                    }

                    if (provider is IMonthlyExchangeRateProvider &&
                        !EnsureMinimumDateRange(minDate, source, ExchangeRateFrequencies.Monthly))
                    {
                        result = false;
                    }

                    if (provider is IWeeklyExchangeRateProvider &&
                        !EnsureMinimumDateRange(minDate, source, ExchangeRateFrequencies.Weekly))
                    {
                        result = false;
                    }

                    if (provider is IBiWeeklyExchangeRateProvider &&
                        !EnsureMinimumDateRange(minDate, source, ExchangeRateFrequencies.BiWeekly))
                    {
                        result = false;
                    }
                }

                return result;
            }
        }

        /// <summary>
        /// Ensures that the database contains all exchange rates after <paramref name="minDate"/> for the given <paramref name="source"/> and <paramref name="frequency"/>.
        /// </summary>
        private bool EnsureMinimumDateRange(DateTime minDate, ExchangeRateSources source, ExchangeRateFrequencies frequency)
        {
            minDate = PeriodHelper.GetStartOfMonth(minDate);

            var minFxDate = PeriodHelper.GetStartOfMonth(_minFxDateBySourceAndFrequency[(source, frequency)]);

            // if the minimum exchange rate date is lower than or equal to the specified date, then we don't need to update the rates
            if (minFxDate <= minDate)
                return true;

            LoadRatesFromDb(minDate);

            minFxDate = PeriodHelper.GetStartOfMonth(_minFxDateBySourceAndFrequency[(source, frequency)]);
            if (minFxDate <= minDate)
                return true;

            var provider = _exchangeRateSourceFactory.GetExchangeRateProvider(source);

            return EnsureMinimumDateRange(provider, minDate, source, frequency);
        }

        private bool EnsureMinimumDateRange(IExchangeRateProvider provider, DateTime minDate, ExchangeRateSources source, ExchangeRateFrequencies frequency)
        {
            if (!_minFxDateBySourceAndFrequency.TryGetValue((source, frequency), out var minFxDate))
                throw new ExchangeRateException($"Couldn't find min FX date for source {source} with frequency {frequency}");

            // if the minimum exchange rate date is lower than or equal to the specified date, then we don't need to update the rates
            if (minFxDate <= minDate)
                return true;

            if (minFxDate == DateTime.MaxValue)
            {
                minFxDate = DateTime.UtcNow.Date;
            }

            // if there would still be missing FX rates, we need to collect them from the historical data source
            return UpdateRates(provider, minDate, minFxDate, source, frequency);
        }

        private bool UpdateRates(IExchangeRateProvider provider, DateTime minDate, DateTime minFxDate, ExchangeRateSources source, ExchangeRateFrequencies frequency)
        {
            // Ensure dates are in the correct chronological order (from <= to)
            var from = minDate <= minFxDate ? minDate : minFxDate;
            var to = minDate <= minFxDate ? minFxDate : minDate;
            var itemsToSave = GetHistoricalRates(provider, from, to, frequency).ToList();

            if (itemsToSave.Count == 0)
            {
                _logger.LogError("No historical data found between date {minDate:yyyy-MM-dd} and {v:yyyy-MM-dd} for source {source} with frequency {frequency}.", minDate, minFxDate, source, frequency);
                return false;
            }

            var fetchedItems = itemsToSave.ToArray();
            var newMinFxDate = minFxDate;
            foreach (var item in itemsToSave.ToArray())
            {
                if (!AddRateToDictionaries(item))
                    itemsToSave.Remove(item);

                if (item.Date!.Value < newMinFxDate)
                    newMinFxDate = item.Date.Value;
            }
            _minFxDateBySourceAndFrequency[(source, frequency)] = newMinFxDate;

            // if storing in memory was successful, we can save it to the database
            SaveRatesToStore(itemsToSave);

            TrackMonthsAsLoaded(fetchedItems, fromProvider: true);
            return true;
        }

        private List<Entities.ExchangeRate> CollectLatestRates(IExchangeRateProvider provider, ExchangeRateSources source)
        {
            var rates = new List<Entities.ExchangeRate>();

            if (provider is IDailyExchangeRateProvider dailyProvider)
                TryCollectLatestRates(source, ExchangeRateFrequencies.Daily, dailyProvider.GetDailyFxRates, rates);

            if (provider is IMonthlyExchangeRateProvider monthlyProvider)
                TryCollectLatestRates(source, ExchangeRateFrequencies.Monthly, monthlyProvider.GetMonthlyFxRates, rates);

            if (provider is IWeeklyExchangeRateProvider weeklyProvider)
                TryCollectLatestRates(source, ExchangeRateFrequencies.Weekly, weeklyProvider.GetWeeklyFxRates, rates);

            if (provider is IBiWeeklyExchangeRateProvider biWeeklyProvider)
                TryCollectLatestRates(source, ExchangeRateFrequencies.BiWeekly, biWeeklyProvider.GetBiWeeklyFxRates, rates);

            return rates;
        }

        private void TryCollectLatestRates(
            ExchangeRateSources source,
            ExchangeRateFrequencies frequency,
            Func<IEnumerable<Entities.ExchangeRate>> collectRates,
            List<Entities.ExchangeRate> target)
        {
            try
            {
                target.AddRange(collectRates().Where(IsValidRate));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update {frequency} rates for {source}", frequency, source);
            }
        }

        private IEnumerable<Entities.ExchangeRate> GetHistoricalRates(
            IExchangeRateProvider provider,
            DateTime from,
            DateTime to,
            ExchangeRateFrequencies frequency)
        {
            return frequency switch
            {
                ExchangeRateFrequencies.Daily when provider is IDailyExchangeRateProvider dailyProvider => dailyProvider.GetHistoricalDailyFxRates(from, to),
                ExchangeRateFrequencies.Monthly when provider is IMonthlyExchangeRateProvider monthlyProvider => monthlyProvider.GetHistoricalMonthlyFxRates(from, to),
                ExchangeRateFrequencies.Weekly when provider is IWeeklyExchangeRateProvider weeklyProvider => weeklyProvider.GetHistoricalWeeklyFxRates(from, to),
                ExchangeRateFrequencies.BiWeekly when provider is IBiWeeklyExchangeRateProvider biweeklyProvider => biweeklyProvider.GetHistoricalBiWeeklyFxRates(from, to),
                _ => throw new ExchangeRateException($"Provider {provider} does not support frequency {frequency}")
            };
        }

        private static bool IsValidRate(Entities.ExchangeRate rate)
        {
            return rate.Date.HasValue &&
                   rate.Source.HasValue &&
                   rate.Frequency.HasValue &&
                   rate.CurrencyId.HasValue &&
                   rate.Rate.HasValue;
        }

        private void SaveRatesToStore(IEnumerable<Entities.ExchangeRate> rates)
        {
            var validRates = rates.Where(IsValidRate).ToList();
            if (!validRates.Any())
                return;

            _dataStore.SaveExchangeRatesAsync(validRates).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Loads FX rates into cache dictionary for a specific date range.
        /// </summary>
        private void LoadRatesFromDb(DateTime minDate)
        {
            var maxDateExclusive = DateTime.UtcNow.Date.AddDays(1);
            LoadRatesFromDb(minDate, maxDateExclusive);
        }

        /// <summary>
        /// Loads FX rates into cache dictionary for an exact date range.
        /// </summary>
        private void LoadRatesFromDb(DateTime minDate, DateTime maxDateExclusive)
        {
            var fxRatesInDb = _dataStore.GetExchangeRatesAsync(minDate, maxDateExclusive).GetAwaiter().GetResult();
            LoadRates(fxRatesInDb);
        }

        /// <summary>
        /// Loads FX rates into cache dictionary starting with the specified date and sets the <see cref="_minFxDateBySourceAndFrequency"/>.
        /// </summary>
        private void LoadRates(IEnumerable<Entities.ExchangeRate> fxRatesInDb)
        {
            // Store them in memory and refresh minimum FX date by source/frequency.
            foreach (var item in fxRatesInDb)
            {
                if (item.Date is null || item.Source is null || item.Frequency is null || item.CurrencyId is null || item.Rate is null)
                    continue;

                AddRateToDictionaries(item);

                var source = item.Source.Value;
                var frequency = item.Frequency.Value;

                if (!_minFxDateBySourceAndFrequency.TryGetValue((source, frequency), out var minFxDate))
                    throw new ExchangeRateException($"Couldn't find min FX date for source {source} with frequency {frequency}");

                if (item.Date!.Value < minFxDate)
                    _minFxDateBySourceAndFrequency[(source, frequency)] = item.Date.Value;
            }
        }

        private void EnsureMonthLoadedFromDb(ExchangeRateSources source, ExchangeRateFrequencies frequency, DateTime date)
        {
            var monthStart = PeriodHelper.GetStartOfMonth(date);
            var monthKey = (source, frequency, monthStart);
            if (_monthsLoadedFromDb.Contains(monthKey))
                return;

            LoadRatesFromDb(monthStart, monthStart.AddMonths(1));
            _monthsLoadedFromDb.Add(monthKey);
        }

        private void EnsureMonthFetchedFromProvider(IExchangeRateProvider provider, ExchangeRateSources source, ExchangeRateFrequencies frequency, DateTime date)
        {
            var monthStart = PeriodHelper.GetStartOfMonth(date);
            var monthKey = (source, frequency, monthStart);
            if (_monthsFetchedFromProvider.Contains(monthKey))
                return;

            _monthsFetchedFromProvider.Add(monthKey);
            UpdateRates(provider, monthStart, monthStart.AddMonths(1).AddDays(-1), source, frequency);
        }

        private void TrackMonthsAsLoaded(IEnumerable<Entities.ExchangeRate> rates, bool fromProvider)
        {
            foreach (var rate in rates)
            {
                if (rate.Source is null || rate.Frequency is null || rate.Date is null)
                    continue;

                var monthStart = PeriodHelper.GetStartOfMonth(rate.Date.Value);
                var monthKey = (rate.Source.Value, rate.Frequency.Value, monthStart);
                _monthsLoadedFromDb.Add(monthKey);
                if (fromProvider)
                    _monthsFetchedFromProvider.Add(monthKey);
            }
        }

        /// <summary>
        /// Adds exchange rates to the FX rate dictionaries.
        /// It should be called to every currency-date pairs once.
        /// </summary>
        private bool AddRateToDictionaries(Entities.ExchangeRate item)
        {
            var currency = item.CurrencyId!.Value;
            var date = item.Date!.Value;
            var source = item.Source!.Value;
            var frequency = item.Frequency!.Value;
            var newRate = item.Rate!.Value;

            if (!_fxRatesBySourceFrequencyAndCurrency.TryGetValue((source, frequency), out var currenciesBySource))
                _fxRatesBySourceFrequencyAndCurrency.Add((source, frequency), currenciesBySource = new Dictionary<CurrencyTypes, Dictionary<DateTime, decimal>>());

            if (!currenciesBySource.TryGetValue(currency, out var datesByCurrency))
                currenciesBySource.Add(currency, datesByCurrency = new Dictionary<DateTime, decimal>());

            if (datesByCurrency.TryGetValue(date, out var savedRate))
            {
                if (decimal.Round(newRate, Entities.ExchangeRate.Precision) != decimal.Round(savedRate, Entities.ExchangeRate.Precision))
                {
                    _logger.LogInformation("Updating corrected exchange rate. Currency: {currency}. Old rate: {savedRate}. New rate: {newRate}. Source: {source}. Frequency: {frequency}", currency, savedRate, newRate, source, frequency);
                    datesByCurrency[date] = newRate;
                    return true;
                }

                return false;
            }

            datesByCurrency.Add(date, newRate);
            return true;
        }

        private Result<decimal> GetFxRate(
            IReadOnlyDictionary<CurrencyTypes, Dictionary<DateTime, decimal>> ratesByCurrencyAndDate,
            DateTime date,
            DateTime minFxDate,
            IExchangeRateProvider provider,
            CurrencyTypes fromCurrency,
            CurrencyTypes toCurrency,
            out CurrencyTypes lookupCurrency)
        {
                // Handle same-currency conversion (can happen in recursive pegged currency lookups)
                if (fromCurrency == toCurrency)
                {
                    lookupCurrency = fromCurrency;
                    return Result.Ok(1m);
                }

                //  always need to find the rate for the currency that is not the provider's currency
                lookupCurrency = toCurrency == provider.Currency ? fromCurrency : toCurrency;
                var nonLookupCurrency = toCurrency == provider.Currency ? toCurrency : fromCurrency;

                if (!ratesByCurrencyAndDate.TryGetValue(lookupCurrency, out var currencyDict))
                {
                    if (!_peggedCurrencies.TryGetValue(lookupCurrency, out var peggedCurrency))
                        return Result.Fail(new NoFxRateFoundError());

                    var peggedToCurrencyResult = GetFxRate(ratesByCurrencyAndDate, date, minFxDate, provider, nonLookupCurrency, peggedCurrency.PeggedTo!.Value, out _);

                    if (peggedToCurrencyResult.IsFailed)
                    {
                        return peggedToCurrencyResult;
                    }

                    var peggedRate = peggedCurrency.Rate!.Value;
                    var resultRate = peggedToCurrencyResult.Value;

                    return Result.Ok(toCurrency == provider.Currency
                        ? peggedRate / resultRate
                        : resultRate / peggedRate);

                }
                // start looking for the date, and decreasing the date if no match found (but only until the minFxDate)

            for (var d = date; d >= minFxDate; d = d.AddDays(-1d))
            {
                if (currencyDict.TryGetValue(d, out var fxRate))
                {
                    /*
                       If your local currency is EUR:
                       - Direct exchange rate: 1 USD = 0.92819 EUR
                       - Indirect exchange rate: 1 EUR = 1.08238 USD
                    */

                    // QuoteType    ProviderCurrency    FromCurrency    ToCurrency    Rate
                    // Direct       EUR                 USD             EUR           fxRate
                    // Direct       EUR                 EUR             USD           1/fxRate
                    // InDirect     EUR                 USD             EUR           1/fxRate
                    // InDirect     EUR                 EUR             USD           fxRate

                    return provider.QuoteType switch
                    {
                        QuoteTypes.Direct when toCurrency == provider.Currency => Result.Ok(fxRate),
                        QuoteTypes.Direct when fromCurrency == provider.Currency => Result.Ok(1 / fxRate),
                        QuoteTypes.Indirect when fromCurrency == provider.Currency => Result.Ok(fxRate),
                        QuoteTypes.Indirect when toCurrency == provider.Currency => Result.Ok(1 / fxRate),
                        _ => throw new InvalidOperationException("Unsupported QuoteType")
                    };
                }
            }

            return Result.Fail(new NoFxRateFoundError());
        }

        private static CurrencyTypes GetCurrencyType(string currencyCode)
        {
            if (string.IsNullOrWhiteSpace(currencyCode))
                throw new ExchangeRateException("Null or empty currency code.");

            if (!CurrencyMapping.TryGetValue(currencyCode.ToUpperInvariant(), out var currency))
                throw new ExchangeRateException("Not supported currency code: " + currencyCode);

            return currency;
        }

        private DateTime GetMinFxDate(DateTime date, ExchangeRateSources source, ExchangeRateFrequencies frequency)
        {
            if (!_minFxDateBySourceAndFrequency.TryGetValue((source, frequency), out var minFxDate))
                throw new ExchangeRateException("Couldn't find base min FX date for source: " + source);

            return minFxDate == DateTime.MaxValue ? date : minFxDate;
        }

        private IReadOnlyDictionary<CurrencyTypes, Dictionary<DateTime, decimal>> GetRatesByCurrency(ExchangeRateSources source, ExchangeRateFrequencies frequency)
        {
            if (!_fxRatesBySourceFrequencyAndCurrency.TryGetValue((source, frequency), out var ratesByCurrency))
            {
                ratesByCurrency = new Dictionary<CurrencyTypes, Dictionary<DateTime, decimal>>();
                _fxRatesBySourceFrequencyAndCurrency.Add((source, frequency), ratesByCurrency);
            }

            return ratesByCurrency;
        }
    }

    class NoOpExchangeRateDataStore : IExchangeRateDataStore
    {
        public IQueryable<Entities.ExchangeRate> ExchangeRates => Enumerable.Empty<Entities.ExchangeRate>().AsQueryable();

        public Task<List<Entities.ExchangeRate>> GetExchangeRatesAsync(DateTime minDate, DateTime maxDate)
        {
            return Task.FromResult(new List<Entities.ExchangeRate>());
        }

        public Task SaveExchangeRatesAsync(IEnumerable<Entities.ExchangeRate> rates)
        {
            return Task.CompletedTask;
        }

        public List<PeggedCurrency> GetPeggedCurrencies()
        {
            return new List<PeggedCurrency>();
        }
    }

    class NoFxRateFoundError : Error
    {
        public NoFxRateFoundError()
            : base("No fx rate found") { }
    }
}
