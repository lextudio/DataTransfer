using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace LeXtudio.UI.Hosting;

/// <summary>The clipboard of the windows on a Wayland connection that something else has opened, such as GLFW.</summary>
/// <remarks>
///  <para>
///   Wayland gives the clipboard to the client whose window has the keyboard, and a client is a connection. So this is a second user of the same connection:
///   with a seat, a data device and an event queue of its own, and a thread that serves the queue. The owner of the connection notices nothing,
///   and a busy window keeps nobody waiting.
///  </para>
///  <para>
///   A data device is also told of what is dragged over the windows; see the other part of this class. GNOME tells only the newest one of a client, so
///   what the connection's owner would do with a drop does not happen there.
///  </para>
/// </remarks>
internal sealed unsafe partial class WaylandClipboard : IClipboardBackend
{
    // Tells an own copy from what another program offers, also when it has no form for others.
    private const string Mark = "application/x-lextudio-clipboard;copy=";
    private const string GnomeFiles = "x-special/gnome-copied-files";

    // The other names under which programs ask for the same thing, the best first.
    private static readonly (string Type, string Mime)[] s_aliases =
    [
        ("UTF8_STRING", ClipboardFormats.Text), ("text/plain", ClipboardFormats.Text), ("TEXT", ClipboardFormats.Text),
        ("STRING", ClipboardFormats.Text), ("application/rtf", ClipboardFormats.Rtf), ("text/richtext", ClipboardFormats.Rtf),
        ("audio/x-wav", ClipboardFormats.Wave), (GnomeFiles, "text/uri-list"),
    ];

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(2);

    // Around the fields. The events come on the thread of the queue; it is never held while waiting for one.
    private readonly Lock _lock = new();
    private readonly nint _display;
    private readonly nint _queue;
    private readonly nint _wrapper;
    private readonly nint _self;
    private readonly nint _registry;
    private readonly Thread? _thread;
    private readonly Dictionary<nint, Offer> _offers = [];
    private readonly Dictionary<nint, ClipboardCopy> _sources = [];
    private readonly Dictionary<nint, ManualResetEventSlim> _answers = [];
    private nint _seat;
    private nint _manager;
    private uint _managerVersion;
    private nint _device;
    private nint _pointer;
    private nint _keyboard;
    private nint _touch;
    private bool _hasKeyboard;
    private uint _serial;
    private bool _isLost;
    private nint _selection;
    private nint _source;
    private Action? _changed;

    private WaylandClipboard(nint display)
    {
        _display = display;
        _self = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        _queue = wl_display_create_queue(display);
        // What is made with the wrapper belongs to the queue, and what is made with that, too.
        _wrapper = wl_proxy_create_wrapper(display);
        wl_proxy_set_queue(_wrapper, _queue);
        _registry = Create(_wrapper, DisplayGetRegistry, "wl_registry_interface", 1, 0);
        wl_proxy_add_listener(_registry, s_registryListener, _self);
        // Nobody else serves the queue yet. The first gives the globals, the second what the seat has.
        wl_display_roundtrip_queue(display, _queue);
        wl_display_roundtrip_queue(display, _queue);
        if (_seat == 0 || _manager == 0)
        {
            return;
        }

        _device = Create(_manager, ManagerGetDataDevice, "wl_data_device_interface", _managerVersion, 0, (ulong)_seat);
        wl_proxy_add_listener(_device, s_deviceListener, _self);
        // What is on the clipboard now.
        wl_display_roundtrip_queue(display, _queue);
        _thread = new Thread(Run) { IsBackground = true, Name = "Wayland clipboard" };
        _thread.Start();
    }

