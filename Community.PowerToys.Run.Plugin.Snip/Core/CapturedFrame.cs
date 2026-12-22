// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Core;

/// <summary>
/// Screen pixels from GDI. Production capture owns a top-down BGRA
/// <c>CreateDIBSection</c> HBITMAP across the thread-pool → UI boundary (no
/// full-frame managed <c>byte[]</c>). Call <see cref="ToWriteableBitmap"/> on
/// the UI STA to Span-copy into <see cref="WriteableBitmap.BackBuffer"/> then
/// release the DIB. A managed-buffer constructor remains for unit tests.
/// </summary>
public sealed class CapturedFrame : IDisposable
{
    private readonly bool _pixelsRentedFromPool;
    private IntPtr _dib;
    private IntPtr _bits;
    private byte[]? _pixels;

    // 0 = alive, 1 = disposed. Exchanged atomically so concurrent Dispose
    // calls (UI thread vs capture thread vs finalizer) cannot double-release
    // the HBITMAP or return the pooled array twice.
    private int _disposed;

    /// <summary>
    /// Takes ownership of a GDI DIB section. <paramref name="bits"/> stays
    /// valid until <see cref="Dispose"/> / <see cref="ToWriteableBitmap"/>.
    /// Caller must have unselected the HBITMAP from any DC.
    /// </summary>
    internal CapturedFrame(IntPtr dib, IntPtr bits, int width, int height, int stride)
    {
        if (dib == IntPtr.Zero)
        {
            throw new ArgumentNullException(nameof(dib));
        }

        if (bits == IntPtr.Zero)
        {
            throw new ArgumentNullException(nameof(bits));
        }

        ValidateSize(width, height, stride);

        _dib = dib;
        _bits = bits;
        Width = width;
        Height = height;
        Stride = stride;
    }

    /// <summary>Managed BGRA32 buffer (tests / no GDI). Does not allocate extra copies.</summary>
    public CapturedFrame(byte[] pixels, int width, int height, int stride)
        : this(pixels, width, height, stride, rentedFromPool: false)
    {
    }

    /// <summary>
    /// Managed BGRA32 buffer. When <paramref name="rentedFromPool"/> is true,
    /// <see cref="Dispose"/> returns the array to <c>ArrayPool&lt;byte&gt;.Shared</c>.
    /// </summary>
    public CapturedFrame(byte[] pixels, int width, int height, int stride, bool rentedFromPool)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ValidateSize(width, height, stride);

        if (pixels.Length < stride * height)
        {
            throw new ArgumentException("Pixel buffer shorter than stride * height.", nameof(pixels));
        }

        _pixels = pixels;
        _pixelsRentedFromPool = rentedFromPool;
        Width = width;
        Height = height;
        Stride = stride;
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride { get; }

    /// <summary>Sampled luminance range of this frame (diagnostics for blank captures).</summary>
    internal readonly record struct LumaStats(int Min, int Max, double Mean);

    /// <summary>
    /// Samples up to ~4096 pixels and returns their luma range/mean. Safe to call
    /// before the frame is consumed; never copies the whole frame.
    /// </summary>
    internal LumaStats GetLumaStats()
    {
        int byteCount = CaptureBuffers.BgraByteCount(Width, Height);
        IntPtr bits = Volatile.Read(ref _bits);
        if (bits != IntPtr.Zero)
        {
            unsafe
            {
                return ComputeLumaStats(new ReadOnlySpan<byte>((void*)bits, byteCount));
            }
        }

        byte[]? pixels = Volatile.Read(ref _pixels);
        return pixels != null
            ? ComputeLumaStats(pixels.AsSpan(0, Math.Min(byteCount, pixels.Length)))
            : new LumaStats(0, 0, 0);
    }

    private static LumaStats ComputeLumaStats(ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length < 16 * 1024)
        {
            return new LumaStats(0, 0, 0);
        }

        int min = 255;
        int max = 0;
        long sum = 0;
        int count = 0;
        int step = Math.Max(4, (pixels.Length / 4096) & ~3);
        for (int offset = 0; offset + 3 < pixels.Length; offset += step)
        {
            int luma = (pixels[offset] + pixels[offset + 1] + pixels[offset + 2]) / 3;
            if (luma < min)
            {
                min = luma;
            }

            if (luma > max)
            {
                max = luma;
            }

            sum += luma;
            count++;
        }

