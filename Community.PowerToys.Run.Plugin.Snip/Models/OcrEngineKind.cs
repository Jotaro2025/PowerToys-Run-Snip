// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;

namespace Community.PowerToys.Run.Plugin.Snip.Models;

/// <summary>
/// OCR engine used by text extraction and image translate. PaddleOCR is the
/// only engine; the legacy values below are kept (with their persisted
/// numeric values unchanged) solely so old settings still deserialize, and
/// are migrated to <see cref="SimdPaddle"/> when settings load.
/// </summary>
public enum OcrEngineKind
{
    /// <summary>Removed: formerly picked between the legacy engines. Migrated to <see cref="SimdPaddle"/>.</summary>
    [Obsolete("The Auto/WeChat/Windows OCR engines were removed; PaddleOCR is the only engine. Legacy values are migrated to SimdPaddle on settings load.")]
    Auto = 0,

    /// <summary>Removed: formerly the bundled / downloaded WeChat OCR component. Migrated to <see cref="SimdPaddle"/>.</summary>
    [Obsolete("The Auto/WeChat/Windows OCR engines were removed; PaddleOCR is the only engine. Legacy values are migrated to SimdPaddle on settings load.")]
    WeChat = 1,

    /// <summary>Removed: formerly the built-in <c>Windows.Media.Ocr</c>. Migrated to <see cref="SimdPaddle"/>.</summary>
    [Obsolete("The Auto/WeChat/Windows OCR engines were removed; PaddleOCR is the only engine. Legacy values are migrated to SimdPaddle on settings load.")]
    Windows = 2,

    /// <summary>
    /// Built-in PaddleOCR (PP-OCRv6) via the pure C# <c>Sdcb.SimdPaddleOCR</c>
    /// package: offline, no native binaries, works on x64 and ARM64.
    /// Chinese-only dictionary for now. The only remaining engine.
    /// </summary>
    SimdPaddle = 3,
}
