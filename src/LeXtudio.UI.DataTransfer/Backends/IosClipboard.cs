using System.Runtime.InteropServices;
using static LeXtudio.UI.Hosting.ObjectiveC;

namespace LeXtudio.UI.Hosting;

/// <summary>The pasteboard of iOS. The system asks the user before a program reads what another one copied, but not for the types.</summary>
internal sealed class IosClipboard : ApplePasteboard
{
    private static readonly nint s_uiKit = NativeLibrary.Load("/System/Library/Frameworks/UIKit.framework/UIKit");

    internal static IosClipboard Instance { get; } = new();

    // iOS stops the timer with the program, so nothing is reported in the background.
    public override ClipboardFeatures Features => ClipboardFeatures.ReportsChanges | ClipboardFeatures.MarksSensitive;

    protected override nint Pasteboard => Send(Class("UIPasteboard"), "generalPasteboard");

    protected override nint Write(nint pasteboard, ClipboardCopy copy)
    {
        nint item = Send(Class("NSMutableDictionary"), "dictionary");
        foreach ((string mime, byte[] data) in copy.Data)
        {
            // Not files: a path of this program's own folder means nothing to another one.
            if (ToType(mime) is { } type)
            {
                Send(item, "setObject:forKey:", Data(data), String(type));
            }
        }

        nint options = Send(Class("NSMutableDictionary"), "dictionary");
        if (copy.IsSensitive)
        {
            Send(item, "setObject:forKey:", Data([]), String(Concealed));
            nint localOnly = Marshal.ReadIntPtr(NativeLibrary.GetExport(s_uiKit, "UIPasteboardOptionLocalOnly"));
            Send(options, "setObject:forKey:", Send(Class("NSNumber"), "numberWithBool:", 1), localOnly);
        }

        nint items = Send(item, "count") == 0 ? Send(Class("NSArray"), "array") : Send(Class("NSArray"), "arrayWithObject:", item);
        Send(pasteboard, "setItems:options:", items, options);
        return Send(pasteboard, "changeCount");
    }

    protected override void ReadTypes(nint pasteboard, HashSet<string> types)
    {
        foreach (string type in ReadStrings(Send(pasteboard, "pasteboardTypes")))
        {
            if (ToMime(type) is { } mime)
            {
                types.Add(mime);
            }
        }

        // Text and pictures come under more types than the known ones; the pasteboard turns them into what is asked for.
        if (Ask(pasteboard, "hasStrings"))
        {
            types.Add(ClipboardFormats.Text);
        }

        if (Ask(pasteboard, "hasImages"))
        {
            types.Add(ClipboardFormats.Png);
        }
    }

    protected override byte[]? Read(nint pasteboard, string mime)
    {
        if (ToType(mime) is { } type && ReadData(Send(pasteboard, "dataForPasteboardType:", String(type))) is { } data)
        {
            return data;
        }

        switch (mime)
        {
            case ClipboardFormats.Text:
                nint text = Send(pasteboard, "string");
                return text == 0 ? null : ClipboardFormats.EncodeText(ReadString(text));
            case ClipboardFormats.Png:
                nint image = Send(pasteboard, "image");
                return image == 0 ? null : ReadData(UIImagePNGRepresentation(image));
            default:
                return null;
        }
    }

    [DllImport("/System/Library/Frameworks/UIKit.framework/UIKit")]
    private static extern nint UIImagePNGRepresentation(nint image);
}
