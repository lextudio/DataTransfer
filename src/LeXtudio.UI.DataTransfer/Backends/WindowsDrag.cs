using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace LeXtudio.UI.Hosting;

/// <summary>What the two sides of a drag on Windows share.</summary>
internal static unsafe partial class WindowsDragging
{
    internal const int Ok = 0;
    internal const int InMemory = 1;
    internal const int AsBitmap = 16;

    [StructLayout(LayoutKind.Sequential)]
    internal struct FormatEtc
    {
        internal ushort Format;
        internal nint Device;
        internal uint Aspect;
        internal int Index;
        internal uint Medium;

        internal static FormatEtc Of(uint format) => new() { Format = (ushort)format, Aspect = 1, Index = -1, Medium = format == WindowsClipboard.CfBitmap ? (uint)AsBitmap : InMemory };
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StgMedium
    {
        internal uint Medium;
        internal nint Memory;
        internal nint Owner;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point
    {
        internal int X;
        internal int Y;
    }

    [ThreadStatic]
    private static bool s_isInitialized;

    /// <returns>False on a thread that is not a single-threaded apartment.</returns>
    internal static bool Initialize() => s_isInitialized = s_isInitialized || OleInitialize(0) >= 0;

    [LibraryImport("ole32.dll")]
    private static partial int OleInitialize(nint reserved);

    [LibraryImport("ole32.dll")]
    internal static partial int RegisterDragDrop(nint window, nint target);

    [LibraryImport("ole32.dll")]
    internal static partial int RevokeDragDrop(nint window);

    [LibraryImport("ole32.dll")]
    internal static partial int DoDragDrop(nint data, nint source, uint allowed, uint* effect);

    [LibraryImport("ole32.dll")]
    internal static partial void ReleaseStgMedium(StgMedium* medium);

    [LibraryImport("shell32.dll")]
    internal static partial int SHCreateStdEnumFmtEtc(uint count, FormatEtc* formats, nint* result);

    [LibraryImport("user32.dll")]
    internal static partial int ScreenToClient(nint window, Point* point);

    [LibraryImport("user32.dll")]
    internal static partial int GetCursorPos(Point* point);

    [LibraryImport("user32.dll")]
    internal static partial short GetKeyState(int key);

    /// <returns>Whether the window took files in the way of Windows 3.1, which GLFW asks for; now it does not.</returns>
    internal static bool StopFileMessages(nint window)
    {
        const int ExtendedStyle = -20;
        const int AcceptsFiles = 0x10;
        if ((GetWindowLong(window, ExtendedStyle) & AcceptsFiles) == 0)
        {
            return false;
        }

        DragAcceptFiles(window, 0);
        return true;
    }

    [LibraryImport("shell32.dll")]
    internal static partial void DragAcceptFiles(nint window, int accept);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowLong(nint window, int index);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    internal static partial nint SendMessage(nint window, uint message, nint wParam, nint lParam);
}

/// <summary>A drag from here, in OLE's own loop.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class WindowsDrag
{
    // The key, its flag in the key state of OLE, and the message that it came up.
    private static readonly (int Key, uint Flag, uint Up)[] s_buttons = [(1, 1, 0x0202), (2, 2, 0x0205), (4, 16, 0x0208)];

    internal static bool TryStart(nint window, ClipboardCopy copy, DropEffects allowed, Action<DropEffects> completed)
    {
        (int Key, uint Flag, uint Up) button = Array.Find(s_buttons, static button => WindowsDragging.GetKeyState(button.Key) < 0);
        if (button.Key == 0 || !WindowsDragging.Initialize())
        {
            return false;
        }

        nint data = (nint)ComInterfaceMarshaller<IDataObject>.ConvertToUnmanaged(new WindowsDragData(copy));
        nint source = (nint)ComInterfaceMarshaller<IDropSource>.ConvertToUnmanaged(new WindowsDragSource(button.Flag));
        uint effect = 0;
        int result;
        try
        {
            result = WindowsDragging.DoDragDrop(data, source, (uint)allowed, &effect);
        }
        finally
        {
            Marshal.Release(source);
            Marshal.Release(data);
        }

        // OLE kept the release of the button, for which the window still waits.
        WindowsDragging.Point place;
        WindowsDragging.GetCursorPos(&place);
        WindowsDragging.ScreenToClient(window, &place);
        WindowsDragging.SendMessage(window, button.Up, 0, (place.Y << 16) | (place.X & 0xFFFF));
        const int Dropped = 0x40100;
        completed(result == Dropped ? (DropEffects)effect & (DropEffects.Copy | DropEffects.Move | DropEffects.Link) : DropEffects.None);
        return true;
    }
}

/// <summary>What is dragged onto a window.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class WindowsDrop
{
    /// <returns>Null when the window has a target already, or its thread cannot have one.</returns>
    internal static IDisposable? TryAttach(nint window, Action<DropEventArgs> handler)
    {
        if (!WindowsDragging.Initialize())
        {
            return null;
        }

        nint target = (nint)ComInterfaceMarshaller<IDropTarget>.ConvertToUnmanaged(new WindowsDropTarget(window, handler));
        int result = WindowsDragging.RegisterDragDrop(window, target);
        // The window has a reference of its own.
        Marshal.Release(target);
        if (result != WindowsDragging.Ok)
        {
            return null;
        }

        // Else OLE sends the files that this target refuses as a message, and tells the source that they were copied.
        bool tookMessages = WindowsDragging.StopFileMessages(window);
        return new DragDropHost.Subscription(() =>
        {
            _ = WindowsDragging.RevokeDragDrop(window);
            if (tookMessages)
            {
                WindowsDragging.DragAcceptFiles(window, 1);
            }
        });
    }
}

[GeneratedComInterface]
[Guid("00000122-0000-0000-C000-000000000046")]
internal unsafe partial interface IDropTarget
{
    [PreserveSig] int DragEnter(nint data, uint keyState, WindowsDragging.Point place, uint* effect);
    [PreserveSig] int DragOver(uint keyState, WindowsDragging.Point place, uint* effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(nint data, uint keyState, WindowsDragging.Point place, uint* effect);
}

[GeneratedComInterface]
[Guid("00000121-0000-0000-C000-000000000046")]
internal partial interface IDropSource
{
    [PreserveSig] int QueryContinueDrag(int isEscapeDown, uint keyState);
    [PreserveSig] int GiveFeedback(uint effect);
}

[GeneratedComInterface]
[Guid("0000010E-0000-0000-C000-000000000046")]
internal unsafe partial interface IDataObject
{
    [PreserveSig] int GetData(WindowsDragging.FormatEtc* format, WindowsDragging.StgMedium* medium);
    [PreserveSig] int GetDataHere(WindowsDragging.FormatEtc* format, WindowsDragging.StgMedium* medium);
    [PreserveSig] int QueryGetData(WindowsDragging.FormatEtc* format);
    [PreserveSig] int GetCanonicalFormatEtc(WindowsDragging.FormatEtc* format, WindowsDragging.FormatEtc* result);
    [PreserveSig] int SetData(WindowsDragging.FormatEtc* format, WindowsDragging.StgMedium* medium, int release);
    [PreserveSig] int EnumFormatEtc(uint direction, nint* result);
    [PreserveSig] int DAdvise(WindowsDragging.FormatEtc* format, uint flags, nint sink, uint* connection);
    [PreserveSig] int DUnadvise(uint connection);
    [PreserveSig] int EnumDAdvise(nint* result);
}

[GeneratedComClass]
internal sealed partial class WindowsDragSource(uint button) : IDropSource
{
    public int QueryContinueDrag(int isEscapeDown, uint keyState)
    {
        const int Drop = 0x40100;
        const int Cancel = 0x40101;
        return isEscapeDown != 0 ? Cancel : (keyState & button) == 0 ? Drop : WindowsDragging.Ok;
    }

