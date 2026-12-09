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
using NUnit.Framework;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Securities;

namespace QuantConnect.Tests.Common.Orders
{
    [TestFixture]
    public class MarketOnCloseOrderTests
    {
        private static readonly SecurityExchangeHours Hours = MarketHoursDatabase.FromDataFolder()
            .GetExchangeHours(Market.USA, Symbols.SPY, SecurityType.Equity);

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
        public void IsNeverForTheCloseAtSubmissionUnlessOptedIn()
        {
            MarketOnCloseOrder.FillDailyDataAtSubmissionClose = false;
            var close = new DateTime(2015, 6, 5, 16, 0, 0);
            Assert.IsFalse(MarketOnCloseOrder.IsForCloseAtSubmission(Hours, close, Configs(Resolution.Daily), close));
            Assert.AreEqual(new DateTime(2015, 6, 8, 16, 0, 0), MarketOnCloseOrder.GetMarketClose(Hours, close, Configs(Resolution.Daily), close));
        }

        private static SubscriptionDataConfig[] Configs(Resolution resolution)
        {
            return new[]
            {
                new SubscriptionDataConfig(typeof(TradeBar), Symbols.SPY, resolution, TimeZones.NewYork, TimeZones.NewYork,
                    true, false, false)
            };
        }

        // Friday 2015-06-05 closes at 16:00; Friday 2015-11-27 closes early, at 13:00
        [TestCase("2015-06-05 16:00:00", Resolution.Daily, true)]
        [TestCase("2015-11-27 13:00:00", Resolution.Daily, true)]
        [TestCase("2015-06-05 15:59:00", Resolution.Daily, false)]
        [TestCase("2015-06-05 16:01:00", Resolution.Daily, false)]
        [TestCase("2015-06-06 16:00:00", Resolution.Daily, false)]
        [TestCase("2015-06-05 16:00:00", Resolution.Minute, false)]
        [TestCase("2015-06-05 16:00:00", Resolution.Hour, false)]
        public void IsForTheCloseAtSubmissionOnlyAtACloseOfDailyOnlyData(string localTime, Resolution resolution, bool expected)
        {
            var time = DateTime.Parse(localTime);
            Assert.AreEqual(expected, MarketOnCloseOrder.IsForCloseAtSubmission(Hours, time, Configs(resolution), time));
        }

        [Test]
        public void IsNotForTheCloseAtSubmissionWithoutSubscriptionsOrWithAnIntradayOne()
        {
            var close = new DateTime(2015, 6, 5, 16, 0, 0);
            Assert.IsFalse(MarketOnCloseOrder.IsForCloseAtSubmission(Hours, close, Array.Empty<SubscriptionDataConfig>(), close));
            Assert.IsFalse(MarketOnCloseOrder.IsForCloseAtSubmission(Hours, close, null, close));
            var mixed = new[] { Configs(Resolution.Daily)[0], Configs(Resolution.Minute)[0] };
            Assert.IsFalse(MarketOnCloseOrder.IsForCloseAtSubmission(Hours, close, mixed, close));
        }

        [Test]
        public void IsNotForTheCloseAtSubmissionWhenTheCachedBarIsNotThatClosesBar()
        {
            // Without daily bars ending at the close, D's bar arrives after midnight: at D's close the cache still
            // holds D-1's bar, which ended at D's midnight
            var close = new DateTime(2015, 6, 5, 16, 0, 0);
            Assert.IsFalse(MarketOnCloseOrder.IsForCloseAtSubmission(Hours, close, Configs(Resolution.Daily), close.Date));
            Assert.IsFalse(MarketOnCloseOrder.IsForCloseAtSubmission(Hours, close, Configs(Resolution.Daily), null));
            Assert.AreEqual(new DateTime(2015, 6, 8, 16, 0, 0), MarketOnCloseOrder.GetMarketClose(Hours, close, Configs(Resolution.Daily), close.Date));
        }

        [TestCase("2015-06-05 16:00:00", Resolution.Daily, "2015-06-05 16:00:00")]
        [TestCase("2015-06-05 16:00:00", Resolution.Minute, "2015-06-08 16:00:00")]
        [TestCase("2015-06-05 15:00:00", Resolution.Daily, "2015-06-05 16:00:00")]
        [TestCase("2015-11-27 13:00:00", Resolution.Daily, "2015-11-27 13:00:00")]
        public void GetMarketCloseIsInclusiveOnlyForTheCloseAtSubmission(string localTime, Resolution resolution, string expected)
        {
            Assert.AreEqual(DateTime.Parse(expected),
                MarketOnCloseOrder.GetMarketClose(Hours, DateTime.Parse(localTime), Configs(resolution), DateTime.Parse(localTime)));
        }
    }
}
