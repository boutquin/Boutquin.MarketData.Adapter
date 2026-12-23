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
using System.Text;

using Boutquin.Domain.Enumerations;
using Boutquin.MarketData.Abstractions.Diagnostics;
using Boutquin.MarketData.Abstractions.Records;
using Boutquin.MarketData.Abstractions.ReferenceData;
using Boutquin.MarketData.Abstractions.Requests;
using Boutquin.MarketData.Abstractions.Results;
using Boutquin.MarketData.Adapter.Tests.Shared;
using Boutquin.MarketData.Adapter.TwelveData;
using Boutquin.MarketData.Calendars;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Boutquin.MarketData.Adapter.Tests.Unit.TwelveData;

/// <summary>
/// Twelve Data cash-dividend history: listed payments in the response currency, the split-basis refusal shared
/// with the price adapter, event-sparse coverage, and fail-closed handling of every malformed or error response.
/// </summary>
public sealed class TwelveDataDividendHistoryAdapterTests
{
    private const string VcnMeta = "\"meta\":{\"symbol\":\"VCN\",\"name\":\"Vanguard FTSE Canada All Cap Index ETF\",\"currency\":\"CAD\",\"exchange\":\"TSX\",\"mic_code\":\"XTSE\",\"exchange_timezone\":\"America/Toronto\"}";
    private static readonly FakeClock s_clock = new();   // 2024-06-15
    private static readonly IssueCode s_fetchFailed = new("FETCH_FAILED");
    private static readonly IssueCode s_apiError = new("API_ERROR");
    private static readonly IssueCode s_basis = new("DIVIDEND_SPLIT_BASIS_UNVERIFIED");
    private static readonly IssueCode s_currency = new("DIVIDEND_CURRENCY_UNVERIFIED");

    private static TwelveDataDividendHistoryAdapter CreateAdapter(
        FakeHttpDataTransport transport,
        FakeRawDocumentStore? store = null,
        FakeClock? clock = null,
        ILogger<TwelveDataDividendHistoryAdapter>? logger = null) =>
        new(transport, store ?? new FakeRawDocumentStore(), clock ?? s_clock,
            Options.Create(new TwelveDataOptions { ApiKey = "test-key" }),
            logger ?? NullLogger<TwelveDataDividendHistoryAdapter>.Instance);

    private static bool IsPath(Uri uri, string endpoint) => uri.AbsolutePath.EndsWith("/" + endpoint, StringComparison.Ordinal);

    private static FakeHttpDataTransport Transport(string dividends, string? splits = null)
    {
        var transport = new FakeHttpDataTransport();
        transport.RespondDynamic(u => IsPath(u, "dividends"), _ => dividends);
        if (splits is not null)
        {
            transport.RespondDynamic(u => IsPath(u, "splits"), _ => splits);
        }

        return transport;
    }

    private static string Rows(params (string ExDate, string Amount)[] rows) =>
        string.Join(',', rows.Select(r => $$"""{"ex_date":"{{r.ExDate}}","amount":{{r.Amount}}}"""));

    private static string Dividends(string meta, params (string ExDate, string Amount)[] rows) =>
        "{" + (meta.Length > 0 ? meta + "," : string.Empty) + "\"dividends\":[" + Rows(rows) + "]}";

    private static string Splits(params string[] dates) =>
        "{\"splits\":[" + string.Join(',', dates.Select(d => $$"""{"date":"{{d}}","description":"2-for-1 split","ratio":0.5,"from_factor":2,"to_factor":1}""")) + "]}";

    private static DividendHistoryRequest Request(string from, string to, ExchangeCode? exchange = ExchangeCode.XTSE, string ticker = "VCN") =>
        new([new Symbol(ticker)], new DateRange(D(from), D(to))) { Exchange = exchange };

    private static DateOnly D(string iso) => DateOnly.Parse(iso, CultureInfo.InvariantCulture);

    private static void ShouldBeRefusal(DataEnvelope<IReadOnlyList<DividendPayment>> result, IssueCode code)
    {
        result.Payload.Should().BeEmpty();
        result.Coverage.CoverageRatio.Should().Be(0m);
        result.Coverage.Status.Should().Be(CompletenessStatus.Missing);
        result.Issues.Should().ContainSingle().Which.Code.Should().Be(code);
        result.Issues[0].Severity.Should().Be(IssueSeverity.Warning);
        result.Provenance.Should().BeEmpty();
    }

