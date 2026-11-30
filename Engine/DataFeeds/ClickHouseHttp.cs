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
using QuantConnect.Configuration;
using QuantConnect.Logging;

namespace QuantConnect.Lean.Engine.DataFeeds
{
    /// <summary>
    /// Minimal ClickHouse HTTP client shared by the ClickHouse bar and map file providers.
    /// Connection settings come from the <c>clickhouse-*</c> configuration keys.
    /// </summary>
    internal sealed class ClickHouseHttp
    {
        private readonly HttpClient _http;

        public string Host { get; }
        public int Port { get; }
        public string Database { get; }
        private readonly string _user;
        private readonly string _password;

        public ClickHouseHttp()
        {
            Host = Config.Get("clickhouse-host", "localhost");
            Port = Config.GetInt("clickhouse-http-port", 8123);
            Database = Config.Get("clickhouse-database", string.Empty);
            _user = Config.Get("clickhouse-user", string.Empty);
            _password = Config.Get("clickhouse-password", string.Empty);
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(Config.GetInt("clickhouse-timeout-seconds", 60))
            };
        }

        /// <summary>
        /// Posts <paramref name="sql"/> and returns the response body. Throws on HTTP or transport errors.
        /// </summary>
        public byte[] Query(string sql)
        {
            try
            {
                var url = $"http://{Host}:{Port}/?database={Uri.EscapeDataString(Database)}";

                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Content = new StringContent(sql, Encoding.UTF8, "text/plain");

                if (!string.IsNullOrEmpty(_user)) req.Headers.Add("X-ClickHouse-User", _user);
                if (!string.IsNullOrEmpty(_password)) req.Headers.Add("X-ClickHouse-Key", _password);

                using var resp = _http.Send(req);
                var body = resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false).GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode)
                {
                    var message = Encoding.UTF8.GetString(body);
                    if (message.Length > 500) message = message.Substring(0, 500);
                    throw new HttpRequestException($"ClickHouse HTTP {(int)resp.StatusCode}: {message.Trim()}");
                }
                return body;
            }
            catch (Exception e)
            {
                Log.Error($"ClickHouseHttp.Query(): {e.GetType().Name}: {e.Message}");
                throw;
            }
        }
    }
}
