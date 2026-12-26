using System.Runtime.InteropServices;
using System.Text;
using static LeXtudio.UI.Hosting.ObjectiveC;

namespace LeXtudio.UI.Hosting;

/// <summary>A macOS pasteboard.</summary>
internal sealed unsafe class MacOsClipboard(string? name = null) : ApplePasteboard
{
    private const string FileUrl = "public.file-url";
    private const string Tiff = "public.tiff";
    internal static MacOsClipboard Instance { get; } = new();

    public override ClipboardFeatures Features
    {
        get
        {
            using var pool = new Pool();
            nint pasteboard = Pasteboard;
            // From macOS 15.4 the user decides for each program; before, nobody was asked.
            const nint AlwaysAllow = 2;
            nint selector = Selector("accessBehavior");
            bool asks = (byte)MessageSend(pasteboard, Selector("respondsToSelector:"), selector, 0) != 0 &&
                MessageSend(pasteboard, selector, 0, 0) != AlwaysAllow;
            return ClipboardFeatures.ReportsChanges | ClipboardFeatures.ChangesWhileInactive | ClipboardFeatures.MarksSensitive |
                (asks ? ClipboardFeatures.None : ClipboardFeatures.ReadAnytime);
        }
    }

    /// <summary>The pasteboard items of a copy, in an array that the caller releases.</summary>
    internal static nint CreateItems(ClipboardCopy copy)
    {
        nint items = Send(Send(Class("NSMutableArray"), "alloc"), "init");
        string[] files = ClipboardFormats.DecodeFiles(copy.Read(ClipboardFormats.Files));
        // One item for each file, as Finder has them; the other forms of the contents go with the first.
        for (int index = 0; index < Math.Max(files.Length, 1); index++)
        {
            nint item = Send(Send(Class("NSPasteboardItem"), "alloc"), "init");
            if (index < files.Length)
            {
                nint url = Send(Class("NSURL"), "fileURLWithPath:", String(files[index]));
                SetData(item, FileUrl, Encoding.UTF8.GetBytes(ReadString(Send(url, "absoluteString"))));
            }

            if (index == 0)
            {
                if (copy.IsSensitive)
                {
                    SetData(item, Concealed, []);
                }

                foreach ((string mime, byte[] data) in copy.Data)
                {
                    if (ToType(mime) is { } type)
                    {
                        SetData(item, type, data);
                    }
                }
            }

            Send(items, "addObject:", item);
            Send(item, "release");
        }

        return items;
    }

    protected override nint Write(nint pasteboard, ClipboardCopy copy)
    {
        nint items = CreateItems(copy);
        try
        {
            // A secret stays on this Mac; other devices may get everything else.
            Send(pasteboard, "prepareForNewContentsWithOptions:", copy.IsSensitive ? 1 : 0);
            if (copy.Data.Count > 0)
            {
                Send(pasteboard, "writeObjects:", items);
            }

            return Send(pasteboard, "changeCount");
        }
        finally
        {
            Send(items, "release");
        }
    }

    protected override nint Pasteboard
    {
        get
        {
            nint type = Class("NSPasteboard");
            return name is null ? Send(type, "generalPasteboard") : Send(type, "pasteboardWithName:", String(name));
        }
    }

    protected override void ReadTypes(nint pasteboard, HashSet<string> types)
    {
        foreach (string type in ReadStrings(Send(pasteboard, "types")))
        {
            if (type == Tiff)
            {
                types.Add(ClipboardFormats.Png);
            }
            else if (type == FileUrl)
            {
                types.Add(ClipboardFormats.Files);
            }
            else if (ToMime(type) is { } mime)
            {
                types.Add(mime);
            }
        }
    }

    protected override byte[]? Read(nint pasteboard, string mime)
    {
        if (mime == ClipboardFormats.Files)
        {
            var files = new List<string>();
            nint items = Send(pasteboard, "pasteboardItems");
            for (nint index = 0, length = Send(items, "count"); index < length; index++)
            {
                nint text = Send(Send(items, "objectAtIndex:", index), "stringForType:", String(FileUrl));
                nint url = text == 0 ? 0 : Send(Class("NSURL"), "URLWithString:", text);
                // Finder names files by their number on the disk.
                nint path = url == 0 ? 0 : Send(Send(url, "filePathURL"), "path");
                if (path != 0)
                {
                    files.Add(ReadString(path));
                }
            }

            return ClipboardFormats.EncodeFiles(files);
        }

        byte[]? data = ToType(mime) is { } type ? ReadData(Send(pasteboard, "dataForType:", String(type))) : null;
        if (data is null && mime == ClipboardFormats.Png)
        {
            nint tiff = Send(pasteboard, "dataForType:", String(Tiff));
            nint image = tiff == 0 ? 0 : Send(Class("NSBitmapImageRep"), "imageRepWithData:", tiff);
            const nint NSBitmapImageFileTypePng = 4;
            data = image == 0 ? null
                : ReadData(Send(image, "representationUsingType:properties:", NSBitmapImageFileTypePng, Send(Class("NSDictionary"), "dictionary")));
        }

        return data;
    }

    internal static void SetData(nint item, string type, byte[] data)
    {
        fixed (byte* bytes = data)
        {
            nint value = Send(Class("NSData"), "dataWithBytes:length:", (nint)bytes, data.Length);
            Send(item, "setData:forType:", value, String(type));
        }
    }

    static MacOsClipboard() => NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
}
