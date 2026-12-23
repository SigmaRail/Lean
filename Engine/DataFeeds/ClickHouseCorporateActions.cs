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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace QuantConnect.Lean.Engine.DataFeeds
{
    /// <summary>
    /// Builds LEAN factor files from Sharadar <c>actions</c> rows and raw (as traded) closes.
    ///
    /// Sharadar <c>actions</c> gives each split's declared ratio (<c>value</c> = 2 for 2-for-1,
    /// 0.1 for 1-for-10) on its ex-date, and each cash dividend on its ex-date with
    /// <c>value</c> restated to today's share basis (divided by every later split). The raw
    /// dividend is therefore <c>value</c> times the product of the ratios of splits after the
    /// ex-date. Those ratios are exact; ratios of <c>close</c> to <c>closeunadj</c> are not,
    /// because <c>close</c> is rounded to three decimals (NVDA 2021-07-15: 40.0005 for 40).
    ///
    /// LEAN factor file rows are <c>date,priceFactor,splitFactor,referencePrice</c>. A row dated
    /// at the last session before an ex-date carries the cumulative factors that apply up to that
    /// session, and its reference price is that session's raw close. LEAN emits a split or a
    /// dividend on the next session when adjacent rows' factors differ
    /// (<see cref="QuantConnect.Data.Auxiliary.CorporateFactorProvider"/>). LEAN also drops data
    /// before the first row's date minus one day, so the file starts on the first bar.
    /// </summary>
    public static class ClickHouseCorporateActions
    {
        /// <summary>Sharadar action codes applied as LEAN events.</summary>
        public const string Split = "split";

        /// <summary>Sharadar action code for a cash dividend.</summary>
        public const string Dividend = "dividend";

        /// <summary>Final factor file row: no adjustment after the last event.</summary>
        public const string TerminalRow = "20501231,1,1,0";

        /// <summary>One Sharadar action row.</summary>
        public readonly record struct ActionRow(DateTime Date, string Action, decimal Value);

        /// <summary>One raw daily close.</summary>
        public readonly record struct RawClose(DateTime Date, decimal Close);

        /// <summary>
        /// SQL that returns <c>ticker, date, action, value</c> for splits and cash dividends
        /// after <paramref name="after"/>, one row per distinct event. Sharadar revises some
        /// values, and the table keeps the earlier copy until it merges: FINAL reads the latest
        /// only, so a payment is not added twice. Sharadar also repeats some rows with an empty
        /// and an <c>N/A</c> contra ticker; grouping by value collapses them.
        /// No upper date bound: a dividend's raw amount needs every later split.
        /// </summary>
        public static string ActionsSql(IEnumerable<string> tickers, DateTime after)
        {
            var filter = string.Join("','", tickers);
            return $@"
                SELECT ticker, toString(date), action, toString(value)
                FROM actions FINAL
                WHERE ticker IN ('{filter}')
                  AND action IN ('{Split}', '{Dividend}')
                  AND value IS NOT NULL AND value > 0
                  AND date > toDate('{after:yyyy-MM-dd}')
                GROUP BY ticker, date, action, value
                ORDER BY ticker ASC, date ASC
                FORMAT TabSeparated
            ";
        }

        /// <summary>
        /// Parses <see cref="ActionsSql"/> output into rows per upper-case ticker.
        /// </summary>
        public static Dictionary<string, List<ActionRow>> ParseActions(byte[] tabSeparated)
        {
            var result = new Dictionary<string, List<ActionRow>>(StringComparer.OrdinalIgnoreCase);
            if (tabSeparated == null || tabSeparated.Length == 0)
            {
                return result;
            }
            using var reader = new StreamReader(new MemoryStream(tabSeparated), Encoding.UTF8);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var parts = line.Split('\t');
                if (parts.Length < 4) continue;
                if (!DateTime.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
                if (!decimal.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value <= 0) continue;
                var ticker = parts[0].Trim().ToUpperInvariant();
                if (!result.TryGetValue(ticker, out var rows))
                {
                    result[ticker] = rows = new List<ActionRow>();
                }
                rows.Add(new ActionRow(date, parts[2].Trim().ToLowerInvariant(), value));
            }
            return result;
        }

        /// <summary>
        /// Builds the factor file for one ticker.
        /// </summary>
        /// <param name="closes">Raw closes in ascending date order (the bars LEAN receives).</param>
        /// <param name="actions">Split and dividend actions after the bar range start, any order.</param>
        /// <returns>Factor file lines: the first bar's row, one row per event session, and
        /// <see cref="TerminalRow"/>.</returns>
        public static List<string> BuildFactorFile(IReadOnlyList<RawClose> closes, IEnumerable<ActionRow> actions)
        {
            var lines = new List<string>();
            var all = (actions ?? Enumerable.Empty<ActionRow>()).ToList();
            if (closes == null || closes.Count == 0)
            {
                lines.Add(TerminalRow);
                return lines;
            }

            var splits = all.Where(a => a.Action == Split).ToList();
            var first = closes[0].Date;
            var last = closes[closes.Count - 1].Date;

            // Events LEAN can apply: ex-date after the first bar and on or before the last bar.
            var events = new SortedDictionary<DateTime, (decimal SplitRatio, decimal Dividend)>();
            foreach (var a in all)
            {
                if (a.Date <= first || a.Date > last) continue;
                events.TryGetValue(a.Date, out var e);
                if (a.Action == Split)
                {
                    e.SplitRatio = (e.SplitRatio == 0 ? 1m : e.SplitRatio) * a.Value;
                }
                else if (a.Action == Dividend)
                {
                    // Restate to the share basis traded on the ex-date: undo every later split.
                    var later = 1m;
                    foreach (var s in splits)
                    {
                        if (s.Date > a.Date) later *= s.Value;
                    }
                    e.Dividend += a.Value * later;
                }
                events[a.Date] = e;
            }

            // Group events by the last session before their ex-date (weekend ex-dates share it).
            var bySession = new SortedDictionary<DateTime, (decimal PriceFactor, decimal SplitFactor, decimal Reference)>();
            foreach (var kvp in events)
            {
                var index = LastIndexBefore(closes, kvp.Key);
                if (index < 0) continue;
                var session = closes[index];
                bySession.TryGetValue(session.Date, out var f);
                if (f.Reference == 0)
                {
                    f = (1m, 1m, session.Close);
                }
                var (ratio, dividend) = kvp.Value;
                if (dividend > 0 && session.Close > dividend)
                {
                    f.PriceFactor *= (session.Close - dividend) / session.Close;
                }
                if (ratio > 0 && ratio != 1m)
                {
                    f.SplitFactor *= 1m / ratio;
                }
                bySession[session.Date] = f;
            }

            // Cumulative factors: a row applies to its session and earlier ones, so it carries
            // the product of its own events and every later event.
            var price = 1m;
            var split = 1m;
            var rows = new List<string>(bySession.Count + 1);
            foreach (var kvp in bySession.Reverse())
            {
                price *= kvp.Value.PriceFactor;
                split *= kvp.Value.SplitFactor;
                rows.Add(string.Join(",",
                    kvp.Key.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    Format(price),
                    Format(split),
                    Format(kvp.Value.Reference)));
            }
            // LEAN starts data the day before the first row (FactorFileMinimumDate), so the
            // file opens on the first bar with the earliest cumulative factors and no event.
            if (!bySession.ContainsKey(first))
            {
                rows.Add(string.Join(",",
                    first.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    Format(price),
                    Format(split),
                    Format(closes[0].Close)));
            }
            rows.Reverse();
            lines.AddRange(rows);
            lines.Add(TerminalRow);
            return lines;
        }

        /// <summary>
        /// Raw closes from Lean daily CSV lines (<c>yyyyMMdd HH:mm,o,h,l,c,v</c>, prices x 10000).
        /// </summary>
        public static List<RawClose> ParseLeanDailyCloses(string csv)
        {
            var result = new List<RawClose>();
            if (string.IsNullOrEmpty(csv)) return result;
            foreach (var line in csv.Split('\n'))
            {
                var parts = line.Trim().Split(',');
                if (parts.Length < 5 || parts[0].Length < 8) continue;
                if (!DateTime.TryParseExact(parts[0].Substring(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
                if (!decimal.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var scaled)) continue;
                result.Add(new RawClose(date, scaled / 10000m));
            }
            return result;
        }

        private static int LastIndexBefore(IReadOnlyList<RawClose> closes, DateTime date)
        {
            var lo = 0;
            var hi = closes.Count - 1;
            var found = -1;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                if (closes[mid].Date < date)
                {
                    found = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return found;
        }

        private static string Format(decimal value)
        {
            // Full decimal precision, no exponent (LEAN parses factors with NumberStyles.Number),
            // so the ratio of adjacent rows reproduces each event.
            return value.ToString("0.############################", CultureInfo.InvariantCulture);
        }
    }
}
