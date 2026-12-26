using System.Runtime.Versioning;

namespace LeXtudio.UI.Hosting;

/// <summary>
/// The clipboard for a UI framework that puts its own one on top. The system says what is on it at every request; what this
/// process copied is given back as the object it was only while it is still there. Applications use <see cref="SystemClipboard"/>.
/// </summary>
public static class ClipboardHost
{
    private static readonly Lock s_lock = new();
    private static IClipboardBackend[]? s_systems;
    // What the system refused, or only a lesser way to it took, such as one for text: this process still has all of it.
    private static ClipboardCopy? s_ownOnly;
    // What the system held right after that. Anything else there later is newer than the copy.
    private static IClipboardContents? s_beforeAnother;
    private static IClipboardBackend? s_host;
    private static IClipboardBackend? s_waylandWindows;
    private static nint s_waylandDisplay;
    private static WaylandClipboard? s_waylandConnection;
    private static bool s_usesX11Windows;
    private static readonly Lock s_watchLock = new();
    private static readonly List<IClipboardBackend> s_watched = [];
    private static Action? s_changed;

    static ClipboardHost()
    {
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => Flush();
    }

    /// <summary>A clipboard in place of every other one, such as that of a platform this package does not know.</summary>
    public static void UseHost(IClipboardBackend clipboard) => Change(ref s_host, clipboard);

    /// <summary>The clipboard of the Wayland windows of a framework: Wayland gives it to a window, not to a program.</summary>
    public static void UseWayland(IClipboardBackend clipboard) => Change(ref s_waylandWindows, clipboard);

    /// <summary>
    /// The clipboard of the windows on a Wayland connection, with every format, for a framework that has no clipboard of its own for them, such as one on GLFW.
    /// On GNOME what is dragged onto these windows no longer reaches the owner of the connection; <see cref="DragDropHost.Attach"/> takes it.
    /// </summary>
    /// <param name="display">The <c>wl_display*</c>. The owner goes on to serve it, and keeps it open until the process ends.</param>
    /// <returns>False when the compositor has no clipboard.</returns>
    public static bool UseWaylandDisplay(nint display)
    {
        ArgumentOutOfRangeException.ThrowIfZero(display);
        lock (s_lock)
        {
            if (s_waylandDisplay == display)
            {
                return s_waylandConnection is not null;
            }

            s_waylandDisplay = display;
        }

        if (WaylandClipboard.Create(display) is not { } clipboard)
        {
            return false;
        }

        lock (s_lock)
        {
            s_waylandConnection = clipboard;
            s_systems = null;
        }

        lock (s_watchLock)
        {
            Watch();
        }

        return true;
    }

    internal static WaylandClipboard? WaylandConnection
    {
        get
        {
            lock (s_lock)
            {
                return s_usesX11Windows ? null : s_waylandConnection;
            }
        }
    }

    /// <summary>The windows of this process are X11's, also when the desktop is Wayland's. The clipboard of one needs a window of its own kind.</summary>
    public static void UseX11Windows()
    {
        lock (s_lock)
        {
            if (s_usesX11Windows)
            {
                return;
            }

            s_usesX11Windows = true;
            s_systems = null;
        }

        lock (s_watchLock)
        {
            Watch();
        }
    }

    /// <summary>
    /// For a page: what its paste event carries, which is the one way to read without a question to the user. It can be read without <c>await</c> until
    /// something else may be on the clipboard.
    /// </summary>
    /// <param name="text">Its <c>text/plain</c>.</param>
    /// <param name="html">Its <c>text/html</c>.</param>
    /// <param name="png">Its PNG file.</param>
    [SupportedOSPlatform("browser")]
    public static void SetFromPasteEvent(string? text, string? html, byte[]? png) => BrowserClipboard.Instance.Pasted(text, html, png);

    /// <summary>
    /// For a page, before a paste that no paste event starts, such as that of a menu: reads the clipboard, for which the browser may ask the user, so that it
    /// can then be read without <c>await</c>.
    /// </summary>
    /// <returns>False when the browser or the user refuses.</returns>
    [SupportedOSPlatform("browser")]
    public static Task<bool> ReadPageAsync() => BrowserClipboard.Instance.ReadAheadAsync();

    /// <summary>
    /// Copies. The data is a string, a string array (files) or bytes (a PNG file for an image) under the format names of Windows;
    /// anything else only comes back with <paramref name="source"/>, in this process.
    /// </summary>
    /// <returns>False when no system took it; this process still has it.</returns>
    public static bool Set(object? source, IEnumerable<KeyValuePair<string, object>> data) =>
        Set(ClipboardCopy.Create(source, data), Systems);

    internal static bool Set(ClipboardCopy copy) => Set(copy, Systems);

    internal static bool Set(ClipboardCopy copy, IReadOnlyList<IClipboardBackend> systems)
    {
        int taker = 0;
        while (taker < systems.Count && !systems[taker].TrySet(copy))
        {
            taker++;
        }

        Taken(copy, systems, taker);
        return taker < systems.Count;
    }

    internal static async ValueTask<bool> SetAsync(ClipboardCopy copy, CancellationToken cancellationToken)
    {
        IReadOnlyList<IClipboardBackend> systems = Systems;
        int taker = 0;
        while (taker < systems.Count && !await systems[taker].TrySetAsync(copy, cancellationToken).ConfigureAwait(false))
        {
            taker++;
        }

        Taken(copy, systems, taker);
        return taker < systems.Count;
    }

