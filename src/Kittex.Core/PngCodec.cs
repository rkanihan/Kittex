using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace Kittex.Core;

public static class PngCodec
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    // Kittex palette: AccentRose (#83475A), Blossom (#F1C8CD), WarmPaper (#FFFCF8)
    private const byte AccentRoseR = 0x83;
    private const byte AccentRoseG = 0x47;
    private const byte AccentRoseB = 0x5A;

    private const byte BlossomR = 0xF1;
    private const byte BlossomG = 0xC8;
    private const byte BlossomB = 0xCD;

    private const byte PaperR = 0xFF;
    private const byte PaperG = 0xFC;
    private const byte PaperB = 0xF8;

    public static byte[] EncodeBgra32ToPng(ReadOnlySpan<byte> bgraPixels, int width, int height, int strideBytes)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "PNG width must be greater than zero.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), "PNG height must be greater than zero.");

        int minRowBytes = checked(width * 4);
        if (strideBytes < minRowBytes)
            throw new ArgumentOutOfRangeException(nameof(strideBytes), $"Stride must be at least {minRowBytes} bytes.");

        long requiredBytes = (long)(height - 1) * strideBytes + minRowBytes;
        if (bgraPixels.Length < requiredBytes)
            throw new ArgumentException($"Pixel buffer length ({bgraPixels.Length}) is smaller than required ({requiredBytes}).", nameof(bgraPixels));

        byte[] idatPayload;
        int scanlineLen = checked(1 + minRowBytes);
        byte[] scanline = ArrayPool<byte>.Shared.Rent(scanlineLen);
        try
        {
            using var compressed = new MemoryStream(Math.Max(256, (width * height) / 2));
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                for (int y = 0; y < height; y++)
                {
                    ReadOnlySpan<byte> srcRow = bgraPixels.Slice(y * strideBytes, minRowBytes);
                    scanline[0] = 0; // Filter type 0 (None)
                    int dstIdx = 1;
                    for (int srcIdx = 0; srcIdx < minRowBytes; srcIdx += 4)
                    {
                        byte b = srcRow[srcIdx];
                        byte g = srcRow[srcIdx + 1];
                        byte r = srcRow[srcIdx + 2];
                        byte a = srcRow[srcIdx + 3];
                        scanline[dstIdx] = r;
                        scanline[dstIdx + 1] = g;
                        scanline[dstIdx + 2] = b;
                        scanline[dstIdx + 3] = a;
                        dstIdx += 4;
                    }

                    zlib.Write(scanline, 0, scanlineLen);
                }
            }

            idatPayload = compressed.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scanline);
        }

        return BuildPngDocument(width, height, idatPayload);
    }

    public static byte[] EncodeSolidPng(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "PNG width must be greater than zero.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), "PNG height must be greater than zero.");

        int rowPixelsBytes = checked(width * 4);
        int scanlineLen = checked(1 + rowPixelsBytes);
        byte[] scanline = ArrayPool<byte>.Shared.Rent(scanlineLen);
        byte[] idatPayload;
        try
        {
            scanline[0] = 0; // Filter type 0 (None)
            for (int idx = 1; idx < scanlineLen; idx += 4)
            {
                scanline[idx] = r;
                scanline[idx + 1] = g;
                scanline[idx + 2] = b;
                scanline[idx + 3] = a;
            }

            using var compressed = new MemoryStream(Math.Max(128, height * 8));
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                for (int y = 0; y < height; y++)
                {
                    zlib.Write(scanline, 0, scanlineLen);
                }
            }

            idatPayload = compressed.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scanline);
        }

        return BuildPngDocument(width, height, idatPayload);
    }

    public static void DrawHighlightOverlayBgra32(
        Span<byte> bgraPixels,
        int width,
        int height,
        int strideBytes,
        ArtifactRect? targetBounds,
        (int X, int Y)? cursorPoint)
    {
        if (width <= 0 || height <= 0 || strideBytes < width * 4)
            return;

        long requiredBytes = (long)(height - 1) * strideBytes + (long)width * 4;
        if (bgraPixels.Length < requiredBytes)
            return;

        if (targetBounds is { Width: > 0, Height: > 0 } rect)
        {
            int left = (int)Math.Round(rect.X);
            int top = (int)Math.Round(rect.Y);
            int right = (int)Math.Round(rect.X + rect.Width) - 1;
            int bottom = (int)Math.Round(rect.Y + rect.Height) - 1;

            // Outer 1px Blossom contrast halo
            DrawRectOutline(bgraPixels, width, height, strideBytes, left - 1, top - 1, right + 1, bottom + 1, BlossomR, BlossomG, BlossomB);
            // Crisp 2px AccentRose frame
            DrawRectOutline(bgraPixels, width, height, strideBytes, left, top, right, bottom, AccentRoseR, AccentRoseG, AccentRoseB);
            DrawRectOutline(bgraPixels, width, height, strideBytes, left + 1, top + 1, right - 1, bottom - 1, AccentRoseR, AccentRoseG, AccentRoseB);
        }

        if (cursorPoint is { } pt)
        {
            int cx = pt.X;
            int cy = pt.Y;

            // Crosshair arms with Paper outline + AccentRose stroke
            for (int d = -10; d <= 10; d++)
            {
                if (Math.Abs(d) >= 4)
                {
                    SetPixelSafe(bgraPixels, width, height, strideBytes, cx + d, cy - 1, PaperR, PaperG, PaperB);
                    SetPixelSafe(bgraPixels, width, height, strideBytes, cx + d, cy + 1, PaperR, PaperG, PaperB);
                    SetPixelSafe(bgraPixels, width, height, strideBytes, cx + d, cy, AccentRoseR, AccentRoseG, AccentRoseB);

                    SetPixelSafe(bgraPixels, width, height, strideBytes, cx - 1, cy + d, PaperR, PaperG, PaperB);
                    SetPixelSafe(bgraPixels, width, height, strideBytes, cx + 1, cy + d, PaperR, PaperG, PaperB);
                    SetPixelSafe(bgraPixels, width, height, strideBytes, cx, cy + d, AccentRoseR, AccentRoseG, AccentRoseB);
                }
            }

            // Filled center dot (radius 3 AccentRose, radius 4 Paper ring)
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int distSq = dx * dx + dy * dy;
                    if (distSq <= 9)
                    {
                        SetPixelSafe(bgraPixels, width, height, strideBytes, cx + dx, cy + dy, AccentRoseR, AccentRoseG, AccentRoseB);
                    }
                    else if (distSq <= 16)
                    {
                        SetPixelSafe(bgraPixels, width, height, strideBytes, cx + dx, cy + dy, PaperR, PaperG, PaperB);
                    }
                }
            }
        }
    }

    public static bool TryReadPngDimensions(ReadOnlySpan<byte> pngBytes, out int width, out int height)
    {
        width = 0;
        height = 0;

        // 8-byte PNG signature + 4-byte length + 4-byte "IHDR" + 13-byte IHDR data + 4-byte CRC = 33 bytes minimum
        if (pngBytes.Length < 33)
            return false;

        if (!pngBytes[..8].SequenceEqual(PngSignature))
            return false;

        uint ihdrLength = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(8, 4));
        if (ihdrLength < 13)
            return false;

        if (pngBytes[12] != (byte)'I' || pngBytes[13] != (byte)'H' || pngBytes[14] != (byte)'D' || pngBytes[15] != (byte)'R')
            return false;

        uint rawW = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(16, 4));
        uint rawH = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(20, 4));
        if (rawW == 0 || rawH == 0 || rawW > int.MaxValue || rawH > int.MaxValue)
            return false;

        width = (int)rawW;
        height = (int)rawH;
        return true;
    }

    private static byte[] BuildPngDocument(int width, int height, ReadOnlySpan<byte> idatPayload)
    {
        // 8 sig + (12 + 13 IHDR) + (12 + idatPayload.Length IDAT) + 12 IEND = 57 + idatPayload.Length
        byte[] output = new byte[57 + idatPayload.Length];
        Span<byte> dst = output;

        PngSignature.CopyTo(dst);
        int offset = 8;

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), (uint)height);
        ihdr[8] = 8;  // 8 bits per sample
        ihdr[9] = 6;  // Color type 6: Truecolor with alpha (RGBA)
        ihdr[10] = 0; // Deflate compression
        ihdr[11] = 0; // Adaptive filtering
        ihdr[12] = 0; // Non-interlaced

        offset += WriteChunk(dst[offset..], "IHDR"u8, ihdr);
        offset += WriteChunk(dst[offset..], "IDAT"u8, idatPayload);
        _ = WriteChunk(dst[offset..], "IEND"u8, []);

        return output;
    }

    private static int WriteChunk(Span<byte> destination, ReadOnlySpan<byte> chunkTypeAscii, ReadOnlySpan<byte> data)
    {
        BinaryPrimitives.WriteUInt32BigEndian(destination[..4], (uint)data.Length);
        chunkTypeAscii.CopyTo(destination.Slice(4, 4));
        if (!data.IsEmpty)
        {
            data.CopyTo(destination.Slice(8, data.Length));
        }

        uint crc = ComputeCrc32(destination.Slice(4, 4 + data.Length));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8 + data.Length, 4), crc);
        return 12 + data.Length;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        uint[] table = Crc32Table;
        for (int i = 0; i < data.Length; i++)
        {
            crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
            }

            table[n] = c;
        }

        return table;
    }

    private static void DrawRectOutline(
        Span<byte> bgraPixels,
        int width,
        int height,
        int strideBytes,
        int left,
        int top,
        int right,
        int bottom,
        byte r,
        byte g,
        byte b)
    {
        if (right < left || bottom < top)
            return;

        int xStart = Math.Max(0, left);
        int xEnd = Math.Min(width - 1, right);
        int yStart = Math.Max(0, top);
        int yEnd = Math.Min(height - 1, bottom);

        if (xStart <= xEnd)
        {
            if (top >= 0 && top < height)
            {
                for (int x = xStart; x <= xEnd; x++)
                    SetPixelUnchecked(bgraPixels, strideBytes, x, top, r, g, b);
            }

            if (bottom >= 0 && bottom < height && bottom != top)
            {
                for (int x = xStart; x <= xEnd; x++)
                    SetPixelUnchecked(bgraPixels, strideBytes, x, bottom, r, g, b);
            }
        }

        if (yStart <= yEnd)
        {
            if (left >= 0 && left < width)
            {
                for (int y = yStart; y <= yEnd; y++)
                    SetPixelUnchecked(bgraPixels, strideBytes, left, y, r, g, b);
            }

            if (right >= 0 && right < width && right != left)
            {
                for (int y = yStart; y <= yEnd; y++)
                    SetPixelUnchecked(bgraPixels, strideBytes, right, y, r, g, b);
            }
        }
    }

    private static void SetPixelSafe(
        Span<byte> bgraPixels,
        int width,
        int height,
        int strideBytes,
        int x,
        int y,
        byte r,
        byte g,
        byte b)
    {
        if ((uint)x < (uint)width && (uint)y < (uint)height)
        {
            SetPixelUnchecked(bgraPixels, strideBytes, x, y, r, g, b);
        }
    }

    private static void SetPixelUnchecked(Span<byte> bgraPixels, int strideBytes, int x, int y, byte r, byte g, byte b)
    {
        int offset = y * strideBytes + x * 4;
        bgraPixels[offset] = b;
        bgraPixels[offset + 1] = g;
        bgraPixels[offset + 2] = r;
        bgraPixels[offset + 3] = 255;
    }
}
