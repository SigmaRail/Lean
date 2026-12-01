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
using System.Net.Http;
using System.Text;
using System.Threading;
using QuantConnect.Configuration;
using QuantConnect.Logging;

namespace QuantConnect.Lean.Engine.DataFeeds
{
    /// <summary>
    /// Minimal ClickHouse HTTP client shared by the ClickHouse bar and map file providers.
    /// Connection settings come from the <c>clickhouse-*</c> configuration keys.
    /// </summary>
    /// <remarks>
    /// Lean fetches the files of many symbols in parallel, and a ClickHouse server refuses
    /// queries above its <c>max_concurrent_queries</c> limit. So all instances share one cap
    /// on the queries in flight (<c>clickhouse-max-concurrent-queries</c>, default 4), and a
    /// query the server refuses for that reason is sent again after a delay
    /// (<c>clickhouse-busy-retries</c>, default 6). A query that still fails throws: a
    /// refused query must never read as a symbol without data.
    /// </remarks>
    internal sealed class ClickHouseHttp
    {
        /// <summary>ClickHouse error code TOO_MANY_SIMULTANEOUS_QUERIES.</summary>
        private const string BusyCode = "Code: 202.";
        private const string BusyName = "TOO_MANY_SIMULTANEOUS_QUERIES";

        private static readonly object GateLock = new();
        private static SemaphoreSlim _gate;

        private readonly HttpClient _http;
        private readonly SemaphoreSlim _queries;
        private readonly int _busyRetries;
        private readonly TimeSpan _busyDelay;

        public string Host { get; }
        public int Port { get; }
        public string Database { get; }
        private readonly string _user;
        private readonly string _password;

        public ClickHouseHttp()
            : this(new HttpClientHandler(), SharedGate(Config.GetInt("clickhouse-max-concurrent-queries", 4)),
                Config.GetInt("clickhouse-busy-retries", 6), TimeSpan.FromMilliseconds(250))
        {
        }

        /// <summary>
        /// For tests: the transport, the cap and the retry delay are supplied.
        /// </summary>
        internal ClickHouseHttp(HttpMessageHandler handler, SemaphoreSlim queries, int busyRetries, TimeSpan busyDelay)
        {
            Host = Config.Get("clickhouse-host", "localhost");
            Port = Config.GetInt("clickhouse-http-port", 8123);
            Database = Config.Get("clickhouse-database", string.Empty);
            _user = Config.Get("clickhouse-user", string.Empty);
            _password = Config.Get("clickhouse-password", string.Empty);
            _queries = queries;
            _busyRetries = Math.Max(0, busyRetries);
            _busyDelay = busyDelay;
            _http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(Config.GetInt("clickhouse-timeout-seconds", 60))
            };
        }

        /// <summary>
        /// The cap shared by every instance in the process. The first caller sets its size.
        /// </summary>
        private static SemaphoreSlim SharedGate(int size)
        {
            lock (GateLock)
            {
                return _gate ??= new SemaphoreSlim(Math.Max(1, size));
            }
        }

        /// <summary>
        /// True when the server refused the query because it is at its concurrent query limit.
        /// </summary>
        internal static bool IsBusy(string message)
        {
            return message != null
                && (message.Contains(BusyCode, StringComparison.Ordinal) || message.Contains(BusyName, StringComparison.Ordinal));
        }

        /// <summary>
        /// Posts <paramref name="sql"/> and returns the response body. Throws on HTTP or transport errors.
        /// </summary>
        public byte[] Query(string sql)
        {
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    string busy;
                    _queries.Wait();
                    try
                    {
                        var body = Send(sql, out busy);
                        if (busy == null)
                        {
                            return body;
                        }
                    }
                    finally
                    {
                        _queries.Release();
                    }

                    if (attempt >= _busyRetries)
                    {
                        throw new HttpRequestException(busy);
                    }
                    // Wait outside the cap, a little longer each time, so other queries can finish.
                    Thread.Sleep(TimeSpan.FromTicks(_busyDelay.Ticks * (attempt + 1)));
                }
            }
            catch (Exception e)
            {
                Log.Error($"ClickHouseHttp.Query(): {e.GetType().Name}: {e.Message}");
                throw;
            }
        }

        /// <summary>
        /// One request. Returns the body, or null with <paramref name="busy"/> set when the
        /// server is at its concurrent query limit. Throws on any other failure.
        /// </summary>
        private byte[] Send(string sql, out string busy)
        {
            busy = null;
            var url = $"http://{Host}:{Port}/?database={Uri.EscapeDataString(Database)}";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(sql, Encoding.UTF8, "text/plain");

            if (!string.IsNullOrEmpty(_user)) req.Headers.Add("X-ClickHouse-User", _user);
            if (!string.IsNullOrEmpty(_password)) req.Headers.Add("X-ClickHouse-Key", _password);

            using var resp = _http.Send(req);
            var body = resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false).GetAwaiter().GetResult();
            if (resp.IsSuccessStatusCode)
            {
                return body;
            }

            var message = Encoding.UTF8.GetString(body);
            if (message.Length > 500) message = message.Substring(0, 500);
            var error = $"ClickHouse HTTP {(int)resp.StatusCode}: {message.Trim()}";
            if (IsBusy(message))
            {
                busy = error;
                return null;
            }
            throw new HttpRequestException(error);
        }
    }
}
