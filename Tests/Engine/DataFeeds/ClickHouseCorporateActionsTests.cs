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
using QuantConnect.Data.Auxiliary;
using QuantConnect.Data.Market;
using QuantConnect.Lean.Engine.DataFeeds;
using Row = QuantConnect.Lean.Engine.DataFeeds.ClickHouseCorporateActions.ActionRow;
using Close = QuantConnect.Lean.Engine.DataFeeds.ClickHouseCorporateActions.RawClose;

namespace QuantConnect.Tests.Engine.DataFeeds
{
    [TestFixture]
    public class ClickHouseCorporateActionsTests
    {
        private static readonly List<Close> Closes = new()
        {
            new Close(new DateTime(2024, 12, 2), 100.00m),
            new Close(new DateTime(2024, 12, 3), 102.00m),
            new Close(new DateTime(2024, 12, 4), 101.50m),
            new Close(new DateTime(2024, 12, 5), 103.00m),
            new Close(new DateTime(2024, 12, 6), 52.00m),
            new Close(new DateTime(2024, 12, 9), 52.40m),
            new Close(new DateTime(2024, 12, 10), 53.00m),
        };

        // Sharadar restates a dividend to today's share basis: $1.00 paid before a 2-for-1 split is 0.50.
        private static readonly List<Row> Actions = new()
        {
            new Row(new DateTime(2024, 12, 4), ClickHouseCorporateActions.Dividend, 0.50m),
            new Row(new DateTime(2024, 12, 6), ClickHouseCorporateActions.Split, 2m),
            new Row(new DateTime(2024, 12, 10), ClickHouseCorporateActions.Dividend, 0.30m),
        };

        [Test]
        public void FactorRowsSitOnTheSessionBeforeEachExDate()
        {
            var lines = ClickHouseCorporateActions.BuildFactorFile(Closes, Actions);

            Assert.AreEqual(5, lines.Count, string.Join("\n", lines));
            Assert.AreEqual(new[] { "20241202", "20241203", "20241205", "20241209", "20501231" },
                lines.Select(l => l.Split(',')[0]).ToArray());
            Assert.AreEqual(ClickHouseCorporateActions.TerminalRow, lines.Last());
            // The first bar's row repeats the earliest factors, so it is not an event.
            Assert.AreEqual(lines[1].Split(',')[1], lines[0].Split(',')[1]);
            Assert.AreEqual(lines[1].Split(',')[2], lines[0].Split(',')[2]);
            Assert.AreEqual("102", lines[1].Split(',')[3]);
            Assert.AreEqual("0.5", lines[1].Split(',')[2]);
            Assert.AreEqual("0.5", lines[2].Split(',')[2]);
            Assert.AreEqual("1", lines[3].Split(',')[2]);
        }

        [Test]
        public void LeanReadsRawSplitAndDividendEvents()
        {
            var lines = ClickHouseCorporateActions.BuildFactorFile(Closes, Actions);
            var rows = CorporateFactorRow.Parse(lines, out var minimumDate);
            var provider = new CorporateFactorProvider("SYNSD", rows, minimumDate);

            // Data starts on the first bar, not at the first event.
            Assert.AreEqual(new DateTime(2024, 12, 1), provider.FactorFileMinimumDate);
            Assert.IsFalse(provider.HasDividendEventOnNextTradingDay(new DateTime(2024, 12, 2), out _, out _));
            Assert.IsTrue(provider.HasDividendEventOnNextTradingDay(new DateTime(2024, 12, 3), out var ratio1, out var ref1));
            Assert.AreEqual(1.00m, Dividend.ComputeDistribution(ref1, ratio1, 2));
            Assert.IsFalse(provider.HasSplitEventOnNextTradingDay(new DateTime(2024, 12, 3), out _, out _));

            Assert.IsTrue(provider.HasSplitEventOnNextTradingDay(new DateTime(2024, 12, 5), out var splitFactor, out var splitRef));
            Assert.AreEqual(0.5m, splitFactor);
            Assert.AreEqual(103m, splitRef);
            Assert.IsFalse(provider.HasDividendEventOnNextTradingDay(new DateTime(2024, 12, 5), out _, out _));

            Assert.IsTrue(provider.HasDividendEventOnNextTradingDay(new DateTime(2024, 12, 9), out var ratio2, out var ref2));
            Assert.AreEqual(0.30m, Dividend.ComputeDistribution(ref2, ratio2, 2));
        }

        [Test]
        public void EventsOutsideTheBarsAreIgnored()
        {
            var actions = new List<Row>
            {
                new Row(new DateTime(2024, 12, 2), ClickHouseCorporateActions.Dividend, 0.25m),
                new Row(new DateTime(2025, 1, 15), ClickHouseCorporateActions.Split, 4m),
            };

            var lines = ClickHouseCorporateActions.BuildFactorFile(Closes, actions);

            Assert.AreEqual(new[] { "20241202,1,1,100", ClickHouseCorporateActions.TerminalRow }, lines.ToArray());
        }

        [Test]
        public void LaterSplitsRestateTheDividendToTheTradedBasis()
        {
            // A 4-for-1 split after the bar range still converts the stored 0.25 back to $1.00.
            var actions = new List<Row>
            {
                new Row(new DateTime(2024, 12, 4), ClickHouseCorporateActions.Dividend, 0.25m),
                new Row(new DateTime(2025, 1, 15), ClickHouseCorporateActions.Split, 4m),
            };

            var lines = ClickHouseCorporateActions.BuildFactorFile(Closes, actions);
            var provider = new CorporateFactorProvider("SYNSD", CorporateFactorRow.Parse(lines, out _));

            Assert.IsTrue(provider.HasDividendEventOnNextTradingDay(new DateTime(2024, 12, 3), out var ratio, out var reference));
            Assert.AreEqual(1.00m, Dividend.ComputeDistribution(reference, ratio, 2));
        }

        [Test]
        public void ReadsTheLatestCopyOfEachActionOnce()
        {
            // The table keeps a revised row beside its first copy until ClickHouse merges them
            // (SPY 2026-06-18: 1.90352, later 1.9035199999999999). FINAL drops the first copy; the
            // grouping still collapses the copies that differ only in contra ticker.
            var sql = string.Join(" ", ClickHouseCorporateActions.ActionsSql(new[] { "SPY" }, new DateTime(2024, 12, 2))
                .Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

            Assert.AreEqual(
                "SELECT ticker, toString(date), action, toString(value) FROM actions FINAL " +
                "WHERE ticker IN ('SPY') AND action IN ('split', 'dividend') AND value IS NOT NULL AND value > 0 " +
                "AND date > toDate('2024-12-02') GROUP BY ticker, date, action, value " +
                "ORDER BY ticker ASC, date ASC FORMAT TabSeparated", sql);
        }

        [Test]
        public void ParsesLeanDailyCloses()
        {
            var closes = ClickHouseCorporateActions.ParseLeanDailyCloses("20241202 00:00,1000000,1010000,990000,1005000,1000\n");

            Assert.AreEqual(1, closes.Count);
            Assert.AreEqual(new DateTime(2024, 12, 2), closes[0].Date);
            Assert.AreEqual(100.5m, closes[0].Close);
        }
    }
}
