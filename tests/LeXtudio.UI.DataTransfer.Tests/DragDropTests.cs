using System.Runtime.InteropServices;
using LeXtudio.UI.Hosting;
using Xunit;

namespace LeXtudio.UI.Tests;

[Collection("clipboard")]
public sealed unsafe partial class DragDropTests
{
    private readonly Queue<Action> _posted = new();
    private readonly List<string> _log = [];

    private void Work()
    {
        while (_posted.TryDequeue(out Action? action))
        {
            action();
        }
    }

    private PendingDrop Start(out DropTarget target, Func<DropEventArgs, DropEffects> answer)
    {
        target = new DropTarget(_posted.Enqueue, e =>
        {
            _log.Add($"{e.Step} {e.X},{e.Y} {e.Allowed}");
            e.Effect = answer(e);
        });
        return new PendingDrop(
            target, HostingTests.Copy(null, ("UnicodeText", "a")), effect => _log.Add("answer " + effect), effect => _log.Add("finish " + effect));
    }

    [Fact]
    public void ABusyWindowHearsOnlyOfTheLastPlace()
    {
        PendingDrop drop = Start(out _, static _ => DropEffects.Copy | DropEffects.Link);
        drop.Enter(1, 1, DropEffects.Copy);
        Work();
        drop.Move(2, 2, DropEffects.Copy);
        drop.Move(3, 3, DropEffects.Copy);
        drop.Drop();
        Work();

        // What the source does not allow is no answer. After the drop the system asks for none.
        Assert.Equal(["Enter 1,1 Copy", "answer Copy", "Over 3,3 Copy", "Drop 3,3 Copy", "finish Copy"], _log);
    }

    [Fact]
    public void ADragThatLeftGetsNoAnswer()
    {
        PendingDrop drop = Start(out _, static _ => DropEffects.Copy);
        drop.Enter(1, 1, DropEffects.Copy);
        drop.Leave();
        Work();

        Assert.Equal(["Enter 1,1 Copy", "Leave 1,1 Copy"], _log);
    }

    [Fact]
    public void AWindowThatIsGoneTakesNothingAndTheSourceIsTold()
    {
        PendingDrop drop = Start(out DropTarget target, static _ => DropEffects.Copy);
        drop.Drop();
        target.IsGone = true;
        Work();

        Assert.Equal(["finish None"], _log);
    }

    /// <summary>Another program's drag over a window of Xlib's. The program that owns the window must not see the messages.</summary>
    [Fact]
    public void X11MessagesOfADragAreTakenFromXlib()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")), "Needs X11.");
        nint display = XOpenDisplay(0), other = XOpenDisplay(0);
        nint window = XCreateSimpleWindow(display, XDefaultRootWindow(display), 0, 0, 100, 100, 0, 0, 0);
        nint source = XCreateSimpleWindow(other, XDefaultRootWindow(other), 0, 0, 1, 1, 0, 0, 0);
        XSync(display, 0);
        var steps = new List<string>();
        using IDisposable? attached = new X11Clipboard().AttachDrop(display, (uint)window, new DropTarget(static action => action(), e =>
        {
            steps.Add($"{e.Step} {e.X},{e.Y} {e.Data.Formats.Contains("UnicodeText")}");
            e.Effect = DropEffects.Copy;
        }));
        Assert.NotNull(attached);

        Send("XdndEnter", 5 << 24, Atom("UTF8_STRING"), 0, 0);
        Send("XdndPosition", 0, (7 << 16) | 8, 0, Atom("XdndActionCopy"));
        Send("NotOfADrag", 0, 0, 0, 0);
        XSync(other, 0);
        // Reads what has come, as the window's owner does.
        XSync(display, 0);
        Assert.Equal(1, XPending(display));

        nint* status = stackalloc nint[24];
        for (int i = 0; i < 100 && XCheckTypedWindowEvent(other, source, ClientMessage, status) == 0; i++)
        {
            Thread.Sleep(20);
        }

        Assert.Equal((nint)Atom("XdndStatus"), status[5]);
        Assert.Equal((window, 1, Atom("XdndActionCopy")), (status[7], status[8] & 1, status[11]));
        Assert.Equal(["Enter 7,8 True"], steps);
        XCloseDisplay(other);

        nint Atom(string name) => XInternAtom(other, name, 0);

        void Send(string message, nint first, nint second, nint third, nint fourth)
        {
            // type, serial, send_event, display, window, message type, format, data
            nint* e = stackalloc nint[24];
            (e[0], e[4], e[5], e[6], e[7]) = (ClientMessage, window, Atom(message), 32, source);
            (e[8], e[9], e[10], e[11]) = (first, second, third, fourth);
            XSendEvent(other, window, 0, 0, e);
        }
    }

    private const int ClientMessage = 33;

    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern nint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")] private static extern int XSync(nint display, int discard);
    [DllImport("libX11.so.6")] private static extern int XPending(nint display);
    [DllImport("libX11.so.6")] private static extern int XSendEvent(nint display, nint window, int propagate, nint mask, nint* e);
    [DllImport("libX11.so.6")] private static extern int XCheckTypedWindowEvent(nint display, nint window, int type, nint* e);
    [DllImport("libX11.so.6")] private static extern nint XInternAtom(nint display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int onlyIfExists);
    [DllImport("libX11.so.6")]
    private static extern nint XCreateSimpleWindow(nint display, nint parent, int x, int y, uint width, uint height, uint border, nuint color, nuint background);
}
