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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using QuantConnect.Configuration;
using QuantConnect.Logging;
using QuantConnect.Util;

namespace QuantConnect.Lean.Engine.DataFeeds
{
    /// <summary>
    /// IDataProvider that serves LEAN US equity daily bars and factor files from ClickHouse.
    ///
    /// Bars are raw (as traded) and come from <c>daily_prices</c> (Sharadar SEP and SFP):
    /// close is <c>closeunadj</c>; open, high and low are scaled by that session's
    /// <c>closeunadj / close</c>; volume is scaled by the inverse, giving shares as traded.
    /// Factor files (<c>equity/usa/factor_files/{ticker}.csv</c>) are built from Sharadar
    /// <c>actions</c> splits and cash dividends (<see cref="ClickHouseCorporateActions"/>), so a
    /// security in <c>DataNormalizationMode.Raw</c> receives LEAN Split and Dividend events.
    ///
    /// Bulk <see cref="PreHydrate"/> loads many tickers in large <c>WHERE ticker IN (...)</c>
    /// queries for the <b>full</b> configured backtest range, then stores Lean zip envelopes and
    /// factor files in RAM. <see cref="Fetch"/> returns a cache hit, or one single-ticker
    /// full-range load on miss. Date windows passed into PreHydrate are ignored so a short screen
    /// span cannot become the ticker's entire history. <see cref="Evict"/> is a no-op (do not
    /// drop bars while invested).
    ///
    /// CompositeDataProvider order: ClickHouseDataProvider then DefaultDataProvider.
    /// </summary>
    public class ClickHouseDataProvider : BaseDownloaderDataProvider
    {
        private readonly ClickHouseHttp _clickHouse;
        private readonly string _database;

        private readonly bool _materialize;
        private readonly int _historyPadDays;
        private readonly DateTime _startDate;
        private readonly DateTime _endDate;

        // Full-range Lean zip envelopes and factor files from PreHydrate / Fetch miss, keyed by
        // normalized data path. Never store a truncated screen window under these keys.
        private static readonly ConcurrentDictionary<string, byte[]> _zipBytesCache = new();
        private static readonly ConcurrentDictionary<string, byte[]> _factorFileCache = new();
        private readonly bool _trace;
        private int _actionsUnavailableLogged;

        // Sharadar SEP + SFP OHLCV with closeunadj (narrow, unlike L7 screener tables).
        private const string EquityBarTable = "daily_prices";
        // Large IN lists so a decade hydrate is one (or few) scans, not 50-name loops.
        private const int PreHydrateChunkSize = 2000;
        private const string DailyPrefix = "equity/usa/daily/";
        private const string FactorFilePrefix = "equity/usa/factor_files/";

        /// <summary>
        /// The most-recently-constructed provider instance. Python drives bulk
        /// <see cref="PreHydrate"/>; Lean <see cref="Fetch"/> reads the cache.
        /// </summary>
        public static ClickHouseDataProvider Current { get; private set; }