    public int GiveFeedback(uint effect)
    {
        const int UseDefaultCursors = 0x40102;
        return UseDefaultCursors;
    }
}

[GeneratedComClass]
internal sealed unsafe partial class WindowsDragData(ClipboardCopy copy) : IDataObject
{
    private const int NotImplemented = unchecked((int)0x80004001);
    private const int UnknownFormat = unchecked((int)0x80040064);
    private const int OutOfMemory = unchecked((int)0x8007000E);
    private const int NoAdvice = unchecked((int)0x80040003);

    private readonly List<(uint Format, byte[] Data)> _data = [.. copy.Data.SelectMany(static entry => ToWindows(entry.Key, entry.Value))];

    // What the system attaches for its own use, such as the picture under the pointer.
    private readonly Dictionary<ushort, byte[]> _attached = [];

    // The clipboard makes the older forms of a picture itself; for a drag nobody does.
    private static IEnumerable<(uint Format, byte[] Data)> ToWindows(string type, byte[] data)
    {
        foreach ((uint format, byte[] bytes) in WindowsClipboard.ToWindows(type, data))
        {
            yield return (format, bytes);
            if (format == WindowsClipboard.CfDibV5)
            {
                byte[] dib = WindowsImage.ToOldDib(bytes);
                yield return (WindowsClipboard.CfDib, dib);
                yield return (WindowsClipboard.CfBitmap, dib);
            }
        }
    }

