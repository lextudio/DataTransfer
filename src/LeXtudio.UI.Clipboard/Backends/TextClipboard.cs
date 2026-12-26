namespace LeXtudio.UI.Hosting;

/// <summary>A clipboard that holds text alone, such as GLFW's.</summary>
/// <param name="read">Gives the text, or null.</param>
/// <param name="write">Replaces the text.</param>
/// <param name="isUnavailable">Whether an exception of these two means that there is no such clipboard here.</param>
public sealed class TextClipboard(Func<string?> read, Action<string> write, Func<Exception, bool> isUnavailable) : IClipboardBackend
{
    private ClipboardCopy? _copy;
    private string _written = string.Empty;
    private ClipboardCopy? _other;

    /// <inheritdoc/>
    public bool CanTake(string type) => type == ClipboardFormats.Text;

    /// <inheritdoc/>
    public bool TrySet(ClipboardCopy copy)
    {
        string text = ClipboardFormats.DecodeText(copy.Read(ClipboardFormats.Text)) ?? string.Empty;
        try
        {
            // Also without text: what was there before is replaced.
            write(text);
        }
        catch (Exception exception) when (isUnavailable(exception))
        {
            return false;
        }

        (_copy, _written) = (copy, text);
        return true;
    }

    /// <inheritdoc/>
    public bool TryGet(out IClipboardContents? contents)
    {
        contents = null;
        string text;
        try
        {
            text = read() ?? string.Empty;
        }
        catch (Exception exception) when (isUnavailable(exception))
        {
            contents = _copy;
            return _copy is not null;
        }

        if (_copy is not null && string.Equals(text, _written, StringComparison.Ordinal))
        {
            contents = _copy;
        }
        else if (text.Length > 0)
        {
            // The same object while nothing changes.
            if (_other is null || ClipboardFormats.DecodeText(_other.Read(ClipboardFormats.Text)) != text)
            {
                _other = new ClipboardCopy(null, new Dictionary<string, byte[]>
                {
                    [ClipboardFormats.Text] = ClipboardFormats.EncodeText(text),
                });
            }

            contents = _other;
        }

        return true;
    }
}
