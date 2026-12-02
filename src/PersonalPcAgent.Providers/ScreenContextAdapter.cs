using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using PersonalPcAgent.Core.Interfaces;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Explicit on-demand screen and foreground-window capture adapter (never runs silently in background).
/// Uses DPI-aware Win32 BitBlt + pure-managed PNG encoding so no extra native/WPF dependencies are needed.
/// </summary>
public sealed class ScreenContextAdapter : IScreenContextAdapter
{
    private const int Srccopy = 0x00CC0020;
    private const int Captureblt = 0x40000000;
    private const int SmXvirtualscreen = 76;
    private const int SmYvirtualscreen = 77;
    private const int SmCxvirtualscreen = 78;
    private const int SmCyvirtualscreen = 79;
    private const int SmCxscreen = 0;
    private const int SmCyscreen = 1;
    private const int DwmwaExtendedFrameBounds = 9;
    private const uint MonitorDefaultToNearest = 2;
    private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public uint cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader bmiHeader;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out Rect lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out Rect pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint hdc, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BitmapInfo lpbmi, uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    public Task<ScreenCaptureResult> CaptureAsync(string scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedScope = string.IsNullOrWhiteSpace(scope) ? "active_window" : scope.Trim().ToLowerInvariant();
        if (normalizedScope is not ("active_window" or "active_monitor" or "full_screen"))
        {
            throw new ArgumentException($"Unsupported capture scope '{scope}'. Expected 'active_window', 'active_monitor', or 'full_screen'.", nameof(scope));
        }

        return Task.Run(() => CaptureInternal(normalizedScope, cancellationToken), cancellationToken);
    }

    public Task<ScreenCaptureResult> CaptureRegionAsync(
        int left,
        int top,
        int width,
        int height,
        string label = "Watched Screen",
        CancellationToken cancellationToken = default)
    {
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        var title = string.IsNullOrWhiteSpace(label) ? "Watched Screen" : label.Trim();
        return Task.Run(() => CaptureRectInternal(left, top, w, h, title, cancellationToken), cancellationToken);
    }

    public Task<(byte[] Bgra, int Width, int Height)> CaptureRegionBgraAsync(
        int left,
        int top,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        return Task.Run(() => CaptureRegionBgraInternal(left, top, w, h, cancellationToken), cancellationToken);
    }

    public static byte[] EncodeBgraToPng(byte[] bgra, int width, int height, int maxWidth = 1600)
    {
        var (rgb, scaledW, scaledH) = PngEncoder.ConvertBgraToScaledRgb(bgra, width, height, maxWidth);
        return PngEncoder.EncodeRgb(rgb, scaledW, scaledH);
    }

