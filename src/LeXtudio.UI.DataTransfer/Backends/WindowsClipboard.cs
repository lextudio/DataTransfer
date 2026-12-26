using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace LeXtudio.UI.Hosting;

/// <summary>The clipboard of Windows, through user32.</summary>
/// <remarks>
///  <para>
///   Everything runs on the thread that calls. When a window of this process holds the clipboard, as OLE's does for what WPF copied,
///   Windows sends that window messages while the clipboard is read or replaced. On another thread that would wait for ever if the
///   window's thread waited for the answer.
///  </para>
/// </remarks>
internal sealed unsafe partial class WindowsClipboard : IClipboardBackend
{
    internal const uint CfBitmap = 2;
    internal const uint CfDib = 8;
    private const uint CfWave = 12;
    private const uint CfUnicodeText = 13;
    private const uint CfHDrop = 15;
    internal const uint CfDibV5 = 17;
    private const nint MessageOnly = -3;
    // Names of OLE's own, of no use without it.
    private static readonly string[] s_ignored = ["DataObject", "Ole Private Data"];

    private static readonly uint s_html = RegisterClipboardFormat(ClipboardFormat.Html);
    private static readonly uint s_rtf = RegisterClipboardFormat(ClipboardFormat.Rtf);
    private static readonly uint s_csv = RegisterClipboardFormat(ClipboardFormat.Csv);
    private static readonly uint s_png = RegisterClipboardFormat("PNG");
    // https://learn.microsoft.com/en-us/windows/win32/dataxchg/clipboard-formats: neither history nor cloud.
    private static readonly uint s_exclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    // Says which copy of which process it is. The sequence number alone may go on counting while Windows adds formats.
    private static readonly uint s_mark = RegisterClipboardFormat("LeXtudio.UI.DataTransfer.Copy");

    private readonly Lock _lock = new();
    private ClipboardCopy? _copy;
    private byte[] _copyMark = [];
    private uint? _copyNumber;
    private Contents? _contents;
    private WindowsClipboardListener? _listener;

    internal static WindowsClipboard Instance { get; } = new();

    public ClipboardFeatures Features => ClipboardFeatures.ReadAnytime | ClipboardFeatures.ReportsChanges |
        ClipboardFeatures.ChangesWhileInactive | ClipboardFeatures.MarksSensitive;

    public void Watch(Action? changed)
    {
        _listener?.Dispose();
        _listener = changed is null ? null : new WindowsClipboardListener(changed);
    }

