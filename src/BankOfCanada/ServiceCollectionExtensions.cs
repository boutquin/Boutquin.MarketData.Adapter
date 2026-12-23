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

using Boutquin.MarketData.Abstractions.Calendars;
using Boutquin.MarketData.Abstractions.Contracts;
using Boutquin.MarketData.Abstractions.Records;
using Boutquin.MarketData.Abstractions.Requests;
using Boutquin.MarketData.Adapter.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Boutquin.MarketData.Adapter.BankOfCanada;

/// <summary>
/// Extension methods for registering Bank of Canada adapters with the dependency injection container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <see cref="BankOfCanadaYieldCurveAdapter"/>, <see cref="BankOfCanadaCorraAdapter"/>,
    /// <see cref="BankOfCanadaFxAdapter"/>, and <see cref="BankOfCanadaPostedRatesAdapter"/> with the service collection.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <param name="configure">An optional action to configure <see cref="BankOfCanadaOptions"/>.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddMarketDataBankOfCanada(
        this IServiceCollection services,
        Action<BankOfCanadaOptions>? configure = null)
    {
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.TryAddKeyedSingleton<IBusinessCalendar>(
            "bankofcanada",
            (_, _) => AdapterCalendarFactory.Create("CAST"));

        services.TryAddKeyedSingleton<IBusinessCalendar>(
            "boc-corra",
            (_, _) => AdapterCalendarFactory.Create("CAST"));

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDataSourceAdapter<YieldCurveQuoteRequest, YieldCurveQuote>, BankOfCanadaYieldCurveAdapter>());

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDataSourceAdapter<OvernightFixingRequest, ScalarObservation>, BankOfCanadaCorraAdapter>());

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDataSourceAdapter<FxHistoryRequest, FxRate>, BankOfCanadaFxAdapter>());

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDataSourceAdapter<EconomicSeriesRequest, ScalarObservation>, BankOfCanadaPostedRatesAdapter>());

        return services;
    }
}
