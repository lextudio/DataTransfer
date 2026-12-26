namespace LeXtudio.UI.Hosting;

/// <summary>What is done with what was dropped. The values are those of WPF's and Windows Forms' <c>DragDropEffects</c>.</summary>
[Flags]
public enum DropEffects
{
    /// <summary>Nothing: the target does not take it.</summary>
    None = 0,

    /// <summary>The target gets a copy.</summary>
    Copy = 1,

    /// <summary>The target takes it over, and the source removes its own.</summary>
    Move = 2,

    /// <summary>The target refers to it. Wayland does not know this one.</summary>
    Link = 4,
}

/// <summary>A step of what is dragged over a window.</summary>
public enum DropStep
{
    /// <summary>It came over the window.</summary>
    Enter,

    /// <summary>It moved.</summary>
    Over,

    /// <summary>It left the window, or the user gave up.</summary>
    Leave,

    /// <summary>It was dropped on the window.</summary>
    Drop,
}

/// <summary>Something is dragged over a window, or dropped on it.</summary>
public sealed class DropEventArgs : EventArgs
{
    internal DropEventArgs(DropStep step, ClipboardData data, DropEffects allowed, double x, double y) =>
        (Step, Data, Allowed, X, Y) = (step, data, allowed, x, y);

    /// <summary>What happened.</summary>
    public DropStep Step { get; }

    /// <summary>What is dragged; <see cref="ClipboardData.Source"/> when it comes from this process. To be read before the handler returns.</summary>
    public ClipboardData Data { get; }

    /// <summary>What the source allows.</summary>
    public DropEffects Allowed { get; }

    /// <summary>From the left edge of the window's contents, in the unit in which the system counts pointer positions there.</summary>
    public double X { get; }

    /// <summary>From the top edge of the window's contents.</summary>
    public double Y { get; }

    /// <summary>The answer of the target. The system shows it to the user, and tells the source after the drop.</summary>
    public DropEffects Effect { get; set; }
}

/// <summary>
/// Dragging from and to other programs, for a UI framework that puts its own drag and drop on top. The data is in the forms in which it goes to the
/// clipboard. On Linux the windows have to be made known first: <see cref="ClipboardHost.UseWaylandDisplay"/>, <see cref="ClipboardHost.UseX11Windows"/>.
/// </summary>
public static class DragDropHost
{
    /// <summary>A type of every drag from here. Data without any form for others can still go to another window of this process.</summary>
    internal const string Mark = "application/x-openavalon-drag";

    private static volatile ClipboardCopy? s_dragged;

    /// <summary>
    /// What this process drags at the moment. Its own windows get this instead of asking themselves for the data. Only a framework that hands
    /// a drag to the system in a way of its own sets it.
    /// </summary>
    public static ClipboardCopy? Dragged
    {
        get => s_dragged;
        set => s_dragged = value;
    }

    /// <summary>Hands a drag to the system while the mouse button is down: only the system knows what lies under the pointer outside of the window.</summary>
    /// <param name="window">
    /// The window in which the button went down: an <c>NSWindow*</c>, an <c>HWND</c>, a <c>wl_surface*</c> or an X11 window.
    /// </param>
    /// <param name="copy">What is dragged; see <see cref="ClipboardCopy.Create"/>.</param>
    /// <param name="allowed">What a target may do with it.</param>
    /// <param name="post">Runs an action on the thread of the window, later. Not used on Windows and macOS, where everything happens on it anyway.</param>
    /// <param name="completed">
    /// Called once on that thread with what the target did. On Windows that is before this method returns, and until then the thread serves
    /// nothing but the system's messages. The window does not hear that the button
    /// came up, except on Windows and X11.
    /// </param>
    /// <returns>False when the system does not take the drag; then nothing is called.</returns>
    public static bool TryStart(nint window, ClipboardCopy copy, DropEffects allowed, Action<Action> post, Action<DropEffects> completed)
    {
        ArgumentNullException.ThrowIfNull(copy);
        ArgumentNullException.ThrowIfNull(post);
        ArgumentNullException.ThrowIfNull(completed);
        if (window == 0 || s_dragged is not null)
        {
            return false;
        }

        s_dragged = copy;
        bool started = false;
        try
        {
            return started = Start(window, copy, allowed, post, effect =>
            {
                s_dragged = null;
                completed(effect & allowed);
            });
        }
        finally
        {
            if (!started)
            {
                s_dragged = null;
            }
        }
    }

    private static bool Start(nint window, ClipboardCopy copy, DropEffects allowed, Action<Action> post, Action<DropEffects> completed)
    {
        if (OperatingSystem.IsMacOS())
        {
            return MacOsDrag.TryStart(window, copy, allowed, completed);
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsDrag.TryStart(window, copy, allowed, completed);
        }

        void OnThread(DropEffects effect) => post(() => completed(effect));
        return OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid() &&
            (ClipboardHost.WaylandConnection is { } wayland ? wayland.TryStartDrag(copy, allowed, OnThread)
                : ClipboardHost.UsesX11 && X11Clipboard.Instance.TryStartDrag(copy, allowed, OnThread));
    }