        public ClickHouseDataProvider()
        {
            Current = this;
            _clickHouse = new ClickHouseHttp();
            _database = _clickHouse.Database;

            var dataMode = Config.Get("clickhouse-data-mode", Config.Get("data-mode", string.Empty)).ToLowerInvariant();
            if (dataMode == "in_memory" || dataMode == "in-memory" || dataMode == "ram")
            {
                _materialize = false;
            }
            else if (dataMode == "disk_cache" || dataMode == "disk-cache" || dataMode == "disk")
            {
                _materialize = true;
            }
            else
            {
                _materialize = Config.GetBool("clickhouse-materialize", false);
            }

            _trace = Config.GetBool("clickhouse-trace", false);

            // Calendar days padding. Default 365 ~= 250 trading days.
            _historyPadDays = Config.GetInt("clickhouse-history-pad-days", 365);

            // Provider needs explicit config, since it can't access QCAlgorithm.StartDate/EndDate.
            _startDate = ParseIsoDate(Config.Get("clickhouse-backtest-start", "1998-01-01"));
            _endDate = ParseIsoDate(Config.Get("clickhouse-backtest-end", DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

            if (_trace)
            {
                Log.Trace($"ClickHouseDataProvider(): dataMode={(_materialize ? "disk_cache" : "in_memory")} host={_clickHouse.Host}:{_clickHouse.Port} db={_database} table={EquityBarTable} prices=raw padDays={_historyPadDays} range={_startDate:yyyy-MM-dd}->{_endDate:yyyy-MM-dd}");
            }
        }

        public override Stream Fetch(string key)
        {
            var normalizedKey = NormalizeKey(key);

            if (_trace)
            {
                Log.Trace($"ClickHouseDataProvider.Fetch(): key='{key}' normalized='{normalizedKey}'");
            }

            var kind = KeyKind(normalizedKey);
            if (kind == SupportedKey.None)
            {
                return null;
            }

            var cache = kind == SupportedKey.Daily ? _zipBytesCache : _factorFileCache;
            var cacheKey = normalizedKey.ToLowerInvariant();
            if (cache.TryGetValue(cacheKey, out var cached) && cached != null && cached.Length > 0)
            {
                if (_trace)
                {
                    Log.Trace($"ClickHouseDataProvider.Fetch(): cache HIT {cacheKey} ({cached.Length} bytes)");
                }
                return new MemoryStream(cached, writable: false);
            }

            var ticker = ParseTickerFromKey(normalizedKey);
            if (!IsSafeTicker(ticker) || string.IsNullOrEmpty(_database))
            {
                return null;
            }
            // A factor file for a ticker whose bars are already cached was built with them.
            if (kind == SupportedKey.FactorFile && _zipBytesCache.ContainsKey(DailyZipKey(ticker)))
            {
                return null;
            }

            var range = GetEffectiveRange();
            if (_trace)
            {
                Log.Trace($"ClickHouseDataProvider.Fetch(): cache MISS live ClickHouse {ticker} {range.Start:yyyy-MM-dd}->{range.End:yyyy-MM-dd}");
            }

            if (LoadTickers(new List<string> { ticker }, range.Start, range.End) == 0)
            {
                return null;
            }
            return cache.TryGetValue(cacheKey, out var loaded) && loaded != null && loaded.Length > 0
                ? new MemoryStream(loaded, writable: false)
                : null;
        }

        /// <summary>
        /// Override GetStream to serve from the in-memory zip cache instead of reading from disk.
        /// In in_memory mode the zip is never written to disk.
        /// </summary>
        protected override Stream GetStream(string key)
        {
            var normalizedKey = NormalizeKey(key).ToLowerInvariant();
            if (_zipBytesCache.TryGetValue(normalizedKey, out var cached))
            {
                return new MemoryStream(cached, writable: false);
            }
            if (_factorFileCache.TryGetValue(normalizedKey, out var factor))
            {
                return new MemoryStream(factor, writable: false);
            }
            return base.Fetch(key);
        }

        protected override bool NeedToDownload(string filePath)
        {
            var normalizedKey = NormalizeKey(filePath).ToLowerInvariant();
            return !_zipBytesCache.ContainsKey(normalizedKey) && !_factorFileCache.ContainsKey(normalizedKey);
        }

        /// <summary>
        /// Bulk-load Lean zip envelopes and factor files for many tickers in large ClickHouse
        /// <c>IN (...)</c> queries over the full configured backtest range.
        /// <paramref name="start"/> / <paramref name="end"/> are ignored.
        /// Tickers already cached are skipped (full range is never replaced by a shorter window).
        /// </summary>
        public int PreHydrate(IEnumerable<string> tickers, DateTime? start = null, DateTime? end = null)
        {
            if (tickers == null || string.IsNullOrEmpty(_database))
            {
                return 0;
            }

            var range = GetEffectiveRange();
            if (_trace && (start.HasValue || end.HasValue))
            {
                Log.Trace($"ClickHouseDataProvider.PreHydrate(): ignoring window {start:yyyy-MM-dd}->{end:yyyy-MM-dd}; using full range {range.Start:yyyy-MM-dd}->{range.End:yyyy-MM-dd}");
            }

            var unCached = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in tickers)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var upper = raw.Trim().ToUpperInvariant();
                if (!IsSafeTicker(upper) || !seen.Add(upper)) continue;
                if (!_zipBytesCache.ContainsKey(DailyZipKey(upper)))
                {
                    unCached.Add(upper);
                }
            }

            if (unCached.Count == 0)
            {
                return 0;
            }

            var total = 0;
            for (var i = 0; i < unCached.Count; i += PreHydrateChunkSize)
            {
                var take = Math.Min(PreHydrateChunkSize, unCached.Count - i);
                var chunk = unCached.GetRange(i, take);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var count = LoadTickers(chunk, range.Start, range.End);
                sw.Stop();
                Log.Trace($"ClickHouseDataProvider.PreHydrate(): hydrated {count}/{chunk.Count} symbols in {sw.ElapsedMilliseconds}ms range={range.Start:yyyy-MM-dd}->{range.End:yyyy-MM-dd}");
                total += count;
            }
            return total;
        }

