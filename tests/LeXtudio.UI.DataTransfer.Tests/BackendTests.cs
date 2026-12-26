using System.Runtime.InteropServices;
using LeXtudio.UI.Hosting;
using Xunit;

namespace LeXtudio.UI.Tests;

/// <summary>Two programs, played by two backends, on the clipboard of the system the tests run on.</summary>
/// <remarks>
/// On macOS it is a pasteboard of the test's own. On Linux and Windows it is the one of the desktop, which loses what it held: they run
/// only with <c>CLIPBOARD_TESTS=1</c>, as in the workflow.
/// </remarks>
[Collection("clipboard")]
public sealed partial class BackendTests
{
    private static readonly string s_name = "lextudio-test-" + Guid.NewGuid();

    internal static bool MayUseTheDesktop => Environment.GetEnvironmentVariable("CLIPBOARD_TESTS") == "1";

    private static IClipboardBackend Create()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")), "Needs X11.");
        Assert.SkipUnless(OperatingSystem.IsMacOS() || MayUseTheDesktop, "Would replace what the user has on the clipboard.");
        return OperatingSystem.IsMacOS() ? new MacOsClipboard(s_name)
            : OperatingSystem.IsWindows() ? new WindowsClipboard()
            : new X11Clipboard();
    }

    private static ClipboardFormats.Contents Read(IClipboardBackend backend)
    {
        Assert.True(backend.TryGet(out IClipboardContents? contents));
        return new ClipboardFormats.Contents(contents!);
    }

    /// <summary>Finder and other programs count the items: a text of its own would be one more thing beside the file.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void MacOs_PutsTextIntoTheItemOfTheFirstFile(int count)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Pasteboard items are macOS'.");
        string[] files = [.. new[] { "/tmp/a b.txt", "/tmp/c.txt" }.Take(count)];
        nint items = MacOsClipboard.CreateItems(HostingTests.Copy(null, ("FileDrop", files), ("UnicodeText", "text")));
        try
        {
            Assert.Equal(count, ObjectiveC.Send(items, "count"));
            for (int index = 0; index < count; index++)
            {
                nint item = ObjectiveC.Send(items, "objectAtIndex:", index);
                string[] types = [.. ObjectiveC.ReadStrings(ObjectiveC.Send(item, "types"))];
                Assert.Contains("public.file-url", types);
                Assert.Equal(index == 0, types.Contains("public.utf8-plain-text"));
            }
        }
        finally
        {
            ObjectiveC.Send(items, "release");
        }
    }

    [Fact]
    public void EveryFormatReachesAnother()
    {
        IClipboardBackend mine = Create(), another = Create();
        object source = new();
        string[] files = OperatingSystem.IsWindows() ? [@"C:\Temp\a b.txt", @"C:\Temp\ü.txt"] : ["/tmp/a b.txt", "/tmp/ü.txt"];
        // Larger than X11 sends in one part.
        byte[] large = [.. Enumerable.Range(0, 1_000_003).Select(static index => (byte)(index % 251))];
        ClipboardCopy copy = HostingTests.Copy(
            source, ("UnicodeText", "grüße 你好"), ("HTML Format", "<b>ü</b>"), ("Rich Text Format", @"{\rtf1 a}"), ("CSV", "a,b"),
            ("Bitmap", HostingTests.Png), ("FileDrop", files), ("Mine", "eigen ü"), ("Large", large));

        Assert.True(mine.TrySet(copy));

        Assert.True(mine.TryGet(out IClipboardContents? own));
        Assert.Same(copy, own);
        ClipboardFormats.Contents contents = Read(another);
        Assert.Null(contents.Source);
        Assert.Equal("grüße 你好", contents.Read("UnicodeText"));
        Assert.Contains("<!--StartFragment--><b>ü</b><!--EndFragment-->", (string)contents.Read("HTML Format")!);
        Assert.Equal(@"{\rtf1 a}", contents.Read("Rich Text Format"));
        Assert.Equal("a,b", contents.Read("CSV"));
        Assert.Equal(HostingTests.Png, contents.Read("Bitmap"));
        // macOS takes the letters of a path apart; it names the same file.
        Assert.Equal(files, ((string[])contents.Read("FileDrop")!).Select(static file => file.Normalize()));
        Assert.Equal("eigen ü", contents.Read("Mine"));
        Assert.Equal(large, (byte[])contents.Read("Large")!);
    }

    /// <summary>A connection without a window, which the compositor tells nothing. With windows: LibreWinForms.</summary>
    [Fact]
    public void AWaylandConnectionWithoutTheKeyboardMayNotCopy()
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")), "Needs Wayland.");
        nint display = wl_display_connect(0);
        Assert.NotEqual(0, display);
        WaylandClipboard? clipboard = WaylandClipboard.Create(display);
        Assert.NotNull(clipboard);

        Assert.False(clipboard.TrySet(HostingTests.Copy(new object(), ("UnicodeText", "a"))));
        Assert.False(clipboard.TryGet(out IClipboardContents? contents));
        Assert.Null(contents);
    }

    [DllImport("libwayland-client.so.0")]
    private static extern nint wl_display_connect(nint name);

    [Fact]
    public void TheToolsOfWaylandExchangeText()
    {
        Assert.SkipUnless(
            MayUseTheDesktop && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")), "Needs Wayland and wl-clipboard.");
        IClipboardBackend tools = WaylandTools.Clipboard;
        ClipboardCopy copy = HostingTests.Copy(new object(), ("UnicodeText", "grüße 你好\n"));

        Assert.True(tools.TrySet(copy));
        Assert.True(CommandLineTool.TryRead("wl-paste", "--no-newline --type text", out string? text));
        Assert.Equal("grüße 你好\n", text);
        Assert.True(tools.TryGet(out IClipboardContents? own));
        Assert.Same(copy, own);

        Assert.True(CommandLineTool.TryWrite("wl-copy", "", "newer"));
        Assert.Equal("newer", Read(tools).Read("UnicodeText"));

        // A clipboard without text is an answer, not a failure.
        Assert.True(CommandLineTool.TryWrite("wl-copy", "--type image/png", "picture"));
        Assert.True(tools.TryGet(out IClipboardContents? picture));
        Assert.Null(picture);
        Assert.True(CommandLineTool.TryRead("wl-copy", "--clear", out _));
        Assert.True(tools.TryGet(out IClipboardContents? nothing));
        Assert.Null(nothing);
    }

    [Fact]
    public void ANewerCopyReplacesTheOwnOne()
    {
        IClipboardBackend mine = Create(), another = Create();
        ClipboardCopy copy = HostingTests.Copy(new object(), ("UnicodeText", "old"));
        mine.TrySet(copy);
        ClipboardFormats.Contents old = Read(another);

        another.TrySet(HostingTests.Copy(null, ("UnicodeText", "newer")));

        Assert.True(mine.TryGet(out IClipboardContents? now));
        Assert.NotSame(copy, now);
        Assert.Equal("newer", Read(mine).Read("UnicodeText"));
        // What was there before cannot be read any more, and is not mistaken for the new contents.
        Assert.NotEqual("newer", old.Read("UnicodeText"));
        // Nothing is there after an empty copy.
        another.TrySet(HostingTests.Copy(null));
        Assert.True(mine.TryGet(out IClipboardContents? nothing));
        Assert.Null(nothing);
    }

    [Fact]
    public void WhatAnotherOffersIsTheSameObjectUntilItChanges()
    {
        IClipboardBackend mine = Create(), another = Create();
        another.TrySet(HostingTests.Copy(null, ("UnicodeText", "one")));
        mine.TryGet(out IClipboardContents? first);
        mine.TryGet(out IClipboardContents? second);
        another.TrySet(HostingTests.Copy(null, ("UnicodeText", "one")));
        mine.TryGet(out IClipboardContents? third);

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.NotSame(first, third);
    }

    [Fact]
    public void WhileAnotherProgramHoldsItReadingSaysSo()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows' clipboard is held by one program at a time.");
        IClipboardBackend mine = Create(), another = Create();
        another.TrySet(HostingTests.Copy(null, ("UnicodeText", "there")));
        ClipboardFormats.Contents contents = Read(mine);
        using ManualResetEventSlim held = new(), done = new();
        // It is open for a thread, not for a process.
        Thread holder = new(() =>
        {
            while (!OpenClipboard(0))
            {
                Thread.Sleep(5);
            }

            held.Set();
            done.Wait();
            CloseClipboard();
        });
        holder.Start();
        held.Wait(TestContext.Current.CancellationToken);
        try
        {
            Assert.Throws<ClipboardBusyException>(() => contents.Read("UnicodeText"));
            Assert.False(mine.TrySet(HostingTests.Copy(null, ("UnicodeText", "refused"))));
            Assert.Contains("UnicodeText", Read(mine).Formats);
        }
        finally
        {
            done.Set();
            holder.Join();
        }

        Assert.Equal("there", Read(mine).Read("UnicodeText"));
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint newOwner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [Fact]
    public void ASecretCarriesItsMark()
    {
        IClipboardBackend mine = Create(), another = Create();
        Assert.True(mine.Features.HasFlag(ClipboardFeatures.MarksSensitive));

        mine.TrySet(new ClipboardContent { Text = "password", IsSensitive = true }.ToCopy());
        Assert.True(another.TryGet(out IClipboardContents? secret));
        Assert.Contains(ClipboardFormats.Secret, secret!.Types);
        // No format a program would list or paste.
        Assert.DoesNotContain("x-kde-passwordManagerHint", new ClipboardFormats.Contents(secret).Formats);
        Assert.Equal("password", Read(another).Read("UnicodeText"));

        mine.TrySet(new ClipboardContent { Text = "no secret" }.ToCopy());
        Assert.True(another.TryGet(out IClipboardContents? open));
        Assert.DoesNotContain(ClipboardFormats.Secret, open!.Types);
    }

    [Fact]
    public async Task WatchTellsOfTheCopiesOfAnotherUntilItEnds()
    {
        IClipboardBackend mine = Create(), another = Create();
        using SemaphoreSlim changes = new(0);
        mine.Watch(() => changes.Release());
        // X11 tells of the time before the connection as well.
        await Task.Delay(700, TestContext.Current.CancellationToken);
        while (changes.Wait(0, TestContext.Current.CancellationToken))
        {
        }

        another.TrySet(HostingTests.Copy(null, ("UnicodeText", "one")));
        Assert.True(await changes.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        mine.Watch(null);
        await Task.Delay(700, TestContext.Current.CancellationToken);
        while (changes.Wait(0, TestContext.Current.CancellationToken))
        {
        }

        another.TrySet(HostingTests.Copy(null, ("UnicodeText", "two")));
        Assert.False(await changes.WaitAsync(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken));
    }
}