    private byte[]? Find(WindowsDragging.FormatEtc* format)
    {
        if ((format->Medium & WindowsDragging.FormatEtc.Of(format->Format).Medium) == 0)
        {
            return null;
        }

        ushort wanted = format->Format;
        return _attached.TryGetValue(wanted, out byte[]? attached) ? attached : _data.Find(entry => entry.Format == wanted).Data;
    }

    public int GetData(WindowsDragging.FormatEtc* format, WindowsDragging.StgMedium* medium)
    {
        *medium = default;
        if (Find(format) is not { } data)
        {
            return UnknownFormat;
        }

        uint kind = WindowsDragging.FormatEtc.Of(format->Format).Medium;
        nint memory = kind == WindowsDragging.AsBitmap ? WindowsImage.ToBitmap(data) : WindowsClipboard.Allocate(data);
        *medium = new WindowsDragging.StgMedium { Medium = memory == 0 ? 0u : kind, Memory = memory };
        return memory == 0 ? OutOfMemory : WindowsDragging.Ok;
    }

    public int GetDataHere(WindowsDragging.FormatEtc* format, WindowsDragging.StgMedium* medium) => UnknownFormat;

    public int QueryGetData(WindowsDragging.FormatEtc* format) => Find(format) is null ? UnknownFormat : WindowsDragging.Ok;

    public int GetCanonicalFormatEtc(WindowsDragging.FormatEtc* format, WindowsDragging.FormatEtc* result)
    {
        const int SameFormat = 0x40130;
        *result = *format;
        result->Device = 0;
        return SameFormat;
    }

    public int SetData(WindowsDragging.FormatEtc* format, WindowsDragging.StgMedium* medium, int release)
    {
        if (medium->Medium != WindowsDragging.InMemory || WindowsClipboard.Copy(medium->Memory) is not { } data)
        {
            return NotImplemented;
        }

        _attached[format->Format] = data;
        if (release != 0)
        {
            WindowsDragging.ReleaseStgMedium(medium);
        }

        return WindowsDragging.Ok;
    }

    public int EnumFormatEtc(uint direction, nint* result)
    {
        const uint Get = 1;
        *result = 0;
        if (direction != Get)
        {
            return NotImplemented;
        }

        WindowsDragging.FormatEtc[] formats =
            [.. _data.Select(static entry => WindowsDragging.FormatEtc.Of(entry.Format)), .. _attached.Keys.Select(static key => WindowsDragging.FormatEtc.Of(key))];
        fixed (WindowsDragging.FormatEtc* list = formats)
        {
            return WindowsDragging.SHCreateStdEnumFmtEtc((uint)formats.Length, list, result);
        }
    }

    public int DAdvise(WindowsDragging.FormatEtc* format, uint flags, nint sink, uint* connection) => NoAdvice;

    public int DUnadvise(uint connection) => NoAdvice;

    public int EnumDAdvise(nint* result)
    {
        *result = 0;
        return NoAdvice;
    }
}

[GeneratedComClass]
internal sealed unsafe partial class WindowsDropTarget(nint window, Action<DropEventArgs> handler) : IDropTarget
{
    private ClipboardData? _data;
    private Contents? _contents;
    private WindowsDragging.Point _place;
    private DropEffects _allowed;

    public int DragEnter(nint data, uint keyState, WindowsDragging.Point place, uint* effect)
    {
        Take(data);
        return Raise(DropStep.Enter, place, effect);
    }

    public int DragOver(uint keyState, WindowsDragging.Point place, uint* effect) => Raise(DropStep.Over, place, effect);

    public int DragLeave()
    {
        if (_data is not null)
        {
            uint effect = (uint)_allowed;
            Raise(DropStep.Leave, _place, &effect);
        }

        Release();
        return WindowsDragging.Ok;
    }

    public int Drop(nint data, uint keyState, WindowsDragging.Point place, uint* effect)
    {
        if (_data is null)
        {
            Take(data);
        }
        else if (data != 0)
        {
            // A source may have another object for the drop. The handler keeps what it got when the drag came.
            _contents?.Replace(data);
        }

        Raise(DropStep.Drop, place, effect);
        Release();
        return WindowsDragging.Ok;
    }