        /// <summary>
        /// No-op. Held names keep the bars already loaded from ClickHouse Fetch.
        /// </summary>
        public void Evict(string ticker)
        {
            if (_trace && !string.IsNullOrWhiteSpace(ticker))
            {
                Log.Trace($"ClickHouseDataProvider.Evict(): no-op ticker={ticker}");
            }
        }

        /// <summary>
        /// No-op for each ticker; see <see cref="Evict"/>.
        /// </summary>
        public void EvictMany(IEnumerable<string> tickers)
        {
            if (tickers == null)
            {
                return;
            }
            foreach (var t in tickers)
            {
                Evict(t);
            }
        }

        /// <summary>
        /// Loads raw bars and corporate actions for <paramref name="tickers"/> and caches a daily
        /// zip and a factor file for each ticker that has bars. Returns the number of tickers stored.
        /// </summary>
        private int LoadTickers(List<string> tickers, DateTime rangeStart, DateTime rangeEnd)
        {
            var tickerLines = QueryRawBars(tickers, rangeStart, rangeEnd);
            if (tickerLines.Count == 0)
            {
                if (_trace)
                {
                    Log.Trace($"ClickHouseDataProvider.Load(): no bars tickers={tickers.Count} range={rangeStart:yyyy-MM-dd}->{rangeEnd:yyyy-MM-dd}");
                }
                return 0;
            }

            var actions = QueryActions(tickerLines.Keys.ToList(), rangeStart);

            var count = 0;
            foreach (var kvp in tickerLines)
            {
                var symbol = kvp.Key.ToUpperInvariant();
                var csv = kvp.Value.ToString();
                var zipBytes = WrapLeanDailyZip(symbol, Encoding.UTF8.GetBytes(csv));
                if (zipBytes.Length == 0) continue;

                actions.TryGetValue(symbol, out var tickerActions);
                var factorLines = ClickHouseCorporateActions.BuildFactorFile(
                    ClickHouseCorporateActions.ParseLeanDailyCloses(csv), tickerActions);
                var factorBytes = Encoding.UTF8.GetBytes(string.Join("\n", factorLines) + "\n");

                // Store the factor file first: LEAN may ask for it as soon as the bars are visible.
                StoreCached(_factorFileCache, FactorFileKey(symbol), factorBytes);
                StoreCached(_zipBytesCache, DailyZipKey(symbol), zipBytes);
                if (_trace && factorLines.Count > 1)
                {
                    Log.Trace($"ClickHouseDataProvider.Load(): {symbol} factor file {string.Join(" | ", factorLines)}");
                }
                count++;
            }
            return count;
        }

        private Dictionary<string, StringBuilder> QueryRawBars(List<string> tickers, DateTime rangeStart, DateTime rangeEnd)
        {
            var tickerFilter = string.Join("','", tickers);
            // k converts the split-adjusted open/high/low/volume of the session to its traded basis.
            var sql = $@"
                SELECT ticker, concat(
                    formatDateTime(date, '%Y%m%d 00:00'), ',',
                    toString(toInt64(round(ifNull(open, close) * k * 10000))), ',',
                    toString(toInt64(round(ifNull(high, close) * k * 10000))), ',',
                    toString(toInt64(round(ifNull(low, close) * k * 10000))), ',',
                    toString(toInt64(round(closeunadj * 10000))), ',',
                    toString(toUInt64(round(volume / k)))
                )
                FROM (
                    SELECT ticker, date, open, high, low, close, volume, closeunadj,
                           closeunadj / close AS k
                    FROM {EquityBarTable} FINAL
                    WHERE ticker IN ('{tickerFilter}')
                      AND date BETWEEN toDate('{rangeStart:yyyy-MM-dd}') AND toDate('{rangeEnd:yyyy-MM-dd}')
                      AND close > 0
                      AND closeunadj > 0
                      AND volume IS NOT NULL
                )
                ORDER BY ticker ASC, date ASC
                FORMAT TabSeparated
            ";

            var rawBytes = _clickHouse.Query(sql);
            var tickerLines = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
            if (rawBytes == null || rawBytes.Length == 0)
            {
                return tickerLines;
            }
            using var reader = new StreamReader(new MemoryStream(rawBytes), Encoding.UTF8);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var tabIdx = line.IndexOf('\t');
                if (tabIdx <= 0) continue;

                var symbol = line.Substring(0, tabIdx).Trim();
                if (!tickerLines.TryGetValue(symbol, out var sb))
                {
                    sb = new StringBuilder();
                    tickerLines[symbol] = sb;
                }
                sb.Append(line, tabIdx + 1, line.Length - tabIdx - 1).Append('\n');
            }
            return tickerLines;
        }