    public bool TrySet(ClipboardCopy copy)
    {
        // Made before the clipboard is held: other programs wait meanwhile.
        List<(uint Format, byte[] Data)> data = [.. copy.Data.SelectMany(static entry => ToWindows(entry.Key, entry.Value))];
        if (copy.IsSensitive)
        {
            data.Add((s_exclude, new byte[4]));
        }

        byte[] mark = Guid.NewGuid().ToByteArray();
        if (copy.Data.Count > 0 || copy.Source is not null)
        {
            data.Add((s_mark, mark));
        }

        // Data can only be put there in the name of a window. It stays when the window goes.
        nint window = CreateMessageWindow();
        if (window == 0)
        {
            return false;
        }

        try
        {
            if (!TryOpen(window))
            {
                return false;
            }

            try
            {
                if (!EmptyClipboard())
                {
                    return false;
                }

                foreach ((uint format, byte[] bytes) in data)
                {
                    Put(format, bytes);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            DestroyWindow(window);
        }

        lock (_lock)
        {
            (_copy, _copyMark, _copyNumber, _contents) = (data.Count == 0 ? null : copy, mark, null, null);
        }

        return true;
    }

    public bool TryGet(out IClipboardContents? contents)
    {
        contents = null;
        lock (_lock)
        {
            uint number = GetClipboardSequenceNumber();
            if (_copy is not null && _copyNumber != number)
            {
                byte[]? mark = null;
                if (IsClipboardFormatAvailable(s_mark) && !TryRead(s_mark, null, out mark))
                {
                    // Another program holds the clipboard at the moment, so nobody can say whose copy it is. Its formats can be told.
                    contents = new Contents(number, ReadTypes());
                    return true;
                }

                if (mark is not null && mark.AsSpan().StartsWith(_copyMark))
                {
                    _copyNumber = number;
                }
                else
                {
                    _copy = null;
                }
            }

            if (_copy is not null)
            {
                contents = _copy;
                return true;
            }

            if (_contents?.Number != number)
            {
                _contents = new Contents(number, ReadTypes());
            }

            contents = _contents.Types.Count > 0 ? _contents : null;
            return true;
        }
    }

    /// <summary>The types that are there. The clipboard is not opened for it.</summary>
    private static Dictionary<string, uint> ReadTypes()
    {
        uint[] formats = new uint[512];
        uint count;
        fixed (uint* list = formats)
        {
            if (!GetUpdatedClipboardFormats(list, (uint)formats.Length, out count))
            {
                return [];
            }
        }

        return ToTypes(formats.AsSpan(0, (int)count));
    }

    internal static Dictionary<string, uint> ToTypes(ReadOnlySpan<uint> formats)
    {
        var types = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (uint format in formats)
        {
            // Of several forms of an image a PNG file is best, else the first, which the program that copied put there itself.
            if (ToType(format) is { } type && (format == s_png || !types.ContainsKey(type)))
            {
                types[type] = format;
            }
        }

        return types;
    }

    private static string? ToType(uint format)
    {
        switch (format)
        {
            case CfUnicodeText: return ClipboardFormats.Text;
            case CfHDrop: return ClipboardFormats.Files;
            case CfWave: return ClipboardFormats.Wave;
            case CfDib or CfDibV5: return ClipboardFormats.Png;
        }

        if (format == s_html) return ClipboardFormats.Html;
        if (format == s_rtf) return ClipboardFormats.Rtf;
        if (format == s_csv) return ClipboardFormats.Csv;
        if (format == s_png) return ClipboardFormats.Png;
        if (format == s_exclude) return ClipboardFormats.Secret;
        // Only the numbers from here on have a name.
        if (format == s_mark || format < 0xC000)
        {
            return null;
        }

        char* name = stackalloc char[256];
        int length = GetClipboardFormatName(format, name, 256);
        string text = new(name, 0, length);
        return length == 0 || s_ignored.Contains(text) ? null
            : text.StartsWith(ClipboardFormats.OwnText, StringComparison.Ordinal) ? text
            : ClipboardFormats.OwnBytes + Uri.EscapeDataString(text);
    }

    internal static (uint Format, byte[] Data)[] ToWindows(string type, byte[] data)
    {
        switch (type)
        {
            case ClipboardFormats.Text:
                return [(CfUnicodeText, Encoding.Unicode.GetBytes(ClipboardFormats.DecodeText(data) + '\0'))];
            case ClipboardFormats.Html:
                return [(s_html, Encoding.UTF8.GetBytes(ClipboardFormats.HtmlToWindows(ClipboardFormats.DecodeText(data)!) + '\0'))];
            case ClipboardFormats.Rtf:
                return [(s_rtf, [.. data, 0])];
            case ClipboardFormats.Csv:
                return [(s_csv, [.. data, 0])];
            case ClipboardFormats.Wave:
                return [(CfWave, data)];
            case ClipboardFormats.Files:
                // DROPFILES: where the names begin, a point, whether it counts for the window, and that they are UTF-16.
                byte[] names = Encoding.Unicode.GetBytes(string.Concat(ClipboardFormats.DecodeFiles(data).Select(static file => file + '\0')) + '\0');
                byte[] drop = new byte[20 + names.Length];
                drop[0] = 20;
                drop[16] = 1;
                names.CopyTo(drop, 20);
                return [(CfHDrop, drop)];
            case ClipboardFormats.Png:
                // Windows makes the older forms of the bitmap, which most programs ask for.
                return WindowsImage.ToDib(data) is { } dib ? [(s_png, data), (CfDibV5, dib)] : [(s_png, data)];
        }

        if (type.StartsWith(ClipboardFormats.OwnBytes, StringComparison.Ordinal))
        {
            return [(RegisterClipboardFormat(Uri.UnescapeDataString(type[ClipboardFormats.OwnBytes.Length..])), data)];
        }

        // Under its whole type: the bare name says nothing of the encoding.
        return type.StartsWith(ClipboardFormats.OwnText, StringComparison.Ordinal) ? [(RegisterClipboardFormat(type), [.. data, 0])] : [];
    }

    private static byte[]? Read(uint format, string type, uint number)
    {
        if (!TryRead(format, number, out byte[]? data))
        {
            throw new ClipboardBusyException();
        }

        return data is null ? null : Decode(format, type, data);
    }

    internal static byte[]? Decode(uint format, string type, byte[] data)
    {
        switch (type)
        {
            case ClipboardFormats.Text:
                ReadOnlySpan<char> text = MemoryMarshal.Cast<byte, char>(data);
                int end = text.IndexOf('\0');
                return ClipboardFormats.EncodeText(new string(end < 0 ? text : text[..end]));
            case ClipboardFormats.Html:
                return ClipboardFormats.EncodeText(ClipboardFormats.HtmlFromWindows(Encoding.UTF8.GetString(UpToNull(data))));
            case ClipboardFormats.Rtf or ClipboardFormats.Csv:
                return UpToNull(data).ToArray();
            case ClipboardFormats.Files:
                return ClipboardFormats.EncodeFiles(ReadDrop(data));
            case ClipboardFormats.Png:
                return format == s_png ? data : WindowsImage.FromDib(data);
            default:
                return type.StartsWith(ClipboardFormats.OwnText, StringComparison.Ordinal) ? UpToNull(data).ToArray() : data;
        }
    }

    private static ReadOnlySpan<byte> UpToNull(byte[] data) => data.AsSpan().IndexOf((byte)0) is >= 0 and var end ? data.AsSpan(0, end) : data;

    private static string[] ReadDrop(byte[] data)
    {
        if (data.Length < 20 || BinaryPrimitives.ReadInt32LittleEndian(data) is var start && (start < 20 || start > data.Length))
        {
            return [];
        }

        ReadOnlySpan<byte> names = data.AsSpan(start);
        string text = data[16] != 0 ? new string(MemoryMarshal.Cast<byte, char>(names)) : Encoding.Default.GetString(names);
        int end = text.IndexOf("\0\0", StringComparison.Ordinal);
        return (end < 0 ? text : text[..end]).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <param name="format">The format.</param>
    /// <param name="number">Null for whatever is there; else what is asked about, and nothing copied since.</param>
    /// <param name="data">Null when the format is not there.</param>
    /// <returns>False when another program holds the clipboard.</returns>
    private static bool TryRead(uint format, uint? number, out byte[]? data)
    {
        data = null;
        // In the name of a window here too: Windows takes two that open it without one for the same, and would let this one in beside the other.
        nint window = CreateMessageWindow();
        if (window == 0)
        {
            return false;
        }

        try
        {
            if (!TryOpen(window))
            {
                return false;
            }

            try
            {
                if (number is not { } expected || GetClipboardSequenceNumber() == expected)
                {
                    data = Copy(GetClipboardData(format));
                }

                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            DestroyWindow(window);
        }
    }

    private static nint CreateMessageWindow() => CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);

    // Only one program can have it open. The clipboard history opens it for a moment after every change.
    private static bool TryOpen(nint window)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            if (OpenClipboard(window))
            {
                return true;
            }

            Thread.Sleep(10);
        }

        return false;
    }

    private static void Put(uint format, byte[] bytes)
    {
        nint memory = Allocate(bytes);
        // The clipboard owns the memory from now on.
        if (memory != 0 && SetClipboardData(format, memory) == 0)
        {
            GlobalFree(memory);
        }
    }

    internal static nint Allocate(byte[] bytes)
    {
        const uint Moveable = 2;
        nint memory = GlobalAlloc(Moveable, (nuint)Math.Max(bytes.Length, 1));
        void* start = memory == 0 ? null : GlobalLock(memory);
        if (start is null)
        {
            return 0;
        }

        bytes.CopyTo(new Span<byte>(start, bytes.Length));
        GlobalUnlock(memory);
        return memory;
    }

    internal static byte[]? Copy(nint memory)
    {
        void* start = memory == 0 ? null : GlobalLock(memory);
        if (start is null)
        {
            return null;
        }

        try
        {
            return new ReadOnlySpan<byte>(start, checked((int)GlobalSize(memory))).ToArray();
        }
        finally
        {
            GlobalUnlock(memory);
        }
    }

    private sealed class Contents(uint number, Dictionary<string, uint> types) : IClipboardContents
    {
        internal uint Number => number;

        public IReadOnlyCollection<string> Types => types.Keys;

        public byte[]? Read(string type) => types.TryGetValue(type, out uint format) ? WindowsClipboard.Read(format, type, number) : null;
    }

    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormat(string name);

    [LibraryImport("user32.dll", EntryPoint = "GetClipboardFormatNameW")]
    private static partial int GetClipboardFormatName(uint format, char* name, int size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetUpdatedClipboardFormats(uint* formats, uint size, out uint count);

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint newOwner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateWindowEx(
        uint exStyle, string className, string? name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll")]
    internal static partial int DestroyWindow(nint window);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint flags, nuint size);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint memory);

    [LibraryImport("kernel32.dll")]
    internal static partial void* GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    internal static partial int GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll")]
    internal static partial nuint GlobalSize(nint memory);
}

/// <summary>A window on a thread of its own that Windows tells of every change.</summary>
internal sealed partial class WindowsClipboardListener : IDisposable
{
    private readonly Action _changed;
    private uint _thread;

