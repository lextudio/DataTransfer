using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LeXtudio.UI.Hosting;

// MacDragCheck <folder for logs and pictures>    runs every check, and returns how many failed
// MacDragCheck window <s|t><x>... [fileonly]     windows that give (s) or take (t); used by the checks
if (!OperatingSystem.IsMacOS())
{
    Console.WriteLine("Only for macOS.");
    return 2;
}

// Not on somebody's own Mac: it opens windows and Finder, and moves the mouse.
if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
{
    Console.WriteLine("This runs only on a machine of GitHub Actions.");
    return 2;
}

if (args is ["window", .. var windows])
{
    return Windows.Run(windows);
}

return new Checks(Directory.CreateDirectory(args is [var folder, ..] ? folder : "drag-logs").FullName).Run();

/// <summary>Starts windows as programs of their own, drags with the system's mouse, and reads what the windows say.</summary>
internal sealed class Checks(string folder)
{
    // Of the windows below: 300 x 300, contents from y = 100; the upper half of a target takes, the lower half refuses.
    private const int Source = 150, Target = 750, Upper = 180, Lower = 350;
    private int _failed;

    internal int Run()
    {
        // The first drag on a new machine is slow; it decides nothing.
        Drag("warm-up", [["s0", "t600"]], Target, Upper);

        string[] everything = ["target drop", "text Größe 建置", "html True", "file check.txt", "own eigen ü", "bytes 010203", "source result Copy"];
        Check("two programs", Drag("two", [["s0"], ["t600"]], Target, Upper), has: [.. everything, "same object False"]);
        Check("one program", Drag("one", [["s0", "t600"]], Target, Upper), has: [.. everything, "same object True"]);
        Check("refused", Drag("refused", [["s0"], ["t600"]], Target, Lower), has: ["target enter", "source result None"], hasNot: ["target drop"]);
        Check("Escape, then again", Drag("escape", [["s0"], ["t600"]], Target, Upper, escapeFirst: true),
            has: ["source result None", "source result Copy", "target drop"]);
        CheckFinder("Finder, a file", "fileonly");
        CheckFinder("Finder, a file with text and more", null);
        Console.WriteLine(_failed == 0 ? "All passed." : $"{_failed} failed.");
        return _failed;
    }

    private void CheckFinder(string name, string? option)
    {
        string target = Directory.CreateTempSubdirectory("drop").FullName;
        Process.Start("open", target).WaitForExit();
        Thread.Sleep(4000);
        if (Desk.FindWindow("Finder") is not { } window)
        {
            Say(name, false, "no window of Finder");
            return;
        }

        Console.WriteLine($"   Finder's window: {window}");
        // Its lower right part is empty. The source stays above it.
        string log = Drag("finder-" + (option ?? "all"), [option is null ? ["s0"] : ["s0", option]],
            window.X + window.Width - 60, window.Y + window.Height - 60);
        Thread.Sleep(1500);
        bool copied = File.Exists(Path.Combine(target, "check.txt"));
        Say(name, copied && !log.Contains("source result None"), copied ? log : "the file is not in the folder\n" + log);
        Process.Start("osascript", ["-e", "tell application \"Finder\" to close every window"]).WaitForExit(5000);
    }

    private string Drag(string name, string[][] programs, double x, double y, bool escapeFirst = false)
    {
        string log = Path.Combine(folder, name + ".log");
        File.Delete(log);
        var running = new List<Process>();
        try
        {
            foreach (string[] windows in programs)
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { Environment = { ["DRAG_LOG"] = log } };
                foreach (string argument in (string[])["window", .. windows])
                {
                    start.ArgumentList.Add(argument);
                }

                running.Add(Process.Start(start)!);
                Thread.Sleep(3000);
            }

            if (escapeFirst)
            {
                Desk.Drag(Source, Upper, x, y, () => Desk.Press(53));
                Thread.Sleep(1500);
            }

            Desk.Drag(Source, Upper, x, y, () => Process.Start("screencapture", ["-x", Path.Combine(folder, name + ".png")]).WaitForExit());
            Thread.Sleep(2000);
        }
        finally
        {
            foreach (Process process in running)
            {
                process.Kill();
                process.WaitForExit();
            }
        }

