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

using Boutquin.Domain.Enumerations;
using Boutquin.MarketData.Abstractions.Contracts;
using Boutquin.MarketData.Abstractions.Diagnostics;
using Boutquin.MarketData.Abstractions.Records;
using Boutquin.MarketData.Abstractions.ReferenceData;
using Boutquin.MarketData.Abstractions.Requests;
using Boutquin.MarketData.Abstractions.Results;
using Boutquin.MarketData.Adapter.Tests.Shared;
using Boutquin.MarketData.Adapter.Tiingo;
using Boutquin.MarketData.Adapter.TwelveData;
using Boutquin.MarketData.DependencyInjection;
using Boutquin.MarketData.Transport.Http;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Boutquin.MarketData.Adapter.Tests.Integration.TwelveData;

/// <summary>
/// The real kernel composed with the real Tiingo and Twelve Data registrations, with only the network replaced:
/// a Canadian dividend request reaches the Twelve Data adapter, an empty window is an empty success, and a
/// split-basis refusal surfaces as a failed partition rather than as a zero.
/// </summary>
public sealed class TwelveDataDividendHistoryPipelineTests : IDisposable
{
    private const string Meta = "\"meta\":{\"symbol\":\"VCN\",\"currency\":\"CAD\",\"exchange\":\"TSX\",\"mic_code\":\"XTSE\"}";

    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), $"twelvedata-dividend-pipeline-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private ServiceProvider BuildRealHost(FakeHttpDataTransport transport, string slot)
    {
        var root = Path.Combine(_tempDir, slot);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddMarketDataKernel(
            snapshotDirectory: Path.Combine(root, "snapshots"),
            rawDocumentDirectory: Path.Combine(root, "raw"),
            checkpointDirectory: Path.Combine(root, "checkpoints"),
            eventLogDirectory: Path.Combine(root, "events"),
            timeSeriesDirectory: Path.Combine(root, "timeseries"));
        services.AddMarketDataTiingo(o => o.ApiToken = "test-token");
        services.AddMarketDataTwelveData(o => o.ApiKey = "test-key");
        services.AddSingleton<IHttpDataTransport>(transport);
        return services.BuildServiceProvider();
    }

    private static FakeHttpDataTransport Transport(string dividends, string splits = TwelveDataFundamentalsStubTransport.NoSplits)
    {
        var transport = new FakeHttpDataTransport();
        transport.RespondDynamic(u => u.AbsolutePath.EndsWith("/dividends", StringComparison.Ordinal), _ => dividends);
        transport.RespondDynamic(u => u.AbsolutePath.EndsWith("/splits", StringComparison.Ordinal), _ => splits);
        return transport;
    }

    private static DividendHistoryRequest VcnRequest() =>
        new([new Symbol("VCN")], new DateRange(new DateOnly(2020, 1, 1), new DateOnly(2020, 12, 31)))
        {
            Exchange = ExchangeCode.XTSE,
        };

    [Fact]
    public void AddMarketDataTwelveData_registers_the_dividend_adapter()
    {
        using var provider = BuildRealHost(new FakeHttpDataTransport(), "registration");

        provider.GetServices<IDataSourceAdapter<DividendHistoryRequest, DividendPayment>>()
            .Select(a => a.GetType())
            .Should().Contain([typeof(TwelveDataDividendHistoryAdapter), typeof(TiingoDividendHistoryAdapter)]);
    }

    [Fact]
    public async Task Canadian_request_is_served_by_twelve_data_in_cad()
    {
        var transport = Transport("{" + Meta + ",\"dividends\":[{\"ex_date\":\"2020-12-30\",\"amount\":0.236},{\"ex_date\":\"2020-03-31\",\"amount\":0.158}]}");
        using var provider = BuildRealHost(transport, "dispatch");

        var result = await provider.GetRequiredService<IDataPipeline>()
            .ExecuteAsync<DividendHistoryRequest, DividendPayment>(VcnRequest());

        result.Payload.Should().Equal(
            new DividendPayment(new DateOnly(2020, 3, 31), 0.158m, Currency.CAD, DividendType.Unclassified),
            new DividendPayment(new DateOnly(2020, 12, 30), 0.236m, Currency.CAD, DividendType.Unclassified));
        result.Issues.Should().NotContain(i => i.Severity == IssueSeverity.Error);
        result.Issues.Should().BeEmpty("the Boutquin.Trading contract rejects any warning, so a clean success must carry none");
        transport.RequestedUris.Should().OnlyContain(u => u.Host == "api.twelvedata.com");
    }

    [Theory]
    [InlineData(ExchangeCode.XNYS)]
    [InlineData(null)]
    public async Task Must_fail_a_failed_us_fetch_never_falls_back_to_twelve_data(ExchangeCode? exchange)
    {
        // Tiingo fails; Twelve Data would answer. The dividend pipeline has no price-basis guard, so falling back would
        // silently pair Twelve Data dividends with Tiingo prices. The partition must fail instead.
        var transport = new FakeHttpDataTransport();
        transport.RespondTo("tiingo/daily/SPY/prices", "{\"detail\":\"Error: Ticker 'SPY' not found\"}");
        transport.RespondDynamic(u => u.AbsolutePath.EndsWith("/dividends", StringComparison.Ordinal),
            _ => "{\"meta\":{\"symbol\":\"SPY\",\"currency\":\"USD\"},\"dividends\":[{\"ex_date\":\"2024-03-15\",\"amount\":1.595}]}");
        using var provider = BuildRealHost(transport, $"us-fallback-{exchange}");

        var result = await provider.GetRequiredService<IDataPipeline>().ExecuteAsync<DividendHistoryRequest, DividendPayment>(
            new DividendHistoryRequest([new Symbol("SPY")], new DateRange(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31))) { Exchange = exchange });

        result.Payload.Should().BeEmpty();
        result.Issues.Should().Contain(i => i.Code == IssueCode.PartitionFailed);
        transport.RequestedUris.Should().NotContain(u => u.Host == "api.twelvedata.com");
    }

    [Fact]
    public async Task Dividend_free_window_is_an_empty_success()
    {
        var transport = Transport("{" + Meta + ",\"dividends\":[]}");
        using var provider = BuildRealHost(transport, "empty");

        var result = await provider.GetRequiredService<IDataPipeline>()
            .ExecuteAsync<DividendHistoryRequest, DividendPayment>(VcnRequest());

        transport.RequestedUris.Should().ContainSingle();
        result.Payload.Should().BeEmpty();
        result.Coverage.Status.Should().Be(CompletenessStatus.Complete);
        result.Issues.Should().NotContain(i => i.Severity == IssueSeverity.Error);
        result.Issues.Should().NotContain(i => i.Code == IssueCode.PartitionFailed);
    }

    [Fact]
    public async Task Split_basis_refusal_is_a_failed_partition_never_an_empty_success()
    {
        var transport = Transport(
            "{" + Meta + ",\"dividends\":[{\"ex_date\":\"2020-03-31\",\"amount\":0.158}]}",
            "{\"splits\":[{\"date\":\"2020-03-31\",\"description\":\"2-for-1 split\",\"ratio\":0.5,\"from_factor\":2,\"to_factor\":1}]}");
        using var provider = BuildRealHost(transport, "refusal");

        var result = await provider.GetRequiredService<IDataPipeline>()
            .ExecuteAsync<DividendHistoryRequest, DividendPayment>(VcnRequest());

        // A genuine split dated on the ex-date: the adapter refuses with DIVIDEND_SPLIT_BASIS_UNVERIFIED and coverage ratio 0.
        // The pipeline replaces a rejected partition's adapter issues with PARTITION_FAILED, so the specific reason is
        // visible only in logs or on a direct adapter call; the unit tests pin it there.
        transport.RequestedUris.Should().Contain(u => u.AbsolutePath.EndsWith("/splits", StringComparison.Ordinal));
        result.Payload.Should().BeEmpty();
        result.Coverage.Status.Should().NotBe(CompletenessStatus.Complete);
        result.Issues.Should().Contain(i => i.Code == IssueCode.PartitionFailed && i.Severity == IssueSeverity.Error);
    }
}
