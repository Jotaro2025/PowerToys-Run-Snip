// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class TranslatorProgressTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<int, string> _replyByCall;

        public RecordingHandler(Func<int, string> replyByCall)
        {
            _replyByCall = replyByCall;
        }

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int n = ++Calls;
            string content = _replyByCall(n);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class SyncProgress : IProgress<TranslatorProgress>
    {
        public List<TranslatorProgress> Ticks { get; } = new();

        public void Report(TranslatorProgress value)
        {
            lock (Ticks)
            {
                Ticks.Add(value);
            }
        }
    }
}
