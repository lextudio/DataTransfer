using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace LeXtudio.UI.Hosting;

/// <summary>Dragging between programs on X11, by the messages of XDND: https://freedesktop.org/wiki/Specifications/XDND/</summary>
/// <remarks>
/// The windows belong to other connections. For what is dragged onto one of them it names the window here as its proxy, to which sources then send their
/// messages; for a drag from here no window is needed but this one, because the source reads the pointer from the server.
/// </remarks>
internal sealed unsafe partial class X11Clipboard
{
    private const uint XdndVersion = 5;
    private const uint AnyButton = 0x700;
    // The same on every keyboard that evdev drives.
    private const int EscapeKey = 9;
    private static readonly TimeSpan s_finishPatience = TimeSpan.FromSeconds(5);

    // ---- From here ----

    private ClipboardCopy? _dragged;
    private DropEffects _dragAllowed;
    private Action<DropEffects>? _dragCompleted;
    private uint _dragButtons;
    private uint _dragTarget;
    // Where messages go: the target, or the window it names as its proxy.
    private uint _dragProxy;
    private uint _dragVersion;
    private bool _isStatusDue;
    private (int X, int Y) _dragPlace;
    private long _nextPosition;
    private bool _isDragAccepted;
    private uint _dragAction;
    private long _dragDeadline;
    private bool _isDragReleased;
    private bool _isDragDropped;

    internal bool TryStartDrag(ClipboardCopy copy, DropEffects allowed, Action<DropEffects> completed) => Invoke(() =>
    {
        if (_dragged is not null || !ReadPointer(out _, out _, out uint buttons) || buttons == 0)
        {
            return false;
        }

        xcb_set_selection_owner(_connection, _window, Atom("XdndSelection"), GetTime());
        uint[] types = [.. Offered(copy).Append(DragDropHost.Mark).Select(Atom)];
        SetProperty(_window, "XdndTypeList", AtomAtom, types);
        SetProperty(_window, "XdndActionList", AtomAtom, [.. ToActions(allowed)]);
        xcb_flush(_connection);
        if (GetOwner(Atom("XdndSelection")) != _window)
        {
            return false;
        }

        (_dragged, _dragAllowed, _dragCompleted, _dragButtons) = (copy, allowed, completed, buttons);
        (_dragTarget, _isDragReleased, _isDragDropped, _isStatusDue, _isDragAccepted, _nextPosition) = (0, false, false, false, false, 0);
        return true;
    });

    /// <summary>The next look at the pointer; false when nothing is dragged from here.</summary>
    private bool ContinueDrag()
    {
        if (_dragged is null)
        {
            return false;
        }

        if (_isDragDropped)
        {
            if (Environment.TickCount64 > _dragDeadline)
            {
                EndDrag(DropEffects.None);
            }
        }
        else if (!ReadPointer(out int x, out int y, out uint buttons) || IsEscapeDown())
        {
            LeaveTarget();
            EndDrag(DropEffects.None);
        }
        else if (_isDragReleased || (buttons & _dragButtons) == 0)
        {
            Release();
        }
        else
        {
            MoveTo(FindTarget(x, y, out uint version), version, x, y);
        }

        return _dragged is not null;
    }

    private void MoveTo(uint target, uint version, int x, int y)
    {
        if (target != _dragTarget)
        {
            LeaveTarget();
            if (target != 0)
            {
                (_dragTarget, _dragProxy, _dragVersion) = (target, FindProxy(target), version);
                uint[] types = [.. Offered(_dragged!).Append(DragDropHost.Mark).Select(Atom).Take(4)];
                SendDrag(
                    _dragProxy, _dragTarget, "XdndEnter", (version << 24) | (types.Length > 3 ? 1u : 0u),
                    types.ElementAtOrDefault(0), types.ElementAtOrDefault(1), types.ElementAtOrDefault(2));
            }
        }

        // A pointer at rest is told now and then, for a target that scrolls while the drag is near its edge.
        long now = Environment.TickCount64;
        if (_dragTarget != 0 && !_isStatusDue && ((x, y) != _dragPlace || now >= _nextPosition))
        {
            (_isStatusDue, _dragPlace, _nextPosition) = (true, (x, y), now + 100);
            SendDrag(_dragProxy, _dragTarget, "XdndPosition", 0, ((uint)x << 16) | (uint)(y & 0xFFFF), _time, ToActions(_dragAllowed).First());
        }
    }

    private void LeaveTarget()
    {
        if (_dragTarget != 0)
        {
            SendDrag(_dragProxy, _dragTarget, "XdndLeave", 0, 0, 0, 0);
        }

        (_dragTarget, _isStatusDue, _isDragAccepted, _nextPosition) = (0, false, false, 0);
    }

