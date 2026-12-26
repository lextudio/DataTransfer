using System.Runtime.InteropServices;

namespace LeXtudio.UI.Hosting;

internal static unsafe class ObjectiveC
{
    internal static nint Class(string className) => objc_getClass(className);

    internal static nint Selector(string name) => sel_registerName(name);

    /// <summary>A string that lives as long as the pool.</summary>
    internal static nint String(string value)
    {
        fixed (char* text = value)
        {
            return Send(Class("NSString"), "stringWithCharacters:length:", (nint)text, value.Length);
        }
    }

    internal static string ReadString(nint text) =>
        text == 0 ? string.Empty : Marshal.PtrToStringUTF8(Send(text, "UTF8String")) ?? string.Empty;

    internal static List<string> ReadStrings(nint array)
    {
        var result = new List<string>();
        for (nint index = 0, count = Send(array, "count"); index < count; index++)
        {
            result.Add(ReadString(Send(array, "objectAtIndex:", index)));
        }

        return result;
    }

    /// <summary>Data that lives as long as the pool.</summary>
    internal static nint Data(byte[] data)
    {
        fixed (byte* bytes = data)
        {
            return Send(Class("NSData"), "dataWithBytes:length:", (nint)bytes, data.Length);
        }
    }

    internal static byte[]? ReadData(nint data)
    {
        if (data == 0)
        {
            return null;
        }

        byte[] result = new byte[Send(data, "length")];
        if (result.Length > 0)
        {
            Marshal.Copy(Send(data, "bytes"), result, 0, result.Length);
        }

        return result;
    }

    internal static nint Send(nint receiver, string selector, nint value = 0, nint value2 = 0) =>
        MessageSend(receiver, Selector(selector), value, value2);

    /// <summary>For a method that gives a BOOL: only the lowest byte of the register counts.</summary>
    internal static bool Ask(nint receiver, string selector, nint value = 0) => (byte)Send(receiver, selector, value) != 0;

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    internal static extern nint MessageSend(nint receiver, nint selector, nint value, nint value2);

    internal readonly ref struct Pool
    {
        private readonly nint _pool;

        public Pool() => _pool = Send(Send(Class("NSAutoreleasePool"), "alloc"), "init");

        public void Dispose() => Send(_pool, "drain");
    }
}
