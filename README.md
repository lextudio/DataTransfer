# LeXtudio.UI.DataTransfer

The system clipboard for .NET on Windows, macOS, Linux, iOS, Android and in browsers, for any UI framework or none, and drag and drop between
programs for UI frameworks on Windows, macOS and Linux. The clipboard:

- reading and writing without blocking the window, with cancellation,
- an event when the contents change,
- a mark that asks the system to keep a password out of its clipboard history.

```bash
dotnet add package LeXtudio.UI.DataTransfer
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
- Reading throws `ClipboardBusyException` while another program holds the clipboard, which happens on Windows.
- An image is a PNG file, as bytes.
- What this process copied it can always paste whole, also the formats that the system does not take. `CanShare` tells which ones others get.
- A handler of `Changed` runs on the `SynchronizationContext` it was added on. Added on a thread without one, it runs on a thread of the pool.
- `Changed` is static: remove your handler, or what it belongs to is never collected.
- Do not call `Result` or `Wait` on a window's thread. The program that copied may need that thread to answer.

## What each system can do

`SystemClipboard.Features` tells the same at run time.

| | Formats for other programs | Change event | Read without a paste | Mark for secrets |
|---|---|---|---|---|
| Windows | all | yes | yes | `ExcludeClipboardContentFromMonitorProcessing` |
| macOS | all | yes, compared twice a second while there is a handler | from macOS 15.4 the user may be asked | `org.nspasteboard.ConcealedType`, and the copy stays on this Mac |
| Linux, X11 | all | yes (XFixes) | yes | `x-kde-passwordManagerHint` |
| Linux, Wayland, a framework with windows | all | yes | yes | `x-kde-passwordManagerHint` |
| Linux, Wayland, otherwise | text, with `wl-clipboard` installed | no | yes | no |
| iOS | all but files | while the program is in front, as on macOS | the user is asked | the copy stays on this device |
| Android | text and HTML; pictures can be read | while the program is in front | while it is in front; Android shows a notice | `EXTRA_IS_SENSITIVE` |
| Browser | text, HTML and images | no | the browser may ask | no |

- Without `ClipboardFeatures.ReportsChanges` no event comes: look at `Current` when it matters, or leave Paste enabled.
- A handler hears of changes from then on. Look at `Current` once when you add it.
- Wayland gives the clipboard to the window with the keyboard, not to a program. A UI framework hands its windows over, see below. A program that copies
  while the user works with another one can only use `wl-clipboard`, which takes text.
- A browser says nothing of the contents before they are read: `Current` names every format it could have, and reading gives `null` for what is not there.
  It lets a page write only while the user presses a key or a button. The page's content security policy must allow `data:` scripts.
- On Android the package needs version 8 (API 26) or later.

## For UI frameworks

`ClipboardHost` in `LeXtudio.UI.Hosting` has what a framework needs to put a clipboard class of its own on top:

- `Set` and `Get` are the synchronous calls. In the process that copied, `Get` gives back the very object that was set, while it is still on the
  clipboard.
- On Wayland `UseWaylandDisplay` takes the `wl_display*` of the windows, for example GLFW's. The package serves the clipboard there on a thread and an
  event queue of its own. A framework with a data device of its own implements `IClipboardBackend` and hands it to `UseWayland` instead.
- In a browser nothing can wait for the clipboard. `SetFromPasteEvent` takes what the page's `paste` event carries, which needs no permission, and
  `ReadPageAsync` reads ahead for a paste that a menu starts. `Get` then has the contents.
- `UseHost` puts a clipboard of the framework in place of every other one.

### Drag and drop

`DragDropHost` in the same namespace exchanges drags with other programs, with the same formats as the clipboard. Drags within a window stay with the framework.

```csharp
using LeXtudio.UI.Hosting;

// Into a window, until the result is disposed
IDisposable? drops = DragDropHost.Attach(window, Post, e =>
{
    e.Effect = e.Data.Formats.Contains("UnicodeText") ? DropEffects.Copy : DropEffects.None;
    if (e.Step == DropStep.Drop)
    {
        Insert((string?)e.Data.Read("UnicodeText"), e.X, e.Y);
    }
});

// Out of a window, while the mouse button is down
bool started = DragDropHost.TryStart(window, copy, DropEffects.Copy | DropEffects.Move, Post, effect => Finish(effect));
```

`window` is an `HWND`, an `NSWindow*`, a `wl_surface*` or an X11 window, and `Post` runs an action on its thread.

- Windows: that thread has to be a single-threaded apartment. While something is dragged out, the system has the thread, and windows of this program are not
  painted. `TryStart` returns after the drop.
- macOS: `Attach` works with the windows of GLFW, whose view it extends.
- Linux: call `ClipboardHost.UseWaylandDisplay` or `ClipboardHost.UseX11Windows` first. On X11 `Attach` also needs the `Display*` that made the window.
- Wayland, windows of GLFW: compositors based on wlroots, such as sway, end a drag of anything but files when it comes from another program, because GLFW
  refuses it on a connection of its own. GNOME and KDE should not, going by their code (not tried). A framework with windows of its own is not concerned.
- iOS, Android and browsers: both return nothing (`false`, `null`).

## Building

`dotnet build src/LeXtudio.UI.DataTransfer` and `dotnet run --project tests/LeXtudio.UI.DataTransfer.Tests`. Android's part needs `dotnet workload install android`;
without it set the environment variable `NoAndroid=true`. On Windows and Linux the tests that replace what you have on
the clipboard run only with `CLIPBOARD_TESTS=1`.

A tag such as `v1.0.0` publishes that version to GitHub Packages. `dist.publish2nugetdotorg.ps1` signs it and pushes it to nuget.org.

## License

MIT