    // ---------- Expected-pass ----------

    [Fact]
    public async Task Vcn_rows_become_ascending_cad_unclassified_payments_with_no_issue()
    {
        var logger = new CapturingLogger<TwelveDataDividendHistoryAdapter>();
        var transport = Transport(
            Dividends(VcnMeta, ("2020-12-30", "0.236"), ("2020-06-22", "0.284"), ("2020-03-31", "0.158")),
            TwelveDataFundamentalsStubTransport.NoSplits);

        var result = await CreateAdapter(transport, logger: logger).FetchAsync(Request("2020-01-01", "2020-12-31"));

        result.Payload.Should().Equal(
            new DividendPayment(D("2020-03-31"), 0.158m, Currency.CAD, DividendType.Unclassified),
            new DividendPayment(D("2020-06-22"), 0.284m, Currency.CAD, DividendType.Unclassified),
            new DividendPayment(D("2020-12-30"), 0.236m, Currency.CAD, DividendType.Unclassified));
        result.Issues.Should().BeEmpty("a clean success carries no issue, so a consumer rejecting any warning keeps working");
        result.Coverage.Status.Should().Be(CompletenessStatus.Complete);
        result.Coverage.RequestedPoints.Should().Be(3);
        result.Coverage.ReturnedPoints.Should().Be(3);
        logger.Entries.Count(e => e.Level == LogLevel.Information && e.Message.Contains("inferred as Unclassified", StringComparison.Ordinal))
            .Should().Be(3);
        result.Provenance.Should().HaveCount(2);
        result.Provenance.Should().OnlyContain(p => p.Provider.Value == "twelvedata" && p.Dataset == "VCN" && p.PriceBasis == null);
        result.Provenance[0].DataDate.Should().Be(D("2020-12-30"));
    }

    [Fact]
    public async Task Empty_list_is_an_empty_success_without_a_splits_call()
    {
        var transport = Transport(Dividends(VcnMeta));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-07-01", "2020-12-01"));

        result.Payload.Should().BeEmpty();
        result.Coverage.Status.Should().Be(CompletenessStatus.Complete);
        result.Issues.Should().BeEmpty("a clean success carries no issue, so a consumer rejecting any warning keeps working");
        transport.RequestedUris.Should().ContainSingle().Which.AbsolutePath.Should().EndWith("/dividends");
    }

    [Fact]
    public async Task Empty_list_without_meta_is_still_an_empty_success()
    {
        var result = await CreateAdapter(Transport(TwelveDataFundamentalsStubTransport.NoDividends))
            .FetchAsync(Request("2020-07-01", "2020-12-01"));

        result.Payload.Should().BeEmpty();
        result.Coverage.Status.Should().Be(CompletenessStatus.Complete);
    }

