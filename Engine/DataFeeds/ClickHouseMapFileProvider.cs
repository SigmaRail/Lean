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
using System.Text;
using QuantConnect.Data.Auxiliary;
using QuantConnect.Interfaces;
using QuantConnect.Logging;

namespace QuantConnect.Lean.Engine.DataFeeds
{
    /// <summary>
    /// IMapFileProvider for US equities built from the Sharadar <c>tickers</c> table.
    ///
    /// Each ticker gets one map file with two rows: its first price date and either its last
    /// price date (delisted) or 2050-12-31 (listed). LEAN then starts data at the listing and
    /// emits a delisting on the last session of a delisted ticker.
    ///
    /// Ticker changes are deliberately not mapped. Sharadar stores a security's full price
    /// history under its current ticker (FB's history is under META) and renames a delisted
    /// company's recycled ticker, so the bars in <c>daily_prices</c> are already keyed by one
    /// ticker per security. Mapping <c>tickerchangefrom</c>/<c>tickerchangeto</c> actions would
    /// make LEAN request history under old tickers that the warehouse does not have.
    ///
    /// Other markets and security types, and an unavailable or empty <c>tickers</c> table, fall
    /// back to <see cref="LocalDiskMapFileProvider"/>.
    /// </summary>
    public class ClickHouseMapFileProvider : IMapFileProvider
    {
        private static readonly DateTime OpenEnded = new DateTime(2050, 12, 31);
        private readonly LocalDiskMapFileProvider _disk = new();
        private readonly ConcurrentDictionary<AuxiliaryDataKey, MapFileResolver> _cache = new();
        private readonly ClickHouseHttp _clickHouse = new();

        /// <summary>
        /// Initializes the disk fallback with the data provider.
        /// </summary>
        public void Initialize(IDataProvider dataProvider)
        {
            _disk.Initialize(dataProvider);
        }

        /// <summary>
        /// Gets the map file resolver for the market and security type.
        /// </summary>
        public MapFileResolver Get(AuxiliaryDataKey auxiliaryDataKey)
        {
            return _cache.GetOrAdd(auxiliaryDataKey, Build);
        }

        private MapFileResolver Build(AuxiliaryDataKey key)
        {
            if (key.SecurityType != SecurityType.Equity || key.Market != QuantConnect.Market.USA
                || string.IsNullOrEmpty(_clickHouse.Database))
            {
                return _disk.Get(key);
            }

            List<MapFile> mapFiles;
            try
            {
                mapFiles = LoadMapFiles();
            }
            catch (Exception e)
            {
                Log.Error($"ClickHouseMapFileProvider: tickers query failed, using disk map files: {e.Message}");
                return _disk.Get(key);
            }

            if (mapFiles.Count == 0)
            {
                Log.Trace("ClickHouseMapFileProvider: no tickers rows, using disk map files");
                return _disk.Get(key);
            }
            Log.Trace($"ClickHouseMapFileProvider: built {mapFiles.Count} map files from {_clickHouse.Database}.tickers");
            return new MapFileResolver(mapFiles);
        }

        private List<MapFile> LoadMapFiles()
        {
            // TICKERS has one row per Sharadar table; SEP/SFP rows carry the price dates.
            const string sql = @"
                SELECT ticker, min(firstpricedate), max(lastpricedate), max(isdelisted = 'Y')
                FROM tickers FINAL
                WHERE `table` IN ('SEP', 'SFP', 'stocks', 'funds')
                  AND firstpricedate != '' AND lastpricedate != ''
                GROUP BY ticker
                FORMAT TabSeparated
            ";
            var raw = _clickHouse.Query(sql);
            var result = new List<MapFile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var reader = new StreamReader(new MemoryStream(raw), Encoding.UTF8);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var parts = line.Split('\t');
                if (parts.Length < 4) continue;
                var ticker = parts[0].Trim().ToUpperInvariant();
                if (ticker.Length == 0 || !seen.Add(ticker)) continue;
                if (!TryDate(parts[1], out var first) || !TryDate(parts[2], out var last)) continue;
                var delisted = parts[3].Trim() == "1";
                var end = delisted ? last : OpenEnded;
                if (end < first) continue;
                result.Add(new MapFile(ticker, new[]
                {
                    new MapFileRow(first, ticker),
                    new MapFileRow(end, ticker)
                }));
            }
            return result;
        }

        private static bool TryDate(string value, out DateTime date)
        {
            return DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        }
    }
}
