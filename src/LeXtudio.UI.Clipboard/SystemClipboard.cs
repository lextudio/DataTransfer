using System.Runtime.InteropServices;
using LeXtudio.UI.Hosting;

namespace LeXtudio.UI;

/// <summary>What the clipboard of this system can do.</summary>
[Flags]
public enum ClipboardFeatures
{
    /// <summary>Nothing beyond copying and pasting.</summary>
    None = 0,

    /// <summary>It can be read without the user pasting, and without a question of the system.</summary>
    ReadAnytime = 1,

    /// <summary><see cref="SystemClipboard.Changed"/> also comes while another program is in front.</summary>
    ChangesWhileInactive = 2,

    /// <summary>The system, or programs for it, have a mark for secrets; see <see cref="ClipboardContent.IsSensitive"/>.</summary>
    MarksSensitive = 4,

    /// <summary><see cref="SystemClipboard.Changed"/> comes at all. Without it, look at <see cref="SystemClipboard.Current"/> when it matters.</summary>
    ReportsChanges = 8,
}

/// <summary>Another program holds the clipboard and does not let go. Try again later.</summary>
public sealed class ClipboardBusyException : ExternalException
{
    /// <summary>Creates the exception.</summary>
    public ClipboardBusyException() : base("Another program is using the clipboard.")
    {
    }
}

/// <summary>The clipboard of the system, without blocking the caller.</summary>
/// <remarks>
/// Do not wait for a task with <c>Result</c> or <c>Wait</c> on the thread of a window: the program that copied may be this one, and may need
/// that thread to answer.
/// </remarks>
public static class SystemClipboard
{
    private static readonly SemaphoreSlim s_writes = new(1, 1);
    private static readonly Lock s_lock = new();
    private static readonly List<(EventHandler Handler, SynchronizationContext? Context)> s_handlers = [];

    /// <summary>What is on the clipboard now. Tells the formats and reads no contents.</summary>
    public static ClipboardSnapshot Current => new(ClipboardHost.GetContents());

    /// <summary>What the clipboard of this system can do.</summary>
    public static ClipboardFeatures Features => ClipboardHost.Features;

    /// <summary>Whether other programs can get this format from this one here.</summary>
    /// <param name="format">A name from <see cref="ClipboardFormat"/>, or one of a program's own.</param>
    public static bool CanShare(string format)
    {
        ArgumentException.ThrowIfNullOrEmpty(format);
        return ClipboardHost.CanTake(ClipboardFormats.ToType(format) ?? ClipboardFormats.OwnBytes + Uri.EscapeDataString(format));
    }

    /// <summary>The contents changed, by this program or another one. Nothing listens or polls before the first handler.</summary>
    /// <remarks>
    /// A handler runs on the <see cref="SynchronizationContext"/> it was added on, else on a thread of the pool. The event is static, so
    /// what adds a handler must remove it to be collected.
    /// </remarks>
    public static event EventHandler? Changed
    {
        add
        {
            if (value is null)
            {
                return;
            }

            bool isFirst;
            lock (s_lock)
            {
                isFirst = s_handlers.Count == 0;
                s_handlers.Add((value, SynchronizationContext.Current));
            }

            if (isFirst)
            {
                ClipboardHost.Changed += OnChanged;
            }
        }
        remove
        {
            bool wasLast;
            lock (s_lock)
            {
                int index = s_handlers.FindLastIndex(entry => entry.Handler == value);
                if (index < 0)
                {
                    return;
                }

                s_handlers.RemoveAt(index);
                wasLast = s_handlers.Count == 0;
            }

            if (wasLast)
            {
                ClipboardHost.Changed -= OnChanged;
            }
        }
    }

    /// <summary>Replaces what is on the clipboard.</summary>
    /// <returns>True when the system took it; false when it refused, and only this process can paste it.</returns>
    /// <remarks>After a cancellation the contents may or may not have been replaced.</remarks>
    public static ValueTask<bool> SetAsync(ClipboardContent content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return SetAsync(content.ToCopy(), cancellationToken);
    }

    /// <summary>Replaces what is on the clipboard with text.</summary>
    /// <returns>True when the system took it; false when it refused, and only this process can paste it.</returns>
    public static ValueTask<bool> SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SetAsync(new ClipboardContent { Text = text }, cancellationToken);
    }

    /// <summary>Takes everything off the clipboard.</summary>
    /// <returns>False when the system refused.</returns>
    public static ValueTask<bool> ClearAsync(CancellationToken cancellationToken = default) => SetAsync(new ClipboardContent(), cancellationToken);

    // One after another: the last call wins.
    private static async ValueTask<bool> SetAsync(ClipboardCopy copy, CancellationToken cancellationToken)
    {
        await s_writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ClipboardHost.SetAsync(copy, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            s_writes.Release();
        }
    }

    // Never on the thread that brings the news: a handler asks the clipboard, which may need that thread.
    private static void OnChanged()
    {
        (EventHandler Handler, SynchronizationContext? Context)[] handlers;
        lock (s_lock)
        {
            handlers = [.. s_handlers];
        }

        foreach ((EventHandler handler, SynchronizationContext? context) in handlers)
        {
            if (context is not null)
            {
                context.Post(static state => ((EventHandler)state!)(null, EventArgs.Empty), handler);
            }
            else
            {
                ThreadPool.QueueUserWorkItem(static state => state(null, EventArgs.Empty), handler, preferLocal: false);
            }
        }
    }
}

/// <summary>What was on the clipboard at one moment.</summary>
/// <remarks>
/// Reading gives null when the format is not there, or when something else has been copied since, and throws
/// <see cref="ClipboardBusyException"/> when another program holds the clipboard, which happens on Windows.
/// </remarks>
public sealed class ClipboardSnapshot
{
    private readonly IClipboardContents? _contents;
    private readonly ClipboardData? _data;