    private void Take(nint data)
    {
        Release();
        if (DragDropHost.Dragged is { } own)
        {
            _data = ClipboardHost.Wrap(own);
        }
        else if (data != 0)
        {
            _contents = new Contents(data);
            _data = ClipboardHost.Wrap(_contents);
        }
    }

    private void Release()
    {
        _data = null;
        _contents?.Dispose();
        _contents = null;
    }

    private int Raise(DropStep step, WindowsDragging.Point place, uint* effect)
    {
        if (_data is null)
        {
            *effect = 0;
            return WindowsDragging.Ok;
        }

        _place = place;
        _allowed = (DropEffects)(*effect & 7);
        WindowsDragging.ScreenToClient(window, &place);
        var args = new DropEventArgs(step, _data, _allowed, place.X, place.Y);
        try
        {
            handler(args);
        }
        catch (Exception exception)
        {
            // Not through OLE. The thread's own handlers get it instead.
            DragDropHost.Report(exception);
            args.Effect = DropEffects.None;
        }

        DropEffects accepted = args.Effect & _allowed;
        // One effect: OLE hands it to the source as it is.
        *effect = (uint)((accepted & DropEffects.Copy) != 0 ? DropEffects.Copy : (accepted & DropEffects.Move) != 0 ? DropEffects.Move : accepted);
        return WindowsDragging.Ok;
    }

    /// <summary>What another program drags, called through its table of functions.</summary>
    private sealed class Contents : IClipboardContents, IDisposable
    {
        private const int GetData = 3;
        private const int EnumFormatEtc = 8;
        private const int Next = 3;
        private readonly Dictionary<string, uint> _types;
        private nint _data;

        internal Contents(nint data)
        {
            Marshal.AddRef(data);
            _data = data;
            List<uint> formats = ReadFormats(data);
            _types = WindowsClipboard.ToTypes(formats.ToArray());
            if (formats.Contains(WindowsClipboard.CfBitmap))
            {
                _types.TryAdd(ClipboardFormats.Png, WindowsClipboard.CfBitmap);
            }
        }

        public IReadOnlyCollection<string> Types => _types.Keys;

        internal void Replace(nint data)
        {
            if (_data != 0)
            {
                Marshal.AddRef(data);
                Marshal.Release(_data);
                _data = data;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _data, 0) is not 0 and var data)
            {
                Marshal.Release(data);
            }
        }

        public byte[]? Read(string type)
        {
            if (_data == 0 || !_types.TryGetValue(type, out uint format))
            {
                return null;
            }

            WindowsDragging.FormatEtc wanted = WindowsDragging.FormatEtc.Of(format);
            WindowsDragging.StgMedium medium = default;
            if (((delegate* unmanaged[Stdcall]<nint, WindowsDragging.FormatEtc*, WindowsDragging.StgMedium*, int>)(*(nint**)_data)[GetData])(
                _data, &wanted, &medium) != WindowsDragging.Ok)
            {
                return null;
            }

            byte[]? bytes = medium.Medium switch
            {
                WindowsDragging.InMemory => WindowsClipboard.Copy(medium.Memory),
                WindowsDragging.AsBitmap => WindowsImage.FromBitmap(medium.Memory),
                _ => null,
            };
            WindowsDragging.ReleaseStgMedium(&medium);
            return bytes is null || format == WindowsClipboard.CfBitmap ? bytes : WindowsClipboard.Decode(format, type, bytes);
        }

        private static List<uint> ReadFormats(nint data)
        {
            var formats = new List<uint>();
            nint list = 0;
            const uint Get = 1;
            if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)data)[EnumFormatEtc])(data, Get, &list) != WindowsDragging.Ok || list == 0)
            {
                return formats;
            }

            WindowsDragging.FormatEtc format;
            while (((delegate* unmanaged[Stdcall]<nint, uint, WindowsDragging.FormatEtc*, uint*, int>)(*(nint**)list)[Next])(
                list, 1, &format, null) == WindowsDragging.Ok)
            {
                if (format.Device != 0)
                {
                    Marshal.FreeCoTaskMem(format.Device);
                }

                if ((format.Medium & WindowsDragging.FormatEtc.Of(format.Format).Medium) != 0)
                {
                    formats.Add(format.Format);
                }
            }

            Marshal.Release(list);
            return formats;
        }
    }
}
