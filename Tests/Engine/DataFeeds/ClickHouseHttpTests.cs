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
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using QuantConnect.Lean.Engine.DataFeeds;

namespace QuantConnect.Tests.Engine.DataFeeds
{
    [TestFixture]
    public class ClickHouseHttpTests
    {
        private const string Busy =
            "Code: 202. DB::Exception: Too many simultaneous queries. Maximum: 12. (TOO_MANY_SIMULTANEOUS_QUERIES)";

        /// <summary>Answers each request from a function and records how many run at once.</summary>
        private sealed class FakeServer : HttpMessageHandler
        {
            private readonly Func<int, HttpResponseMessage> _answer;
            private int _calls;
            private int _inFlight;
            public int Calls => _calls;
            public int MaxInFlight;
            public int HoldMilliseconds;

            public FakeServer(Func<int, HttpResponseMessage> answer)
            {
                _answer = answer;
            }

            protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var now = Interlocked.Increment(ref _inFlight);
                int seen;
                while (now > (seen = Volatile.Read(ref MaxInFlight)))
                {
                    Interlocked.CompareExchange(ref MaxInFlight, now, seen);
                }
                try
                {
                    if (HoldMilliseconds > 0) Thread.Sleep(HoldMilliseconds);
                    return _answer(Interlocked.Increment(ref _calls));
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                }
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return Task.FromResult(Send(request, cancellationToken));
            }
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string body)
        {
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }

        private static ClickHouseHttp Client(FakeServer server, int cap = 4, int retries = 3)
        {
            return new ClickHouseHttp(server, new SemaphoreSlim(cap), retries, TimeSpan.FromMilliseconds(1));
        }

        [Test]
        public void ABusyServerIsAskedAgainUntilItAnswers()
        {
            var server = new FakeServer(call => call < 3 ? Reply(HttpStatusCode.InternalServerError, Busy) : Reply(HttpStatusCode.OK, "rows"));

            var body = Client(server).Query("SELECT 1");

            Assert.AreEqual("rows", System.Text.Encoding.UTF8.GetString(body));
            Assert.AreEqual(3, server.Calls);
        }

        [Test]
        public void AServerThatStaysBusyThrowsInsteadOfReturningNoData()
        {
            var server = new FakeServer(_ => Reply(HttpStatusCode.InternalServerError, Busy));

            var error = Assert.Throws<HttpRequestException>(() => Client(server, retries: 2).Query("SELECT 1"));

            StringAssert.Contains("TOO_MANY_SIMULTANEOUS_QUERIES", error.Message);
            Assert.AreEqual(3, server.Calls);
        }

        [Test]
        public void OtherErrorsAreNotRetried()
        {
            var server = new FakeServer(_ => Reply(HttpStatusCode.InternalServerError, "Code: 60. DB::Exception: Unknown table"));

            var error = Assert.Throws<HttpRequestException>(() => Client(server).Query("SELECT 1"));

            StringAssert.Contains("Code: 60.", error.Message);
            Assert.AreEqual(1, server.Calls);
        }

        [Test]
        public void QueriesInFlightNeverExceedTheCap()
        {
            var server = new FakeServer(_ => Reply(HttpStatusCode.OK, "rows")) { HoldMilliseconds = 20 };
            var client = Client(server, cap: 3);

            var threads = new List<Thread>();
            for (var i = 0; i < 24; i++)
            {
                var thread = new Thread(() => client.Query("SELECT 1"));
                threads.Add(thread);
                thread.Start();
            }
            threads.ForEach(t => t.Join());

            Assert.AreEqual(24, server.Calls);
            Assert.LessOrEqual(server.MaxInFlight, 3);
            Assert.Greater(server.MaxInFlight, 1);
        }

        [TestCase("Code: 202. DB::Exception: Too many simultaneous queries.", true)]
        [TestCase("(TOO_MANY_SIMULTANEOUS_QUERIES)", true)]
        [TestCase("Code: 2020. DB::Exception: something else", false)]
        [TestCase("Code: 60. DB::Exception: Unknown table", false)]
        [TestCase(null, false)]
        public void OnlyTheConcurrentQueryLimitCountsAsBusy(string message, bool expected)
        {
            Assert.AreEqual(expected, ClickHouseHttp.IsBusy(message));
        }
    }
}
