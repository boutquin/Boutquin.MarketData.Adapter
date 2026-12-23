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
using System.Security.Cryptography;

using Boutquin.MarketData.Abstractions.Contracts;
using Boutquin.MarketData.Abstractions.Diagnostics;
using Boutquin.MarketData.Abstractions.Provenance;
using Boutquin.MarketData.Abstractions.Records;
using Boutquin.MarketData.Abstractions.ReferenceData;
using Boutquin.MarketData.Abstractions.Requests;
using Boutquin.MarketData.Abstractions.Results;
using Boutquin.MarketData.Adapter.BankOfCanada;
using Boutquin.MarketData.Adapter.Fred;
using Boutquin.MarketData.Adapter.Tests.Shared;
using Boutquin.MarketData.Calendars;
using Boutquin.MarketData.DependencyInjection;
using Boutquin.MarketData.Transport.Http;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace Boutquin.MarketData.Adapter.Tests.Integration.BankOfCanada;

public sealed class BankOfCanadaPostedRateTests(ITestOutputHelper output)
{
    private static readonly DateOnly s_start = new(2024, 1, 3);
    private static readonly DateOnly s_end = new(2024, 1, 10);
    private const string Gic = "V80691339";

    private static EconomicSeriesRequest Request(string code, DateOnly? start = null, DateOnly? end = null) =>
        new(new EconomicSeriesId("BOC:" + code), new DateRange(start ?? s_start, end ?? s_end), DataFrequency.Weekly);

    private static async Task<DataEnvelope<IReadOnlyList<ScalarObservation>>> Fetch(string code, string json, DateOnly? start = null, DateOnly? end = null)
    {
        var transport = new FakeHttpDataTransport();
        var store = new FakeRawDocumentStore();
        transport.RespondTo("observations/" + code, json);
        var adapter = new BankOfCanadaPostedRatesAdapter(transport, store, new FakeClock(), Options.Create(new BankOfCanadaOptions()));
        var result = await adapter.FetchAsync(Request(code, start, end), CancellationToken.None);
        var stored = store.Store.Single();
        stored.Value.Should().Be(json);
        stored.Key.Should().Be(FormattableString.Invariant(
            $"boc/posted-rates/{code}/{start ?? s_start:yyyyMMdd}-{end ?? s_end:yyyyMMdd}/{result.Provenance.Single().RetrievedAtUtc.UtcTicks}"));
        transport.RequestedUris.Single().AbsoluteUri.Should().Be(FormattableString.Invariant(
            $"https://www.bankofcanada.ca/valet/observations/{code}/json?start_date={start ?? s_start:yyyy-MM-dd}&end_date={end ?? s_end:yyyy-MM-dd}"));
        return result;
    }

    [Theory]
    [InlineData(Gic, "0.0465", "9a080a344fe0fa3dae3602f8b8c917b57d91bf41648cd939963c145ca73e90ee")]
    [InlineData("V80691335", "0.0704", "71757683b8a456b1e5f83cdb0e5d062d13d7198ac0444006f40193f3c431b711")]
    public async Task Valet_january_fixture_retains_identity_and_once_normalized_values(string code, string expected, string digest)
    {
        var bytes = GoldenFileHelper.LoadBytes($"testdata/bankofcanada/{code}.json");
        Convert.ToHexStringLower(SHA256.HashData(bytes)).Should().Be(digest);
        var raw = GoldenFileHelper.LoadText($"testdata/bankofcanada/{code}.json");
        var result = await Fetch(code, raw);
        result.Payload.Select(x => x.Date).Should().Equal(s_start, s_end);
        result.Payload.Should().OnlyContain(x => x.Units == "decimal-rate" && x.Value == decimal.Parse(expected, CultureInfo.InvariantCulture));
        result.Coverage.Should().Be(new DataCoverage(2, 2, 0, 1m) { WeeklyObservationDay = DayOfWeek.Wednesday });
        result.Issues.Should().BeEmpty();
        var source = result.Provenance.Single();
        source.Provider.Value.Should().Be("boc-posted-rates");
        source.Dataset.Should().Be("BOC:" + code);
        source.DataDate.Should().Be(s_end);
        source.LicenseFlag.Should().Be(LicenseType.Redistribution);
        source.RetrievedAtUtc.Should().Be(new FakeClock().UtcNow);
    }