    private static void Taken(ClipboardCopy copy, IReadOnlyList<IClipboardBackend> systems, int taker)
    {
        bool isWhole = taker == 0 && systems.Count > 0;
        IClipboardContents? held = null;
        if (!isWhole)
        {
            TryGet(systems, out held);
        }

        lock (s_lock)
        {
            s_ownOnly = isWhole ? null : copy;
            s_beforeAnother = held;
        }

        if (taker >= systems.Count)
        {
            // No system has word of this copy.
            NotifyChanged();
        }
    }

    /// <summary>Takes everything off the clipboard.</summary>
    public static void Clear() => Set(source: null, []);

    /// <returns>Null when nothing is on the clipboard.</returns>
    public static ClipboardData? Get() => Get(Systems);

    internal static ClipboardData? Get(IReadOnlyList<IClipboardBackend> systems) => WrapOrNull(GetContents(systems));

    internal static IClipboardContents? GetContents() => GetContents(Systems);

    private static IClipboardContents? GetContents(IReadOnlyList<IClipboardBackend> systems)
    {
        bool known = TryGet(systems, out IClipboardContents? contents);
        lock (s_lock)
        {
            if (s_ownOnly is { } own)
            {
                if (!known || contents is null || ReferenceEquals(contents, s_beforeAnother))
                {
                    return own;
                }

                s_ownOnly = null;
                s_beforeAnother = null;
            }
        }

        return contents;
    }

    private static bool TryGet(IReadOnlyList<IClipboardBackend> systems, out IClipboardContents? contents)
    {
        foreach (IClipboardBackend system in systems)
        {
            if (system.TryGet(out contents))
            {
                return true;
            }
        }

        contents = null;
        return false;
    }

    /// <summary>Hands what this process copied to one that stays. Happens by itself when the process ends.</summary>
    public static void Flush()
    {
        foreach (IClipboardBackend system in s_systems ?? [])
        {
            system.Flush();
        }
    }

    /// <summary>
    /// For <see cref="IClipboardBackend.Flush"/> of a backend whose copy ends with the process: gives the text to a program of the desktop that
    /// serves it afterwards. A secret ends with the process.
    /// </summary>
    public static void KeepText(ClipboardCopy copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (OperatingSystem.IsLinux() && !copy.IsSensitive && copy.Data.ContainsKey(ClipboardFormats.Text) &&
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            WaylandTools.Clipboard.TrySet(copy);
        }
    }

    private static ClipboardData? WrapOrNull(IClipboardContents? contents) => contents switch
    {
        null or ClipboardCopy { Source: null, Data.Count: 0 } => null,
        _ => Wrap(contents),
    };

    internal static ClipboardData Wrap(IClipboardContents contents) => new ClipboardFormats.Contents(contents);

    internal static ClipboardFeatures Features => Systems is [var first, ..] ? first.Features : ClipboardFeatures.None;

    internal static bool CanTake(string type) => Systems is [var first, ..] && first.CanTake(type);

    /// <summary>The contents changed. Raised on any thread, only while somebody listens.</summary>
    internal static event Action Changed
    {
        add
        {
            lock (s_watchLock)
            {
                s_changed += value;
                Watch();
            }
        }
        remove
        {
            lock (s_watchLock)
            {
                s_changed -= value;
                Watch();
            }
        }
    }

    /// <summary>For a host whose system tells it of a change in a way of its own.</summary>
    public static void NotifyChanged() => Volatile.Read(ref s_changed)?.Invoke();

    // Watches the present systems while somebody listens, and no others.
    private static void Watch()
    {
        IClipboardBackend[] wanted = s_changed is null ? [] : Systems;
        foreach (IClipboardBackend old in s_watched.Except(wanted).ToArray())
        {
            old.Watch(null);
            s_watched.Remove(old);
        }

        foreach (IClipboardBackend added in wanted.Except(s_watched).ToArray())
        {
            s_watched.Add(added);
            added.Watch(NotifyChanged);
        }
    }

    private static IClipboardBackend[] Systems
    {
        get
        {
            lock (s_lock)
            {
                return s_systems ??= [.. Create()];
            }
        }
    }

    private static IEnumerable<IClipboardBackend> Create()
    {
        if (s_host is { } host)
        {
            yield return host;
            yield break;
        }

        if (OperatingSystem.IsWindows())
        {
            yield return WindowsClipboard.Instance;
            yield break;
        }

        if (OperatingSystem.IsBrowser())
        {
            yield return BrowserClipboard.Instance;
            yield break;
        }

        if (OperatingSystem.IsIOS() && !OperatingSystem.IsTvOS())
        {
            yield return IosClipboard.Instance;
            yield break;
        }

#if ANDROID
        yield return AndroidClipboard.Instance;
        yield break;
#endif

#pragma warning disable CS0162 // On Android the rest is out of reach.
        if (OperatingSystem.IsMacOS())
        {
            yield return MacOsClipboard.Instance;
            yield break;
        }

        if (OperatingSystem.IsLinux())
        {
            if (UsesX11)
            {
                yield return X11Clipboard.Instance;
            }
            else
            {
                if (s_waylandWindows is { } wayland)
                {
                    yield return wayland;
                }

                if (s_waylandConnection is { } connection)
                {
                    yield return connection;
                }

                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                {
                    yield return WaylandTools.Clipboard;
                }
            }
        }
#pragma warning restore CS0162
    }

    internal static bool UsesX11 =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
        (s_usesX11Windows || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")));

    private static void Change(ref IClipboardBackend? place, IClipboardBackend clipboard)
    {
        lock (s_lock)
        {
            place = clipboard;
            s_systems = null;
        }

        lock (s_watchLock)
        {
            Watch();
        }
    }
}
