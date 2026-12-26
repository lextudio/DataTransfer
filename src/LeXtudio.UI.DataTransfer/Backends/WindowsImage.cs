using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LeXtudio.UI.Hosting;

/// <summary>Turns PNG files into the device-independent bitmaps of Windows and back, with GDI+, which every Windows has.</summary>
internal static unsafe partial class WindowsImage
{
    private const int V5HeaderSize = 124;
    private const int Argb = 0x26200A;
    private const int BitFields = 3;
    private static readonly uint[] s_masks = [0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000];
    private static readonly Lazy<bool> s_isStarted = new(Start);

    // It runs until the process ends.
    private static bool Start()
    {
        byte* input = stackalloc byte[24];
        new Span<byte>(input, 24).Clear();
        input[0] = 1;
        return GdiplusStartup(out _, input, 0) == 0;
    }

    /// <summary>A bitmap with alpha: a BITMAPV5HEADER, and the rows from the lowest up.</summary>
    internal static byte[]? ToDib(byte[] png)
    {
        if (!s_isStarted.Value)
        {
            return null;
        }

        nint stream = 0;
        nint image = 0;
        try
        {
            fixed (byte* data = png)
            {
                stream = SHCreateMemStream(data, (uint)png.Length);
            }

            if (stream == 0 || GdipCreateBitmapFromStream(stream, out image) != 0 ||
                GdipGetImageWidth(image, out int width) != 0 || GdipGetImageHeight(image, out int height) != 0)
            {
                return null;
            }

            int stride = checked(width * 4);
            byte[] dib = new byte[checked(V5HeaderSize + stride * height)];
            Span<byte> header = dib;
            BinaryPrimitives.WriteInt32LittleEndian(header, V5HeaderSize);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], height);
            BinaryPrimitives.WriteInt16LittleEndian(header[12..], 1);
            BinaryPrimitives.WriteInt16LittleEndian(header[14..], 32);
            BinaryPrimitives.WriteInt32LittleEndian(header[16..], BitFields);
            BinaryPrimitives.WriteInt32LittleEndian(header[20..], stride * height);
            for (int index = 0; index < s_masks.Length; index++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(header[(40 + 4 * index)..], s_masks[index]);
            }

            const int Srgb = 0x73524742;
            const int IntentImages = 4;
            BinaryPrimitives.WriteInt32LittleEndian(header[56..], Srgb);
            BinaryPrimitives.WriteInt32LittleEndian(header[108..], IntentImages);
            fixed (byte* pixels = &dib[V5HeaderSize])
            {
                // Into this memory, the first row last.
                var bits = new BitmapData
                {
                    Width = width, Height = height, Stride = -stride, Format = Argb, Scan0 = (nint)(pixels + (long)stride * (height - 1)),
                };
                const uint ReadIntoBuffer = 1 | 4;
                int* whole = stackalloc int[4] { 0, 0, width, height };
                if (GdipBitmapLockBits(image, whole, ReadIntoBuffer, Argb, ref bits) != 0)
                {
                    return null;
                }

                GdipBitmapUnlockBits(image, ref bits);
            }

