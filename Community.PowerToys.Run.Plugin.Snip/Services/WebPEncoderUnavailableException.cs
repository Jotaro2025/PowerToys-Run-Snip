// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Raised when WebP encoding fails; the save session is kept so another format can be chosen.</summary>
public sealed class WebPEncoderUnavailableException : Exception
{
    public WebPEncoderUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