    private static string Response(string rows) =>
        """{"seriesDetail":{"V80691339":{"dateFormat":"weekly","metadata":{"unit":"Percent","frequency":"Weekly"}}},"observations":[""" + rows + "]}";

    private const string First = """{"d":"2024-01-03","V80691339":{"v":"0.125"}}""";
    private const string Next = """{"d":"2024-01-10","V80691339":{"v":"-0.25"}}""";

    [Fact]
    public async Task Percent_below_one_and_negative_percent_have_no_magnitude_heuristic()
    {
        var result = await Fetch(Gic, Response(Next + "," + First));
        result.Payload.Select(x => x.Value).Should().Equal(0.00125m, -0.0025m);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""",{"d":"2024-01-10","V80691339":{"v":null}}""")]
    [InlineData(""",{"d":"2024-01-10"}""")]
    public async Task Absent_wednesday_retains_one_row_and_the_missing_date(string tail)
    {
        var result = await Fetch(Gic, Response(First + tail));
        result.Payload.Should().ContainSingle();
        result.Coverage.Should().Be(new DataCoverage(2, 1, 1, 0.5m) { WeeklyObservationDay = DayOfWeek.Wednesday });
        result.Issues.Should().ContainSingle(i => i.Code.Value == "MISSING_OBSERVATION" && i.Message.Contains("2024-01-10"));
    }

    [Theory]
    [InlineData("2024-01-04", "2024-01-09", 0)]
    [InlineData("2024-01-03", "2024-01-03", 1)]
    [InlineData("2024-01-04", "2024-01-10", 1)]
    [InlineData("2024-01-03", "2024-01-10", 2)]
    public async Task Coverage_counts_only_wednesdays_including_both_endpoints(string from, string to, int expected)
    {
        var result = await Fetch(Gic, Response(""), DateOnly.ParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateOnly.ParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture));
        result.Coverage.Should().Be(new DataCoverage(expected, 0, expected, expected == 0 ? 1m : 0m)
        {
            WeeklyObservationDay = expected == 0 ? DayOfWeek.Wednesday : null
        });
        result.Issues.Count(i => i.Code.Value == "MISSING_OBSERVATION").Should().Be(expected);
    }

    [Fact]
    public async Task The_pinned_generic_week_count_has_no_wednesday_anchor()
    {
        var request = Request(Gic, s_start.AddDays(1), s_end.AddDays(-1));
        int generic = CoverageComputation.CountExpectedPoints(new WeekendOnlyCalendar("test"), request.Range, request.Frequency);
        var actual = await Fetch(Gic, Response(""), request.Range.From, request.Range.To);
        generic.Should().Be(1);
        actual.Coverage.RequestedPoints.Should().Be(0);
    }

    [Fact]
    public async Task Rebound_kernel_mixed_weekly_read_and_reopened_cache_preserve_the_wednesday_grid()
    {
        var transport = new FakeHttpDataTransport();
        transport.RespondTo("end_date=2024-01-03", Response(First));
        transport.RespondTo("start_date=2024-01-04&end_date=2024-01-17", Response(Next));
        var root = Path.Combine(Path.GetTempPath(), $"posted-rate-coverage-{Guid.NewGuid():N}");
        try
        {
            ServiceProvider Open()
            {
                var services = new ServiceCollection();
                services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
                services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
                services.AddSingleton<IHttpDataTransport>(transport);
                services.AddMarketDataKernel(snapshotDirectory: Path.Combine(root, "snapshots"), rawDocumentDirectory: Path.Combine(root, "raw"),
                    checkpointDirectory: Path.Combine(root, "checkpoints"), eventLogDirectory: Path.Combine(root, "events"),
                    timeSeriesDirectory: Path.Combine(root, "timeseries"), configurePipeline: options =>
                    {
                        options.UseTimeSeriesStore = true;
                        options.L1CacheTtl = TimeSpan.Zero;
                        options.TimeSeriesStalenessMaxAge = null;
                    });
                services.AddMarketDataBankOfCanada();
                return services.BuildServiceProvider();
            }
            using (var seedProvider = Open())
            {
                var first = await seedProvider.GetRequiredService<IDataPipeline>()
                    .ExecuteAsync<EconomicSeriesRequest, ScalarObservation>(Request(Gic, end: s_start));
                first.Coverage.Should().Be(new DataCoverage(1, 1, 0, 1m) { WeeklyObservationDay = DayOfWeek.Wednesday });
            }
            using var provider = Open();
            var pipeline = provider.GetRequiredService<IDataPipeline>();
            var merged = await pipeline.ExecuteAsync<EconomicSeriesRequest, ScalarObservation>(Request(Gic, end: s_end.AddDays(7)));
            transport.RequestedUris.Select(u => u.Query).Should().Equal(
                "?start_date=2024-01-03&end_date=2024-01-03", "?start_date=2024-01-04&end_date=2024-01-17");
            merged.Payload.Select(o => o.Date).Should().Equal(s_start, s_end);
            merged.Payload.Select(o => o.Value).Should().Equal(0.00125m, -0.0025m);
            merged.Coverage.Should().Be(new DataCoverage(3, 2, 1, 2m / 3m) { WeeklyObservationDay = DayOfWeek.Wednesday });
            output.WriteLine($"Candidate kernel mixed read requested={merged.Coverage.RequestedPoints}, returned={merged.Coverage.ReturnedPoints}, missing={merged.Coverage.MissingPoints}.");
            foreach (var (from, to, requested, returned) in new[] { (1, 6, 0, 0), (3, 7, 1, 1), (0, 7, 2, 2) })
            {
                var sliced = await pipeline.ExecuteAsync<EconomicSeriesRequest, ScalarObservation>(Request(Gic, s_start.AddDays(from), s_start.AddDays(to)));
                sliced.Coverage.Should().Be(new DataCoverage(requested, returned, 0, 1m) { WeeklyObservationDay = DayOfWeek.Wednesday });
            }
            var missingTail = () => pipeline.ExecuteAsync<EconomicSeriesRequest, ScalarObservation>(Request(Gic, s_end, s_end.AddDays(7)));
            await missingTail.Should().ThrowAsync<InvalidOperationException>();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("Percent", "Decimal")]
    [InlineData("Weekly", "Daily")]
    [InlineData("weekly", "monthly")]
    [InlineData("V80691339", "V80691335")]
    [InlineData("2024-01-10", "2024-01-11")]
    [InlineData("2024-01-10", "2024-01-17")]
    [InlineData("2024-01-10", "2024-01-03")]
    [InlineData("2024-01-10", "2024-02-32")]
    [InlineData("-0.25", "1,00")]
    [InlineData("-0.25", "0.0000000000000000000000000001")]
    public async Task Wrong_metadata_ambiguous_dates_and_inexact_values_refuse_all_rows(string before, string after)
    {
        var actual = await Fetch(Gic, Response(First + "," + Next).Replace(before, after, StringComparison.Ordinal));
        actual.Payload.Should().BeEmpty();
        actual.Coverage.Should().Be(new DataCoverage(2, 0, 2, 0m));
        actual.Issues.Should().ContainSingle(i => i.Severity == IssueSeverity.Error);
    }

    [Fact]
    public async Task Duplicate_observations_refuse_even_when_values_agree()
    {
        var result = await Fetch(Gic, Response(First + "," + First));
        result.Payload.Should().BeEmpty();
        result.Issues.Should().ContainSingle(i => i.Code.Value == "INVALID_OBSERVATION");
    }

    [Fact]
    public void Only_the_weekly_posted_rate_adapter_routes_the_reserved_names()
    {
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IHttpDataTransport>(new FakeHttpDataTransport());
        services.AddSingleton<IRawDocumentStore>(new FakeRawDocumentStore());
        services.AddSingleton<IClock>(new FakeClock());
        services.AddMarketDataFred(o => o.ApiKey = "offline");
        services.AddMarketDataBankOfCanada();
        services.AddMarketDataBankOfCanada();
        using var provider = services.BuildServiceProvider();
        var adapters = provider.GetServices<IDataSourceAdapter<EconomicSeriesRequest, ScalarObservation>>().ToArray();
        foreach (string code in new[] { Gic, "V80691335" })
        {
            var request = Request(code);
            var single = adapters.Single(a => a.CanHandle(request));
            single.Should().BeOfType<BankOfCanadaPostedRatesAdapter>();
            ((BankOfCanadaPostedRatesAdapter)single).Priority.Should().Be(200);
            var daily = request with { Frequency = DataFrequency.Daily };
            adapters.Should().NotContain(a => a.CanHandle(daily));
        }
        var ordinary = new EconomicSeriesRequest(new("DGS10"), Request(Gic).Range);
        adapters.Single(a => a.CanHandle(ordinary)).Should().BeOfType<FredEconomicSeriesAdapter>();
    }
}