        private Dictionary<string, List<ClickHouseCorporateActions.ActionRow>> QueryActions(List<string> tickers, DateTime rangeStart)
        {
            try
            {
                return ClickHouseCorporateActions.ParseActions(
                    _clickHouse.Query(ClickHouseCorporateActions.ActionsSql(tickers, rangeStart)));
            }
            catch (Exception e)
            {
                // Bars stay usable; LEAN then sees no splits or dividends for these tickers.
                if (System.Threading.Interlocked.Exchange(ref _actionsUnavailableLogged, 1) == 0)
                {
                    Log.Error($"ClickHouseDataProvider: Sharadar actions unavailable in {_database}; splits and dividends are NOT applied: {e.Message}");
                }
                return new Dictionary<string, List<ClickHouseCorporateActions.ActionRow>>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private void StoreCached(ConcurrentDictionary<string, byte[]> cache, string key, byte[] bytes)
        {
            cache[key] = bytes;
            if (!_materialize)
            {
                return;
            }
            try
            {
                var normalizedPath = FileExtension.ToNormalizedPath(key);
                var dir = Path.GetDirectoryName(normalizedPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(normalizedPath, bytes);
            }
            catch
            {
                // Disk write is optional; RAM cache is the serving path.
            }
        }

        private static string DailyZipKey(string ticker)
        {
            return $"{DailyPrefix}{ticker.Trim().ToLowerInvariant()}.zip";
        }

        private static string FactorFileKey(string ticker)
        {
            return $"{FactorFilePrefix}{ticker.Trim().ToLowerInvariant()}.csv";
        }

        /// <summary>
        /// Tickers interpolated into SQL IN lists must be identifier-safe.
        /// </summary>
        private static bool IsSafeTicker(string ticker)
        {
            if (string.IsNullOrEmpty(ticker) || ticker.Length > 16)
            {
                return false;
            }
            foreach (var c in ticker)
            {
                if (!(char.IsLetterOrDigit(c) || c == '.' || c == '-'))
                {
                    return false;
                }
            }
            return true;
        }

        private static byte[] WrapLeanDailyZip(string ticker, byte[] csvBytes)
        {
            if (csvBytes == null || csvBytes.Length == 0)
            {
                return Array.Empty<byte>();
            }
            var lower = ticker.ToLowerInvariant();
            using var ms = new MemoryStream();
            using (var zip = new Ionic.Zip.ZipFile())
            {
                zip.AddEntry($"{lower}.csv", csvBytes);
                zip.Save(ms);
            }
            return ms.ToArray();
        }

        private enum SupportedKey
        {
            None,
            Daily,
            FactorFile
        }

        private static SupportedKey KeyKind(string key)
        {
            var k = key.Replace('\\', '/').ToLowerInvariant();
            if (k.StartsWith(DailyPrefix) && k.EndsWith(".zip"))
            {
                return SupportedKey.Daily;
            }
            if (k.StartsWith(FactorFilePrefix) && k.EndsWith(".csv"))
            {
                return SupportedKey.FactorFile;
            }
            return SupportedKey.None;
        }

        private static string NormalizeKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return key;
            }

            // LEAN sometimes requests keys with a leading '/', but FileExtension.ToNormalizedPath
            // treats such paths as absolute. We always want paths relative to Globals.DataFolder.
            key = key.TrimStart('/', '\\').Replace('\\', '/');

            // Docker Lean CLI mounts often prefix requests with Lean/Data/ or Data/.
            foreach (var prefix in new[] { "Lean/Data/", "Data/" })
            {
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    key = key.Substring(prefix.Length);
                    break;
                }
            }

            // Factor files are requested by absolute data-folder path; keep the relative tail.
            foreach (var prefix in new[] { DailyPrefix, FactorFilePrefix })
            {
                var index = key.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                if (index > 0)
                {
                    key = key.Substring(index);
                    break;
                }
            }

            return key;
        }

        private static string ParseTickerFromKey(string key)
        {
            key = NormalizeKey(key).Replace('\\', '/');
            var file = Path.GetFileNameWithoutExtension(key);
            return file.ToUpperInvariant();
        }

        private (DateTime Start, DateTime End) GetEffectiveRange()
        {
            var start = _startDate.Date.AddDays(-_historyPadDays);
            if (start < new DateTime(1900, 1, 1)) start = new DateTime(1900, 1, 1);
            return (start, _endDate.Date);
        }

        private static DateTime ParseIsoDate(string value)
        {
            return DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }
}