    private ScreenCaptureResult CaptureInternal(string normalizedScope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        nint prevDpi = nint.Zero;
        var dpiSwitched = false;
        try
        {
            try
            {
                prevDpi = SetThreadDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
                dpiSwitched = prevDpi != nint.Zero;
            }
            catch
            {
                // Older hosts without SetThreadDpiAwarenessContext still work cleanly.
            }

            int left, top, width, height;
            string windowTitle;

            if (normalizedScope == "active_window")
            {
                var fg = GetForegroundWindow();
                if (fg != nint.Zero && TryGetVisibleWindowRect(fg, out var rect))
                {
                    left = rect.Left;
                    top = rect.Top;
                    width = rect.Right - rect.Left;
                    height = rect.Bottom - rect.Top;
                    windowTitle = ReadTitle(fg);
                    if (string.IsNullOrWhiteSpace(windowTitle))
                    {
                        windowTitle = "Active Window";
                    }
                }
                else
                {
                    left = 0;
                    top = 0;
                    width = Math.Max(1, GetSystemMetrics(SmCxscreen));
                    height = Math.Max(1, GetSystemMetrics(SmCyscreen));
                    windowTitle = "Primary Display";
                }
            }
            else if (normalizedScope == "active_monitor")
            {
                var fg = GetForegroundWindow();
                var hmon = MonitorFromWindow(fg, MonitorDefaultToNearest);
                var mi = new MonitorInfo { cbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
                if (hmon != nint.Zero && GetMonitorInfo(hmon, ref mi) &&
                    mi.rcMonitor.Right > mi.rcMonitor.Left && mi.rcMonitor.Bottom > mi.rcMonitor.Top)
                {
                    left = mi.rcMonitor.Left;
                    top = mi.rcMonitor.Top;
                    width = mi.rcMonitor.Right - mi.rcMonitor.Left;
                    height = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                    var fgTitle = fg != nint.Zero ? ReadTitle(fg) : string.Empty;
                    windowTitle = string.IsNullOrWhiteSpace(fgTitle) ? "Active Monitor" : $"Active Monitor ({fgTitle})";
                }
                else
                {
                    left = 0;
                    top = 0;
                    width = Math.Max(1, GetSystemMetrics(SmCxscreen));
                    height = Math.Max(1, GetSystemMetrics(SmCyscreen));
                    windowTitle = "Active Monitor";
                }
            }
            else
            {
                left = GetSystemMetrics(SmXvirtualscreen);
                top = GetSystemMetrics(SmYvirtualscreen);
                width = GetSystemMetrics(SmCxvirtualscreen);
                height = GetSystemMetrics(SmCyvirtualscreen);
                if (width <= 0 || height <= 0)
                {
                    left = 0;
                    top = 0;
                    width = Math.Max(1, GetSystemMetrics(SmCxscreen));
                    height = Math.Max(1, GetSystemMetrics(SmCyscreen));
                }
                windowTitle = "Full Desktop";
            }

            return CaptureRectCore(left, top, width, height, windowTitle, cancellationToken);
        }
        finally
        {
            if (dpiSwitched && prevDpi != nint.Zero)
            {
                try { _ = SetThreadDpiAwarenessContext(prevDpi); } catch { /* ignore */ }
            }
        }
    }

    private static ScreenCaptureResult CaptureRectInternal(
        int left,
        int top,
        int width,
        int height,
        string windowTitle,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        nint prevDpi = nint.Zero;
        var dpiSwitched = false;
        try
        {
            try
            {
                prevDpi = SetThreadDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
                dpiSwitched = prevDpi != nint.Zero;
            }
            catch
            {
                // Older hosts without SetThreadDpiAwarenessContext still work cleanly.
            }

            return CaptureRectCore(left, top, width, height, windowTitle, cancellationToken);
        }
        finally
        {
            if (dpiSwitched && prevDpi != nint.Zero)
            {
                try { _ = SetThreadDpiAwarenessContext(prevDpi); } catch { /* ignore */ }
            }
        }
    }

    private static (byte[] Bgra, int Width, int Height) CaptureRegionBgraInternal(
        int left,
        int top,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        nint prevDpi = nint.Zero;
        var dpiSwitched = false;
        try
        {
            try
            {
                prevDpi = SetThreadDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
                dpiSwitched = prevDpi != nint.Zero;
            }
            catch
            {
                // Older hosts without SetThreadDpiAwarenessContext still work cleanly.
            }

            var bgra = CaptureRegionBgra(left, top, width, height);
            return (bgra, width, height);
        }
        finally
        {
            if (dpiSwitched && prevDpi != nint.Zero)
            {
                try { _ = SetThreadDpiAwarenessContext(prevDpi); } catch { /* ignore */ }
            }
        }
    }

    private static ScreenCaptureResult CaptureRectCore(
        int left,
        int top,
        int width,
        int height,
        string windowTitle,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bgra = CaptureRegionBgra(left, top, width, height);
        var (fullRgb, fullW, fullH) = PngEncoder.ConvertBgraToScaledRgb(bgra, width, height, maxWidth: 1600);
        var (thumbRgb, thumbW, thumbH) = PngEncoder.ConvertBgraToScaledRgb(bgra, width, height, maxWidth: 360);

        var fullPng = PngEncoder.EncodeRgb(fullRgb, fullW, fullH);
        var thumbPng = PngEncoder.EncodeRgb(thumbRgb, thumbW, thumbH);

        return new ScreenCaptureResult(
            AttachmentId: Guid.NewGuid().ToString("N"),
            WindowTitle: windowTitle,
            Width: fullW,
            Height: fullH,
            FullPng: fullPng,
            ThumbnailPng: thumbPng,
            CapturedAtUtc: DateTimeOffset.UtcNow);
    }

    private static bool TryGetVisibleWindowRect(nint hwnd, out Rect rect)
    {
        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out rect, Marshal.SizeOf<Rect>()) == 0 &&
            rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return true;
        }

        return GetWindowRect(hwnd, out rect) && rect.Right > rect.Left && rect.Bottom > rect.Top;
    }

    private static byte[] CaptureRegionBgra(int left, int top, int width, int height)
    {
        var screenDc = GetDC(nint.Zero);
        if (screenDc == nint.Zero)
        {
            throw new InvalidOperationException("Failed to acquire desktop DC for screen capture.");
        }

        nint memDc = nint.Zero;
        nint bmp = nint.Zero;
        nint old = nint.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            bmp = CreateCompatibleBitmap(screenDc, width, height);
            if (memDc == nint.Zero || bmp == nint.Zero)
            {
                throw new InvalidOperationException("Failed to allocate compatible bitmap for screen capture.");
            }

            old = SelectObject(memDc, bmp);
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, left, top, Srccopy | Captureblt))
            {
                throw new InvalidOperationException("Win32 BitBlt screen capture failed.");
            }

            var bmi = new BitmapInfo
            {
                bmiHeader = new BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = width,
                    biHeight = -height, // negative for top-down rows
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };

            var buffer = new byte[width * height * 4];
            var lines = GetDIBits(memDc, bmp, 0, (uint)height, buffer, ref bmi, 0);
            if (lines == 0)
            {
                throw new InvalidOperationException("GetDIBits returned 0 scanlines.");
            }

            return buffer;
        }
        finally
        {
            if (old != nint.Zero && memDc != nint.Zero) SelectObject(memDc, old);
            if (bmp != nint.Zero) DeleteObject(bmp);
            if (memDc != nint.Zero) DeleteDC(memDc);
            ReleaseDC(nint.Zero, screenDc);
        }
    }

    private static string ReadTitle(nint hwnd)
    {
        var len = GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }
}