    /// <summary>Takes what is dragged onto a window. On Windows the thread has to be a single-threaded apartment.</summary>
    /// <param name="window">As for <see cref="TryStart"/>.</param>
    /// <param name="post">Runs an action on the thread of the window, later. Not used on Windows and macOS.</param>
    /// <param name="handler">Called on that thread for every step.</param>
    /// <param name="display">
    /// On X11 the <c>Display</c> of Xlib that made the window, such as <c>glfwGetX11Display</c>: only there do the messages of a drag arrive.
    /// </param>
    /// <returns>
    /// Ends it, before the window goes; null when the system or the window does not allow it. On macOS the window has to be one of GLFW's.
    /// </returns>
    public static IDisposable? Attach(nint window, Action<Action> post, Action<DropEventArgs> handler, nint display = 0)
    {
        ArgumentNullException.ThrowIfNull(post);
        ArgumentNullException.ThrowIfNull(handler);
        if (window == 0)
        {
            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacOsDrop.TryAttach(window, handler);
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsDrop.TryAttach(window, handler);
        }

        if (!OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
        {
            return null;
        }

        var target = new DropTarget(post, handler);
        return ClipboardHost.WaylandConnection is { } wayland ? wayland.AttachDrop(window, target)
            : ClipboardHost.UsesX11 ? X11Clipboard.Instance.AttachDrop(display, (uint)window, target)
            : null;
    }

    /// <summary>For a framework that takes drops in a way of its own: the data under the format names of Windows.</summary>
    public static ClipboardData ToData(IClipboardContents contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        return ClipboardHost.Wrap(contents);
    }

    /// <summary>For what must not go through the system's own code: throws it on the calling thread, later.</summary>
    internal static void Report(Exception exception)
    {
        if (SynchronizationContext.Current is { } context)
        {
            context.Post(
                static state => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw((Exception)state!), exception);
        }
        else
        {
            System.Diagnostics.Trace.TraceError(exception.ToString());
        }
    }

    /// <summary>An action that runs once.</summary>
    internal sealed class Subscription(Action end) : IDisposable
    {
        private Action? _end = end;

        public void Dispose() => Interlocked.Exchange(ref _end, null)?.Invoke();
    }
}

/// <summary>A window that takes drops, on a system that tells of them on a thread of this package.</summary>
internal sealed class DropTarget(Action<Action> post, Action<DropEventArgs> handler)
{
    internal Action<Action> Post => post;

    internal Action<DropEventArgs> Handler => handler;

    // Set on any thread; what is on its way to the window's thread then finds nobody.
    internal volatile bool IsGone;
}

/// <summary>
/// One drag over one window. The system's thread says what happens; the window's thread hears of it in the same order, without the moves it had no time for.
/// </summary>
/// <param name="target">The window.</param>
/// <param name="contents">What is dragged.</param>
/// <param name="answer">Told on the window's thread what the target says to the drag where it is now.</param>
/// <param name="finish">Told on the window's thread what the target did with the drop.</param>
internal sealed class PendingDrop(DropTarget target, IClipboardContents contents, Action<DropEffects> answer, Action<DropEffects> finish)
{
    private readonly ClipboardData _data = ClipboardHost.Wrap(contents);
    private readonly Lock _lock = new();
    private (double X, double Y, DropEffects Allowed) _place;
    private bool _isMoveQueued;
    private volatile bool _isOver;

    internal IClipboardContents Contents => contents;

    internal void Enter(double x, double y, DropEffects allowed)
    {
        _place = (x, y, allowed);
        target.Post(() => Answer(DropStep.Enter));
    }

    internal void Move(double x, double y, DropEffects allowed)
    {
        lock (_lock)
        {
            _place = (x, y, allowed);
            if (_isMoveQueued)
            {
                return;
            }

            _isMoveQueued = true;
        }

        target.Post(() =>
        {
            lock (_lock)
            {
                _isMoveQueued = false;
            }

            Answer(DropStep.Over);
        });
    }

    internal void Leave()
    {
        _isOver = true;
        target.Post(() => Raise(DropStep.Leave));
    }

    internal void Drop()
    {
        _isOver = true;
        target.Post(() =>
        {
            DropEffects effect = DropEffects.None;
            try
            {
                effect = Raise(DropStep.Drop);
            }
            finally
            {
                finish(effect);
            }
        });
    }

    private void Answer(DropStep step)
    {
        DropEffects effect = Raise(step);
        // The system does not want to hear of a place that the drag has left.
        if (!_isOver)
        {
            answer(effect);
        }
    }

    private DropEffects Raise(DropStep step)
    {
        if (target.IsGone)
        {
            return DropEffects.None;
        }

        (double x, double y, DropEffects allowed) place;
        lock (_lock)
        {
            place = _place;
        }

        var args = new DropEventArgs(step, _data, place.allowed, place.x, place.y);
        target.Handler(args);
        return args.Effect & place.allowed;
    }
}
