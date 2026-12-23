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

using Boutquin.Domain.Enumerations;

using Boutquin.MarketData.Abstractions.Contracts;
using Boutquin.MarketData.Abstractions.Diagnostics;
using Boutquin.MarketData.Abstractions.Provenance;
using Boutquin.MarketData.Abstractions.Records;
using Boutquin.MarketData.Abstractions.ReferenceData;
using Boutquin.MarketData.Abstractions.Requests;
using Boutquin.MarketData.Abstractions.Results;
using Boutquin.MarketData.Transport.Http;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Boutquin.MarketData.Adapter.TwelveData;

/// <summary>
/// Fetches cash-dividend history for one listing from Twelve Data's <c>/dividends</c> endpoint, emitting one
/// <see cref="DividendPayment"/> per ex-date on which Twelve Data lists a positive cash amount.
/// </summary>
/// <remarks>
/// <para>
/// <b>Venues and routing.</b> The adapter serves only requests whose <see cref="DividendHistoryRequest.Exchange"/> is
/// XTSE or NEOE (Cboe Canada), at priority 50. A request without a venue, or for a US venue, is not handled: the
/// dividend pipeline has no price-basis guard, so accepting it would let a failed Tiingo fetch fall back to Twelve Data
/// and silently pair one provider's dividends with the other's prices. US dividends come from Tiingo. Twelve Data's US
/// service is also unusable today (it rejects <c>mic_code=XNYS</c>/<c>XNAS</c> for many listings and labels them
/// <c>ARCX</c>/<c>XNGS</c>, which the identity check rejects). Set <see cref="DividendHistoryRequest.Exchange"/> on every
/// Canadian request; a venue-less Canadian ticker reaches Tiingo's US namespace instead.
/// </para>
/// <para>
/// <b>Records.</b> <see cref="DividendPayment.Amount"/> is Twelve Data's listed cash per share on the ex-date,
/// requested unadjusted (<c>adjust=false</c>), never restated and never rounded: the same meaning as the Tiingo dividend
/// adapter's amounts and the kernel's definition, so it serves discrete-dividend option pricing and original-share tax
/// lots as well as yield. <see cref="DividendPayment.Currency"/> is the response's <c>meta.currency</c>, never inferred
/// from the venue (a Toronto listing may trade in US dollars). Every payment is typed
/// <see cref="DividendType.Unclassified"/>: Twelve Data lists one cash total per ex-date with no category breakdown,
/// which for a fund blends income, return of capital and capital gains, so no tax character is asserted. The
/// inference is logged at <see cref="LogLevel.Information"/> for every payment. Identical repeated rows count once,
/// zero amounts and rows outside the inclusive range are ignored.
/// </para>
/// <para>
/// <b>Share basis.</b> Returned amounts pair exactly with <see cref="TwelveDataPriceBarAdapter"/>'s split-adjusted
/// <see cref="Bar.Close"/>, because the adapter refuses whenever they would not. It reads <c>/splits</c> from the range
/// start to the later of today and the range end and classifies each row by its factor <c>to_factor / from_factor</c>.
/// A factor in [1, 1.1] is the year-end unit consolidation that follows a reinvested Canadian ETF distribution (VCN
/// <c>994-for-1000</c>, 2025-12-30): a holder keeps the same units at the same price, so it never affects an amount or
/// causes a refusal; it is logged at <see cref="LogLevel.Information"/>. Every other row is a genuine split,
/// for which Twelve Data restates earlier prices. When a genuine split is dated on or after the earliest returned
/// ex-date, listed cash would not match the restated prices, so the symbol is refused with
/// <c>DIVIDEND_SPLIT_BASIS_UNVERIFIED</c> and no payments; request a window starting after the split. The check runs
/// as of the fetch day and the kernel caches each window by its exact range without revalidating it, so a cached success
/// predates any later split: after a genuine split, invalidate or re-request every cached dividend and price window for
/// that symbol whose range starts before the split date (the dividend request then refuses). A consolidation above 1.1 (a reinvested distribution above about 9% of NAV) is misread as a genuine split and
/// refuses the window; unlisted splits cannot be detected.
/// </para>
/// <para>
/// <b>Listed events only</b> (limitation <c>twelvedata_dividends_listed_events_only</c>, documented, not reported per
/// response). Twelve Data omits some cash distributions (VCN on XTSE for 2020 lists nothing between 2020-06-22 and
/// 2020-12-30; XUS.U on NEOE lists none at all for 2020–2026) and may list a reinvested or notional distribution as
/// cash. Income, yield or tax computed from these records covers listed events only, and an empty window means Twelve
/// Data listed none, not a verified zero. A listed dividend whose ex-date is on, or up to seven days before, a
/// consolidation carries a <c>DIVIDEND_REINVESTED_SUSPECTED</c> warning: such a consolidation follows a reinvested
/// distribution, so the row may be that non-cash distribution. It is still returned, because in the one case checked
/// against the issuer (VCN, 2025-12-30: listed 0.388 = cash $0.38809; the reinvested $0.34994 is not listed) it was cash;
/// confirm against issuer data before paying such an amount out. Issues are reserved for refusals and for conditions that
/// need a consumer action; this always-true caveat and correctly handled consolidations are logged, never reported, so a consumer
/// that treats any warning as failure keeps working.
/// </para>
/// <para>
/// <b>Coverage and failures.</b> Coverage is event-sparse, as for the Tiingo dividend adapter: a successful
/// request reports complete coverage whatever the number of ex-dates, including none, which the kernel accepts
/// as an empty success. A refusal reports coverage ratio 0, so the pipeline treats it as failed and never as a
/// zero. <c>API_ERROR</c> marks a <c>status=error</c> body from <c>/dividends</c> or <c>/splits</c>;
/// <c>FETCH_FAILED</c> marks a transport failure, a response for a different symbol or venue, or malformed
/// content (no list, an unparseable date or amount, a negative amount, conflicting amounts for one ex-date, or a
/// split row without positive numeric factors and an agreeing <c>ratio</c>); <c>DIVIDEND_CURRENCY_UNVERIFIED</c> marks payments without a recognisable <c>meta.currency</c>.
/// Parsing and validation are shared with the price adapter, so the two cannot disagree about what Twelve Data
/// listed. Through <c>IDataPipeline</c> a refused partition surfaces as <c>PARTITION_FAILED</c>; the specific code
/// above is visible on a direct adapter call and in the logs. Caller cancellation propagates.
/// </para>
/// <para>
/// <b>Provider cost and raw payloads.</b> Twelve Data returns at most the most recent 100 rows per <c>/dividends</c>
/// request and truncates silently, so a full page is followed by another ending on its oldest ex-date until a page comes
/// back short (one more call per about eight years of a monthly payer); a page that does not reach further back fails the
/// symbol. Otherwise each fetch makes one <c>/dividends</c> call, plus one <c>/splits</c>
/// call when the window has a payment; both requests and raw keys equal the price adapter's for the same window
/// and fetch day. Twelve Data bills both as fundamentals endpoints, which need a plan that
/// includes fundamentals data and cost more credits per call than a <c>/time_series</c> page. The
/// <c>/dividends</c> request and its raw key (<c>twelvedata/dividends/{symbol}/{venue|any}/{from}-{to}</c>) are
/// identical to the price adapter's for the same symbol, venue and range, so the raw store keeps one document;
/// credits are not shared, because neither adapter reads the raw store and the kernel caches records per type.
/// </para>
/// <para>
/// Exactly one symbol is accepted because <see cref="DividendPayment"/> carries no symbol. Partition batches
/// before dispatch and keep each envelope keyed by its symbol.
/// </para>
/// </remarks>
public sealed class TwelveDataDividendHistoryAdapter
    : IDataSourceAdapter<DividendHistoryRequest, DividendPayment>, IPrioritizedAdapter
{
    private static readonly IReadOnlySet<ExchangeCode> s_supportedExchanges =
        new HashSet<ExchangeCode>
        {
            ExchangeCode.XTSE,
            ExchangeCode.NEOE,
        };

    private readonly IClock _clock;
    private readonly TwelveDataOptions _options;
    private readonly ILogger<TwelveDataDividendHistoryAdapter> _logger;
    private readonly TwelveDataCorporateActions _corporateActions;

    /// <summary>
    /// Initializes a new instance of the <see cref="TwelveDataDividendHistoryAdapter"/> class.
    /// </summary>
    /// <param name="transport">HTTP transport for making API requests.</param>
    /// <param name="rawStore">Store for persisting raw API responses before parsing.</param>
    /// <param name="clock">Clock for provenance timestamps and the as-of end of the split check.</param>
    /// <param name="options">Twelve Data-specific configuration (base URL and API key).</param>
    /// <param name="logger">Logger for diagnostic output and classification-inference events.</param>
    /// <exception cref="ArgumentNullException">Any required collaborator is <see langword="null"/>.</exception>
    public TwelveDataDividendHistoryAdapter(
        IHttpDataTransport transport,
        IRawDocumentStore rawStore,
        IClock clock,
        IOptions<TwelveDataOptions> options,
        ILogger<TwelveDataDividendHistoryAdapter> logger)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(rawStore);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _clock = clock;
        _options = options.Value;
        _logger = logger;
        _corporateActions = new TwelveDataCorporateActions(transport, rawStore, clock, _options);
    }

    /// <summary>Identifies Twelve Data in provenance records and adapter selection.</summary>
    /// <value>The provider code <c>twelvedata</c>.</value>
    public ProviderCode ProviderKey => new("twelvedata");

    /// <summary>Orders this adapter in the fallback chain; adapters with higher ranks are attempted first.</summary>
    /// <value><c>50</c>, below the Tiingo dividend adapter's <c>100</c>.</value>
    public int Priority => 50;

    /// <summary>Checks the request against this adapter's routing constraints without performing I/O.</summary>
    /// <param name="request">The dividend-history request to evaluate.</param>
    /// <returns>
    /// <see langword="true"/> when the request has exactly one symbol and its <see cref="DividendHistoryRequest.Exchange"/>
    /// is XTSE or NEOE; otherwise <see langword="false"/>. This does not guarantee provider availability.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public bool CanHandle(DividendHistoryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Symbols.Count == 1
            && request.Exchange is not null
            && s_supportedExchanges.Contains(request.Exchange.Value);
    }

    /// <summary>
    /// Fetches Twelve Data's listed cash dividends for one symbol, persists the raw JSON, verifies the share basis
    /// and currency, and returns one <see cref="DividendPayment"/> per positive ex-date.
    /// </summary>
    /// <param name="request">A dividend-history request with exactly one symbol and an XTSE or NEOE venue.</param>
    /// <param name="cancellationToken">Cancels transport, response reading and raw-payload persistence.</param>
    /// <returns>
    /// A task yielding the payments in ascending ex-date order with event-sparse coverage, provenance for each
    /// provider call, and issues. A refusal or failure returns no payments, coverage ratio 0 and a warning
    /// issue naming the reason; a clean success carries no issue.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="request"/> does not have exactly one symbol or an XTSE or NEOE venue, or the configured
    /// Twelve Data base URL is not a clean absolute HTTPS endpoint.
    /// </exception>
    /// <exception cref="OperationCanceledException">The caller or a dependency cancels the operation.</exception>
    public async Task<DataEnvelope<IReadOnlyList<DividendPayment>>> FetchAsync(
        DividendHistoryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!CanHandle(request))
        {
            throw new ArgumentException(
                "Twelve Data dividend fetches require exactly one symbol with an XTSE or NEOE venue. "
                + "Partition multi-symbol requests before adapter dispatch.",
                nameof(request));
        }

        _options.ValidateEndpoint();
        var symbol = request.Symbols[0];
        var provenance = new List<DataProvenance>();

        try
        {
            var dividendList = await _corporateActions.FetchDividendsAsync(symbol, request.Exchange, request.Range, cancellationToken).ConfigureAwait(false);
            var dividends = dividendList.Dividends;
            provenance.Add(CreateProvenance(symbol, dividendList.SourceUrl, dividends.Count > 0 ? dividends[^1].ExDate : null));

            if (dividends.Count == 0)
            {
                return Success([], provenance, []);
            }

            if (!TryParseCurrency(dividendList.Currency, out var currency))
            {
                _logger.LogWarning("Twelve Data dividend response for {Symbol} has no recognisable currency", symbol);
                return Refusal("DIVIDEND_CURRENCY_UNVERIFIED",
                    $"Twelve Data listed dividends for symbol '{symbol}' without a recognisable currency; no payments were returned.",
                    provenance);
            }

            var splitList = await _corporateActions.FetchSplitsAsync(symbol, request.Exchange, request.Range.From, request.Range.To, cancellationToken).ConfigureAwait(false);
            var splits = splitList.Splits;
            provenance.Add(CreateProvenance(symbol, splitList.SourceUrl, splits.Count > 0 ? splits[^1].Date : null));
            var earliestExDate = dividends[0].ExDate;
            if (TwelveDataCorporateActions.GenuineSplitOnOrAfter(splits, earliestExDate))
            {
                _logger.LogWarning("Twelve Data lists a split on or after the ex-date {ExDate:yyyy-MM-dd} for {Symbol}; listed cash would not pair with split-adjusted prices", earliestExDate, symbol);
                return Refusal("DIVIDEND_SPLIT_BASIS_UNVERIFIED",
                    $"Twelve Data lists a split on or after the ex-date {earliestExDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} for symbol '{symbol}', so the listed cash amounts are not on the split-adjusted price basis; no payments were returned. Request a window starting after the split.",
                    provenance);
            }

            var payments = new List<DividendPayment>(dividends.Count);
            foreach (var dividend in dividends)
            {
                _logger.LogInformation(
                    "Twelve Data lists {Symbol} {Amount} {Currency} on ex-date {ExDate:yyyy-MM-dd} as a single per-date " +
                    "cash total with no category breakdown, so the dividend category is inferred as " +
                    "{Classification} rather than assigned a jurisdictional default.",
                    symbol,
                    dividend.Amount,
                    currency,
                    dividend.ExDate,
                    nameof(DividendType.Unclassified));
                payments.Add(new DividendPayment(dividend.ExDate, dividend.Amount, currency, DividendType.Unclassified));
            }

            TwelveDataCorporateActions.LogConsolidations(_logger, symbol, splits, request.Range.From);
            var notes = new List<DataIssue>();
            foreach (var dividend in dividends)
            {
                if (TwelveDataCorporateActions.ConsolidationFollowing(splits, dividend.ExDate) is { } consolidation)
                {
                    notes.Add(new DataIssue(new IssueCode("DIVIDEND_REINVESTED_SUSPECTED"), IssueSeverity.Warning,
                        $"Twelve Data lists {dividend.Amount.ToString(CultureInfo.InvariantCulture)} for symbol '{symbol}' on ex-date {dividend.ExDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}, and a {consolidation.FromFactor.ToString(CultureInfo.InvariantCulture)}-for-{consolidation.ToFactor.ToString(CultureInfo.InvariantCulture)} unit consolidation on {consolidation.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} marks a reinvested (non-cash) distribution. The listed amount may be that distribution rather than cash; confirm against the issuer before paying it out. (For VCN on 2025-12-30 the listed amount was the cash distribution.)"));
                }
            }
            _logger.LogInformation("Fetched {Count} dividends for {Symbol} from Twelve Data", payments.Count, symbol);

            return Success(payments, provenance, notes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TwelveDataApiErrorException)
        {
            _logger.LogWarning("Twelve Data returned an error response for {Symbol} dividends or splits", symbol);
            return Refusal("API_ERROR", $"Twelve Data returned an error for symbol '{symbol}' dividends or splits.", provenance);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to fetch dividends for {Symbol} from Twelve Data ({ExceptionType})", symbol, ex.GetType().Name);
            return Refusal("FETCH_FAILED", $"Twelve Data dividend or split data for symbol '{symbol}' could not be used; no payments were returned.", provenance);
        }
    }

    private static DataEnvelope<IReadOnlyList<DividendPayment>> Success(
        IReadOnlyList<DividendPayment> payments,
        List<DataProvenance> provenance,
        IReadOnlyList<DataIssue> notes) =>
        new(
            payments,
            new DataCoverage(RequestedPoints: payments.Count, ReturnedPoints: payments.Count, MissingPoints: 0, CoverageRatio: 1m),
            notes,
            provenance);

    // Provenance from a refused symbol is dropped: nothing it describes is returned.
    private static DataEnvelope<IReadOnlyList<DividendPayment>> Refusal(
        string code,
        string message,
        List<DataProvenance> provenance)
    {
        provenance.Clear();
        return new(
            [],
            new DataCoverage(RequestedPoints: 0, ReturnedPoints: 0, MissingPoints: 0, CoverageRatio: 0m),
            [new DataIssue(new IssueCode(code), IssueSeverity.Warning, message)],
            provenance);
    }

    /// <summary>Accepts only a three-letter upper-case ISO code that names a defined currency member.</summary>
    private static bool TryParseCurrency(string? text, out Currency currency)
    {
        currency = default;
        return text is { Length: 3 }
            && text.All(c => c is >= 'A' and <= 'Z')
            && Enum.TryParse(text, ignoreCase: false, out currency)
            && Enum.IsDefined(currency);
    }

    private DataProvenance CreateProvenance(Symbol symbol, string sourceUrl, DateOnly? dataDate) => new(
        Provider: new ProviderCode("twelvedata"),
        Dataset: symbol.Ticker,
        LicenseFlag: LicenseType.Free,
        RetrievalMode: RetrievalMode.Api,
        Freshness: FreshnessClass.EndOfDay,
        RetrievedAtUtc: _clock.UtcNow,
        SourceUrl: sourceUrl,
        DataDate: dataDate);
}