        return File.Exists(log) ? File.ReadAllText(log) : "";
    }

    private void Check(string name, string log, string[] has, string[]? hasNot = null)
    {
        string[] missing = [.. has.Where(line => !log.Contains(line)), .. (hasNot ?? []).Where(log.Contains).Select(static line => "not: " + line)];
        Say(name, missing.Length == 0, $"missing: {string.Join(" | ", missing)}\n{log}");
    }

    private void Say(string name, bool passed, string detail)
    {
        Console.WriteLine($"{(passed ? "passed" : "FAILED")}  {name}");
        if (!passed)
        {
            _failed++;
            Console.WriteLine("   " + detail.TrimEnd().Replace("\n", "\n   "));
        }
    }
}

/// <summary>The windows, made by GLFW as those of the frameworks are.</summary>
internal static unsafe partial class Windows
{
    private const string Library = "libglfw.3.dylib";
    private static readonly Queue<Action> s_actions = [];
    private static readonly object s_object = new();
    private static bool s_fileOnly;
    private static (double X, double Y)? s_pressed;

    internal static int Run(string[] windows)
    {
        s_fileOnly = windows.Contains("fileonly");
        if (Init() == 0)
        {
            Say("GLFW does not start");
            return 1;
        }

        const int Floating = 0x20007;
        WindowHint(Floating, 1);
        foreach (string window in windows.Where(static window => window != "fileonly"))
        {
            nint handle = CreateWindow(300, 300, window, 0, 0);
            SetWindowPos(handle, int.Parse(window[1..]), 100);
            if (window[0] == 's')
            {
                SetMouseButtonCallback(handle, &OnButton);
                SetCursorPosCallback(handle, &OnMove);
            }
            else
            {
                Say("target attached " + (DragDropHost.Attach(GetCocoaWindow(handle), s_actions.Enqueue, OnDrop) is not null));
            }
        }

        Say("open");
        while (true)
        {
            WaitEventsTimeout(0.05);
            while (s_actions.TryDequeue(out Action? action))
            {
                action();
            }
        }
    }