/// <summary>
/// Pure-managed deterministic RGB PNG encoder (zero external image library dependencies).
/// </summary>
public static class PngEncoder
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static (byte[] Rgb, int Width, int Height) ConvertBgraToScaledRgb(byte[] bgra, int srcWidth, int srcHeight, int maxWidth)
    {
        if (srcWidth <= 0 || srcHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(srcWidth));
        }

        var targetWidth = srcWidth > maxWidth ? maxWidth : srcWidth;
        var targetHeight = srcWidth > maxWidth
            ? Math.Max(1, (int)Math.Round(srcHeight * (targetWidth / (double)srcWidth)))
            : srcHeight;

        var rgb = new byte[targetWidth * targetHeight * 3];
        if (targetWidth == srcWidth && targetHeight == srcHeight)
        {
            for (var y = 0; y < targetHeight; y++)
            {
                for (var x = 0; x < targetWidth; x++)
                {
                    var srcIdx = (y * srcWidth + x) * 4;
                    var dstIdx = (y * targetWidth + x) * 3;
                    rgb[dstIdx] = bgra[srcIdx + 2];
                    rgb[dstIdx + 1] = bgra[srcIdx + 1];
                    rgb[dstIdx + 2] = bgra[srcIdx];
                }
            }

            return (rgb, targetWidth, targetHeight);
        }

        // Bilinear downsampling preserves crisp UI text compared to nearest-neighbor.
        var scaleX = (double)srcWidth / targetWidth;
        var scaleY = (double)srcHeight / targetHeight;
        for (var y = 0; y < targetHeight; y++)
        {
            var fy = (y + 0.5) * scaleY - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(fy), 0, srcHeight - 1);
            var y1 = Math.Min(y0 + 1, srcHeight - 1);
            var wy1 = Math.Clamp(fy - y0, 0.0, 1.0);
            var wy0 = 1.0 - wy1;

            for (var x = 0; x < targetWidth; x++)
            {
                var fx = (x + 0.5) * scaleX - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(fx), 0, srcWidth - 1);
                var x1 = Math.Min(x0 + 1, srcWidth - 1);
                var wx1 = Math.Clamp(fx - x0, 0.0, 1.0);
                var wx0 = 1.0 - wx1;

                var w00 = wx0 * wy0;
                var w10 = wx1 * wy0;
                var w01 = wx0 * wy1;
                var w11 = wx1 * wy1;

                var i00 = (y0 * srcWidth + x0) * 4;
                var i10 = (y0 * srcWidth + x1) * 4;
                var i01 = (y1 * srcWidth + x0) * 4;
                var i11 = (y1 * srcWidth + x1) * 4;

                var dstIdx = (y * targetWidth + x) * 3;
                rgb[dstIdx] = (byte)Math.Clamp((int)Math.Round(bgra[i00 + 2] * w00 + bgra[i10 + 2] * w10 + bgra[i01 + 2] * w01 + bgra[i11 + 2] * w11), 0, 255);
                rgb[dstIdx + 1] = (byte)Math.Clamp((int)Math.Round(bgra[i00 + 1] * w00 + bgra[i10 + 1] * w10 + bgra[i01 + 1] * w01 + bgra[i11 + 1] * w11), 0, 255);
                rgb[dstIdx + 2] = (byte)Math.Clamp((int)Math.Round(bgra[i00] * w00 + bgra[i10] * w10 + bgra[i01] * w01 + bgra[i11] * w11), 0, 255);
            }
        }

        return (rgb, targetWidth, targetHeight);
    }

    public static byte[] EncodeRgb(byte[] rgb, int width, int height)
    {
        using var output = new MemoryStream();
        output.Write(PngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // color type: RGB
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(output, "IHDR", ihdr);

        using var idatStream = new MemoryStream();
        using (var zlib = new ZLibStream(idatStream, CompressionLevel.Fastest, leaveOpen: true))
        {
            var rowStride = width * 3;
            var scanline = new byte[1 + rowStride];
            for (var y = 0; y < height; y++)
            {
                scanline[0] = 0; // None filter
                Buffer.BlockCopy(rgb, y * rowStride, scanline, 1, rowStride);
                zlib.Write(scanline, 0, scanline.Length);
            }
        }

        WriteChunk(output, "IDAT", idatStream.ToArray());
        WriteChunk(output, "IEND", ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)data.Length);
        stream.Write(lenBytes);

        Span<byte> typeBytes = stackalloc byte[4];
        Encoding.ASCII.GetBytes(type, typeBytes);
        stream.Write(typeBytes);

        if (!data.IsEmpty)
        {
            stream.Write(data);
        }

        var crc = UpdateCrc(0xFFFFFFFFu, typeBytes);
        crc = UpdateCrc(crc, data) ^ 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }
}