    /// <returns>Null when this compositor has no clipboard, or there is no libwayland.</returns>
    internal static WaylandClipboard? Create(nint display)
    {
        try
        {
            // One without a thread stays unused: the compositor has nothing to say to it.
            return new WaylandClipboard(display) is { _thread: not null } clipboard ? clipboard : null;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    // The compositor tells the program the user works with, and no other.
    public ClipboardFeatures Features =>
        ClipboardFeatures.ReadAnytime | ClipboardFeatures.ReportsChanges | ClipboardFeatures.MarksSensitive;

    public void Watch(Action? changed) => Volatile.Write(ref _changed, changed);

    /// <summary>False when the compositor refuses: only the program the user works with may copy.</summary>
    public bool TrySet(ClipboardCopy copy)
    {
        string mark = Mark + Guid.NewGuid().ToString("N");
        nint source;
        lock (_lock)
        {
            if (_isLost || !_hasKeyboard)
            {
                return false;
            }

            source = Create(_manager, ManagerCreateDataSource, "wl_data_source_interface", _managerVersion, 0);
            wl_proxy_add_listener(source, s_sourceListener, _self);
            _sources[source] = copy;
            foreach (string type in Offered(copy).Append(mark))
            {
                SendText(source, SourceOffer, type);
            }

            Send(_device, DeviceSetSelection, (ulong)source, _serial);
        }

        // It refuses without a word when another program has copied since the event of that serial. What it takes it offers to the window with
        // the keyboard, which is one of this connection.
        bool answered = Synchronize();
        lock (_lock)
        {
            if (answered && _offers.TryGetValue(_selection, out Offer? offer) && offer.Types.Contains(mark))
            {
                _source = source;
                return true;
            }

            DestroySource(source);
            return false;
        }
    }

    /// <summary>The answer comes from the compositor, not from another program: there is nothing to wait for.</summary>
    public ValueTask<bool> TrySetAsync(ClipboardCopy copy, CancellationToken cancellationToken) => new(TrySet(copy));

    /// <summary>False when the compositor has not told these windows what is on the clipboard.</summary>
    public bool TryGet(out IClipboardContents? contents)
    {
        // Word of what another program has just copied may be on its way.
        Synchronize();
        lock (_lock)
        {
            contents = _sources.TryGetValue(_source, out ClipboardCopy? own) ? own : null;
            if (_isLost || contents is not null)
            {
                return !_isLost;
            }

            contents = _offers.GetValueOrDefault(_selection)?.Contents;
            return contents is not null || _hasKeyboard;
        }
    }

    public void Flush()
    {
        ClipboardCopy? own;
        lock (_lock)
        {
            own = _sources.GetValueOrDefault(_source);
        }

        if (own is not null)
        {
            ClipboardHost.KeepText(own);
        }
    }

    // ---- The queue ----

    /// <summary>Waits until the compositor has read everything sent so far and its answers have been dealt with.</summary>
    private bool Synchronize()
    {
        using var answer = new ManualResetEventSlim();
        nint callback;
        lock (_lock)
        {
            if (_isLost)
            {
                return false;
            }

            callback = Create(_wrapper, DisplaySync, "wl_callback_interface", 1, 0);
            _answers[callback] = answer;
            wl_proxy_add_listener(callback, s_callbackListener, _self);
            wl_display_flush(_display);
        }

        bool answered = answer.Wait(s_patience);
        lock (_lock)
        {
            // Not after its answer has been dealt with.
            _answers.Remove(callback);
            return answered && !_isLost;
        }
    }

    private void Run()
    {
        var poll = new PollFd { Fd = wl_display_get_fd(_display), Events = PollIn };
        while (true)
        {
            while (wl_display_prepare_read_queue(_display, _queue) != 0)
            {
                if (wl_display_dispatch_queue_pending(_display, _queue) < 0)
                {
                    Lost();
                    return;
                }
            }

            wl_display_flush(_display);
            poll.Returned = 0;
            // Another thread that reads the connection waits for this one, which wakes when there is something to read.
            int ready = WaylandClipboard.poll(&poll, 1, -1);
            if (ready > 0 && (poll.Returned & PollIn) != 0)
            {
                wl_display_read_events(_display);
            }
            else
            {
                wl_display_cancel_read(_display);
            }

            if (wl_display_dispatch_queue_pending(_display, _queue) < 0 || (ready > 0 && (poll.Returned & PollIn) == 0))
            {
                Lost();
                return;
            }
        }
    }

    // The connection is gone, and the windows with it.
    private void Lost()
    {
        lock (_lock)
        {
            _isLost = true;
            EndDrag(_dragSource, DropEffects.None);
            foreach (ManualResetEventSlim answer in _answers.Values)
            {
                answer.Set();
            }

            _answers.Clear();
        }
    }

    // ---- Events ----

    private void Global(uint name, string type, uint version)
    {
        if (type == "wl_seat" && _seat == 0)
        {
            _seat = Bind(name, type, 1);
            wl_proxy_add_listener(_seat, s_seatListener, _self);
        }
        else if (type == "wl_data_device_manager" && _manager == 0)
        {
            // From 3 on nothing that is dragged counts as accepted before it is.
            _managerVersion = Math.Min(version, 3);
            _manager = Bind(name, type, _managerVersion);
        }
    }

    // The windows' owner has the same devices. Here they only say which event the user caused last.
    private void Capabilities(uint capabilities)
    {
        Update(ref _pointer, (capabilities & 1) != 0, SeatGetPointer, "wl_pointer_interface", s_pointerListener);
        Update(ref _keyboard, (capabilities & 2) != 0, SeatGetKeyboard, "wl_keyboard_interface", s_keyboardListener);
        Update(ref _touch, (capabilities & 4) != 0, SeatGetTouch, "wl_touch_interface", s_touchListener);
        _hasKeyboard &= _keyboard != 0;
    }

    private void Update(ref nint device, bool isThere, uint request, string type, nint listener)
    {
        if (isThere && device == 0)
        {
            device = Create(_seat, request, type, 1, 0);
            wl_proxy_add_listener(device, listener, _self);
        }
        else if (!isThere && device != 0)
        {
            wl_proxy_destroy(device);
            device = 0;
        }
    }

    private void SelectionChanged(nint offer)
    {
        if (_selection != offer)
        {
            DestroyOffer(_selection);
        }

        _selection = offer;
        if (Volatile.Read(ref _changed) is { } changed)
        {
            // Who hears of it may ask what is there, and the answer comes on this thread.
            ThreadPool.UnsafeQueueUserWorkItem(static changed => changed(), changed, preferLocal: false);
        }
    }

    private void DestroyOffer(nint offer)
    {
        if (_offers.Remove(offer))
        {
            Destroy(offer, OfferDestroy);
        }
    }

    private void DestroySource(nint source)
    {
        if (_sources.Remove(source))
        {
            Destroy(source, SourceDestroy);
            wl_display_flush(_display);
        }

        if (_source == source)
        {
            _source = 0;
        }
    }

    // What the compositor is to offer: every type under each of its names.
    private static IEnumerable<string> Offered(ClipboardCopy copy) =>
        copy.Types.Concat(s_aliases.Where(alias => copy.Data.ContainsKey(alias.Mime)).Select(static alias => alias.Type));

    private void Deliver(nint source, string name, int descriptor)
    {
        byte[] data = [];
        if (_sources.TryGetValue(source, out ClipboardCopy? copy))
        {
            data = copy.Read(Array.Find(s_aliases, alias => alias.Type == name).Mime ?? name) ?? [];
            if (name == GnomeFiles)
            {
                data = Encoding.UTF8.GetBytes("copy\n" + Encoding.UTF8.GetString(data).Replace("\r", string.Empty).TrimEnd('\n'));
            }
        }

        // The other program may take its time.
        Task.Run(() => WriteAll(descriptor, data, TimeSpan.FromSeconds(30)));
    }

    private sealed class Offer(WaylandClipboard owner, nint handle)
    {
        internal HashSet<string> Types { get; } = new(StringComparer.Ordinal);

        // Of a drag. Before version 3 everything is a copy.
        internal DropEffects Allowed { get; set; } = DropEffects.Copy;

        internal IClipboardContents Contents => field ??= new OfferContents(owner, handle, Types);
    }

    private sealed class OfferContents : IClipboardContents
    {
        private readonly WaylandClipboard _owner;
        private readonly nint _offer;
        // What the other program calls each type.
        private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);

        internal OfferContents(WaylandClipboard owner, nint offer, HashSet<string> types)
        {
            (_owner, _offer) = (owner, offer);
            foreach (string type in types)
            {
                _names[type] = type;
            }

            foreach ((string type, string mime) in s_aliases)
            {
                if (types.Contains(type))
                {
                    _names.TryAdd(mime, type);
                }
            }
        }

        public IReadOnlyCollection<string> Types => _names.Keys;

        // Asked for before anybody wants to read it, because the offer may end meanwhile.
        private readonly ConcurrentDictionary<string, int> _early = new(StringComparer.Ordinal);

        // What was read of a drag, which does not change: at the drop it may be too late to ask again.
        private readonly Dictionary<string, byte[]?> _read = new(StringComparer.Ordinal);
        private bool _isDragged;

        /// <summary>
        /// Files at once, because most drags from other programs carry them and their names cost little; everything else at the drop.
        /// </summary>
        internal void RequestEarly(bool isDropped)
        {
            _isDragged = true;
            // Once for each content, whatever number of names it has.
            foreach (string name in _names
                .Where(entry => isDropped || entry.Key == "text/uri-list")
                .Where(static entry => entry.Key != DragDropHost.Mark && !s_aliases.Any(alias => alias.Type == entry.Key))
                .Select(static entry => entry.Value).Distinct(StringComparer.Ordinal))
            {
                if (!_early.ContainsKey(name) && _owner.TryRequest(this, _offer, name, out int descriptor))
                {
                    _early[name] = descriptor;
                }
            }
        }

        internal void Close()
        {
            foreach (string name in _early.Keys)
            {
                if (_early.TryRemove(name, out int descriptor))
                {
                    close(descriptor);
                }
            }
        }

        public byte[]? Read(string type)
        {
            if (!_names.TryGetValue(type, out string? name))
            {
                return null;
            }

            if (!_isDragged)
            {
                return ReadOnce(name);
            }

            lock (_read)
            {
                if (!_read.TryGetValue(name, out byte[]? known) || known is null)
                {
                    _read[name] = known = ReadOnce(name);
                }

                return known;
            }
        }

        private byte[]? ReadOnce(string name)
        {
            if (!_early.TryRemove(name, out int descriptor) && !_owner.TryRequest(this, _offer, name, out descriptor))
            {
                return null;
            }

            byte[]? data = ReadToEnd(descriptor, s_patience);
            return data is not null && name == GnomeFiles
                // The first line says whether the files were copied or cut.
                ? Encoding.UTF8.GetBytes(string.Join('\n', Encoding.UTF8.GetString(data).Split('\n').Skip(1)))
                : data;
        }
    }

    private bool TryRequest(OfferContents contents, nint offer, string type, out int descriptor)
    {
        descriptor = -1;
        lock (_lock)
        {
            // An offer ends when something else is copied; the next one may get its address.
            if (_isLost || (_selection != offer && _drop?.Offer != offer) || !ReferenceEquals(_offers.GetValueOrDefault(offer)?.Contents, contents))
            {
                return false;
            }

            int* ends = stackalloc int[2];
            if (pipe2(ends, CloseOnExec) != 0)
            {
                return false;
            }

            SendText(offer, OfferReceive, type, (ulong)(uint)ends[1]);
            // The request carries a copy of the descriptor. With this one open the data would never end.
            wl_display_flush(_display);
            close(ends[1]);
            descriptor = ends[0];
            return true;
        }
    }

    // ---- Pipes ----

    /// <summary>Everything from the pipe, which it closes; null when the other side fell silent.</summary>
    private static byte[]? ReadToEnd(int descriptor, TimeSpan patience)
    {
        try
        {
            using var result = new MemoryStream();
            byte[] part = new byte[65536];
            while (Wait(descriptor, PollIn, patience))
            {
                nint count;
                fixed (byte* buffer = part)
                {
                    count = read(descriptor, buffer, (nuint)part.Length);
                }

                if (count == 0)
                {
                    return result.ToArray();
                }

                if (count > 0)
                {
                    result.Write(part, 0, (int)count);
                }
                else if (Marshal.GetLastPInvokeError() is not (Interrupted or Again))
                {
                    return null;
                }
            }

            return null;
        }
        finally
        {
            close(descriptor);
        }
    }

    /// <summary>Writes everything to the pipe and closes it. The reader may be slow, or go away.</summary>
    private static void WriteAll(int descriptor, byte[] data, TimeSpan patience)
    {
        try
        {
            int sent = 0;
            while (sent < data.Length && Wait(descriptor, PollOut, patience))
            {
                nint count;
                fixed (byte* buffer = data)
                {
                    // No more than a pipe takes at once when it is ready, so that a blocking one cannot hold the thread.
                    count = write(descriptor, buffer + sent, (nuint)Math.Min(data.Length - sent, 4096));
                }

                if (count > 0)
                {
                    sent += (int)count;
                }
                else if (Marshal.GetLastPInvokeError() is not (Interrupted or Again))
                {
                    return;
                }
            }
        }
        finally
        {
            close(descriptor);
        }
    }

    private static bool Wait(int descriptor, short events, TimeSpan patience)
    {
        while (true)
        {
            var wanted = new PollFd { Fd = descriptor, Events = events };
            int ready = poll(&wanted, 1, (int)patience.TotalMilliseconds);
            if (ready >= 0 || Marshal.GetLastPInvokeError() != Interrupted)
            {
                return ready > 0;
            }
        }
    }

    // ---- Requests ----

    private const uint DisplaySync = 0;
    private const uint DisplayGetRegistry = 1;
    private const uint RegistryBind = 0;
    private const uint SeatGetPointer = 0;
    private const uint SeatGetKeyboard = 1;
    private const uint SeatGetTouch = 2;
    private const uint ManagerCreateDataSource = 0;
    private const uint ManagerGetDataDevice = 1;
    private const uint SourceOffer = 0;
    private const uint SourceDestroy = 1;
    private const uint DeviceSetSelection = 1;
    private const uint SourceSetActions = 2;
    private const uint DeviceStartDrag = 0;
    private const uint OfferAccept = 0;
    private const uint OfferReceive = 1;
    private const uint OfferDestroy = 2;
    private const uint OfferFinish = 3;
    private const uint OfferSetActions = 4;

    private static nint Create(nint proxy, uint request, string type, uint version, params ReadOnlySpan<ulong> arguments)
    {
        // The library writes the new object into them, and constants lie in memory that cannot be written.
        ulong* values = stackalloc ulong[arguments.Length];
        arguments.CopyTo(new Span<ulong>(values, arguments.Length));
        return wl_proxy_marshal_array_flags(proxy, request, Interface(type), version, 0, values);
    }

    private static void Send(nint proxy, uint request, params ReadOnlySpan<ulong> arguments)
    {
        fixed (ulong* values = arguments)
        {
            wl_proxy_marshal_array_flags(proxy, request, 0, wl_proxy_get_version(proxy), 0, values);
        }
    }

    private static void SendText(nint proxy, uint request, string text, ulong second = 0)
    {
        nint value = Marshal.StringToCoTaskMemUTF8(text);
        Send(proxy, request, (ulong)value, second);
        Marshal.FreeCoTaskMem(value);
    }

    private static void Destroy(nint proxy, uint request) =>
        wl_proxy_marshal_array_flags(proxy, request, 0, wl_proxy_get_version(proxy), DestroyProxy, null);

    private nint Bind(uint name, string type, uint version)
    {
        nint text = Marshal.StringToCoTaskMemUTF8(type);
        nint proxy = Create(_registry, RegistryBind, type + "_interface", version, name, (ulong)text, version, 0);
        Marshal.FreeCoTaskMem(text);
        return proxy;
    }

    // ---- Listeners: a table of functions per interface, one for each event ----

    private static readonly nint s_registryListener = Table(
        (nint)(delegate* unmanaged<nint, nint, uint, nint, uint, void>)&OnGlobal, (nint)(delegate* unmanaged<nint, nint, uint, void>)&Ignore3);

    private static readonly nint s_callbackListener = Table((nint)(delegate* unmanaged<nint, nint, uint, void>)&OnDone);

    private static readonly nint s_seatListener = Table((nint)(delegate* unmanaged<nint, nint, uint, void>)&OnCapabilities);

    private static readonly nint s_pointerListener = Table(
        (nint)(delegate* unmanaged<nint, nint, uint, nint, int, int, void>)&OnPointerEnter,
        (nint)(delegate* unmanaged<nint, nint, uint, nint, void>)&Ignore4,
        (nint)(delegate* unmanaged<nint, nint, uint, int, int, void>)&Ignore5,
        (nint)(delegate* unmanaged<nint, nint, uint, uint, uint, uint, void>)&OnPointerButton,
        (nint)(delegate* unmanaged<nint, nint, uint, uint, int, void>)&IgnoreAxis);

    private static readonly nint s_keyboardListener = Table(
        (nint)(delegate* unmanaged<nint, nint, uint, int, uint, void>)&OnKeymap,
        (nint)(delegate* unmanaged<nint, nint, uint, nint, nint, void>)&OnKeyboardEnter,
        (nint)(delegate* unmanaged<nint, nint, uint, nint, void>)&OnKeyboardLeave,
        (nint)(delegate* unmanaged<nint, nint, uint, uint, uint, uint, void>)&OnButton,
        (nint)(delegate* unmanaged<nint, nint, uint, uint, uint, uint, uint, void>)&IgnoreModifiers);

    private static readonly nint s_touchListener = Table(
        (nint)(delegate* unmanaged<nint, nint, uint, uint, nint, int, int, int, void>)&OnTouchDown,
        (nint)(delegate* unmanaged<nint, nint, uint, uint, int, void>)&IgnoreAxis,
        (nint)(delegate* unmanaged<nint, nint, uint, int, int, int, void>)&IgnoreTouchMotion,
        (nint)(delegate* unmanaged<nint, nint, void>)&Ignore2,
        (nint)(delegate* unmanaged<nint, nint, void>)&Ignore2);

    private static readonly nint s_deviceListener = Table(
        (nint)(delegate* unmanaged<nint, nint, nint, void>)&OnDataOffer,
        (nint)(delegate* unmanaged<nint, nint, uint, nint, int, int, nint, void>)&OnDragEnter,
        (nint)(delegate* unmanaged<nint, nint, void>)&OnDragLeave,
        (nint)(delegate* unmanaged<nint, nint, uint, int, int, void>)&OnDragMotion,
        (nint)(delegate* unmanaged<nint, nint, void>)&OnDrop,
        (nint)(delegate* unmanaged<nint, nint, nint, void>)&OnSelection);

    private static readonly nint s_offerListener = Table(
        (nint)(delegate* unmanaged<nint, nint, nint, void>)&OnOfferedType,
        (nint)(delegate* unmanaged<nint, nint, uint, void>)&OnOfferedActions,
        (nint)(delegate* unmanaged<nint, nint, uint, void>)&Ignore3);

    private static readonly nint s_sourceListener = Table(
        (nint)(delegate* unmanaged<nint, nint, nint, void>)&IgnoreTarget,
        (nint)(delegate* unmanaged<nint, nint, nint, int, void>)&OnSend,
        (nint)(delegate* unmanaged<nint, nint, void>)&OnCancelled,
        (nint)(delegate* unmanaged<nint, nint, void>)&OnDragDropped,
        (nint)(delegate* unmanaged<nint, nint, void>)&OnDragFinished,
        (nint)(delegate* unmanaged<nint, nint, uint, void>)&OnDragAction);

    private static nint Table(params ReadOnlySpan<nint> functions)
    {
        nint* table = (nint*)NativeMemory.Alloc((nuint)functions.Length, (nuint)sizeof(nint));
        functions.CopyTo(new Span<nint>(table, functions.Length));
        return (nint)table;
    }

    private static WaylandClipboard Of(nint data) => (WaylandClipboard)GCHandle.FromIntPtr(data).Target!;

    [UnmanagedCallersOnly]
    private static void OnGlobal(nint data, nint registry, uint name, nint type, uint version) =>
        Of(data).Global(name, Marshal.PtrToStringUTF8(type)!, version);

    [UnmanagedCallersOnly]
    private static void OnDone(nint data, nint callback, uint time)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            wl_proxy_destroy(callback);
            if (owner._answers.Remove(callback, out ManualResetEventSlim? answer))
            {
                answer.Set();
            }
        }
    }

    [UnmanagedCallersOnly]
    private static void OnCapabilities(nint data, nint seat, uint capabilities)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner.Capabilities(capabilities);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnButton(nint data, nint device, uint serial, uint time, uint button, uint state) => Of(data).Remember(serial);

    [UnmanagedCallersOnly]
    private static void OnTouchDown(nint data, nint touch, uint serial, uint time, nint surface, int id, int x, int y) => Of(data).Remember(serial);

    [UnmanagedCallersOnly]
    private static void OnKeymap(nint data, nint keyboard, uint format, int descriptor, uint size) => close(descriptor);

    [UnmanagedCallersOnly]
    private static void OnKeyboardEnter(nint data, nint keyboard, uint serial, nint surface, nint keys)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner._hasKeyboard = true;
            owner._serial = serial;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnKeyboardLeave(nint data, nint keyboard, uint serial, nint surface)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner._hasKeyboard = false;
        }
    }

    private void Remember(uint serial)
    {
        lock (_lock)
        {
            _serial = serial;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDataOffer(nint data, nint device, nint offer)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner._offers[offer] = new Offer(owner, offer);
            wl_proxy_add_listener(offer, s_offerListener, data);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnOfferedType(nint data, nint offer, nint type)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner._offers.GetValueOrDefault(offer)?.Types.Add(Marshal.PtrToStringUTF8(type)!);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnSelection(nint data, nint device, nint offer)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner.SelectionChanged(offer);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnSend(nint data, nint source, nint type, int descriptor)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner.Deliver(source, Marshal.PtrToStringUTF8(type)!, descriptor);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnCancelled(nint data, nint source)
    {
        WaylandClipboard owner = Of(data);
        lock (owner._lock)
        {
            owner.DestroySource(source);
            // Also when it was dropped where nobody takes it.
            owner.EndDrag(source, DropEffects.None);
        }
    }

    [UnmanagedCallersOnly] private static void Ignore2(nint data, nint proxy) { }
    [UnmanagedCallersOnly] private static void Ignore3(nint data, nint proxy, uint a) { }
    [UnmanagedCallersOnly] private static void Ignore4(nint data, nint proxy, uint a, nint b) { }
    [UnmanagedCallersOnly] private static void Ignore5(nint data, nint proxy, uint a, int b, int c) { }
    [UnmanagedCallersOnly] private static void IgnoreAxis(nint data, nint proxy, uint a, uint b, int c) { }
    [UnmanagedCallersOnly] private static void IgnoreTarget(nint data, nint proxy, nint a) { }
    [UnmanagedCallersOnly] private static void IgnoreTouchMotion(nint data, nint proxy, uint a, int b, int c, int d) { }
    [UnmanagedCallersOnly] private static void IgnoreModifiers(nint data, nint proxy, uint a, uint b, uint c, uint d, uint e) { }

    // ---- libwayland-client and libc ----

    private const string Library = "libwayland-client.so.0";
    private const uint DestroyProxy = 1;
    private const int CloseOnExec = 0x80000;
    private const short PollIn = 1;
    private const short PollOut = 4;
    private const int Interrupted = 4;
    private const int Again = 11;

    private static nint s_library;

    // The descriptions of the core protocol are data in the library.
    private static nint Interface(string name)
    {
        if (s_library == 0)
        {
            s_library = NativeLibrary.Load(Library);
        }

        return NativeLibrary.GetExport(s_library, name);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Returned;
    }

    [DllImport(Library)] private static extern nint wl_display_create_queue(nint display);
    [DllImport(Library)] private static extern int wl_display_roundtrip_queue(nint display, nint queue);
    [DllImport(Library)] private static extern int wl_display_dispatch_queue_pending(nint display, nint queue);
    [DllImport(Library)] private static extern int wl_display_prepare_read_queue(nint display, nint queue);
    [DllImport(Library)] private static extern int wl_display_read_events(nint display);
    [DllImport(Library)] private static extern void wl_display_cancel_read(nint display);
    [DllImport(Library)] private static extern int wl_display_flush(nint display);
    [DllImport(Library)] private static extern int wl_display_get_fd(nint display);
    [DllImport(Library)] private static extern nint wl_proxy_create_wrapper(nint proxy);
    [DllImport(Library)] private static extern void wl_proxy_set_queue(nint proxy, nint queue);
    [DllImport(Library)] private static extern void wl_proxy_destroy(nint proxy);
    [DllImport(Library)] private static extern uint wl_proxy_get_version(nint proxy);
    [DllImport(Library)] private static extern int wl_proxy_add_listener(nint proxy, nint listener, nint data);
    // An argument is a union of eight bytes.
    [DllImport(Library)] private static extern nint wl_proxy_marshal_array_flags(
        nint proxy, uint request, nint type, uint version, uint flags, ulong* arguments);
    [DllImport("libc")] private static extern int pipe2(int* ends, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int poll(PollFd* descriptors, nuint count, int timeout);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int descriptor, void* buffer, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int descriptor, void* buffer, nuint count);
    [DllImport("libc")] private static extern int close(int descriptor);
}
