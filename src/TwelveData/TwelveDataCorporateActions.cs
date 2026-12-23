// Copyright (c) 2026 Pierre G. Boutquin. All rights reserved.
//
//  Licensed under the Apache License, Version 2.0 (the "License").
//  You may not use this file except in compliance with the License.
//  You may obtain a copy of the License at
//
//      http://www.apache.org/licenses/LICENSE-2.0
//
//  Unless required by applicable law or agreed to in writing, software
//  distributed under the License is distributed on an "AS IS" BASIS,
//  WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//
//  See the License for the specific language governing permissions and
//  limitations under the License.
//

using System.Globalization;
using System.Text.Json;

using Boutquin.MarketData.Abstractions.Contracts;
using Boutquin.MarketData.Abstractions.ReferenceData;
using Boutquin.MarketData.Transport.Http;

using Microsoft.Extensions.Logging;

namespace Boutquin.MarketData.Adapter.TwelveData;

/// <summary>
/// The single reader of Twelve Data's <c>/dividends</c> and <c>/splits</c> endpoints, shared by the price and
/// dividend adapters so both see the same listed events: identical URLs and raw-payload keys, identical
/// error detection and identity checks, and identical dividend validation (range filter, zero rows skipped,
/// negative or conflicting amounts rejected, identical repeats collapsed).
/// </summary>
internal sealed class TwelveDataCorporateActions
{
    private readonly IHttpDataTransport _transport;
    private readonly IRawDocumentStore _rawStore;
    private readonly IClock _clock;
    private readonly TwelveDataOptions _options;

    internal TwelveDataCorporateActions(IHttpDataTransport transport, IRawDocumentStore rawStore, IClock clock, TwelveDataOptions options)
    {
        _transport = transport;
        _rawStore = rawStore;
        _clock = clock;
        _options = options;
    }

