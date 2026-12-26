# LeXtudio.UI.Clipboard

The system clipboard for .NET on Windows, macOS and Linux, for any UI framework or none:

- reading and writing without blocking the window, with cancellation,
- an event when the contents change,
- a mark that asks the system to keep a password out of its clipboard history.

```bash
dotnet add package LeXtudio.UI.Clipboard
```

```csharp
using LeXtudio.UI;

await SystemClipboard.SetTextAsync("Hello");

ClipboardSnapshot now = SystemClipboard.Current;      // tells the formats, reads no contents
if (now.Contains(ClipboardFormat.Text))
{
    string? text = await now.GetTextAsync(cancellationToken);
}

// Several forms of the same thing
await SystemClipboard.SetAsync(new ClipboardContent
{
    Text = "bold",
    Html = "<b>bold</b>",
    Data = { ["MyApp.Item"] = bytes },
});

// Out of the clipboard history, as far as the system has a way to ask for that
await SystemClipboard.SetAsync(new ClipboardContent { Text = password, IsSensitive = true });

// In a window: on that window's thread. Nothing listens or polls before the first handler.
SystemClipboard.Changed += OnClipboardChanged;
```

- `SetAsync` gives `false` when the system refused the copy. Then only this process can paste it.
- Reading gives `null` when the format is not there, or when something else has been copied since the snapshot.
- An image is a PNG file, as bytes.
- A handler of `Changed` runs on the `SynchronizationContext` it was added on. Added on a thread without one, it runs on a thread of the pool.
- `Changed` is static: remove your handler, or what it belongs to is never collected.
- Do not call `Result` or `Wait` on a window's thread. The program that copied may need that thread to answer.

## What each system can do

`SystemClipboard.Features` tells the same at run time.

| | Change event | Read without a paste | Mark for secrets |
|---|---|---|---|
| Windows | yes | yes | `ExcludeClipboardContentFromMonitorProcessing` |
| macOS | yes; the change count is compared twice a second while there is a handler | from macOS 15.4 the user may be asked | `org.nspasteboard.ConcealedType`, and the copy stays on this Mac |
| Linux, X11 | yes (XFixes) | yes | `x-kde-passwordManagerHint` |
| Linux, Wayland | needs a host, see below | text, with `wl-clipboard` installed | needs a host |

Wayland gives the clipboard to a window, not to a program. Without help from the UI framework this package uses `wl-copy` and `wl-paste`, for text
alone. iOS, Android and browsers have no implementation here either.

## For UI frameworks

A framework that knows more, such as its Wayland window or the clipboard of a phone, implements `LeXtudio.UI.Hosting.IClipboardBackend` and
hands it to `ClipboardHost.UseWayland` or `ClipboardHost.UseHost`. `ClipboardHost.Set` and `Get` are the synchronous calls to put a clipboard class
of its own on top of. In the process that copied, `Get` gives back the very object that was set, while it is still on the clipboard.

## Building

`dotnet build src/LeXtudio.UI.Clipboard` and `dotnet run --project tests/LeXtudio.UI.Clipboard.Tests`. On Windows and Linux the tests that replace what you have on
the clipboard run only with `CLIPBOARD_TESTS=1`.

A tag such as `v1.0.0` publishes that version to GitHub Packages. `dist.publish2nugetdotorg.ps1` signs it and pushes it to nuget.org.

## License

MIT
