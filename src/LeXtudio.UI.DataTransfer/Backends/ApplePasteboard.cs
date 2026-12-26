using System.Text;
using static LeXtudio.UI.Hosting.ObjectiveC;

namespace LeXtudio.UI.Hosting;

/// <summary>What the pasteboards of macOS and iOS share. The change count says whether what this process copied is still there.</summary>
internal abstract class ApplePasteboard : IClipboardBackend
{
    // The names of a program's own formats must be made of the letters a uniform type identifier may have.
    private const string OwnType = "org.openavalon.format.";
    // An agreement of clipboard managers, not Apple's: http://nspasteboard.org/
    protected const string Concealed = "org.nspasteboard.ConcealedType";
    private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(500);

    private static readonly (string Mime, string Type)[] s_types =
    [
        (ClipboardFormats.Text, "public.utf8-plain-text"),
        (ClipboardFormats.Html, "public.html"),
        (ClipboardFormats.Rtf, "public.rtf"),
        (ClipboardFormats.Csv, "public.comma-separated-values-text"),
        (ClipboardFormats.Png, "public.png"),
        (ClipboardFormats.Wave, "com.microsoft.waveform-audio"),
    ];

    private readonly Lock _lock = new();
    private ClipboardCopy? _copy;
    private nint _copyCount;
    private Contents? _contents;
    private Timer? _timer;
    private nint _seenCount;

    public abstract ClipboardFeatures Features { get; }

    /// <summary>Zero when there is none. Called with a pool, like the others.</summary>
    protected abstract nint Pasteboard { get; }

    /// <returns>The change count afterwards.</returns>
    protected abstract nint Write(nint pasteboard, ClipboardCopy copy);

    protected abstract void ReadTypes(nint pasteboard, HashSet<string> types);

    protected abstract byte[]? Read(nint pasteboard, string mime);

    /// <summary>The system tells nobody what other programs copy; only the count can be compared.</summary>
    public void Watch(Action? changed)
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            if (changed is null)
            {
                return;
            }

            _seenCount = ChangeCount;
            _timer = new Timer(
                _ =>
                {
                    nint count = ChangeCount;
                    if (Interlocked.Exchange(ref _seenCount, count) != count)
                    {
                        changed();
                    }
                }, null, s_interval, s_interval);
        }
    }

    private nint ChangeCount
    {
        get
        {
            using var pool = new Pool();
            return Send(Pasteboard, "changeCount");
        }
    }

    public bool TrySet(ClipboardCopy copy)
    {
        using var pool = new Pool();
        if (Pasteboard is not (not 0 and nint pasteboard))
        {
            return false;
        }

        lock (_lock)
        {
            _copyCount = Write(pasteboard, copy);
            (_copy, _contents) = (copy, null);
        }

        return true;
    }

    public bool TryGet(out IClipboardContents? contents)
    {
        contents = null;
        using var pool = new Pool();
        if (Pasteboard is not (not 0 and nint pasteboard))
        {
            return false;
        }

        nint count = Send(pasteboard, "changeCount");
        lock (_lock)
        {
            if (_copy is not null && _copyCount == count)
            {
                contents = _copy;
                return true;
            }

            _copy = null;
            if (_contents?.Count != count)
            {
                var types = new HashSet<string>(StringComparer.Ordinal);
                ReadTypes(pasteboard, types);
                _contents = new Contents(this, count, types);
            }

            contents = _contents.Types.Count > 0 ? _contents : null;
            return true;
        }
    }

    private byte[]? Read(string mime, nint count)
    {
        // Not under the lock: the system may ask the user meanwhile.
        using var pool = new Pool();
        nint pasteboard = Pasteboard;
        // What was copied since is not what was asked about.
        return Send(pasteboard, "changeCount") == count ? Read(pasteboard, mime) : null;
    }

    protected static string? ToMime(string type)
    {
        if (type == Concealed)
        {
            return ClipboardFormats.Secret;
        }

        if (type.StartsWith(OwnType, StringComparison.Ordinal))
        {
            try
            {
                return Encoding.UTF8.GetString(Convert.FromHexString(type[OwnType.Length..]));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        return s_types.FirstOrDefault(known => known.Type == type).Mime;
    }

    protected static string? ToType(string mime) =>
        s_types.FirstOrDefault(known => known.Mime == mime).Type ??
        (mime.StartsWith("application/x-openavalon-", StringComparison.Ordinal)
            ? OwnType + Convert.ToHexString(Encoding.UTF8.GetBytes(mime)).ToLowerInvariant()
            : null);

    private sealed class Contents(ApplePasteboard owner, nint count, HashSet<string> types) : IClipboardContents
    {
        internal nint Count => count;

        public IReadOnlyCollection<string> Types => types;

        public byte[]? Read(string type) => types.Contains(type) ? owner.Read(type, count) : null;
    }
}
