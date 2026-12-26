namespace LeXtudio.UI.Hosting;

/// <summary>What is on the clipboard, under the format names of Windows.</summary>
public abstract class ClipboardData
{
    /// <summary>The object given with a copy of this process; null for what another program copied.</summary>
    public virtual object? Source => null;

    /// <summary>The names of the formats.</summary>
    public abstract IReadOnlyList<string> Formats { get; }

    /// <summary>Reads one format.</summary>
    /// <returns>A string, a string array (files), or bytes (a PNG file for an image); null when there is none.</returns>
    /// <exception cref="ClipboardBusyException">Another program holds the clipboard.</exception>
    public abstract object? Read(string format);
}

/// <summary>One way to the clipboard of a system. The data is bytes under MIME types.</summary>
public interface IClipboardBackend
{
    /// <summary>Replaces the contents; an empty copy clears them.</summary>
    /// <returns>False when the system does not take it now.</returns>
    bool TrySet(ClipboardCopy copy);

    /// <summary>The same without blocking. A backend that belongs to a thread overrides this.</summary>
    ValueTask<bool> TrySetAsync(ClipboardCopy copy, CancellationToken cancellationToken) =>
        new(Task.Run(() => TrySet(copy), cancellationToken).WaitAsync(cancellationToken));

    /// <summary>Says what is there, without reading it.</summary>
    /// <param name="contents">
    /// The copy itself while it is still what the system holds, what another program offers (the same object while nothing
    /// changes), or null for nothing.
    /// </param>
    /// <returns>False when the system does not say.</returns>
    bool TryGet(out IClipboardContents? contents);

    /// <summary>What the system offers.</summary>
    ClipboardFeatures Features => ClipboardFeatures.None;

    /// <summary>Whether other programs get data of this type.</summary>
    bool CanTake(string type) => true;

    /// <summary>Calls <paramref name="changed"/> at each change, on any thread, until it is called again with null.</summary>
    void Watch(Action? changed)
    {
    }

    /// <summary>The process ends: the system, or a program that stays, is to keep what it can of the copy.</summary>
    void Flush()
    {
    }
}

/// <summary>What the clipboard of a system holds.</summary>
public interface IClipboardContents
{
    /// <summary>The MIME types.</summary>
    IReadOnlyCollection<string> Types { get; }

    /// <summary>Reads one type; null when it is not there, or not any more.</summary>
    /// <exception cref="ClipboardBusyException">Another program holds the clipboard.</exception>
    byte[]? Read(string type);

    /// <summary>The same without blocking. After a cancellation the answer of the other program is dropped.</summary>
    ValueTask<byte[]?> ReadAsync(string type, CancellationToken cancellationToken) =>
        new(Task.Run(() => Read(type), cancellationToken).WaitAsync(cancellationToken));
}

/// <summary>What this process copied, as it was at that moment.</summary>
/// <param name="source">Given back in this process while the copy is on the clipboard.</param>
/// <param name="data">The bytes under their MIME types.</param>
public sealed class ClipboardCopy(object? source, IReadOnlyDictionary<string, byte[]> data) : IClipboardContents
{
    /// <summary>The object the copy was made of.</summary>
    public object? Source => source;

    /// <summary>The bytes under their MIME types.</summary>
    public IReadOnlyDictionary<string, byte[]> Data => data;

    /// <summary>Whether it is to stay out of clipboard histories.</summary>
    public bool IsSensitive => data.ContainsKey(ClipboardFormats.Secret);

    /// <inheritdoc/>
    public IReadOnlyCollection<string> Types { get; } = [.. data.Keys];

    /// <inheritdoc/>
    public byte[]? Read(string type) => data.TryGetValue(type, out byte[]? value) ? value : null;

    /// <summary>A copy of data under the format names of Windows; see <see cref="ClipboardHost.Set(object?, IEnumerable{KeyValuePair{string, object}})"/>.</summary>
    public static ClipboardCopy Create(object? source, IEnumerable<KeyValuePair<string, object>> data) => ClipboardFormats.CreateCopy(source, data);
}
