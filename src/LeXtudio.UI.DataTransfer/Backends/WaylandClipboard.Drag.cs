using System.Runtime.InteropServices;

namespace LeXtudio.UI.Hosting;

/// <summary>Dragging, which on Wayland is done by the same devices as copying.</summary>
/// <remarks>
/// GLFW has a data device too, of the first version of the protocol. Desktops made with wlroots, such as sway, tell both of a drag, and take it for
/// finished when GLFW destroys its offer: at once unless files are dragged, else when the drag leaves the window or has been dropped. A program that
/// ends its drag then cannot drop text on a window of GLFW there. The source below does not.
/// </remarks>
internal sealed unsafe partial class WaylandClipboard
{
    private readonly Dictionary<nint, DropTarget> _targets = [];
    private DropOnSurface? _drop;
    private nint _pointerSurface;
    private nint _pressSurface;
    private uint _pressSerial;
    private nint _dragSource;
    private Action<DropEffects>? _dragCompleted;
    private uint _dragAction;
    private bool _isDragDropped;

    // ---- From here ----

    internal bool TryStartDrag(ClipboardCopy copy, DropEffects allowed, Action<DropEffects> completed)
    {
        lock (_lock)
        {
            // Before version 3 nobody says how a drag ended. The compositor takes one only for a button that is down.
            if (_isLost || _managerVersion < 3 || _pressSerial == 0 || _dragSource != 0)
            {
                return false;
            }

            nint source = Create(_manager, ManagerCreateDataSource, "wl_data_source_interface", _managerVersion, 0);
            wl_proxy_add_listener(source, s_sourceListener, _self);
            _sources[source] = copy;
            foreach (string type in Offered(copy).Append(DragDropHost.Mark))
            {
                SendText(source, SourceOffer, type);
            }

            Send(source, SourceSetActions, ToActions(allowed) is not 0 and var actions ? actions : ActionCopy);
            (_dragSource, _dragCompleted, _dragAction, _isDragDropped) = (source, completed, 0, false);
            Send(_device, DeviceStartDrag, (ulong)source, (ulong)_pressSurface, 0, _pressSerial);
            // The compositor keeps the release of the button.
            _pressSerial = 0;
            wl_display_flush(_display);
            return true;
        }
    }

    // In the lock. The source stays for a while: where GLFW ends a drag too early, the target may still ask for the data.
    private void EndDrag(nint source, DropEffects effect)
    {
        if (source == 0 || source != _dragSource)
        {
            return;
        }

        Task.Delay(s_patience + s_patience).ContinueWith(
            _ =>
            {
                lock (_lock)
                {
                    DestroySource(source);
                }
            },
            TaskScheduler.Default);
        Action<DropEffects>? completed = _dragCompleted;
        (_dragSource, _dragCompleted) = (0, null);
        completed?.Invoke(effect);
    }

    // Wayland has no link.
    private static uint ToActions(DropEffects effects) =>
        ((effects & DropEffects.Copy) != 0 ? ActionCopy : 0) | ((effects & DropEffects.Move) != 0 ? ActionMove : 0);

    private static DropEffects ToEffects(uint actions) =>
        ((actions & ActionCopy) != 0 ? DropEffects.Copy : 0) | ((actions & ActionMove) != 0 ? DropEffects.Move : 0);

    // ---- To here ----

    internal IDisposable? AttachDrop(nint surface, DropTarget target)
    {
        lock (_lock)
        {
            if (_isLost || !_targets.TryAdd(surface, target))
            {
                return null;
            }
        }

        return new DragDropHost.Subscription(() =>
        {
            target.IsGone = true;
            lock (_lock)
            {
                _targets.Remove(surface);
            }
        });
    }

    private void Entered(uint serial, nint surface, double x, double y, nint offer)
    {
        Left();
        if (!_offers.TryGetValue(offer, out Offer? listener))
        {
            return;
        }

        // To destroy an offer that nobody here answers would end the drag for the windows' owner, so it stays until the next one.
        DropTarget? target = _targets.GetValueOrDefault(surface);
        _drop = new DropOnSurface(this, offer, listener, serial, target);
        if (target is not null)
        {
            (listener.Contents as OfferContents)?.RequestEarly(isDropped: false);
        }

        _drop.Start(x, y);
    }

    private void Left()
    {
        if (_drop is { } drop)
        {
            _drop = null;
            if (!drop.IsDropped)
            {
                drop.Pending?.Leave();
                drop.Close();
            }
        }
    }

    /// <summary>What is dragged over one surface.</summary>
    private sealed class DropOnSurface
    {
        private readonly WaylandClipboard _owner;
        private readonly Offer _listener;
        private readonly uint _serial;
        private bool _isClosed;
        private DropEffects? _effect;

        internal DropOnSurface(WaylandClipboard owner, nint offer, Offer listener, uint serial, DropTarget? target)
        {
            (_owner, Offer, _listener, _serial) = (owner, offer, listener, serial);
            if (target is not null)
            {
                Pending = new PendingDrop(target, DragDropHost.Dragged ?? listener.Contents, Answer, Finish);
            }
        }