    internal WindowsClipboardListener(Action changed)
    {
        _changed = changed;
        using var ready = new ManualResetEventSlim();
        new Thread(() => Run(ready)) { IsBackground = true, Name = "Clipboard listener" }.Start();
        ready.Wait();
    }

    public void Dispose()
    {
        const uint Quit = 0x0012;
        PostThreadMessage(_thread, Quit, 0, 0);
    }

    private void Run(ManualResetEventSlim ready)
    {
        const uint ClipboardUpdate = 0x031D;
        _thread = GetCurrentThreadId();
        // A window of a class of Windows' own. The message is posted, so the loop sees it before the window would.
        nint window = WindowsClipboard.CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0, -3, 0, 0, 0);
        AddClipboardFormatListener(window);
        ready.Set();
        while (GetMessage(out Message message, 0, 0, 0) > 0)
        {
            if (message.Id == ClipboardUpdate)
            {
                _changed();
            }
            else
            {
                DispatchMessage(message);
            }
        }

        RemoveClipboardFormatListener(window);
        WindowsClipboard.DestroyWindow(window);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nint WParam;
        internal nint LParam;
        internal uint Time;
        internal int X;
        internal int Y;
        internal uint Private;
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    private static partial int PostThreadMessage(uint thread, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    private static partial int GetMessage(out Message message, nint window, uint first, uint last);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static partial nint DispatchMessage(in Message message);

    [LibraryImport("user32.dll")]
    private static partial int AddClipboardFormatListener(nint window);

    [LibraryImport("user32.dll")]
    private static partial int RemoveClipboardFormatListener(nint window);
}