        return new LumaStats(min, max, count > 0 ? (double)sum / count : 0);
    }

    /// <summary>
    /// True when this frame still owns a GDI DIB (production capture path).
    /// </summary>
    internal bool OwnsNativeDib => Volatile.Read(ref _dib) != IntPtr.Zero;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Copies pixels into a managed buffer on any thread, then releases the DIB.
    /// Prefer this for scroll tiles so the UI STA never holds hundreds of WriteableBitmaps.
    /// </summary>
    public ScrollTilePixels ToOwnedPixels()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (Volatile.Read(ref _bits) == IntPtr.Zero && _pixelsRentedFromPool)
        {
            // Atomically claim the pooled array: if a concurrent Dispose
            // exchanged it out first, pooled is null and that Dispose owns
            // (and returns) it; if we win, Dispose sees null and cannot
            // return the array we are transferring to ScrollTilePixels.
            byte[]? pooled = Interlocked.Exchange(ref _pixels, null);
            if (pooled != null)
            {
                Dispose();
                return new ScrollTilePixels(pooled, Width, Height, Stride, rentedFromPool: true);
            }

            // Constructor guarantees a non-null buffer, so null here means a
            // concurrent Dispose/ToOwnedPixels already claimed it.
            throw new ObjectDisposedException(nameof(CapturedFrame));
        }

        int byteCount = CaptureBuffers.BgraByteCount(Width, Height);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            IntPtr bits = Volatile.Read(ref _bits);
            if (bits != IntPtr.Zero)
            {
                unsafe
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref _dib) == IntPtr.Zero, this);
                    var src = new ReadOnlySpan<byte>((void*)bits, byteCount);
                    src.CopyTo(buffer.AsSpan(0, byteCount));
                }
            }
            else
            {
                byte[]? pixels = Volatile.Read(ref _pixels);
                ArgumentNullException.ThrowIfNull(pixels);
                pixels.AsSpan(0, byteCount).CopyTo(buffer.AsSpan(0, byteCount));
            }

            var tile = new ScrollTilePixels(buffer, Width, Height, Stride, rentedFromPool: true);
            buffer = null; // ownership transferred
            return tile;
        }
        finally
        {
            if (buffer != null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }

            Dispose();
        }
    }

    /// <summary>
    /// Builds a 96-DPI BGRA <see cref="WriteableBitmap"/> (call on the UI thread).
    /// Copies via <see cref="Span{T}"/> into <see cref="WriteableBitmap.BackBuffer"/>
    /// when a native DIB is held, then releases the HBITMAP (no mid-frame
    /// <c>byte[]</c>). Idempotent with <see cref="Dispose"/>.
    /// </summary>
    public WriteableBitmap ToWriteableBitmap()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var wb = new WriteableBitmap(
            Width,
            Height,
            96,
            96,
            PixelFormats.Bgra32,
            null);

        try
        {
            int byteCount = CaptureBuffers.BgraByteCount(Width, Height);
            wb.Lock();
            try
            {
                if (wb.BackBufferStride != Stride)
                {
                    throw new InvalidOperationException(
                        $"WriteableBitmap stride {wb.BackBufferStride} != frame stride {Stride}.");
                }

                if (Volatile.Read(ref _bits) != IntPtr.Zero)
                {
                    CopyNativeBitsToBackBuffer(wb.BackBuffer, byteCount);
                }
                else
                {
                    byte[]? pixels = Volatile.Read(ref _pixels);
                    ArgumentNullException.ThrowIfNull(pixels);
                    pixels.AsSpan(0, byteCount).CopyTo(BackBufferSpan(wb.BackBuffer, byteCount));
                }

                wb.AddDirtyRect(new Int32Rect(0, 0, Width, Height));
            }
            finally
            {
                wb.Unlock();
            }

            return wb;
        }
        finally
        {
            // Release DIB immediately after the copy attempt so peak stays
            // DIB+WB only briefly; never leave bits usable after Dispose.
            Dispose();
        }
    }

    /// <summary>
    /// Thread-safe and idempotent: exactly one caller wins the atomic
    /// disposed exchange and releases the HBITMAP / pooled array; concurrent
    /// callers (including the finalizer) observe the already-claimed state
    /// and do nothing, so DeleteObject and ArrayPool.Return each run at
    /// most once. Note this does not make reading pixels concurrently with
    /// Dispose safe — ownership still transfers at a single point.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ReleaseNativeDib();

        byte[]? pixels = Interlocked.Exchange(ref _pixels, null);
        if (pixels != null && _pixelsRentedFromPool)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
        }

        GC.SuppressFinalize(this);
    }

    ~CapturedFrame()
    {
        // Best-effort GDI cleanup if ToWriteableBitmap / Dispose was skipped.
        // Same atomic claim as Dispose; the pooled array (if any) is left to
        // the GC rather than returned from the finalizer thread.
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ReleaseNativeDib();
        }
    }

    private void ReleaseNativeDib()
    {
        // Clear bits before DeleteObject so a racy reader cannot observe a
        // non-zero bits pointer after the HBITMAP is gone. Exchange (not
        // read-then-clear) so only the claiming caller deletes the handle.
        Volatile.Write(ref _bits, IntPtr.Zero);
        IntPtr dib = Interlocked.Exchange(ref _dib, IntPtr.Zero);
        if (dib != IntPtr.Zero)
        {
            _ = Win32.DeleteObject(dib);
        }
    }

    private unsafe void CopyNativeBitsToBackBuffer(IntPtr backBuffer, int byteCount)
    {
        // Snapshot bits under the same rules as Dispose: only use while _dib lives.
        IntPtr bits = Volatile.Read(ref _bits);
        ObjectDisposedException.ThrowIf(bits == IntPtr.Zero || Volatile.Read(ref _dib) == IntPtr.Zero, this);

        var src = new ReadOnlySpan<byte>((void*)bits, byteCount);
        var dst = new Span<byte>((void*)backBuffer, byteCount);
        src.CopyTo(dst);
    }

    private static unsafe Span<byte> BackBufferSpan(IntPtr backBuffer, int byteCount)
        => new Span<byte>((void*)backBuffer, byteCount);

    private static void ValidateSize(int width, int height, int stride)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Frame must have positive size.");
        }

        if (stride < width * 4)
        {
            throw new ArgumentOutOfRangeException(nameof(stride), "Stride too small for BGRA32.");
        }
    }
}