        internal nint Offer { get; }

        internal PendingDrop? Pending { get; }

        internal bool IsDropped { get; private set; }

        internal void Start(double x, double y)
        {
            if (Pending is null)
            {
                return;
            }

            // Until the window has answered: it may be dropped before that.
            Accept((_listener.Allowed & DropEffects.Copy) != 0 ? DropEffects.Copy : _listener.Allowed);
            Pending.Enter(x, y, _listener.Allowed);
        }

        internal void Move(double x, double y) => Pending?.Move(x, y, _listener.Allowed);

        internal void Drop()
        {
            if (Pending is null)
            {
                return;
            }

            IsDropped = true;
            // See the remarks on GLFW. It holds an offer until now only for files.
            (Pending.Contents as OfferContents)?.RequestEarly(isDropped: true);
            Pending.Drop();
        }

        private void Answer(DropEffects effect)
        {
            lock (_owner._lock)
            {
                if (!_isClosed)
                {
                    Accept(effect);
                }
            }
        }

        // In the lock.
        private void Accept(DropEffects effect)
        {
            effect = (effect & DropEffects.Copy) != 0 ? DropEffects.Copy : effect & DropEffects.Move;
            if (_effect == effect)
            {
                return;
            }

            _effect = effect;
            if (effect != DropEffects.None && _listener.Types.FirstOrDefault() is { } type)
            {
                nint text = Marshal.StringToCoTaskMemUTF8(type);
                Send(Offer, OfferAccept, _serial, (ulong)text);
                Marshal.FreeCoTaskMem(text);
            }
            else
            {
                Send(Offer, OfferAccept, _serial, 0);
            }

            if (_owner._managerVersion >= 3)
            {
                uint action = ToActions(effect);
                Send(Offer, OfferSetActions, action, action);
            }

            wl_display_flush(_owner._display);
        }

        private void Finish(DropEffects effect)
        {
            lock (_owner._lock)
            {
                // To finish what was not accepted is an error for which the compositor ends the connection. The action it chose is no help: sway does
                // not say it when it chose the same for GLFW's offer.
                if (!_isClosed && effect != DropEffects.None && _owner._managerVersion >= 3 &&
                    ((_effect ?? DropEffects.None) & _listener.Allowed) != DropEffects.None)
                {
                    Send(Offer, OfferFinish);
                }

                if (ReferenceEquals(_owner._drop, this))
                {
                    _owner._drop = null;
                }

                Close();
            }
        }

        // In the lock.
        internal void Close()
        {
            if (!_isClosed)
            {
                _isClosed = true;
                (Pending?.Contents as OfferContents)?.Close();
                _owner.DestroyOffer(Offer);
                wl_display_flush(_owner._display);
            }
        }
    }

    // ---- Events ----

    private const uint ActionCopy = 1;
    private const uint ActionMove = 2;

    // A number with 8 bits behind the point.
    private static double FromFixed(int value) => value / 256.0;

    [UnmanagedCallersOnly]
    private static void OnPointerEnter(nint data, nint pointer, uint serial, nint surface, int x, int y)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner._pointerSurface = surface;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnPointerButton(nint data, nint pointer, uint serial, uint time, uint button, uint state)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner._serial = serial;
            (owner._pressSerial, owner._pressSurface) = state != 0 ? (serial, owner._pointerSurface) : (0, 0);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDragEnter(nint data, nint device, uint serial, nint surface, int x, int y, nint offer)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner.Entered(serial, surface, FromFixed(x), FromFixed(y), offer);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDragLeave(nint data, nint device)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            // One without a target stays; see above. One that was dropped ends when the window has dealt with it.
            if (owner._drop is { Pending: not null })
            {
                owner.Left();
            }
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDragMotion(nint data, nint device, uint time, int x, int y)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner._drop?.Move(FromFixed(x), FromFixed(y));
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDrop(nint data, nint device)
    {
        WaylandClipboard owner = Of(data);
        DropOnSurface? drop;
        lock (owner._lock)
        {
            drop = owner._drop;
        }

        drop?.Drop();
    }

    [UnmanagedCallersOnly]
    private static void OnOfferedActions(nint data, nint offer, uint actions)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            if (owner._offers.TryGetValue(offer, out Offer? known))
            {
                known.Allowed = ToEffects(actions);
            }
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDragDropped(nint data, nint source)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner._isDragDropped |= source == owner._dragSource;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDragFinished(nint data, nint source)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            // Before the drop it is GLFW's doing, and the drag goes on.
            if (owner._isDragDropped)
            {
                owner.EndDrag(source, ToEffects(owner._dragAction));
            }
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDragAction(nint data, nint source, uint action)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            if (source == owner._dragSource)
            {
                owner._dragAction = action;
            }
        }
    }
}
