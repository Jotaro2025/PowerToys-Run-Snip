// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class TranslatorFactoryTests
{
    [TestMethod]
    public void ValidateReportsOffProvider()
    {
        var error = TranslatorFactory.Validate(new SnipSettings { TranslatorProvider = TranslatorProvider.Off });
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }

    [TestMethod]
    public void ValidateAcceptsHttpWhenConfigured()
    {
        var error = TranslatorFactory.Validate(new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.HttpOpenAi,
            HttpBaseUrl = "http://127.0.0.1:8080/v1",
            HttpModel = "hy-mt2",
            TargetLanguage = "English",
        });
        Assert.IsNull(error);
    }

    [TestMethod]
    public void ValidateRejectsHttpWithoutUrl()
    {
        var error = TranslatorFactory.Validate(new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.HttpOpenAi,
            HttpBaseUrl = string.Empty,
            HttpModel = "hy-mt2",
            TargetLanguage = "English",
        });
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }

    [TestMethod]
    public void ValidateRejectsHyMtWithoutExistingFile()
    {
        try
        {
            // Isolate from whatever model the developer machine has downloaded.
            HyMtModelDownloader.SetCachePathForTests(
                Path.Combine(Path.GetTempPath(), "snip-cache-" + Path.GetRandomFileName(), HyMtModelDownloader.FileName));

            var error = TranslatorFactory.Validate(new SnipSettings
            {
                TranslatorProvider = TranslatorProvider.HyMT2Sharp,
                HyMtGgufPath = Path.Combine(Path.GetTempPath(), "snip-missing-" + Path.GetRandomFileName() + ".gguf"),
                TargetLanguage = "简体中文",
            });
            Assert.IsFalse(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            HyMtModelDownloader.SetCachePathForTests(null);
        }
    }

    [TestMethod]
    public void ValidateAcceptsBilibiliIndexWithoutApiKey()
    {
        var settings = new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.BilibiliIndex,
            TargetLanguage = "简体中文",
        };
        Assert.IsNull(TranslatorFactory.Validate(settings));
        Assert.IsTrue(TranslatorFactory.SupportsDirectImageTranslate(settings));

        using var translator = TranslatorFactory.Create(settings) as HttpOpenAiTranslator;
        Assert.IsNotNull(translator);
        Assert.IsInstanceOfType<IMultimodalImageTranslator>(translator);
    }

    [TestMethod]
    public async Task TranslateImageAsyncSendsMultimodalImageUrlAndUserAgent()
    {
        string capturedBody = null;
        string capturedUserAgent = null;
        var handler = new StubHandler(async req =>
        {
            capturedUserAgent = req.Headers.TryGetValues("User-Agent", out var vals) ? vals.FirstOrDefault() : null;
            capturedBody = await req.Content.ReadAsStringAsync().ConfigureAwait(false);
            var json = """{"choices":[{"message":{"content":"你好，世界。"}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        using var translator = new HttpOpenAiTranslator(
            TranslatorFactory.BilibiliBaseUrl,
            apiKey: null,
            model: TranslatorFactory.DefaultBilibiliModel,
            httpClient: http,
            userAgent: TranslatorFactory.BilibiliUserAgent);

        string result = await translator.TranslateImageAsync(new byte[] { 1, 2, 3, 4 }, "简体中文");
        Assert.AreEqual("你好，世界。", result);
        Assert.AreEqual(TranslatorFactory.BilibiliUserAgent, capturedUserAgent);

        using var doc = JsonDocument.Parse(capturedBody);
        var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.AreEqual(2, content.GetArrayLength());
        Assert.AreEqual("image_url", content[1].GetProperty("type").GetString());
        string url = content[1].GetProperty("image_url").GetProperty("url").GetString();
        Assert.IsTrue(url.StartsWith("data:image/png;base64,", StringComparison.Ordinal));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _send;

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) => _send = send;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _send(request);
    }
}
