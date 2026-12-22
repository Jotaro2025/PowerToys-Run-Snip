// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class OcrServiceTests
{
    [TestMethod]
    public void DefaultOcrEngineIsSimdPaddle()
    {
        Assert.AreEqual(OcrEngineKind.SimdPaddle, new SnipSettings().OcrEngine);
    }

    [TestMethod]
    [DataRow(0)] // legacy Auto
    [DataRow(1)] // legacy WeChat
    [DataRow(2)] // legacy Windows
    public void MigrateLegacyOcrEngineMapsToSimdPaddle(int legacyValue)
    {
        // Cast instead of naming the obsolete enum members.
        var settings = new SnipSettings { OcrEngine = (OcrEngineKind)legacyValue };

        Assert.IsTrue(SnipSettingsPersister.MigrateLegacyOcrEngine(settings));
        Assert.AreEqual(OcrEngineKind.SimdPaddle, settings.OcrEngine);

        // Already migrated: a second pass is a no-op.
        Assert.IsFalse(SnipSettingsPersister.MigrateLegacyOcrEngine(settings));
        Assert.AreEqual(OcrEngineKind.SimdPaddle, settings.OcrEngine);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public void BuildPatchesFromSettingsPersistsMigratedOcrEngine(int legacyValue)
    {
        var settings = new SnipSettings { OcrEngine = (OcrEngineKind)legacyValue };

        var patches = SnipSettingsPersister.BuildPatchesFromSettings(settings);

        var ocrEngine = patches.Single(p => p.Key == "OcrEngine");
        Assert.AreEqual((int)OcrEngineKind.SimdPaddle, ocrEngine.ComboBoxValue);
        Assert.AreEqual(OcrEngineKind.SimdPaddle, settings.OcrEngine);
        Assert.IsFalse(patches.Any(p => p.Key == "WindowsOcrLanguage"));
    }

    [TestMethod]
    public void PrewarmSkipsGpuPaddleBackend()
    {
        // Loading Vulkan while the overlay is being captured/rendered can blank
        // D3D composition on some drivers; the GPU pipeline must stay lazy.
        SimdPaddleOcrService.ShutdownOcr();
        try
        {
            OcrService.Prewarm(new SnipSettings
            {
                OcrBackend = OcrBackendKind.Vulkan,
                PrewarmOcrOnCapture = true,
            });

            Assert.IsFalse(SimdPaddleOcrService.IsPipelineLoaded);
        }
        finally
        {
            SimdPaddleOcrService.ShutdownOcr();
        }
    }

    [TestMethod]
    public void PrewarmRespectsDisabledSetting()
    {
        SimdPaddleOcrService.ShutdownOcr();
        try
        {
            OcrService.Prewarm(new SnipSettings
            {
                OcrBackend = OcrBackendKind.Cpu,
                PrewarmOcrOnCapture = false,
            });

            Assert.IsFalse(SimdPaddleOcrService.IsPipelineLoaded);
        }
        finally
        {
            SimdPaddleOcrService.ShutdownOcr();
        }
    }
}