    private void Release()
    {
        if (!_isDragReleased)
        {
            _isDragReleased = true;
            _dragDeadline = Environment.TickCount64 + (long)s_patience.TotalMilliseconds;
        }

        // The last status may still be on its way, and says whether the target takes it.
        if (_dragTarget != 0 && _isStatusDue && Environment.TickCount64 <= _dragDeadline)
        {
            return;
        }

        if (_dragTarget == 0 || !_isDragAccepted)
        {
            LeaveTarget();
            EndDrag(DropEffects.None);
            return;
        }

        _isDragDropped = true;
        _dragDeadline = Environment.TickCount64 + (long)s_finishPatience.TotalMilliseconds;
        SendDrag(_dragProxy, _dragTarget, "XdndDrop", 0, _time, 0, 0);
    }

    private void EndDrag(DropEffects effect)
    {
        Action<DropEffects>? completed = _dragCompleted;
        (_dragged, _dragCompleted, _dragTarget) = (null, null, 0);
        completed?.Invoke(effect);
    }

    // ---- To here ----

    private readonly Dictionary<uint, DropTarget> _targets = [];
    private uint _dropSource;
    private uint _dropWindow;
    private uint _dropVersion;
    private DropEffects _dropAllowed;
    private DropEffects _dropEffect;
    private Contents? _dropContents;
    private PendingDrop? _drop;
    private bool _isDropped;

    /// <remarks>
    ///  The server gives the messages of a drag only to the connection that made the window. XdndProxy would send them here, but GTK (4.22 too)
    ///  forgets the proxy with the second move. So they are taken as Xlib reads them, before the window's owner sees them.
    /// </remarks>
    internal IDisposable? AttachDrop(nint display, uint window, DropTarget target)
    {
        if (display == 0)
        {
            return null;
        }

        uint[] messages = [];
        bool attached = Invoke(() =>
        {
            if (!_targets.TryAdd(window, target))
            {
                return false;
            }

            messages = [Atom("XdndEnter"), Atom("XdndPosition"), Atom("XdndLeave"), Atom("XdndDrop")];
            SetProperty(window, "XdndAware", AtomAtom, XdndVersion);
            xcb_flush(_connection);
            return true;
        });
        if (!attached)
        {
            return null;
        }

        lock (s_readers)
        {
            s_messages = messages;
            s_receivers[window] = this;
            if (!s_readers.ContainsKey(display))
            {
                // There from the start: between the two calls the display may read an event on another thread.
                s_readers[display] = 0;
                s_readers[display] = XESetWireToEvent(display, ClientMessage, &ReadMessage);
            }
        }

        return new DragDropHost.Subscription(() =>
        {
            target.IsGone = true;
            s_receivers.TryRemove(window, out _);
            Invoke(() =>
            {
                _targets.Remove(window);
                return true;
            });
        });
    }

    // What Xlib would have called, for each display.
    private static readonly ConcurrentDictionary<nint, nint> s_readers = new();
    private static readonly ConcurrentDictionary<uint, X11Clipboard> s_receivers = new();
    private static uint[] s_messages = [];

    /// <summary>Called by Xlib, with its lock, for every client message it reads. Zero keeps the event from the program.</summary>
    [UnmanagedCallersOnly]
    private static int ReadMessage(nint display, nint e, uint* message)
    {
        // type and format, window, type, data
        if (Array.IndexOf(s_messages, message[2]) >= 0 && s_receivers.TryGetValue(message[1], out X11Clipboard? receiver))
        {
            (uint window, uint type) = (message[1], message[2]);
            uint[] data = new ReadOnlySpan<uint>(message + 3, 5).ToArray();
            receiver.Enqueue(() =>
            {
                fixed (uint* first = data)
                {
                    receiver.HandleDragMessage(window, receiver.Name(type), first);
                }
            });
            return 0;
        }

        return s_readers.TryGetValue(display, out nint next) && next != 0
            ? ((delegate* unmanaged<nint, nint, uint*, int>)next)(display, e, message)
            : 0;
    }

    private void Enqueue(Action action)
    {
        lock (_work)
        {
            _work.Enqueue(action);
        }

        byte wake = 1;
        write(_wakeWrite, &wake, 1);
    }

