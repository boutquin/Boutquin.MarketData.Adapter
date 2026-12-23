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

using Boutquin.MarketData.Abstractions.Diagnostics;
using Boutquin.MarketData.Abstractions.ReferenceData;
using Boutquin.MarketData.Abstractions.Requests;
using Boutquin.MarketData.Adapter.Tests.Shared;
using Boutquin.MarketData.Adapter.TwelveData;
using Boutquin.MarketData.Calendars;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Boutquin.MarketData.Adapter.Tests.Unit.TwelveData;

/// <summary>
/// Amendment A1 in the price adapter: Twelve Data restates prices for year-end unit consolidations it lists as splits;
/// the adapter divides that restatement back out, keeps genuine splits, and restates dividends only for genuine splits.
/// </summary>
public sealed class TwelveDataConsolidationTests
{
    private static readonly FakeClock s_clock = new(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));

    private static TwelveDataPriceBarAdapter CreateAdapter(FakeHttpDataTransport transport) =>
        new(transport, new FakeRawDocumentStore(), s_clock, new WeekendOnlyCalendar("TEST"),
            Options.Create(new TwelveDataOptions { ApiKey = "test-key" }), NullLogger<TwelveDataPriceBarAdapter>.Instance);

    private static bool IsPath(Uri uri, string endpoint) => uri.AbsolutePath.EndsWith("/" + endpoint, StringComparison.Ordinal);

    private static FakeHttpDataTransport Transport(string series, string dividends, string splits)
    {
        var transport = new FakeHttpDataTransport();
        transport.RespondDynamic(u => IsPath(u, "time_series"), _ => series);
        transport.RespondDynamic(u => IsPath(u, "dividends"), _ => dividends);
        transport.RespondDynamic(u => IsPath(u, "splits"), _ => splits);
        return transport;
    }

    /// <summary>Bars newest first, OHLC equal to the close, as Twelve Data emits them.</summary>
    private static string Series(params (string Date, string Close, long Volume)[] bars) =>
        "{\"status\":\"ok\",\"values\":[" + string.Join(',', bars.OrderByDescending(b => b.Date, StringComparer.Ordinal).Select(b =>
            $$"""{"datetime":"{{b.Date}}","open":"{{b.Close}}","high":"{{b.Close}}","low":"{{b.Close}}","close":"{{b.Close}}","volume":"{{b.Volume}}"}""")) + "]}";

    private static string Dividends(params (string ExDate, string Amount)[] rows) =>
        "{\"dividends\":[" + string.Join(',', rows.Select(r => $$"""{"ex_date":"{{r.ExDate}}","amount":{{r.Amount}}}""")) + "]}";

    private static string Splits(params (string Date, int From, int To)[] rows) =>
        "{\"splits\":[" + string.Join(',', rows.Select(r => string.Create(CultureInfo.InvariantCulture,
            $$"""{"date":"{{r.Date}}","description":"{{r.From}}-for-{{r.To}} split","ratio":{{(decimal)r.To / r.From}},"from_factor":{{r.From}},"to_factor":{{r.To}}}"""))) + "]}";

    private static PriceHistoryRequest Request(string from, string to) =>
        new([new Symbol("VCN")], new DateRange(D(from), D(to)))
        {
            Basis = TwelveDataPriceBarAdapter.DeliveredPriceBasis,
            Exchange = ExchangeCode.XTSE,
        };

    private static DateOnly D(string iso) => DateOnly.Parse(iso, CultureInfo.InvariantCulture);

    [Fact]
    public async Task Consolidation_restatement_is_undone_and_leaves_no_fake_drop()
    {
        // Live VCN values: raw 65.42 / 65.21 before 2025-12-30, provider-restated by 1000/994 to 65.81489 / 65.60362;
        // raw volume 1000 restated to 994. The 2025-12-30 ex-date carries 0.388 cash.
        var transport = Transport(
            Series(("2025-12-24", "65.81489", 994), ("2025-12-29", "65.60362", 994), ("2025-12-30", "64.80", 1000), ("2025-12-31", "64.50", 1000)),
            Dividends(("2025-12-30", "0.388")),
            Splits(("2025-12-30", 994, 1000)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2025-12-24", "2025-12-31"));

        var bars = result.Payload;
        bars.Select(b => b.Close).Should().Equal(65.81489m * 994m / 1000m, 65.60362m * 994m / 1000m, 64.80m, 64.50m);
        bars.Select(b => b.Open).Should().Equal(bars.Select(b => b.Close));
        bars.Select(b => b.Volume).Should().Equal(1000L, 1000L, 1000L, 1000L);
        (bars[2].AdjustedClose / bars[1].AdjustedClose).Should().Be((64.80m + 0.388m) / (65.60362m * 994m / 1000m));
        result.Issues.Should().BeEmpty("a consolidation is handled correctly and is logged, not reported");
    }

    [Fact]
    public async Task Two_consolidations_compound_and_volume_is_rounded_once()
    {
        var transport = Transport(
            Series(("2025-12-24", "100", 985), ("2025-12-30", "100", 994), ("2025-12-31", "100", 1000)),
            Dividends(),
            Splits(("2025-12-29", 991, 1000), ("2025-12-31", 994, 1000)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2025-12-24", "2025-12-31"));

        result.Payload.Select(b => b.Close).Should().Equal(100m * 994m / 1000m * 991m / 1000m, 100m * 994m / 1000m, 100m);
        result.Payload[0].Volume.Should().Be((long)Math.Round(985m * 1000m / 994m * 1000m / 991m, MidpointRounding.AwayFromZero));
        result.Payload[1].Volume.Should().Be(1000L);
        result.Issues.Should().OnlyContain(i => i.Code.Value != "SPLIT_TREATED_AS_CONSOLIDATION"); // the sparse fixture raises only gap warnings
    }

    [Fact]
    public async Task Only_the_consolidation_is_undone_when_a_genuine_split_is_also_listed()
    {
        var transport = Transport(
            Series(("2025-12-22", "40", 2000), ("2025-12-29", "41", 994), ("2025-12-30", "42", 1000)),
            Dividends(),
            Splits(("2025-12-23", 2, 1), ("2025-12-30", 994, 1000)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2025-12-22", "2025-12-30"));

        // The genuine 2-for-1 restatement stays in the fixture's 40; only the consolidation factor is removed.
        result.Payload.Select(b => b.Close).Should().Equal(40m * 994m / 1000m, 41m * 994m / 1000m, 42m);
        result.Issues.Should().OnlyContain(i => i.Code.Value != "SPLIT_TREATED_AS_CONSOLIDATION"); // the sparse fixture raises only gap warnings
    }

    [Fact]
    public async Task Weekend_ex_date_with_a_genuine_split_before_its_crediting_bar_uses_the_restated_amount()
    {
        // Ex-date Saturday 2024-01-13 (2.00 per pre-split share), genuine 2-for-1 on Monday 2024-01-15, the crediting bar.
        var transport = Transport(
            Series(("2024-01-12", "50", 1000), ("2024-01-15", "51", 1000)),
            Dividends(("2024-01-13", "2")),
            Splits(("2024-01-15", 2, 1)));

        var result = await CreateAdapter(transport).FetchAsync(Request("2024-01-12", "2024-01-15"));

        (result.Payload[1].AdjustedClose / result.Payload[0].AdjustedClose).Should().Be((51m + 1m) / 50m);
        result.Issues.Should().BeEmpty();
    }

    [Fact]
    public async Task Genuine_split_on_a_non_applicable_ex_date_does_not_refuse_prices_but_refuses_dividends()
    {
        var series = Series(("2024-01-08", "10", 1000), ("2024-01-09", "11", 1000));
        var dividends = "{\"meta\":{\"symbol\":\"VCN\",\"currency\":\"CAD\",\"mic_code\":\"XTSE\"},\"dividends\":[{\"ex_date\":\"2024-01-08\",\"amount\":0.5}]}";
        var splits = Splits(("2024-01-08", 2, 1));

        var prices = await CreateAdapter(Transport(series, dividends, splits)).FetchAsync(Request("2024-01-08", "2024-01-09"));
        var payments = await new TwelveDataDividendHistoryAdapter(Transport(series, dividends, splits), new FakeRawDocumentStore(), s_clock,
                Options.Create(new TwelveDataOptions { ApiKey = "test-key" }), NullLogger<TwelveDataDividendHistoryAdapter>.Instance)
            .FetchAsync(new DividendHistoryRequest([new Symbol("VCN")], new DateRange(D("2024-01-08"), D("2024-01-09"))) { Exchange = ExchangeCode.XTSE });

        prices.Payload.Should().HaveCount(2);
        prices.Issues.Should().ContainSingle().Which.Code.Value.Should().Be("DIVIDEND_OUTSIDE_BARS");
        payments.Payload.Should().BeEmpty();
        payments.Issues.Should().ContainSingle().Which.Code.Value.Should().Be("DIVIDEND_SPLIT_BASIS_UNVERIFIED");
    }

    [Theory]
    [InlineData("""{"code":429,"message":"credits","status":"error"}""")]
    [InlineData("""{"splits":{}}""")]
    [InlineData("""{"splits":[{"date":"2025-12-30","ratio":4,"from_factor":4,"to_factor":1}]}""")]
    public async Task Must_fail_unusable_splits_fail_a_window_without_dividends(string splits)
    {
        var transport = Transport(Series(("2024-01-08", "10", 1000), ("2024-01-09", "11", 1000)), Dividends(), splits);

        var result = await CreateAdapter(transport).FetchAsync(Request("2024-01-08", "2024-01-09"));

        result.Payload.Should().BeEmpty();
        result.Issues.Should().Contain(i => i.Code == new IssueCode("FETCH_FAILED"));
        transport.RequestedUris.Count(u => IsPath(u, "splits")).Should().Be(1);
    }
}