    /// <summary>
    /// Fetches the cash dividends whose ex-date lies in <paramref name="range"/>, unadjusted (<c>adjust=false</c>),
    /// ascending by ex-date. Throws <see cref="TwelveDataApiErrorException"/> on a <c>status=error</c> body and
    /// <see cref="FormatException"/> (or a JSON/lookup exception) on malformed or contradictory content.
    /// </summary>
    internal async Task<DividendList> FetchDividendsAsync(
        Symbol symbol,
        ExchangeCode? exchange,
        DateRange range,
        CancellationToken cancellationToken)
    {
        // Twelve Data returns at most the most recent ProviderRowCap rows of a /dividends window and says nothing when it
        // truncates (ZAG 2015-2025 stops at 2017-07-26 while 2015-2016 alone lists 25 rows). A full page is therefore read
        // as "maybe truncated" and the next page ends on its oldest ex-date (inclusive, so a date split across the cap is
        // read whole; repeats collapse below), until a page comes back short or reaches the range start.
        var byDate = new Dictionary<DateOnly, decimal>();
        string? currency = null;
        string? firstSourceUrl = null;
        var pageEnd = range.To;
        DateOnly? previousOldest = null;
        for (var page = 0; ; page++)
        {
            if (page == MaxDividendPages)
            {
                throw new FormatException("Twelve Data /dividends pagination did not finish within the page limit.");
            }

            // adjust=false: amounts as the provider stores them. Its split restatement of dividends was found
            // inconsistent across listings, so splits are checked separately instead of trusted.
            var sourceUrl = $"{_options.BaseUrl.TrimEnd('/')}/dividends" +
                            $"?symbol={Uri.EscapeDataString(symbol.Ticker)}" +
                            MicCodeParam(exchange) +
                            $"&start_date={range.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" +
                            $"&end_date={pageEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" +
                            "&adjust=false";
            var rawKey = DividendsRawKey(symbol, exchange, new DateRange(range.From, pageEnd));
            using var document = await FetchAsync(sourceUrl, rawKey, symbol, exchange, cancellationToken).ConfigureAwait(false);
            firstSourceUrl ??= $"{sourceUrl}&format=JSON";
            currency ??= ReadMetaCurrency(document.RootElement);

            if (!document.RootElement.TryGetProperty("dividends", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("Twelve Data /dividends response has no dividends array.");
            }

            var rows = 0;
            DateOnly? oldest = null;
            foreach (var element in list.EnumerateArray())
            {
                rows++;
                var exDate = DateOnly.ParseExact(element.GetProperty("ex_date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (oldest is null || exDate < oldest)
                {
                    oldest = exDate;
                }

                var amountElement = element.GetProperty("amount");
                var amount = amountElement.ValueKind == JsonValueKind.String
                    // Plain decimal text only: NumberStyles.Number would read "0,284" as 284 through its thousands separator.
                    ? decimal.Parse(amountElement.GetString()!, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)
                    : amountElement.GetDecimal();
                if (amount < 0m)
                {
                    throw new FormatException("Twelve Data returned a negative dividend amount.");
                }

                if (exDate < range.From || exDate > range.To || amount == 0m)
                {
                    continue;
                }

                if (byDate.TryGetValue(exDate, out var existing))
                {
                    if (existing != amount)
                    {
                        throw new FormatException("Twelve Data returned conflicting dividend amounts for one ex-date.");
                    }

                    continue;
                }

                byDate.Add(exDate, amount);
            }

            if (rows < ProviderRowCap || oldest is null || oldest <= range.From)
            {
                break;
            }

            if (previousOldest is not null && oldest >= previousOldest)
            {
                // A full page that does not reach further back cannot be completed (more than ProviderRowCap rows on one
                // date); fail rather than return a silently truncated history.
                throw new FormatException("Twelve Data /dividends pagination did not advance.");
            }

            previousOldest = oldest;
            pageEnd = oldest.Value;
        }

        var dividends = byDate.Select(kv => new CashDividend(kv.Key, kv.Value)).OrderBy(d => d.ExDate).ToList();
        return new DividendList(dividends, currency, firstSourceUrl!);
    }

    /// <summary>The most rows Twelve Data returns for one <c>/dividends</c> or <c>/splits</c> request (it truncates silently).</summary>
    internal const int ProviderRowCap = 100;

    /// <summary>Safety bound on <c>/dividends</c> pages: 50 × 100 rows covers any listed history.</summary>
    internal const int MaxDividendPages = 50;

    /// <summary>
    /// Fetches the splits recorded from <paramref name="from"/> to the later of today and <paramref name="rangeTo"/>:
    /// split-adjusted prices are restated to the present, so splits after the window matter too. Every row must carry
    /// an ISO date and positive JSON-number <c>from_factor</c> and <c>to_factor</c>.
    /// </summary>
    internal async Task<SplitList> FetchSplitsAsync(
        Symbol symbol,
        ExchangeCode? exchange,
        DateOnly from,
        DateOnly rangeTo,
        CancellationToken cancellationToken)
    {
        var asOf = DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime);
        if (asOf < rangeTo)
        {
            asOf = rangeTo;
        }

        var sourceUrl = $"{_options.BaseUrl.TrimEnd('/')}/splits" +
                        $"?symbol={Uri.EscapeDataString(symbol.Ticker)}" +
                        MicCodeParam(exchange) +
                        $"&start_date={from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" +
                        $"&end_date={asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        var rawKey = $"twelvedata/splits/{symbol}/{exchange?.ToString() ?? "any"}/{from.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}-{asOf.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
        using var document = await FetchAsync(sourceUrl, rawKey, symbol, exchange, cancellationToken).ConfigureAwait(false);

        if (!document.RootElement.TryGetProperty("splits", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("Twelve Data /splits response has no splits array.");
        }

        if (list.GetArrayLength() >= ProviderRowCap)
        {
            // Twelve Data truncates silently at ProviderRowCap rows; a full split list may be incomplete.
            throw new FormatException("Twelve Data /splits returned a full page, which may be truncated.");
        }

        var splits = list.EnumerateArray()
            .Select(ParseSplit)
            .OrderBy(split => split.Date)
            .ToList();
        return new SplitList(splits, $"{sourceUrl}&format=JSON");
    }

    /// <summary>
    /// The factor that restates a cash amount listed for <paramref name="exDate"/> to the share basis of the fetch day:
    /// the product of the genuine splits dated after the ex-date. Consolidations are price-neutral and never count.
    /// </summary>
    internal static decimal GenuineFactorAfter(IEnumerable<Split> splits, DateOnly exDate)
    {
        var factor = 1m;
        foreach (var split in splits)
        {
            if (!split.IsConsolidation && split.Date > exDate)
            {
                factor *= split.Factor;
            }
        }

        return factor;
    }

    /// <summary>
    /// <see langword="true"/> when a genuine split is dated on or after <paramref name="earliestExDate"/>: listed cash from that
    /// ex-date on is then not on the split-adjusted price basis. Consolidations never count.
    /// </summary>
    internal static bool GenuineSplitOnOrAfter(IEnumerable<Split> splits, DateOnly earliestExDate) =>
        splits.Any(split => !split.IsConsolidation && split.Date >= earliestExDate);

    /// <summary>
    /// <see langword="true"/> when a genuine split is dated on one of <paramref name="exDates"/>: the listed cash could be per
    /// pre- or post-split share, so its basis cannot be established.
    /// </summary>
    internal static bool GenuineSplitOnExDate(IEnumerable<Split> splits, IEnumerable<DateOnly> exDates)
    {
        var dates = exDates.ToHashSet();
        return splits.Any(split => !split.IsConsolidation && dates.Contains(split.Date));
    }

    /// <summary>The raw-payload key of a <c>/dividends</c> response; shared so both adapters store one document.</summary>
    internal static string DividendsRawKey(Symbol symbol, ExchangeCode? exchange, DateRange range) =>
        $"twelvedata/dividends/{symbol}/{exchange?.ToString() ?? "any"}/{range.From.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}-{range.To.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

    /// <summary>Fetches, persists and identity-checks one fundamentals response; throws on a <c>status=error</c> body.</summary>
    private async Task<JsonDocument> FetchAsync(
        string sourceUrl,
        string rawKey,
        Symbol symbol,
        ExchangeCode? exchange,
        CancellationToken cancellationToken)
    {
        var uri = new Uri($"{sourceUrl}&apikey={Uri.EscapeDataString(_options.ApiKey)}&format=JSON");
        using var stream = await _transport.GetAsync(uri, null, cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await _rawStore.SaveAsync(rawKey, json, cancellationToken).ConfigureAwait(false);

        if (TwelveDataResponse.IsErrorResponse(json))
        {
            throw new TwelveDataApiErrorException("Twelve Data fundamentals request returned status=error.");
        }

        TwelveDataResponse.ValidateIdentity(json, symbol, exchange);
        return JsonDocument.Parse(json);
    }

    private static string? ReadMetaCurrency(JsonElement root) =>
        root.TryGetProperty("meta", out var meta)
        && meta.ValueKind == JsonValueKind.Object
        && meta.TryGetProperty("currency", out var currency)
        && currency.ValueKind == JsonValueKind.String
            ? currency.GetString()
            : null;

    // The ratio must agree with to/from, which makes the factor direction self-checking: live rows read
    // 4-for-1 as from 4, to 1, ratio 0.25 and 994-for-1000 as from 994, to 1000, ratio 1.00604.
    private static Split ParseSplit(JsonElement row)
    {
        var split = new Split(
            DateOnly.ParseExact(row.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            PositiveFactor(row, "from_factor"),
            PositiveFactor(row, "to_factor"));
        var ratio = PositiveFactor(row, "ratio");
        if (Math.Abs(ratio - split.Factor) > split.Factor * 0.001m)
        {
            throw new FormatException("Twelve Data split ratio contradicts its from and to factors.");
        }

        return split;
    }

    /// <summary>
    /// Logs each consolidation dated on or after <paramref name="from"/> at <see cref="LogLevel.Information"/>. A
    /// consolidation is handled correctly (price-neutral), so it is an audit fact, not a data issue: an issue would make a
    /// consumer that rejects any warning discard a correct series.
    /// </summary>
    internal static void LogConsolidations(ILogger logger, Symbol symbol, IEnumerable<Split> splits, DateOnly from)
    {
        foreach (var split in splits.Where(split => split.IsConsolidation && split.Date >= from))
        {
            logger.LogInformation(
                "Twelve Data lists a {From}-for-{To} split for {Symbol} on {Date:yyyy-MM-dd}; it is treated as a price-neutral unit consolidation after a reinvested distribution",
                split.FromFactor,
                split.ToFactor,
                symbol,
                split.Date);
        }
    }

    /// <summary>How many calendar days before a consolidation a listed dividend is treated as possibly reinvested.</summary>
    internal const int ReinvestedSuspicionDays = 7;

    /// <summary>
    /// The consolidation dated on, or up to <see cref="ReinvestedSuspicionDays"/> days after, <paramref name="exDate"/>, if
    /// any: a year-end reinvested (notional) distribution is followed by such a consolidation, so a listed row there may be
    /// that distribution rather than cash. In the one case verified against the issuer (VCN, 2025-12-30) the listed row was
    /// the cash distribution, so this is a suspicion, not a classification.
    /// </summary>
    internal static Split? ConsolidationFollowing(IEnumerable<Split> splits, DateOnly exDate) =>
        splits
            .Where(split => split.IsConsolidation
                && split.Date >= exDate
                && split.Date.DayNumber - exDate.DayNumber <= ReinvestedSuspicionDays)
            .Select(split => (Split?)split)
            .FirstOrDefault();

    private static decimal PositiveFactor(JsonElement row, string name)
    {
        var element = row.GetProperty(name);
        var value = element.ValueKind == JsonValueKind.Number
            ? element.GetDecimal()
            : throw new FormatException($"Twelve Data split {name} must be a JSON number.");
        return value > 0m ? value : throw new FormatException($"Twelve Data split {name} must be positive.");
    }

    internal static string MicCodeParam(ExchangeCode? exchange) =>
        exchange is null ? string.Empty : $"&mic_code={exchange.Value}";

    /// <summary>One cash dividend: ex-date and amount per share in the listing's currency, as listed.</summary>
    internal readonly record struct CashDividend(DateOnly ExDate, decimal Amount);

    /// <summary>The validated dividends of a window, the response's <c>meta.currency</c> text if any, and the key-free source URL.</summary>
    internal sealed record DividendList(IReadOnlyList<CashDividend> Dividends, string? Currency, string SourceUrl);

    /// <summary>The recorded splits, ascending by date, and the key-free source URL.</summary>
    internal sealed record SplitList(IReadOnlyList<Split> Splits, string SourceUrl);

    /// <summary>
    /// One listed split. <see cref="Factor"/> (<c>to_factor / from_factor</c>) is what Twelve Data applies to prices dated
    /// before it: 4-for-1 gives 0.25. A factor in [1, 1.1] is a consolidation after a reinvested distribution, which leaves
    /// a holder's units and price unchanged; Twelve Data nevertheless restates earlier prices for it.
    /// </summary>
    internal readonly record struct Split(DateOnly Date, decimal FromFactor, decimal ToFactor)
    {
        /// <summary>Upper bound of the consolidation band.</summary>
        internal const decimal ConsolidationCeiling = 1.1m;

        internal decimal Factor => ToFactor / FromFactor;

        internal bool IsConsolidation => Factor >= 1m && Factor <= ConsolidationCeiling;
    }
}

/// <summary>Response checks shared by every Twelve Data adapter in this package.</summary>
internal static class TwelveDataResponse
{
    /// <summary>
    /// Checks whether the Twelve Data response indicates an error via the <c>status</c> field.
    /// </summary>
    internal static bool IsErrorResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("status", out var statusProp) &&
               statusProp.ValueKind == JsonValueKind.String &&
               string.Equals(statusProp.GetString(), "error", StringComparison.OrdinalIgnoreCase);
    }

    // Older snapshots omit meta, so absence alone does not disqualify a response. Supplied
    // identity fields must agree with the request; sending mic_code is not proof of identity.
    internal static void ValidateIdentity(string json, Symbol symbol, ExchangeCode? exchange)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("meta", out var meta))
        {
            return;
        }

        if (meta.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Twelve Data time-series metadata must be an object.");
        }

        if (meta.TryGetProperty("symbol", out var responseSymbol)
            && (responseSymbol.ValueKind != JsonValueKind.String
                || !string.Equals(responseSymbol.GetString(), symbol.Ticker, StringComparison.OrdinalIgnoreCase)))
        {
            throw new FormatException("Twelve Data returned a different time-series symbol.");
        }

        if (meta.TryGetProperty("interval", out var interval)
            && (interval.ValueKind != JsonValueKind.String || interval.GetString() != "1day"))
        {
            throw new FormatException("Twelve Data returned a different time-series interval.");
        }

        if (meta.TryGetProperty("mic_code", out var mic)
            && (mic.ValueKind != JsonValueKind.String
                || !Enum.TryParse<ExchangeCode>(mic.GetString(), true, out var returnedExchange)
                || !Enum.IsDefined(returnedExchange)
                || !string.Equals(mic.GetString(), returnedExchange.ToString(), StringComparison.OrdinalIgnoreCase)
                || (exchange is not null && returnedExchange != exchange.Value)))
        {
            throw new FormatException("Twelve Data returned an invalid or conflicting time-series MIC.");
        }

        // Older provider snapshots have only the display exchange name. Recognize the
        // four venues this adapter declares instead of treating a contradictory label as proof.
        if (exchange is not null && !meta.TryGetProperty("mic_code", out _)
            && meta.TryGetProperty("exchange", out var exchangeName))
        {
            var legacyExchange = exchangeName.ValueKind == JsonValueKind.String
                ? exchangeName.GetString()?.ToUpperInvariant() switch
                {
                    "NASDAQ" or "XNAS" => ExchangeCode.XNAS,
                    "NYSE" or "XNYS" => ExchangeCode.XNYS,
                    "TSX" or "XTSE" => ExchangeCode.XTSE,
                    "NEO" or "NEO EXCHANGE" or "NEOE" => ExchangeCode.NEOE,
                    _ => (ExchangeCode?)null,
                }
                : null;
            if (legacyExchange != exchange)
            {
                throw new FormatException("Twelve Data returned an unrecognized or conflicting exchange label.");
            }
        }
    }
}

/// <summary>
/// Signals that Twelve Data returned a <c>status=error</c> JSON body. Caught at the
/// single-symbol boundary and returned as an issue-bearing failed fetch.
/// </summary>
internal sealed class TwelveDataApiErrorException : Exception
{
    internal TwelveDataApiErrorException(string message) : base(message) { }
}