    private void HandleDragMessage(uint window, string message, uint* data)
    {
        switch (message)
        {
            case "XdndEnter":
                Entered(window, data);
                break;
            case "XdndPosition" when data[0] == _dropSource:
                Moved(window, data);
                break;
            case "XdndLeave" when data[0] == _dropSource && !_isDropped:
                ForgetDrop(isLeft: true);
                break;
            case "XdndDrop" when data[0] == _dropSource && !_isDropped:
                if (_drop is { } drop)
                {
                    _isDropped = true;
                    drop.Drop();
                }
                else
                {
                    FinishDrop(DropEffects.None);
                }

                break;
            case "XdndStatus" when data[0] == _dragTarget && _dragged is not null:
                (_isStatusDue, _isDragAccepted, _dragAction) = (false, (data[1] & 1) != 0, data[4]);
                break;
            case "XdndFinished" when _isDragDropped && data[0] == _dragTarget && _dragged is not null:
                // Before version 5 it says nothing more: the drop was taken as accepted. GLFW puts the length of what it read
                // where the specification has a flag, so any of it says taken.
                bool isTaken = _dragVersion < 5 || data[1] != 0;
                EndDrag(isTaken ? ToEffect(_dragVersion < 5 ? _dragAction : data[2]) : DropEffects.None);
                break;
        }
    }

    private void Entered(uint window, uint* data)
    {
        ForgetDrop(isLeft: true);
        uint[] types = (data[1] & 1) != 0 && ReadProperty(data[0], Atom("XdndTypeList"), delete: false, out _) is { } list
            ? MemoryMarshal.Cast<byte, uint>(list).ToArray()
            : [.. new[] { data[2], data[3], data[4] }.Where(static atom => atom != 0)];
        (_dropSource, _dropWindow, _dropVersion) = (data[0], window, data[1] >> 24);
        _dropContents = new Contents(this, ToTypes(types), isDragged: true);
        _dropAllowed = DropEffects.None;
        if (ReadProperty(data[0], Atom("XdndActionList"), delete: false, out _) is { } actions)
        {
            foreach (uint action in MemoryMarshal.Cast<byte, uint>(actions))
            {
                _dropAllowed |= ToEffect(action, unknown: DropEffects.None);
            }
        }
    }

    private void Moved(uint window, uint* data)
    {
        if (_isDropped)
        {
            return;
        }

        if (!_targets.TryGetValue(window, out DropTarget? target))
        {
            SendStatus(DropEffects.None);
            return;
        }

        // window, source window, x and y of the first
        void* reply = xcb_translate_coordinates_reply(
            _connection, xcb_translate_coordinates(_connection, _root, window, (short)(data[2] >> 16), (short)data[2]), null);
        (short x, short y) = reply is null ? ((short)0, (short)0) : (((short*)reply)[6], ((short*)reply)[7]);
        free(reply);
        DropEffects allowed = _dropAllowed | ToEffect(data[4]);
        if (_drop is not null)
        {
            _drop.Move(x, y, allowed);
            return;
        }

        PendingDrop? drop = null;
        drop = _drop = new PendingDrop(
            target, DragDropHost.Dragged ?? (IClipboardContents)_dropContents!, effect => OnThread(drop!, () => SendStatus(effect)),
            effect => OnThread(drop!, () => FinishDrop(effect)));
        drop.Enter(x, y, allowed);
    }

    // From the window's thread, which does not wait for it.
    private void OnThread(PendingDrop drop, Action action) => Enqueue(() =>
    {
        if (ReferenceEquals(drop, _drop))
        {
            action();
        }
    });

    private void SendStatus(DropEffects effect)
    {
        _dropEffect = effect;
        // 2: every move is wanted. No rectangle in which nothing changes.
        SendDrag(_dropSource, _dropSource, "XdndStatus", _dropWindow, (effect == DropEffects.None ? 0u : 1u) | 2, 0, 0, ToAction(effect));
    }

    private void FinishDrop(DropEffects effect)
    {
        SendDrag(_dropSource, _dropSource, "XdndFinished", _dropWindow, effect == DropEffects.None ? 0u : 1u, ToAction(effect), 0, 0);
        ForgetDrop(isLeft: false);
    }

    private void ForgetDrop(bool isLeft)
    {
        if (isLeft && !_isDropped)
        {
            _drop?.Leave();
        }

        (_drop, _dropContents, _dropSource, _isDropped) = (null, null, 0, false);
    }

    // ---- X11 ----

    private IEnumerable<uint> ToActions(DropEffects effects)
    {
        if ((effects & DropEffects.Copy) != 0 || (effects & (DropEffects.Move | DropEffects.Link)) == 0)
        {
            yield return Atom("XdndActionCopy");
        }

        if ((effects & DropEffects.Move) != 0)
        {
            yield return Atom("XdndActionMove");
        }

        if ((effects & DropEffects.Link) != 0)
        {
            yield return Atom("XdndActionLink");
        }
    }