    internal ClipboardSnapshot(IClipboardContents? contents)
    {
        _contents = contents;
        _data = contents is null ? null : new ClipboardFormats.Contents(contents);
    }

    /// <summary>The names of the formats, as in <see cref="ClipboardFormat"/>.</summary>
    public IReadOnlyList<string> Formats => _data?.Formats ?? [];

    /// <summary>Whether a format is there.</summary>
    public bool Contains(string format) =>
        Formats.Contains(format, StringComparer.Ordinal) || (ClipboardFormats.IsImage(format) && Formats.Any(ClipboardFormats.IsImage));

    /// <summary>False once the clipboard holds something else.</summary>
    public bool IsCurrent => ReferenceEquals(ClipboardHost.GetContents(), _contents);

    /// <summary>Reads the text.</summary>
    public async ValueTask<string?> GetTextAsync(CancellationToken cancellationToken = default) =>
        ClipboardFormats.DecodeText(await ReadAsync(ClipboardFormats.Text, cancellationToken).ConfigureAwait(false));

    /// <summary>Reads the HTML, without the header that it has on Windows.</summary>
    public async ValueTask<string?> GetHtmlAsync(CancellationToken cancellationToken = default) =>
        ClipboardFormats.DecodeText(await ReadAsync(ClipboardFormats.Html, cancellationToken).ConfigureAwait(false));

    /// <summary>Reads the paths of copied files.</summary>
    public async ValueTask<IReadOnlyList<string>?> GetFilesAsync(CancellationToken cancellationToken = default) =>
        ClipboardFormats.DecodeFiles(await ReadAsync(ClipboardFormats.Files, cancellationToken).ConfigureAwait(false)) is { Length: > 0 } files
            ? files : null;

    /// <summary>Reads a format as bytes: a PNG file for an image, UTF-8 for text, else what the program that copied put there.</summary>
    public async ValueTask<byte[]?> GetBytesAsync(string format, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(format);
        if (ClipboardFormats.ToType(format) is { } type)
        {
            return await ReadAsync(type, cancellationToken).ConfigureAwait(false);
        }

        string name = Uri.EscapeDataString(format);
        return await ReadAsync(ClipboardFormats.OwnBytes + name, cancellationToken).ConfigureAwait(false) ??
            await ReadAsync(ClipboardFormats.OwnText + name, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<byte[]?> ReadAsync(string type, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_contents is null || !_contents.Types.Contains(type))
        {
            return null;
        }

        // A copy of this process has all of its data for good; the others notice a change themselves.
        return _contents is ClipboardCopy && !IsCurrent ? null : await _contents.ReadAsync(type, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>One thing to copy, in as many forms as the program has.</summary>
public sealed class ClipboardContent
{
    /// <summary>The text.</summary>
    public string? Text { get; init; }

    /// <summary>The same as HTML: the markup alone, or with the header that it has on Windows.</summary>
    public string? Html { get; init; }

    /// <summary>The full paths of files.</summary>
    public IReadOnlyList<string>? Files { get; init; }

    /// <summary>An image, as a PNG file.</summary>
    public byte[]? Png { get; init; }

    /// <summary>Other formats: those of <see cref="ClipboardFormat"/>, or a program's own under any name.</summary>
    public IDictionary<string, byte[]> Data { get; } = new Dictionary<string, byte[]>(StringComparer.Ordinal);

    /// <summary>
    /// Asks the system to keep it out of the clipboard history and off other devices, as far as the system has a way to ask.
    /// A program that watches the clipboard may not care.
    /// </summary>
    public bool IsSensitive { get; init; }

    internal ClipboardCopy ToCopy()
    {
        var types = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (Text is not null)
        {
            types[ClipboardFormats.Text] = ClipboardFormats.EncodeText(Text);
        }

        if (Html is not null)
        {
            types[ClipboardFormats.Html] = ClipboardFormats.EncodeText(ClipboardFormats.HtmlFromWindows(Html));
        }

        if (Files is not null && ClipboardFormats.EncodeFiles(Files) is { Length: > 0 } files)
        {
            types[ClipboardFormats.Files] = files;
        }

        if (Png is not null)
        {
            types[ClipboardFormats.Png] = [.. Png];
        }

        foreach ((string format, byte[] data) in Data)
        {
            string type = ClipboardFormats.ToType(format) ?? ClipboardFormats.OwnBytes + Uri.EscapeDataString(format);
            types.TryAdd(type, type == ClipboardFormats.Html
                ? ClipboardFormats.EncodeText(ClipboardFormats.HtmlFromWindows(ClipboardFormats.DecodeText(data)!)) : [.. data]);
        }

        if (IsSensitive && types.Count > 0)
        {
            types[ClipboardFormats.Secret] = ClipboardFormats.SecretValue.ToArray();
        }

        return new ClipboardCopy(null, types);
    }
}

/// <summary>The names of the common formats: those of Windows, as in the <c>DataFormats</c> classes of WPF and Windows Forms.</summary>
public static class ClipboardFormat
{
    /// <summary>Text.</summary>
    public const string Text = "UnicodeText";

    /// <summary>HTML.</summary>
    public const string Html = "HTML Format";

    /// <summary>Rich Text Format.</summary>
    public const string Rtf = "Rich Text Format";

    /// <summary>Comma-separated values.</summary>
    public const string Csv = "CSV";

    /// <summary>Paths of files.</summary>
    public const string Files = "FileDrop";

    /// <summary>An image.</summary>
    public const string Image = "Bitmap";

    /// <summary>Sound, as a WAV file.</summary>
    public const string Audio = "WaveAudio";
}
