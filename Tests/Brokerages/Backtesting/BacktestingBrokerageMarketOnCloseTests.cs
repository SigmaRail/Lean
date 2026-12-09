/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using QuantConnect.Brokerages.Backtesting;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Lean.Engine.DataFeeds;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Tests.Brokerages.Backtesting
{
    [TestFixture]
    public class BacktestingBrokerageMarketOnCloseTests
    {
        private static readonly DateTime Open = new DateTime(2015, 6, 5, 9, 30, 0);
        private static readonly DateTime Close = new DateTime(2015, 6, 5, 16, 0, 0);

        [SetUp]
        public void SetUp()
        {
            MarketOnCloseOrder.FillDailyDataAtSubmissionClose = true;
        }

        [TearDown]
        public void TearDown()
        {
            MarketOnCloseOrder.FillDailyDataAtSubmissionClose = false;
        }

        [Test]
        public void WithoutTheOptInAMarketOnCloseOrderOfDailyDataSubmittedAtTheCloseWaitsForTheNextStep()
        {
            MarketOnCloseOrder.FillDailyDataAtSubmissionClose = false;
            var (algorithm, brokerage, events) = Setup(Resolution.Daily);
            using var _ = brokerage;
            brokerage.PlaceOrder(new MarketOnCloseOrder(Symbols.SPY, 10, algorithm.UtcTime) { Id = 1, Status = OrderStatus.New });

            brokerage.Scan();

            Assert.IsFalse(events.Any(e => e.Status == OrderStatus.Filled));
        }

        [Test]
        public void AMarketOnCloseOrderOfDailyDataWithoutBarsEndingAtTheCloseDoesNotFillAtTheStaleClose()
        {
            // DailyPreciseEndTime false: at D's close the cache still holds D-1's bar, which ended at D's midnight
            var (algorithm, brokerage, events) = Setup(Resolution.Daily);
            using var _ = brokerage;
            var previous = Open.Date.AddDays(-1);
            algorithm.Securities[Symbols.SPY].SetMarketPrice(new TradeBar(previous, Symbols.SPY, 90m, 92m, 89m, 91m, 1000, Time.OneDay));
            brokerage.PlaceOrder(new MarketOnCloseOrder(Symbols.SPY, 10, algorithm.UtcTime) { Id = 1, Status = OrderStatus.New });

            brokerage.Scan();

            Assert.IsFalse(events.Any(e => e.Status == OrderStatus.Filled));
        }

        private static (AlgorithmStub, BacktestingBrokerage, List<OrderEvent>) Setup(Resolution resolution)
        {
            var algorithm = new AlgorithmStub(new MockDataFeed());
            var spy = algorithm.AddEquity("SPY", resolution);
            // this test is about when the order fills, not the buying power check, which needs an order ticket
            spy.SetBuyingPowerModel(new NullBuyingPowerModel());
            algorithm.PostInitialize();
            algorithm.SetDateTime(Close.ConvertToUtc(TimeZones.NewYork));
            spy.SetMarketPrice(new TradeBar(Open, Symbols.SPY, 100m, 102m, 99m, 101m, 1000, Close - Open));
            algorithm.SetFinishedWarmingUp();
            var brokerage = new BacktestingBrokerage(algorithm);
            var events = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (sender, orderEvents) => events.AddRange(orderEvents);
            return (algorithm, brokerage, events);
        }

        [Test]
        public void AMarketOnCloseOrderOfDailyDataSubmittedAtTheCloseFillsAtThatCloseInItsOwnStep()
        {
            var (algorithm, brokerage, events) = Setup(Resolution.Daily);
            using var _ = brokerage;
            var order = new MarketOnCloseOrder(Symbols.SPY, 10, algorithm.UtcTime) { Id = 1, Status = OrderStatus.New };
            brokerage.PlaceOrder(order);

            brokerage.Scan();

            var fill = events.Single(e => e.Status == OrderStatus.Filled);
            Assert.AreEqual(10, fill.FillQuantity);
            Assert.AreEqual(101m, fill.FillPrice);
            Assert.AreEqual(algorithm.UtcTime, fill.UtcTime);
        }

        [Test]
        public void AMarketOnCloseOrderOfIntradayDataSubmittedAtTheCloseWaitsForTheNextClose()
        {
            var (algorithm, brokerage, events) = Setup(Resolution.Minute);
            using var _ = brokerage;
            brokerage.PlaceOrder(new MarketOnCloseOrder(Symbols.SPY, 10, algorithm.UtcTime) { Id = 1, Status = OrderStatus.New });

            brokerage.Scan();

            Assert.IsFalse(events.Any(e => e.Status == OrderStatus.Filled));
        }

        [Test]
        public void AMarketOnCloseOrderOfDailyDataSubmittedBeforeTheCloseStillWaitsForTheNextStep()
        {
            var (algorithm, brokerage, events) = Setup(Resolution.Daily);
            using var _ = brokerage;
            algorithm.SetDateTime(Close.AddHours(-1).ConvertToUtc(TimeZones.NewYork));
            brokerage.PlaceOrder(new MarketOnCloseOrder(Symbols.SPY, 10, algorithm.UtcTime) { Id = 1, Status = OrderStatus.New });

            brokerage.Scan();

            Assert.IsFalse(events.Any(e => e.Status == OrderStatus.Filled));
        }
    }
}