            return dib;
        }
        finally
        {
            Release(image, stream);
        }
    }

    /// <summary>The same rows behind a BITMAPINFOHEADER, for programs that know no other.</summary>
    internal static byte[] ToOldDib(byte[] dib)
    {
        const int OldHeaderSize = 40;
        byte[] old = new byte[dib.Length - V5HeaderSize + OldHeaderSize];
        dib.AsSpan(0, OldHeaderSize).CopyTo(old);
        BinaryPrimitives.WriteInt32LittleEndian(old, OldHeaderSize);
        // No masks: these are the ones that count without.
        BinaryPrimitives.WriteInt32LittleEndian(old.AsSpan(16), 0);
        dib.AsSpan(V5HeaderSize).CopyTo(old.AsSpan(OldHeaderSize));
        return old;
    }

    /// <summary>A bitmap of GDI, which the caller deletes, of what <see cref="ToOldDib"/> made.</summary>
    internal static nint ToBitmap(byte[] dib)
    {
        nint screen = GetDC(0);
        try
        {
            const uint WithPixels = 4;
            fixed (byte* data = dib)
            {
                return CreateDIBitmap(screen, data, WithPixels, data + BinaryPrimitives.ReadInt32LittleEndian(dib), data, 0);
            }
        }
        finally
        {
            _ = ReleaseDC(0, screen);
        }
    }

    /// <summary>A PNG file of a bitmap of GDI.</summary>
    internal static byte[]? FromBitmap(nint bitmap)
    {
        nint image = 0;
        try
        {
            return s_isStarted.Value && GdipCreateBitmapFromHBITMAP(bitmap, 0, out image) == 0 ? ToPng(image) : null;
        }
        finally
        {
            Release(image, 0);
        }
    }

    /// <summary>A PNG file of a packed bitmap of any version since BITMAPINFOHEADER.</summary>
    internal static byte[]? FromDib(byte[] dib)
    {
        if (dib.Length < 40 || !s_isStarted.Value)
        {
            return null;
        }

        int size = BinaryPrimitives.ReadInt32LittleEndian(dib);
        int width = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4));
        int height = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8));
        int depth = BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14));
        int compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16));
        int colors = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(32));
        // Another program wrote these numbers, and GDI+ trusts them. Compressed ones say nothing of their length here.
        if (size < 40 || size > dib.Length || width <= 0 || height is 0 or int.MinValue || compression is not (0 or BitFields) ||
            depth is not (1 or 4 or 8 or 16 or 24 or 32) || colors is < 0 or > 256)
        {
            return null;
        }

        // The old header has its masks behind it.
        long start = size + (size == 40 && compression == BitFields ? 12 : 0) + 4L * (colors != 0 ? colors : depth <= 8 ? 1 << depth : 0);
        long stride = ((long)width * depth + 31) / 32 * 4;
        int rows = Math.Abs(height);
        if (stride > int.MaxValue || start + stride * rows > dib.Length)
        {
            return null;
        }

        // GDI+ takes such a bitmap for opaque; its alpha counts where the header has a mask for it.
        bool hasAlpha = depth == 32 && size >= 56 && compression == BitFields &&
            MemoryMarshal.Cast<byte, uint>(dib.AsSpan(40, 16)).SequenceEqual(s_masks);
        nint image = 0;
        try
        {
            fixed (byte* data = dib)
            {
                byte* pixels = data + start;
                int status = hasAlpha
                    ? GdipCreateBitmapFromScan0(
                        width, rows, (int)(height > 0 ? -stride : stride), Argb, height > 0 ? pixels + stride * (rows - 1) : pixels, out image)
                    : GdipCreateBitmapFromGdiDib(data, pixels, out image);
                // The image reads from this memory until it is written.
                return status == 0 ? ToPng(image) : null;
            }
        }
        finally
        {
            Release(image, 0);
        }
    }

    private static byte[]? ToPng(nint image)
    {
        nint stream = 0;
        try
        {
            Guid png = new("557cf406-1a04-11d3-9a73-0000f81ef32e");
            if (CreateStreamOnHGlobal(0, 1, out stream) != 0 || GdipSaveImageToStream(image, stream, png, 0) != 0 ||
                GetHGlobalFromStream(stream, out nint memory) != 0)
            {
                return null;
            }

            void* file = WindowsClipboard.GlobalLock(memory);
            try
            {
                // The memory grows in steps; the file ends with its last chunk and that one's checksum.
                var bytes = new ReadOnlySpan<byte>(file, checked((int)WindowsClipboard.GlobalSize(memory)));
                int end = bytes.LastIndexOf("IEND"u8);
                return end < 0 ? null : bytes[..(end + 8)].ToArray();
            }
            finally
            {
                WindowsClipboard.GlobalUnlock(memory);
            }
        }
        finally
        {
            Release(0, stream);
        }
    }

    private static void Release(nint image, nint stream)
    {
        if (image != 0)
        {
            GdipDisposeImage(image);
        }

        if (stream != 0)
        {
            Marshal.Release(stream);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapData
    {
        internal int Width;
        internal int Height;
        internal int Stride;
        internal int Format;
        internal nint Scan0;
        internal nint Reserved;
    }

    [LibraryImport("gdiplus.dll")]
    private static partial int GdiplusStartup(out nint token, byte* input, nint output);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipCreateBitmapFromStream(nint stream, out nint bitmap);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipCreateBitmapFromGdiDib(byte* info, byte* bits, out nint bitmap);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, byte* scan0, out nint bitmap);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipGetImageWidth(nint image, out int width);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipGetImageHeight(nint image, out int height);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipBitmapLockBits(nint bitmap, int* rectangle, uint flags, int format, ref BitmapData data);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipBitmapUnlockBits(nint bitmap, ref BitmapData data);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipSaveImageToStream(nint image, nint stream, in Guid encoder, nint parameters);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipDisposeImage(nint image);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipCreateBitmapFromHBITMAP(nint bitmap, nint palette, out nint result);

    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint window);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint window, nint context);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBitmap(nint context, byte* header, uint flags, byte* pixels, byte* info, uint usage);

    [LibraryImport("shlwapi.dll")]
    private static partial nint SHCreateMemStream(byte* data, uint size);

    [LibraryImport("ole32.dll")]
    private static partial int CreateStreamOnHGlobal(nint memory, int deleteOnRelease, out nint stream);

    [LibraryImport("ole32.dll")]
    private static partial int GetHGlobalFromStream(nint stream, out nint memory);
}