    [Fact]
    public async Task Identical_repeated_rows_count_once()
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-03-31", "0.158"), ("2020-03-31", "0.158")), TwelveDataFundamentalsStubTransport.NoSplits);

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        result.Payload.Should().ContainSingle().Which.Amount.Should().Be(0.158m);
    }

    [Fact]
    public async Task Out_of_range_and_zero_rows_are_dropped()
    {
        var transport = Transport(
            Dividends(VcnMeta, ("2019-12-30", "0.3"), ("2020-03-31", "0"), ("2020-06-22", "0.284"), ("2021-01-04", "0.2")),
            TwelveDataFundamentalsStubTransport.NoSplits);

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        result.Payload.Select(p => p.ExDate).Should().Equal(D("2020-06-22"));
    }

    [Fact]
    public async Task String_amounts_are_parsed_like_the_price_adapter_does()
    {
        var transport = Transport(VcnMetaJson("""{"ex_date":"2020-06-22","amount":"0.284"}"""), TwelveDataFundamentalsStubTransport.NoSplits);

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        result.Payload.Should().ContainSingle().Which.Amount.Should().Be(0.284m);
    }

    [Fact]
    public async Task Usd_listing_on_a_canadian_venue_takes_the_response_currency()
    {
        const string meta = "\"meta\":{\"symbol\":\"XUS.U\",\"currency\":\"USD\",\"exchange\":\"NEO\",\"mic_code\":\"NEOE\"}";
        var transport = Transport(Dividends(meta, ("2024-06-25", "0.1")), TwelveDataFundamentalsStubTransport.NoSplits);

        var result = await CreateAdapter(transport).FetchAsync(Request("2024-01-01", "2024-06-30", ExchangeCode.NEOE, "XUS.U"));

        result.Payload.Should().ContainSingle().Which.Currency.Should().Be(Currency.USD);
    }

    [Fact]
    public async Task Split_before_the_earliest_ex_date_does_not_block()
    {
        // The /splits request starts at the earliest ex-date, so a provider that still echoes an earlier split
        // must not block the window.
        var transport = Transport(Dividends(VcnMeta, ("2020-06-22", "0.284")), Splits("2020-06-19"));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        result.Payload.Should().ContainSingle();
    }

    // ---------- Provider row cap: /dividends truncates silently at 100 rows ----------

    /// <summary>Monthly ex-dates (the 25th) from <paramref name="first"/> for <paramref name="count"/> months, newest first.</summary>
    private static (string ExDate, string Amount)[] Monthly(DateOnly first, int count, string amount = "0.05") =>
        Enumerable.Range(0, count)
            .Select(i => (first.AddMonths(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), amount))
            .Reverse()
            .ToArray();

    private static FakeHttpDataTransport PagedTransport(Func<string, string> dividendsByEndDate, string? splits = null)
    {
        var transport = new FakeHttpDataTransport();
        transport.RespondDynamic(
            u => IsPath(u, "dividends"),
            u => dividendsByEndDate(System.Web.HttpUtility.ParseQueryString(u.Query)["end_date"]!));
        transport.RespondDynamic(u => IsPath(u, "splits"), _ => splits ?? TwelveDataFundamentalsStubTransport.NoSplits);
        return transport;
    }

    [Fact]
    public async Task A_full_page_is_followed_back_to_the_range_start()
    {
        // 130 monthly rows 2015-01-25 .. 2025-10-25. Page 1 (end 2025-12-31) holds the newest 100: 2017-07-25 .. 2025-10-25.
        // Page 2 ends on page 1's oldest date (inclusive) and returns the remaining 30 plus the boundary row again.
        var all = Monthly(new DateOnly(2015, 1, 25), 130);
        var store = new FakeRawDocumentStore();
        var transport = PagedTransport(end =>
        {
            var endDate = DateOnly.Parse(end, CultureInfo.InvariantCulture);
            return Dividends(VcnMeta, all.Where(r => DateOnly.Parse(r.ExDate, CultureInfo.InvariantCulture) <= endDate).Take(100).ToArray());
        });

        var result = await CreateAdapter(transport, store).FetchAsync(Request("2015-01-01", "2025-12-31"));

        result.Payload.Should().HaveCount(130);
        result.Payload[0].ExDate.Should().Be(D("2015-01-25"));
        result.Payload[^1].ExDate.Should().Be(D("2025-10-25"));
        transport.RequestedUris.Where(u => IsPath(u, "dividends")).Select(u => System.Web.HttpUtility.ParseQueryString(u.Query)["end_date"])
            .Should().Equal("2025-12-31", "2017-07-25");
        store.SavedKeys.Should().Contain(["twelvedata/dividends/VCN/XTSE/20150101-20251231", "twelvedata/dividends/VCN/XTSE/20150101-20170725"]);
        result.Issues.Should().BeEmpty();
    }

    [Fact]
    public async Task Must_fail_a_full_page_that_does_not_reach_further_back()
    {
        var page = Dividends(VcnMeta, Monthly(new DateOnly(2017, 7, 25), 100));
        var result = await CreateAdapter(PagedTransport(_ => page)).FetchAsync(Request("2015-01-01", "2025-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Fact]
    public async Task Must_fail_conflicting_amounts_across_pages()
    {
        var all = Monthly(new DateOnly(2015, 1, 25), 130);
        var transport = PagedTransport(end => end == "2025-12-31"
            ? Dividends(VcnMeta, all.Take(100).ToArray())
            : Dividends(VcnMeta, all.Skip(99).Select((r, i) => i == 0 ? (r.ExDate, "0.06") : r).ToArray()));

        var result = await CreateAdapter(transport).FetchAsync(Request("2015-01-01", "2025-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Fact]
    public async Task Must_fail_a_full_splits_page()
    {
        var splits = "{\"splits\":[" + string.Join(',', Enumerable.Range(0, 100).Select(i =>
            SplitRow(new DateOnly(2000, 1, 3).AddDays(i * 30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), 2, 1))) + "]}";
        var transport = Transport(Dividends(VcnMeta, ("2025-06-20", "0.3")), splits);

        var result = await CreateAdapter(transport).FetchAsync(Request("2025-01-01", "2025-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    // ---------- Must-fail ----------

    [Fact]
    public async Task Negative_amount_fails_the_symbol()
    {
        var result = await CreateAdapter(Transport(Dividends(VcnMeta, ("2020-06-22", "-0.284")), TwelveDataFundamentalsStubTransport.NoSplits))
            .FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Fact]
    public async Task Conflicting_amounts_for_one_ex_date_fail_the_symbol()
    {
        var result = await CreateAdapter(Transport(Dividends(VcnMeta, ("2020-06-22", "0.284"), ("2020-06-22", "0.285")), TwelveDataFundamentalsStubTransport.NoSplits))
            .FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Theory]
    [InlineData("""{"ex_date":"2020-06-22","amount":"0,284"}""")]
    [InlineData("""{"ex_date":"2020-06-22","amount":"n/a"}""")]
    [InlineData("""{"ex_date":"2020-06-22","amount":true}""")]
    [InlineData("""{"amount":0.284}""")]
    [InlineData("""{"ex_date":"22/06/2020","amount":0.284}""")]
    public async Task Malformed_rows_fail_the_symbol(string row)
    {
        var result = await CreateAdapter(Transport(VcnMetaJson(row), TwelveDataFundamentalsStubTransport.NoSplits))
            .FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Theory]
    [InlineData("""{"meta":{"symbol":"VCN"}}""")]
    [InlineData("""{"dividends":{}}""")]
    [InlineData("not json")]
    public async Task Missing_dividends_array_or_invalid_json_fails_the_symbol(string body)
    {
        var result = await CreateAdapter(Transport(body)).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Fact]
    public async Task Error_body_on_dividends_is_an_api_error()
    {
        var result = await CreateAdapter(Transport("""{"code":404,"message":"symbol not found","status":"error"}"""))
            .FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_apiError);
    }

    [Fact]
    public async Task Error_body_on_splits_is_an_api_error()
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-06-22", "0.284")), """{"code":429,"message":"credits","status":"error"}""");

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_apiError);
    }

    // ---------- Amendments A1/A2: consolidations are price-neutral; a later genuine split refuses listed cash ----------

    private static string SplitRow(string date, decimal from, decimal to, decimal? ratio = null) =>
        string.Create(CultureInfo.InvariantCulture,
            $$"""{"date":"{{date}}","description":"{{from}}-for-{{to}} split","ratio":{{ratio ?? to / from}},"from_factor":{{from}},"to_factor":{{to}}}""");

    private static string SplitList(params string[] rows) => "{\"splits\":[" + string.Join(',', rows) + "]}";

    [Theory]
    [InlineData("2020-09-01")] // between the ex-dates
    [InlineData("2020-12-30")] // on the last ex-date
    [InlineData("2024-06-01")] // after the range but before the fake clock's today: prices are restated for it
    public async Task Must_fail_genuine_split_after_the_earliest_ex_date_refuses_listed_cash(string splitDate)
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-06-22", "0.284"), ("2020-12-30", "0.236")), SplitList(SplitRow(splitDate, 4, 1)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_basis);
    }

    [Fact]
    public async Task Must_fail_genuine_split_on_the_monday_crediting_a_saturday_ex_date_refuses()
    {
        var transport = Transport(Dividends(VcnMeta, ("2024-01-13", "0.2")), SplitList(SplitRow("2024-01-15", 2, 1)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2024-01-01", "2024-01-31"));

        ShouldBeRefusal(result, s_basis);
    }

    [Fact]
    public async Task Must_fail_two_genuine_splits_after_the_ex_date_refuse()
    {
        var transport = Transport(
            Dividends(VcnMeta, ("2020-06-22", "0.3")),
            SplitList(SplitRow("2020-07-01", 2, 1), SplitRow("2020-11-02", 3, 1)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_basis);
    }

    [Fact]
    public async Task Genuine_split_before_the_earliest_ex_date_leaves_listed_cash()
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-06-22", "0.284"), ("2020-12-30", "0.236")), SplitList(SplitRow("2020-03-02", 3, 1)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        result.Payload.Select(p => p.Amount).Should().Equal(0.284m, 0.236m);
        result.Issues.Should().BeEmpty("a clean success carries no issue, so a consumer rejecting any warning keeps working");
    }

    [Fact]
    public async Task Must_fail_genuine_split_on_an_ex_date_refuses_the_symbol()
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-06-22", "0.284"), ("2020-12-30", "0.236")), SplitList(SplitRow("2020-12-30", 2, 1)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_basis);
    }

    [Fact]
    public async Task Consolidation_leaves_listed_amounts_and_flags_only_the_coinciding_row()
    {
        // VCN-shaped: the year-end consolidation shares its date with the last cash ex-date.
        var transport = Transport(
            Dividends(VcnMeta, ("2025-09-19", "0.358"), ("2025-12-30", "0.388")),
            SplitList(SplitRow("2025-12-30", 994, 1000, 1.00604m)));

        var result = await CreateAdapter(transport, clock: new FakeClock(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero)))
            .FetchAsync(Request("2025-01-01", "2025-12-31"));

        result.Payload.Select(p => p.Amount).Should().Equal(0.358m, 0.388m);
        var suspected = result.Issues.Should().ContainSingle().Which;
        suspected.Code.Value.Should().Be("DIVIDEND_REINVESTED_SUSPECTED");
        suspected.Message.Should().Contain("2025-12-30").And.Contain("0.388").And.Contain("994-for-1000");
    }

    [Theory]
    [InlineData("2025-12-30", true)]  // consolidation on the ex-date
    [InlineData("2026-01-06", true)]  // 7 days after the ex-date
    [InlineData("2026-01-07", false)] // 8 days after: not flagged
    [InlineData("2025-12-29", false)] // before the ex-date: not flagged
    public async Task Reinvested_suspicion_covers_only_consolidations_on_or_up_to_seven_days_after_the_ex_date(string consolidationDate, bool flagged)
    {
        var transport = Transport(Dividends(VcnMeta, ("2025-12-30", "0.388")), SplitList(SplitRow(consolidationDate, 994, 1000, 1.00604m)));

        var result = await CreateAdapter(transport, clock: new FakeClock(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero)))
            .FetchAsync(Request("2025-01-01", "2025-12-31"));

        result.Payload.Should().ContainSingle().Which.Amount.Should().Be(0.388m, "nothing is excluded");
        result.Issues.Any(i => i.Code.Value == "DIVIDEND_REINVESTED_SUSPECTED").Should().Be(flagged);
    }

    [Fact]
    public async Task A_genuine_split_after_an_ex_date_is_not_a_reinvestment_suspicion()
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-06-22", "0.284")), SplitList(SplitRow("2020-06-24", 2, 1)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        result.Issues.Should().NotContain(i => i.Code.Value == "DIVIDEND_REINVESTED_SUSPECTED");
    }

    [Theory]
    [InlineData(994, 1000, true)]    // VCN 2025
    [InlineData(991, 1000, true)]    // XEQT 2025
    [InlineData(10, 11, true)]       // exactly 1.1
    [InlineData(1, 1, true)]         // exactly 1
    [InlineData(10000, 11001, false)] // 1.1001: above the band
    [InlineData(21, 20, false)]      // 5% stock dividend: adds shares
    [InlineData(4, 1, false)]        // forward split
    [InlineData(1, 10, false)]       // 1-for-10 reverse split
    public async Task Only_factors_between_1_and_1_point_1_are_consolidations_others_refuse_listed_cash(int from, int to, bool consolidation)
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-06-22", "1")), SplitList(SplitRow("2020-09-01", from, to)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        if (consolidation)
        {
            result.Payload.Should().ContainSingle().Which.Amount.Should().Be(1m);
            result.Issues.Should().BeEmpty();
        }
        else
        {
            ShouldBeRefusal(result, s_basis);
        }

        result.Issues.Should().NotContain(i => i.Code.Value == "DIVIDENDS_RESTATED_FOR_SPLITS");
    }

    [Fact]
    public async Task Splits_request_runs_from_the_range_start_to_the_later_of_today_and_the_range_end()
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-12-30", "0.236"), ("2020-06-22", "0.284")), TwelveDataFundamentalsStubTransport.NoSplits);

        await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));
        var futureEnd = Transport(Dividends(VcnMeta, ("2020-06-22", "0.284")), TwelveDataFundamentalsStubTransport.NoSplits);
        await CreateAdapter(futureEnd).FetchAsync(Request("2020-01-01", "2025-01-31"));

        var splits = transport.RequestedUris.Single(u => IsPath(u, "splits")).Query;
        splits.Should().Contain("start_date=2020-01-01").And.Contain("end_date=2024-06-15");
        futureEnd.RequestedUris.Single(u => IsPath(u, "splits")).Query.Should().Contain("end_date=2025-01-31");
    }

    [Theory]
    [InlineData("""{"date":"2020-09-01","ratio":0.25,"to_factor":1}""")]
    [InlineData("""{"date":"2020-09-01","ratio":0.25,"from_factor":0,"to_factor":1}""")]
    [InlineData("""{"date":"2020-09-01","ratio":-0.25,"from_factor":-4,"to_factor":1}""")]
    [InlineData("""{"date":"2020-09-01","ratio":0.25,"from_factor":"4","to_factor":1}""")]
    [InlineData("""{"date":"2020-09-01","ratio":0.25,"from_factor":4,"to_factor":null}""")]
    [InlineData("""{"date":"2020-09-01","ratio":4,"from_factor":4,"to_factor":1}""")]
    [InlineData("""{"date":"2020-09-01","from_factor":4,"to_factor":1}""")]
    public async Task Must_fail_split_rows_with_bad_factors_or_a_contradicting_ratio(string row)
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-06-22", "0.284")), SplitList(row));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Theory]
    [InlineData("{\"splits\":{}}")]
    [InlineData("{\"meta\":{\"symbol\":\"VCN\"}}")]
    [InlineData("""{"splits":[{"date":"June 2020"}]}""")]
    [InlineData("""{"splits":[{"ratio":0.5}]}""")]
    public async Task Malformed_splits_fail_the_symbol(string splits)
    {
        var transport = Transport(Dividends(VcnMeta, ("2020-06-22", "0.284")), splits);

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"meta\":{\"symbol\":\"VCN\"}")]
    [InlineData("\"meta\":{\"symbol\":\"VCN\",\"currency\":\"cad\"}")]
    [InlineData("\"meta\":{\"symbol\":\"VCN\",\"currency\":\"124\"}")]
    [InlineData("\"meta\":{\"symbol\":\"VCN\",\"currency\":\"ZZZ\"}")]
    [InlineData("\"meta\":{\"symbol\":\"VCN\",\"currency\":\"Unspecified\"}")]
    [InlineData("\"meta\":{\"symbol\":\"VCN\",\"currency\":124}")]
    public async Task Payments_without_a_recognisable_currency_are_refused(string meta)
    {
        var transport = Transport(Dividends(meta, ("2020-06-22", "0.284")), TwelveDataFundamentalsStubTransport.NoSplits);

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_currency);
    }

    [Theory]
    [InlineData("\"meta\":{\"symbol\":\"VFV\",\"currency\":\"CAD\",\"mic_code\":\"XTSE\"}")]
    [InlineData("\"meta\":{\"symbol\":\"VCN\",\"currency\":\"CAD\",\"mic_code\":\"NEOE\"}")]
    [InlineData("\"meta\":{\"symbol\":\"VCN\",\"currency\":\"CAD\",\"exchange\":\"NYSE\"}")]
    public async Task Response_for_another_listing_fails_the_symbol(string meta)
    {
        var transport = Transport(Dividends(meta, ("2020-06-22", "0.284")), TwelveDataFundamentalsStubTransport.NoSplits);

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Fact]
    public async Task Transport_failure_fails_the_symbol()
    {
        var transport = Transport(Dividends(VcnMeta));
        transport.ThrowOnNext(new HttpRequestException("boom"));

        var result = await CreateAdapter(transport).FetchAsync(Request("2020-01-01", "2020-12-31"));

        ShouldBeRefusal(result, s_fetchFailed);
    }

    [Fact]
    public async Task Cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => CreateAdapter(Transport(Dividends(VcnMeta))).FetchAsync(Request("2020-01-01", "2020-12-31"), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---------- Routing ----------

    [Fact]
    public void CanHandle_accepts_one_symbol_on_a_supported_venue_or_none()
    {
        var adapter = CreateAdapter(new FakeHttpDataTransport());
        var range = new DateRange(D("2020-01-01"), D("2020-12-31"));

        adapter.CanHandle(Request("2020-01-01", "2020-12-31", ExchangeCode.XTSE)).Should().BeTrue();
        adapter.CanHandle(Request("2020-01-01", "2020-12-31", ExchangeCode.NEOE)).Should().BeTrue();
        // No venue or a US venue is refused, so a failed Tiingo fetch can never fall back to Twelve Data dividends.
        adapter.CanHandle(Request("2020-01-01", "2020-12-31", ExchangeCode.XNYS)).Should().BeFalse();
        adapter.CanHandle(Request("2020-01-01", "2020-12-31", ExchangeCode.XNAS)).Should().BeFalse();
        adapter.CanHandle(Request("2020-01-01", "2020-12-31", null)).Should().BeFalse();
        adapter.CanHandle(Request("2020-01-01", "2020-12-31", ExchangeCode.XLON)).Should().BeFalse();
        adapter.CanHandle(new DividendHistoryRequest([new Symbol("VCN"), new Symbol("XIC")], range)).Should().BeFalse();
        adapter.Priority.Should().Be(50);
        adapter.ProviderKey.Value.Should().Be("twelvedata");
    }

    [Fact]
    public async Task FetchAsync_rejects_requests_CanHandle_refuses_before_any_io()
    {
        var transport = new FakeHttpDataTransport();
        var adapter = CreateAdapter(transport);
        var range = new DateRange(D("2020-01-01"), D("2020-12-31"));

        var multi = () => adapter.FetchAsync(new DividendHistoryRequest([new Symbol("VCN"), new Symbol("XIC")], range));
        var venue = () => adapter.FetchAsync(Request("2020-01-01", "2020-12-31", ExchangeCode.XLON));
        var nullRequest = () => adapter.FetchAsync(null!);

        await multi.Should().ThrowAsync<ArgumentException>();
        await venue.Should().ThrowAsync<ArgumentException>();
        await nullRequest.Should().ThrowAsync<ArgumentNullException>();
        transport.RequestedUris.Should().BeEmpty();
    }

    // ---------- Parity with the price adapter ----------

    [Fact]
    public async Task Dividends_url_and_raw_key_equal_the_price_adapters_and_carry_no_api_key()
    {
        var dividendTransport = Transport(Dividends(VcnMeta, ("2024-01-10", "1")), TwelveDataFundamentalsStubTransport.NoSplits);
        var dividendStore = new FakeRawDocumentStore();
        var dividends = await CreateAdapter(dividendTransport, dividendStore).FetchAsync(Request("2024-01-08", "2024-01-31"));

        var priceTransport = PriceTransport(Dividends(VcnMeta, ("2024-01-10", "1")));
        var priceStore = new FakeRawDocumentStore();
        await CreatePriceAdapter(priceTransport, priceStore).FetchAsync(PriceRequest());

        dividendTransport.RequestedUris.Single(u => IsPath(u, "dividends"))
            .Should().Be(priceTransport.RequestedUris.Single(u => IsPath(u, "dividends")));
        dividendStore.SavedKeys.Should().Contain("twelvedata/dividends/VCN/XTSE/20240108-20240131");
        priceStore.SavedKeys.Should().Contain("twelvedata/dividends/VCN/XTSE/20240108-20240131");
        dividends.Provenance.Should().OnlyContain(p => !p.SourceUrl!.Contains("apikey", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Every_credited_bar_return_reconciles_to_the_dividend_adapters_amounts()
    {
        // Ex-dates: 2024-01-08 (on the first bar: not credited), 2024-01-10 (credited to 01-10),
        // Saturday 2024-01-13 and Sunday 2024-01-14 (both credited to Monday 01-15), 2024-01-20 (after the last bar).
        var listing = Dividends(VcnMeta, ("2024-01-08", "0.5"), ("2024-01-10", "1.25"), ("2024-01-13", "0.4"), ("2024-01-14", "0.35"), ("2024-01-20", "0.7"));

        // A consolidation on 2024-01-12 (after the 01-10 ex-date) must be undone in the closes and leave listed D pairing.
        var splits = SplitList(SplitRow("2024-01-12", 994, 1000, 1.00604m));
        var dividends = await CreateAdapter(Transport(listing, splits)).FetchAsync(Request("2024-01-08", "2024-01-31"));
        var prices = await CreatePriceAdapter(PriceTransport(listing, splits), new FakeRawDocumentStore()).FetchAsync(PriceRequest());

        dividends.Payload.Select(p => p.ExDate).Should().Equal(D("2024-01-08"), D("2024-01-10"), D("2024-01-13"), D("2024-01-14"), D("2024-01-20"));
        prices.Issues.Count(i => i.Code.Value == "DIVIDEND_OUTSIDE_BARS").Should().Be(2);
        prices.Payload[1].Close.Should().Be(41.60m * 994m / 1000m);

        var bars = prices.Payload.ToList();
        var credited = new Dictionary<int, decimal>();
        foreach (var payment in dividends.Payload)
        {
            var index = bars.FindIndex(b => b.Date >= payment.ExDate);
            if (payment.ExDate > bars[0].Date && payment.ExDate <= bars[^1].Date)
            {
                credited[index] = credited.GetValueOrDefault(index) + payment.Amount;
            }
        }

        credited.Keys.Select(i => bars[i].Date).Should().Equal(D("2024-01-10"), D("2024-01-15"));
        for (var i = 1; i < bars.Count; i++)
        {
            var ratio = bars[i].AdjustedClose / bars[i - 1].AdjustedClose * (bars[i - 1].Close / bars[i].Close);
            var expected = (bars[i].Close + credited.GetValueOrDefault(i)) / bars[i].Close;
            ((double)Math.Abs(ratio - expected) / (double)expected).Should().BeLessThan(1e-12d, $"bar {bars[i].Date}");
        }
    }

    private static TwelveDataPriceBarAdapter CreatePriceAdapter(FakeHttpDataTransport transport, FakeRawDocumentStore store) =>
        new(transport, store, s_clock, new WeekendOnlyCalendar("TEST"),
            Options.Create(new TwelveDataOptions { ApiKey = "test-key" }), NullLogger<TwelveDataPriceBarAdapter>.Instance);

    private static PriceHistoryRequest PriceRequest() =>
        new([new Symbol("VCN")], new DateRange(D("2024-01-08"), D("2024-01-31")))
        {
            Basis = TwelveDataPriceBarAdapter.DeliveredPriceBasis,
            Exchange = ExchangeCode.XTSE,
        };

    private static FakeHttpDataTransport PriceTransport(string dividends, string splits = TwelveDataFundamentalsStubTransport.NoSplits)
    {
        var transport = Transport(dividends, splits);
        var series = new StringBuilder("""{"meta":{"symbol":"VCN","interval":"1day","mic_code":"XTSE"},"status":"ok","values":[""");
        var closes = new[] { ("2024-01-15", "41.80"), ("2024-01-12", "42.10"), ("2024-01-11", "41.95"), ("2024-01-10", "40.70"), ("2024-01-09", "41.60"), ("2024-01-08", "41.20") };
        series.Append(string.Join(',', closes.Select(c => $$"""{"datetime":"{{c.Item1}}","open":"{{c.Item2}}","high":"{{c.Item2}}","low":"{{c.Item2}}","close":"{{c.Item2}}","volume":"1000"}""")));
        series.Append("]}");
        var body = series.ToString();
        transport.RespondDynamic(u => IsPath(u, "time_series"), _ => body);
        return transport;
    }

    private static string VcnMetaJson(string row) => "{" + VcnMeta + ",\"dividends\":[" + row + "]}";

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
