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
using Boutquin.MarketData.Abstractions.Diagnostics;
using Boutquin.MarketData.Abstractions.Provenance;
using Boutquin.MarketData.Abstractions.Records;
using Boutquin.MarketData.Abstractions.Requests;
using Boutquin.MarketData.Abstractions.Results;
using Boutquin.MarketData.Transport.Http;

using Microsoft.Extensions.Options;

namespace Boutquin.MarketData.Adapter.BankOfCanada;

/// <summary>Retrieves weekly Canadian chartered-bank posted rates for one-year GICs and five-year conventional mortgages.</summary>
/// <remarks>The Bank of Canada compiles these indicative rates. Each observation is a decimal annual rate attributed to its Wednesday
/// observation date. Valet supplies no historical publication timestamp or revision vintage in this response.</remarks>
public sealed class BankOfCanadaPostedRatesAdapter : IDataSourceAdapter<EconomicSeriesRequest, ScalarObservation>, IPrioritizedAdapter
{
    private readonly IHttpDataTransport _transport;
    private readonly IRawDocumentStore _rawStore;
    private readonly IClock _clock;
    private readonly BankOfCanadaOptions _options;

    /// <summary>Creates the posted-rate adapter with its Valet transport, raw document store, clock and endpoint configuration.</summary>
    /// <param name="transport">Borrowed transport used to read the selected Valet endpoint.</param>
    /// <param name="rawStore">Borrowed store receiving the unmodified JSON before parsing.</param>
    /// <param name="clock">Clock providing retrieval time for provenance.</param>
    /// <param name="options">Bank of Canada Valet endpoint configuration.</param>
    public BankOfCanadaPostedRatesAdapter(IHttpDataTransport transport, IRawDocumentStore rawStore, IClock clock, IOptions<BankOfCanadaOptions> options)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(rawStore);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);
        _transport = transport;
        _rawStore = rawStore;
        _clock = clock;
        _options = options.Value;
    }

    /// <summary>The stable provider identity <c>boc-posted-rates</c>.</summary>
    public ProviderCode ProviderKey => new("boc-posted-rates");

    /// <summary>Routing rank for explicitly identified Bank of Canada weekly rate requests.</summary>
    public int Priority => 200;

    /// <summary>Recognizes the two explicitly namespaced weekly economic series.</summary>
    /// <param name="request">A dated economic-series request with explicit weekly frequency.</param>
    /// <returns>True for BOC:V80691339 or BOC:V80691335 at weekly frequency.</returns>
    public bool CanHandle(EconomicSeriesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Frequency == DataFrequency.Weekly && request.SeriesId.Value is "BOC:V80691339" or "BOC:V80691335";
    }

    /// <summary>Retrieves, persists and validates a Valet response for a requested posted-rate series.</summary>
    /// <param name="request">One supported weekly series and an inclusive range of observation dates.</param>
    /// <param name="cancellationToken">Cancels transport, persistence or parsing.</param>
    /// <returns>Wednesday coverage, dated missing-observation issues, original source identity and normalized observations.</returns>
    /// <exception cref="ArgumentException">The identifier or frequency is outside the supported set.</exception>
    /// <exception cref="OperationCanceledException">The request was cancelled.</exception>
    /// <remarks>Transport and persistence failures and invalid payloads return error envelopes. No rows from a malformed response are emitted.</remarks>
    public async Task<DataEnvelope<IReadOnlyList<ScalarObservation>>> FetchAsync(EconomicSeriesRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanHandle(request))
        {
            throw new ArgumentException("Only the two named weekly Bank of Canada posted-rate series are supported.", nameof(request));
        }
        var code = request.SeriesId.Value[4..];
        if (!Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0)
        {
            throw new InvalidOperationException("The Valet base URL must be HTTPS without user info, query or fragment.");
        }
        var url = FormattableString.Invariant($"{origin.AbsoluteUri.TrimEnd('/')}/observations/{code}/json?start_date={request.Range.From:yyyy-MM-dd}&end_date={request.Range.To:yyyy-MM-dd}");
        int first = request.Range.From.DayNumber + ((int)DayOfWeek.Wednesday - (int)request.Range.From.DayOfWeek + 7) % 7;
        int last = request.Range.To.DayNumber;
        int expected = first <= last ? (last - first) / 7 + 1 : 0;
        var retrieved = _clock.UtcNow;
        DataProvenance Source(DateOnly? latest) => new(ProviderKey, request.SeriesId.Value, LicenseType.Redistribution, RetrievalMode.Api,
            FreshnessClass.Unknown, retrieved, url, latest);
        DataEnvelope<IReadOnlyList<ScalarObservation>> Failure(string issue, string reason) =>
            new([], new DataCoverage(expected, 0, expected, 0m), [new DataIssue(new IssueCode(issue), IssueSeverity.Error, reason)], [Source(null)]);

        string json;
        try
        {
            using var stream = await _transport.GetAsync(new Uri(url), null, cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            var storeKey = FormattableString.Invariant($"boc/posted-rates/{code}/{request.Range.From:yyyyMMdd}-{request.Range.To:yyyyMMdd}/{retrieved.UtcTicks}");
            await _rawStore.SaveAsync(storeKey, json, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failure("FETCH_FAILED", "The Valet posted-rate response could not be retrieved or persisted.");
        }

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var detail = doc.RootElement.GetProperty("seriesDetail");
            var series = detail.GetProperty(code);
            var metadata = series.GetProperty("metadata");
            if (detail.EnumerateObject().Count() != 1 || series.GetProperty("dateFormat").GetString() != "weekly" ||
                metadata.GetProperty("unit").GetString() != "Percent" || metadata.GetProperty("frequency").GetString() != "Weekly")
            {
                return Failure("INVALID_SERIES", "The Valet series, frequency or source unit differs from the posted-rate contract.");
            }

            var values = new SortedDictionary<DateOnly, ScalarObservation>();
            var seen = new HashSet<DateOnly>();
            foreach (var row in doc.RootElement.GetProperty("observations").EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!DateOnly.TryParseExact(row.GetProperty("d").GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) || date.DayOfWeek != DayOfWeek.Wednesday || date < request.Range.From ||
                    date > request.Range.To || !seen.Add(date) || row.EnumerateObject().Any(p => p.Name != "d" && p.Name != code))
                {
                    return Failure("INVALID_OBSERVATION", "A posted-rate observation has an invalid, out-of-range or repeated date or an unexpected series.");
                }
                if (!row.TryGetProperty(code, out var point))
                {
                    continue;
                }
                var raw = point.GetProperty("v").GetString();
                if (string.IsNullOrEmpty(raw))
                {
                    continue;
                }
                if (!TryNormalize(raw, out var rate))
                {
                    return Failure("INVALID_OBSERVATION", "The posted percentage cannot be converted exactly to a decimal annual rate.");
                }
                values.Add(date, new ScalarObservation(date, rate, "decimal-rate"));
            }
            var issues = new List<DataIssue>();
            for (int day = first; day <= last; day += 7)
            {
                var date = DateOnly.FromDayNumber(day);
                if (!values.ContainsKey(date))
                {
                    issues.Add(new(new IssueCode("MISSING_OBSERVATION"), IssueSeverity.Warning,
                        FormattableString.Invariant($"No posted rate for {code} on {date:yyyy-MM-dd}.")));
                }
            }
            if (expected > 0 && values.Count == 0)
            {
                issues.Add(new(new IssueCode("NO_DATA"), IssueSeverity.Error, "No weekly posted rates were returned for the expected dates."));
            }
            var coverage = new DataCoverage(expected, values.Count, expected - values.Count, expected == 0 ? 1m : (decimal)values.Count / expected)
            {
                WeeklyObservationDay = expected == 0 || values.Count > 0 ? DayOfWeek.Wednesday : null
            };
            return new(values.Values.ToArray(), coverage, issues, [Source(values.Count == 0 ? null : values.Keys.Last())]);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return Failure("INVALID_PAYLOAD", "The Valet posted-rate response has an invalid JSON shape.");
        }
    }

    private static bool TryNormalize(string raw, out decimal rate)
    {
        rate = 0m;
        if (!decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent))
        {
            return false;
        }
        // Compare source digits so decimal parsing cannot silently round a long coefficient.
        var magnitude = raw.TrimStart('+', '-').TrimStart('0');
        if (magnitude.Contains('.', StringComparison.Ordinal))
        {
            magnitude = magnitude.TrimEnd('0').TrimEnd('.');
        }
        var canonical = decimal.Abs(percent).ToString("0.############################", CultureInfo.InvariantCulture).TrimStart('0');
        if (magnitude != canonical)
        {
            return false;
        }
        rate = percent / 100m;
        return rate * 100m == percent;
    }
}