    private static void Say(string line) => File.AppendAllText(Environment.GetEnvironmentVariable("DRAG_LOG") ?? "/dev/stdout", line + "\n");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnButton(nint window, int button, int action, int modifiers)
    {
        double x, y;
        GetCursorPos(window, &x, &y);
        s_pressed = action == 1 ? (x, y) : null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnMove(nint window, double x, double y)
    {
        if (s_pressed is not { } start || Math.Abs(x - start.X) + Math.Abs(y - start.Y) < 5)
        {
            return;
        }

        s_pressed = null;
        string file = Path.Combine(Path.GetTempPath(), "check.txt");
        File.WriteAllText(file, "dragged");
        var data = new List<KeyValuePair<string, object>> { new("FileDrop", new[] { file }) };
        if (!s_fileOnly)
        {
            data.AddRange([new("UnicodeText", "Größe 建置"), new("HTML Format", "<b>fett</b>"), new("my.format", "eigen ü"), new("my.bytes", new byte[] { 1, 2, 3 })]);
        }

        bool started = DragDropHost.TryStart(GetCocoaWindow(window), ClipboardCopy.Create(s_object, data), DropEffects.Copy | DropEffects.Move,
            s_actions.Enqueue, static effect => Say("source result " + effect));
        Say("source started " + started);
    }

    private static void OnDrop(DropEventArgs e)
    {
        e.Effect = e.Y < 150 ? DropEffects.Copy : DropEffects.None;
        if (e.Step != DropStep.Over)
        {
            Say($"target {e.Step.ToString().ToLowerInvariant()} {e.X:0},{e.Y:0} allowed {e.Allowed} formats {string.Join(",", e.Data.Formats)}");
        }

        if (e.Step == DropStep.Drop)
        {
            Say("   text " + e.Data.Read("UnicodeText"));
            Say("   html " + (e.Data.Read("HTML Format") as string)?.Contains("<b>fett</b>"));
            Say("   file " + string.Join(",", (e.Data.Read("FileDrop") as string[] ?? []).Select(Path.GetFileName)));
            Say("   own " + e.Data.Read("my.format"));
            Say("   bytes " + (e.Data.Read("my.bytes") is byte[] bytes ? Convert.ToHexString(bytes) : "none"));
            Say("   same object " + ReferenceEquals(e.Data.Source, s_object));
        }
    }

    [LibraryImport(Library, EntryPoint = "glfwInit")]
    private static partial int Init();

    [LibraryImport(Library, EntryPoint = "glfwWindowHint")]
    private static partial void WindowHint(int hint, int value);

    [LibraryImport(Library, EntryPoint = "glfwCreateWindow", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CreateWindow(int width, int height, string title, nint monitor, nint share);

    [LibraryImport(Library, EntryPoint = "glfwSetWindowPos")]
    private static partial void SetWindowPos(nint window, int x, int y);

    [LibraryImport(Library, EntryPoint = "glfwGetCursorPos")]
    private static partial void GetCursorPos(nint window, double* x, double* y);

    [LibraryImport(Library, EntryPoint = "glfwGetCocoaWindow")]
    private static partial nint GetCocoaWindow(nint window);

    [LibraryImport(Library, EntryPoint = "glfwSetMouseButtonCallback")]
    private static partial nint SetMouseButtonCallback(nint window, delegate* unmanaged[Cdecl]<nint, int, int, int, void> callback);

    [LibraryImport(Library, EntryPoint = "glfwSetCursorPosCallback")]
    private static partial nint SetCursorPosCallback(nint window, delegate* unmanaged[Cdecl]<nint, double, double, void> callback);

    [LibraryImport(Library, EntryPoint = "glfwWaitEventsTimeout")]
    private static partial void WaitEventsTimeout(double seconds);
}

/// <summary>The mouse, a key, and where another program's window is.</summary>
internal static unsafe partial class Desk
{
    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const int Down = 1, Up = 2, Moved = 5, Dragged = 6;

    internal record struct Rectangle(double X, double Y, double Width, double Height);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        internal double X;
        internal double Y;
    }

    internal static void Drag(double fromX, double fromY, double toX, double toY, Action beforeRelease)
    {
        Mouse(Moved, fromX, fromY, 300);
        Mouse(Down, fromX, fromY, 200);
        const int Steps = 40;
        for (int step = 1; step <= Steps; step++)
        {
            Mouse(Dragged, fromX + (toX - fromX) * step / Steps, fromY + (toY - fromY) * step / Steps, 25);
        }

        Mouse(Dragged, toX + 2, toY, 700);
        Mouse(Dragged, toX, toY, 300);
        beforeRelease();
        Thread.Sleep(300);
        Mouse(Up, toX, toY, 200);
    }

    private static void Mouse(uint type, double x, double y, int pause)
    {
        nint mouse = CGEventCreateMouseEvent(0, type, new Point { X = x, Y = y }, 0);
        CGEventPost(0, mouse);
        CFRelease(mouse);
        Thread.Sleep(pause);
    }

    internal static void Press(ushort key)
    {
        foreach (byte down in (byte[])[1, 0])
        {
            nint press = CGEventCreateKeyboardEvent(0, key, down);
            CGEventPost(0, press);
            CFRelease(press);
            Thread.Sleep(100);
        }
    }

    /// <summary>The frontmost ordinary window of a program, large enough to be one with contents.</summary>
    internal static Rectangle? FindWindow(string program)
    {
        const uint OnScreen = 1, NoDesktop = 16;
        nint windows = CGWindowListCopyWindowInfo(OnScreen | NoDesktop, 0);
        for (nint index = 0, count = Send(windows, "count"); index < count; index++)
        {
            nint window = Send(windows, "objectAtIndex:", index);
            string? owner = Marshal.PtrToStringUTF8(Send(Send(window, "objectForKey:", String("kCGWindowOwnerName")), "UTF8String"));
            if (owner == program && Send(Send(window, "objectForKey:", String("kCGWindowLayer")), "integerValue") == 0 &&
                CGRectMakeWithDictionaryRepresentation(Send(window, "objectForKey:", String("kCGWindowBounds")), out Rectangle bounds) != 0 &&
                bounds is { Width: > 300, Height: > 200 })
            {
                return bounds;
            }
        }

        return null;
    }

    private static nint String(string text) => SendText(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), text);

    private static nint Send(nint receiver, string selector, nint argument = 0) => MessageSend(receiver, sel_registerName(selector), argument);

    [LibraryImport(Graphics)]
    private static partial nint CGEventCreateMouseEvent(nint source, uint type, Point position, uint button);

    [LibraryImport(Graphics)]
    private static partial nint CGEventCreateKeyboardEvent(nint source, ushort key, byte down);

    [LibraryImport(Graphics)]
    private static partial void CGEventPost(uint tap, nint item);

    [LibraryImport(Graphics)]
    private static partial nint CGWindowListCopyWindowInfo(uint options, uint window);

    [LibraryImport(Graphics)]
    private static partial byte CGRectMakeWithDictionaryRepresentation(nint dictionary, out Rectangle rectangle);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial void CFRelease(nint item);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_getClass(string name);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint MessageSend(nint receiver, nint selector, nint argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SendText(nint receiver, nint selector, string text);
}