    private uint ToAction(DropEffects effect) => effect == DropEffects.None ? 0 : ToActions(effect).First();

    private DropEffects ToEffect(uint action, DropEffects unknown = DropEffects.Copy) => action == 0 ? unknown : Name(action) switch
    {
        "XdndActionCopy" => DropEffects.Copy,
        "XdndActionMove" => DropEffects.Move,
        "XdndActionLink" => DropEffects.Link,
        _ => unknown,
    };

    private void SetProperty(uint window, string name, uint type, params ReadOnlySpan<uint> values)
    {
        fixed (uint* list = values)
        {
            xcb_change_property(_connection, 0, window, Atom(name), type, 32, (uint)values.Length, list);
        }
    }

    private void SendDrag(uint destination, uint window, string message, uint first, uint second, uint third, uint fourth) =>
        SendDrag(destination, window, message, _window, first, second, third, fourth);

    private void SendDrag(uint destination, uint window, string message, uint sender, uint first, uint second, uint third, uint fourth)
    {
        uint* e = stackalloc uint[8];
        *(byte*)e = ClientMessage;
        ((byte*)e)[1] = 32;
        ((ushort*)e)[1] = 0;
        (e[1], e[2], e[3], e[4], e[5], e[6], e[7]) = (window, Atom(message), sender, first, second, third, fourth);
        xcb_send_event(_connection, 0, destination, 0, e);
        xcb_flush(_connection);
    }

    private bool ReadPointer(out int x, out int y, out uint buttons)
    {
        // type, on this screen, sequence, length, root, child, x and y on the root, x and y in the window, mask
        void* reply = xcb_query_pointer_reply(_connection, xcb_query_pointer(_connection, _root), null);
        (x, y, buttons) = reply is null ? (0, 0, 0u) : (((short*)reply)[8], ((short*)reply)[9], ((ushort*)reply)[12] & AnyButton);
        free(reply);
        return reply is not null;
    }

    private bool IsEscapeDown()
    {
        byte* reply = (byte*)xcb_query_keymap_reply(_connection, xcb_query_keymap(_connection), null);
        bool isDown = reply is not null && (reply[8 + EscapeKey / 8] & (1 << (EscapeKey % 8))) != 0;
        free(reply);
        return isDown;
    }

    /// <summary>The innermost window under the pointer that takes drags, and the version it speaks.</summary>
    private uint FindTarget(int x, int y, out uint version)
    {
        version = 0;
        uint window = _root;
        for (int depth = 0; depth < 16; depth++)
        {
            uint* reply = (uint*)xcb_translate_coordinates_reply(
                _connection, xcb_translate_coordinates(_connection, _root, window, (short)x, (short)y), null);
            window = reply is null ? 0 : reply[2];
            free(reply);
            if (window == 0)
            {
                return 0;
            }

            if (ReadProperty(window, Atom("XdndAware"), delete: false, out _) is { Length: >= 4 } aware)
            {
                version = Math.Min(XdndVersion, MemoryMarshal.Read<uint>(aware));
                return version >= 3 ? window : 0;
            }
        }

        return 0;
    }

    private uint FindProxy(uint window) =>
        ReadProperty(window, Atom("XdndProxy"), delete: false, out _) is { Length: 4 } data && MemoryMarshal.Read<uint>(data) is not 0 and var proxy &&
        ReadProperty(proxy, Atom("XdndProxy"), delete: false, out _) is { Length: 4 } same && MemoryMarshal.Read<uint>(same) == proxy
            ? proxy
            : window;

#pragma warning disable IDE1006 // The names of the C functions.
    [DllImport(Xcb)] private static extern uint xcb_query_pointer(nint c, uint window);
    [DllImport(Xcb)] private static extern void* xcb_query_pointer_reply(nint c, uint cookie, void** error);
    [DllImport(Xcb)] private static extern uint xcb_query_keymap(nint c);
    [DllImport(Xcb)] private static extern void* xcb_query_keymap_reply(nint c, uint cookie, void** error);
    [DllImport(Xcb)] private static extern uint xcb_translate_coordinates(nint c, uint source, uint destination, short x, short y);
    [DllImport(Xcb)] private static extern void* xcb_translate_coordinates_reply(nint c, uint cookie, void** error);
    [DllImport("libX11.so.6")]
    private static extern nint XESetWireToEvent(nint display, int type, delegate* unmanaged<nint, nint, uint*, int> read);
#pragma warning restore IDE1006
}
