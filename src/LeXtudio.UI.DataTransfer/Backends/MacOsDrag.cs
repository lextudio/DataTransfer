using System.Runtime.InteropServices;
using static LeXtudio.UI.Hosting.ObjectiveC;

namespace LeXtudio.UI.Hosting;

/// <summary>What the two sides of a drag on macOS share.</summary>
internal static unsafe partial class MacOsDragging
{
    private const ulong Copy = 1;
    private const ulong Link = 2;
    private const ulong Generic = 4;
    private const ulong Move = 16;

    /// <summary>On everything dragged from here. A view gets only types it has named, and a program's own formats have names nobody knows before.</summary>
    internal const string Mark = "org.openavalon.drag";

    internal static readonly nint s_send = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libobjc.A.dylib"), "objc_msgSend");

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point
    {
        internal double X;
        internal double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rectangle
    {
        internal double X;
        internal double Y;
        internal double Width;
        internal double Height;
    }

    /// <summary>Many programs ask for the generic operation, which is a copy.</summary>
    internal static ulong ToMask(DropEffects effects) =>
        ((effects & DropEffects.Copy) != 0 || effects == DropEffects.None ? Copy | Generic : 0) |
        ((effects & DropEffects.Move) != 0 ? Move : 0) | ((effects & DropEffects.Link) != 0 ? Link : 0);

    internal static DropEffects ToEffects(ulong mask) =>
        ((mask & (Copy | Generic)) != 0 ? DropEffects.Copy : 0) |
        ((mask & Move) != 0 ? DropEffects.Move : 0) | ((mask & Link) != 0 ? DropEffects.Link : 0);

    /// <summary>What was done, in one word; none when the drop was refused.</summary>
    internal static DropEffects ToEffect(ulong operation) => ToEffects(operation) switch
    {
        var effects when (effects & DropEffects.Move) != 0 => DropEffects.Move,
        var effects when (effects & DropEffects.Copy) != 0 => DropEffects.Copy,
        var effects => effects,
    };

    /// <summary>One operation that the source allows; copying comes first when the target accepts several.</summary>
    internal static ulong ToOperation(DropEffects accepted, ulong mask) =>
        (accepted & DropEffects.Copy) != 0 && (mask & Copy) != 0 ? Copy
        : (accepted & DropEffects.Copy) != 0 && (mask & Generic) != 0 ? Generic
        : (accepted & DropEffects.Move) != 0 && (mask & Move) != 0 ? Move
        : (accepted & DropEffects.Link) != 0 && (mask & Link) != 0 ? Link
        : 0;

    internal static Point SendPoint(nint receiver, string selector) =>
        ((delegate* unmanaged<nint, nint, Point>)s_send)(receiver, Selector(selector));

    internal static Point ToView(nint view, Point inWindow) =>
        ((delegate* unmanaged<nint, nint, Point, nint, Point>)s_send)(view, Selector("convertPoint:fromView:"), inWindow, 0);

    [LibraryImport("/usr/lib/libobjc.A.dylib", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint objc_getProtocol(string name);

    [LibraryImport("/usr/lib/libobjc.A.dylib", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint objc_allocateClassPair(nint superclass, string name, nuint extraBytes);

    [LibraryImport("/usr/lib/libobjc.A.dylib")]
    internal static partial void objc_registerClassPair(nint type);

    [LibraryImport("/usr/lib/libobjc.A.dylib", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial byte class_addMethod(nint type, nint selector, nint implementation, string types);

    [LibraryImport("/usr/lib/libobjc.A.dylib")]
    internal static partial byte class_addProtocol(nint type, nint protocol);

    [LibraryImport("/usr/lib/libobjc.A.dylib")]
    internal static partial nint object_getClass(nint instance);

    [LibraryImport("/usr/lib/libobjc.A.dylib")]
    internal static partial nint class_getName(nint type);

    [LibraryImport("/usr/lib/libobjc.A.dylib")]
    internal static partial nint class_getInstanceMethod(nint type, nint selector);

    [LibraryImport("/usr/lib/libobjc.A.dylib")]
    internal static partial nint method_getImplementation(nint method);

    [LibraryImport("/usr/lib/libobjc.A.dylib", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint class_replaceMethod(nint type, nint selector, nint implementation, string types);
}

/// <summary>A drag from here: an AppKit dragging session.</summary>
internal static unsafe class MacOsDrag
{
    private const nint LeftMouseDown = 1;
    private const nint LeftMouseDragged = 6;
    private static readonly Dictionary<nint, (ulong Mask, Action<DropEffects> Completed)> s_sessions = [];
    private static nint s_sourceClass;

    /// <returns>False when AppKit cannot start a session.</returns>
    internal static bool TryStart(nint window, ClipboardCopy copy, DropEffects allowed, Action<DropEffects> completed)
    {
        using var pool = new Pool();
        nint view = Send(window, "contentView");
        nint mouseEvent = view == 0 ? 0 : GetMouseEvent(window);
        if (mouseEvent == 0)
        {
            return false;
        }

        nint dragged = Send(Send(Class("NSMutableArray"), "alloc"), "init");
        nint items = MacOsClipboard.CreateItems(copy);
        try
        {
            nint count = Send(items, "count");
            MacOsClipboard.SetData(Send(items, "objectAtIndex:", 0), MacOsDragging.Mark, []);
            MacOsDragging.Point place = MacOsDragging.ToView(view, MacOsDragging.SendPoint(mouseEvent, "locationInWindow"));
            var frame = new MacOsDragging.Rectangle { X = place.X - 16, Y = place.Y - 16, Width = 32, Height = 32 };
            nint image = Send(Class("NSImage"), "imageNamed:", String(count > 1 ? "NSMultipleDocuments" : "NSGenericDocument"));
            for (nint index = 0; index < count; index++)
            {
                nint item = Send(Send(Class("NSDraggingItem"), "alloc"), "initWithPasteboardWriter:", Send(items, "objectAtIndex:", index));
                ((delegate* unmanaged<nint, nint, MacOsDragging.Rectangle, nint, void>)MacOsDragging.s_send)(
                    item, Selector("setDraggingFrame:contents:"), frame, image);
                Send(dragged, "addObject:", item);
                Send(item, "release");
            }

            nint source = Send(Send(GetSourceClass(), "alloc"), "init");
            s_sessions[source] = (MacOsDragging.ToMask(allowed), completed);
            nint session = ((delegate* unmanaged<nint, nint, nint, nint, nint, nint>)MacOsDragging.s_send)(
                view, Selector("beginDraggingSessionWithItems:event:source:"), dragged, mouseEvent, source);
            if (session == 0)
            {
                s_sessions.Remove(source);
                Send(source, "release");
                return false;
            }

            return true;
        }
        finally
        {
            Send(items, "release");
            Send(dragged, "release");
        }
    }

    // A session starts from the event that moved the pointer with the button down, as AppKit hands it to a view. A framework may handle that move after
    // AppKit has gone on to the next event; then one is made at the pointer.
    private static nint GetMouseEvent(nint window)
    {
        nint current = Send(Send(Class("NSApplication"), "sharedApplication"), "currentEvent");
        if (current != 0 && Send(current, "type") is LeftMouseDown or LeftMouseDragged && Send(current, "window") == window)
        {
            return current;
        }

        MacOsDragging.Point onScreen = MacOsDragging.SendPoint(Class("NSEvent"), "mouseLocation");
        MacOsDragging.Point inWindow = ((delegate* unmanaged<nint, nint, MacOsDragging.Point, MacOsDragging.Point>)MacOsDragging.s_send)(
            window, Selector("convertPointFromScreen:"), onScreen);
        double time = ((delegate* unmanaged<nint, nint, double>)MacOsDragging.s_send)(
            Send(Class("NSProcessInfo"), "processInfo"), Selector("systemUptime"));
        return ((delegate* unmanaged<nint, nint, nint, MacOsDragging.Point, ulong, double, nint, nint, nint, nint, float, nint>)MacOsDragging.s_send)(
            Class("NSEvent"),
            Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
            LeftMouseDragged, inWindow, 0, time, Send(window, "windowNumber"), 0, 0, 1, 1f);
    }

    private static nint GetSourceClass()
    {
        if (s_sourceClass == 0)
        {
            nint type = MacOsDragging.objc_allocateClassPair(Class("NSObject"), "LeXtudioDragSource", 0);
            if (type == 0)
            {
                // Another load of this assembly has it, with functions of its own.
                type = MacOsDragging.objc_allocateClassPair(Class("NSObject"), "LeXtudioDragSource" + Guid.NewGuid().ToString("N"), 0);
            }

            MacOsDragging.class_addMethod(
                type, Selector("draggingSession:sourceOperationMaskForDraggingContext:"),
                (nint)(delegate* unmanaged<nint, nint, nint, nint, ulong>)&GetMask, "Q@:@q");
            MacOsDragging.class_addMethod(
                type, Selector("draggingSession:endedAtPoint:operation:"),
                (nint)(delegate* unmanaged<nint, nint, nint, MacOsDragging.Point, ulong, void>)&Ended, "v@:@{CGPoint=dd}Q");
            if (MacOsDragging.objc_getProtocol("NSDraggingSource") is not 0 and var protocol)
            {
                MacOsDragging.class_addProtocol(type, protocol);
            }

            MacOsDragging.objc_registerClassPair(type);
            s_sourceClass = type;
        }

        return s_sourceClass;
    }

    [UnmanagedCallersOnly]
    private static ulong GetMask(nint self, nint command, nint session, nint context) =>
        s_sessions.TryGetValue(self, out var started) ? started.Mask : 0;

    [UnmanagedCallersOnly]
    private static void Ended(nint self, nint command, nint session, MacOsDragging.Point point, ulong operation)
    {
        if (s_sessions.Remove(self, out var ended))
        {
            Send(self, "autorelease");
            try
            {
                ended.Completed(MacOsDragging.ToEffect(operation));
            }
            catch (Exception exception)
            {
                DragDropHost.Report(exception);
            }
        }
    }
}

/// <summary>What is dragged onto a window of GLFW.</summary>
/// <remarks>
/// Its content view takes files only, and tells of the drop alone. This replaces the view's NSDraggingDestination methods. Views that are not
/// attached here keep GLFW's.
/// </remarks>
internal static unsafe class MacOsDrop
{
    private static readonly Dictionary<nint, Target> s_targets = [];
    private static nint s_class;
    private static nint s_entered;
    private static nint s_updated;
    private static nint s_exited;
    private static nint s_prepare;
    private static nint s_perform;

    private sealed class Target(Action<DropEventArgs> handler)
    {
        internal Action<DropEventArgs> Handler => handler;
        internal ClipboardData? Data { get; set; }
    }

    internal static IDisposable? TryAttach(nint window, Action<DropEventArgs> handler)
    {
        using var pool = new Pool();
        nint view = Send(window, "contentView");
        if (view == 0 || !Hook(MacOsDragging.object_getClass(view)) || !s_targets.TryAdd(view, new Target(handler)))
        {
            return null;
        }

        nint types = Send(Class("NSMutableArray"), "array");
        foreach (string type in (ReadOnlySpan<string>)[MacOsDragging.Mark, "public.url", "public.file-url", "public.utf8-plain-text", "public.html",
            "public.rtf", "public.png", "public.tiff", "public.comma-separated-values-text", "com.microsoft.waveform-audio"])
        {
            Send(types, "addObject:", String(type));
        }

        Send(view, "registerForDraggedTypes:", types);
        return new DragDropHost.Subscription(() => s_targets.Remove(view));
    }

    private static bool Hook(nint type)
    {
        if (s_class != 0)
        {
            return s_class == type;
        }

        if (type == 0 || Marshal.PtrToStringUTF8(MacOsDragging.class_getName(type)) != "GLFWContentView")
        {
            return false;
        }

        s_entered = Replace(type, "draggingEntered:", (nint)(delegate* unmanaged<nint, nint, nint, ulong>)&Entered, "Q@:@");
        s_updated = Replace(type, "draggingUpdated:", (nint)(delegate* unmanaged<nint, nint, nint, ulong>)&Updated, "Q@:@");
        s_exited = Replace(type, "draggingExited:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Exited, "v@:@");
        s_prepare = Replace(type, "prepareForDragOperation:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&Prepare, "B@:@");
        s_perform = Replace(type, "performDragOperation:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&Perform, "B@:@");
        s_class = type;
        return true;
    }

    /// <returns>What was there; 0 when there was nothing.</returns>
    private static nint Replace(nint type, string name, nint implementation, string types)
    {
        nint method = MacOsDragging.class_getInstanceMethod(type, Selector(name));
        nint original = method == 0 ? 0 : MacOsDragging.method_getImplementation(method);
        MacOsDragging.class_replaceMethod(type, Selector(name), implementation, types);
        return original;
    }

    [UnmanagedCallersOnly]
    private static ulong Entered(nint self, nint command, nint info)
    {
        if (!s_targets.TryGetValue(self, out Target? target))
        {
            return s_entered == 0 ? 0 : ((delegate* unmanaged<nint, nint, nint, ulong>)s_entered)(self, command, info);
        }

        return Guard(() =>
        {
            target.Data = Read(Send(info, "draggingPasteboard"));
            return target.Data is null ? 0 : Raise(self, target, info, DropStep.Enter);
        });
    }

    [UnmanagedCallersOnly]
    private static ulong Updated(nint self, nint command, nint info)
    {
        if (!s_targets.TryGetValue(self, out Target? target))
        {
            // GLFW answers the entry only; AppKit keeps that answer for the moves.
            const ulong Generic = 4;
            return s_updated == 0 ? Generic : ((delegate* unmanaged<nint, nint, nint, ulong>)s_updated)(self, command, info);
        }

        return Guard(() => target.Data is null ? 0 : Raise(self, target, info, DropStep.Over));
    }

    [UnmanagedCallersOnly]
    private static void Exited(nint self, nint command, nint info)
    {
        if (!s_targets.TryGetValue(self, out Target? target))
        {
            if (s_exited != 0)
            {
                ((delegate* unmanaged<nint, nint, nint, void>)s_exited)(self, command, info);
            }

            return;
        }

        Guard(() => target.Data is null ? 0 : Raise(self, target, info, DropStep.Leave));
        target.Data = null;
    }

    // AppKit asks before the drop whether it may go ahead.
    [UnmanagedCallersOnly]
    private static byte Prepare(nint self, nint command, nint info)
    {
        if (s_targets.TryGetValue(self, out Target? target))
        {
            return target.Data is null ? (byte)0 : (byte)1;
        }

        return s_prepare == 0 ? (byte)1 : ((delegate* unmanaged<nint, nint, nint, byte>)s_prepare)(self, command, info);
    }

    [UnmanagedCallersOnly]
    private static byte Perform(nint self, nint command, nint info)
    {
        if (!s_targets.TryGetValue(self, out Target? target))
        {
            return s_perform == 0 ? (byte)0 : ((delegate* unmanaged<nint, nint, nint, byte>)s_perform)(self, command, info);
        }

        ulong done = Guard(() => target.Data is null ? 0 : Raise(self, target, info, DropStep.Drop));
        target.Data = null;
        return done == 0 ? (byte)0 : (byte)1;
    }

    // An exception must not unwind into AppKit. The thread's own handlers get it instead.
    private static ulong Guard(Func<ulong> action)
    {
        try
        {
            return action();
        }
        catch (Exception exception)
        {
            DragDropHost.Report(exception);
            return 0;
        }
    }

    private static ClipboardData? Read(nint pasteboard)
    {
        if (DragDropHost.Dragged is { } own)
        {
            return ClipboardHost.Wrap(own);
        }

        return new MacOsClipboard(ReadString(Send(pasteboard, "name"))).TryGet(out IClipboardContents? contents) && contents is not null
            ? ClipboardHost.Wrap(contents)
            : null;
    }

    private static ulong Raise(nint view, Target target, nint info, DropStep step)
    {
        ulong mask = (ulong)Send(info, "draggingSourceOperationMask");
        MacOsDragging.Point place = MacOsDragging.ToView(view, MacOsDragging.SendPoint(info, "draggingLocation"));
        double y = Ask(view, "isFlipped") ? place.Y : GetHeight(view) - place.Y;
        var args = new DropEventArgs(step, target.Data!, MacOsDragging.ToEffects(mask), place.X, y);
        target.Handler(args);
        return MacOsDragging.ToOperation(args.Effect, mask);
    }

    private static double GetHeight(nint view)
    {
        MacOsDragging.Rectangle bounds;
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            // There a structure this large comes back through memory that the caller passes.
            ((delegate* unmanaged<MacOsDragging.Rectangle*, nint, nint, void>)NativeLibrary.GetExport(
                NativeLibrary.Load("/usr/lib/libobjc.A.dylib"), "objc_msgSend_stret"))(&bounds, view, Selector("bounds"));
        }
        else
        {
            bounds = ((delegate* unmanaged<nint, nint, MacOsDragging.Rectangle>)MacOsDragging.s_send)(view, Selector("bounds"));
        }

        return bounds.Height;
    }
}
