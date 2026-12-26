using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace LeXtudio.UI.Hosting;

/// <summary>
/// The clipboard of a web page. The browser lets a page write only while the user does something, may ask before it lets the page read, and
/// says nothing of what is there until then: the contents name every type that a page can read, and reading gives null for what is not there.
/// </summary>
/// <remarks>
/// Reading never blocks, because a page has no way to wait: without <c>await</c> only this program's own copy can be read, and what
/// <see cref="Pasted"/> or <see cref="ReadAheadAsync"/> has brought.
/// </remarks>
[SupportedOSPlatform("browser")]
internal sealed partial class BrowserClipboard : IClipboardBackend
{
    private const string Module = "LeXtudio.UI.DataTransfer";
    // After the page has lost the focus, or something of it was copied by the browser, the clipboard may hold anything.
    private const string Source =
        """
        let changes = 0;
        const count = () => { changes++; };
        globalThis.addEventListener('blur', count);
        globalThis.document?.addEventListener('copy', count);
        globalThis.document?.addEventListener('cut', count);
        export const changeCount = () => changes;
        export async function write(text, html, png) {
          const clipboard = globalThis.navigator?.clipboard;
          try {
            if ((html === null && png === null) || !clipboard.write || !globalThis.ClipboardItem) {
              await clipboard.writeText(text ?? '');
              return true;
            }
            const types = {};
            const add = (type, data) => { if (data !== null) types[type] = new Blob([data], { type }); };
            add('text/plain', text);
            add('text/html', html);
            add('image/png', png);
            await clipboard.write([new ClipboardItem(types)]);
            return true;
          } catch { return false; }
        }
        export async function read() {
          const clipboard = globalThis.navigator?.clipboard;
          const result = {};
          try {
            if (!clipboard.read) {
              result.text = await clipboard.readText();
              return result;
            }
            for (const item of await clipboard.read()) {
              const get = async type => item.types.includes(type) ? await item.getType(type) : null;
              const text = await get('text/plain'), html = await get('text/html'), png = await get('image/png');
              if (text) result.text ??= await text.text();
              if (html) result.html ??= await html.text();
              if (png) result.png ??= new Uint8Array(await png.arrayBuffer());
            }
            return result;
          } catch { return null; }
        }
        """;

    private static Task<JSObject>? s_module;

    private ClipboardCopy? _copy;
    private int _copyCount;
    // The copy that was begun last. An earlier one may be finished after it.
    private ClipboardCopy? _newest;
    private IClipboardContents? _contents;
    private int _contentsCount;

    internal static BrowserClipboard Instance { get; } = new();

    private BrowserClipboard() => Load();

    public bool CanTake(string type) => type is ClipboardFormats.Text or ClipboardFormats.Html or ClipboardFormats.Png;

    private static Task Load() => s_module ??= JSHost.ImportAsync(Module, "data:text/javascript," + Uri.EscapeDataString(Source));

    private static bool IsLoaded => Load().IsCompletedSuccessfully;

    public bool TrySet(ClipboardCopy copy)
    {
        // The answer of the browser comes too late for the caller, who may read it back at once.
        (_copy, _copyCount) = (copy, Count);
        _ = TrySetAsync(copy, CancellationToken.None).AsTask();
        return true;
    }

    public async ValueTask<bool> TrySetAsync(ClipboardCopy copy, CancellationToken cancellationToken)
    {
        _newest = copy;
        try
        {
            if (!IsLoaded)
            {
                await Load().WaitAsync(cancellationToken);
            }
        }
        catch (JSException)
        {
            // The rules of the page forbid the script.
            return false;
        }

        Task<bool> writing = Write(
            ClipboardFormats.DecodeText(copy.Read(ClipboardFormats.Text)), ClipboardFormats.DecodeText(copy.Read(ClipboardFormats.Html)),
            copy.Read(ClipboardFormats.Png));
        if (!await writing.WaitAsync(cancellationToken))
        {
            return false;
        }

        if (_newest == copy)
        {
            (_copy, _copyCount) = (copy, Count);
        }

        return true;
    }

    public bool TryGet(out IClipboardContents? contents)
    {
        int count = Count;
        if (_copy is not null && _copyCount == count)
        {
            contents = _copy;
            return true;
        }

        if (_contents is null || _contentsCount != count)
        {
            (_contents, _contentsCount) = (new Contents(_copy), count);
        }

        contents = _contents is ClipboardCopy { Data.Count: 0 } ? null : _contents;
        return true;
    }

    /// <summary>What a paste event of the page carries.</summary>
    internal void Pasted(string? text, string? html, byte[]? png)
    {
        var data = new Dictionary<string, byte[]>();
        if (!string.IsNullOrEmpty(text))
        {
            data[ClipboardFormats.Text] = ClipboardFormats.EncodeText(text);
        }

        if (!string.IsNullOrEmpty(html))
        {
            data[ClipboardFormats.Html] = ClipboardFormats.EncodeText(html);
        }

        if (png is { Length: > 0 })
        {
            data[ClipboardFormats.Png] = png;
        }

        if (IsOwn(_copy, data.GetValueOrDefault(ClipboardFormats.Text)))
        {
            _copyCount = Count;
            return;
        }

        _copy = null;
        (_contents, _contentsCount) = (new ClipboardCopy(source: null, data), Count);
    }

    /// <summary>Reads everything the browser gives, so that it can be read without <c>await</c> until something else may be there.</summary>
    internal async Task<bool> ReadAheadAsync()
    {
        try
        {
            await Load();
        }
        catch (JSException)
        {
            return false;
        }

        using JSObject? page = await ReadPage();
        if (page is null)
        {
            return false;
        }

        Pasted(page.GetPropertyAsString("text"), page.GetPropertyAsString("html"), page.GetPropertyAsByteArray("png"));
        return true;
    }

    // Still what this program copied, which may have more than the browser took.
    private static bool IsOwn(ClipboardCopy? copy, byte[]? text) =>
        text is { Length: > 0 } && copy?.Read(ClipboardFormats.Text) is { } own && text.AsSpan().SequenceEqual(own);

    private static int Count => IsLoaded ? GetChangeCount() : -1;

    [JSImport("changeCount", Module)]
    private static partial int GetChangeCount();

    [JSImport("write", Module)]
    private static partial Task<bool> Write(string? text, string? html, byte[]? png);

    [JSImport("read", Module)]
    private static partial Task<JSObject?> ReadPage();

    private sealed class Contents(ClipboardCopy? copy) : IClipboardContents
    {
        public IReadOnlyCollection<string> Types { get; } =
            [.. new[] { ClipboardFormats.Text, ClipboardFormats.Html, ClipboardFormats.Png }.Union(copy?.Types ?? [])];

        public byte[]? Read(string type) => null;

        public async ValueTask<byte[]?> ReadAsync(string type, CancellationToken cancellationToken)
        {
            try
            {
                await Load().WaitAsync(cancellationToken);
            }
            catch (JSException)
            {
                return null;
            }

            using JSObject? page = await ReadPage().WaitAsync(cancellationToken);
            if (page is null)
            {
                return null;
            }

            byte[]? text = page.GetPropertyAsString("text") is { } value ? ClipboardFormats.EncodeText(value) : null;
            if (IsOwn(copy, text))
            {
                return copy!.Read(type);
            }

            return type switch
            {
                ClipboardFormats.Text => text,
                ClipboardFormats.Html => page.GetPropertyAsString("html") is { } html ? ClipboardFormats.EncodeText(html) : null,
                ClipboardFormats.Png => page.GetPropertyAsByteArray("png"),
                _ => null,
            };
        }
    }
}
