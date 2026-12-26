using System.Text;
using LeXtudio.UI.Hosting;
using Xunit;

namespace LeXtudio.UI.Tests;

// ClipboardHost has one state for the process.
[Collection("clipboard")]
public sealed class HostingTests
{
    internal static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    // Paths as each system has them.
    private static readonly string[] s_files = OperatingSystem.IsWindows()
        ? [@"C:\Temp\a b.txt", @"C:\Temp\50%\ü#1.txt", @"\\server\share\c.txt"] : ["/tmp/a b.txt", "/tmp/50%/ü#1.txt"];

    [Fact]
    public void Get_GivesTheSourceOnlyWhileItIsOnTheClipboard()
    {
        FakeClipboard system = new();
        object source = new();
        ClipboardHost.Set(Copy(source, ("UnicodeText", "mine")), [system]);

        Assert.Same(source, ClipboardHost.Get([system])!.Source);

        // Another program copies the very same text.
        system.Contents = Copy(null, ("UnicodeText", "mine"));

        ClipboardData other = ClipboardHost.Get([system])!;
        Assert.Null(other.Source);
        Assert.Equal("mine", other.Read("UnicodeText"));
    }

    [Fact]
    public void Set_WithoutAnyPartOthersUnderstandIsStillACopy()
    {
        FakeClipboard system = new();
        object source = new();

        ClipboardHost.Set(Copy(source, ("Mine", new object())), [system]);

        Assert.Same(source, ClipboardHost.Get([system])!.Source);
        ClipboardHost.Set(Copy(null), [system]);
        Assert.Null(ClipboardHost.Get([system]));
    }

    [Fact]
    public void Set_ThatTheSystemDoesNotTakeLastsUntilSomethingElseIsCopied()
    {
        FakeClipboard system = new() { Contents = Copy(null, ("UnicodeText", "before")), Takes = false };
        object source = new();

        Assert.False(ClipboardHost.Set(Copy(source, ("UnicodeText", "mine")), [system]));
        Assert.Same(source, ClipboardHost.Get([system])!.Source);

        system.Contents = Copy(null, ("UnicodeText", "after"));
        Assert.Equal("after", ClipboardHost.Get([system])!.Read("Text"));

        system.Contents = null;
        Assert.Null(ClipboardHost.Get([system]));
    }

    [Fact]
    public void Text_OfAnotherProgramIsTheSameObjectUntilItChanges()
    {
        string text = "one";
        TextClipboard clipboard = new(() => text, value => text = value, static _ => false);

        clipboard.TryGet(out IClipboardContents? first);
        clipboard.TryGet(out IClipboardContents? second);
        text = "two";
        clipboard.TryGet(out IClipboardContents? third);

        Assert.Same(first, second);
        Assert.NotSame(first, third);
    }

    [Fact]
    public void Formats_ComeBackUnderTheNamesOfWindows()
    {
        ClipboardFormats.Contents contents = new(Copy(
            null,
            ("UnicodeText", "text"), ("Text", "second"), ("System.Drawing.Bitmap", Png), ("FileDrop", s_files),
            ("Rich Text Format", @"{\rtf1 a}"), ("CSV", "a,b"), ("My text", "own"), ("My/bytes;x", new byte[] { 1, 2 }),
            ("My object", new object())));

        Assert.Equal(
            ["Bitmap", "CSV", "FileDrop", "My text", "My/bytes;x", "OEMText", "Rich Text Format", "System.String", "Text", "UnicodeText"],
            contents.Formats.Order(StringComparer.Ordinal));
        Assert.Equal("text", contents.Read("Text"));
        Assert.Equal(Png, contents.Read("Bitmap"));
        Assert.Equal(s_files, contents.Read("FileDrop"));
        Assert.Equal(@"{\rtf1 a}", contents.Read("Rich Text Format"));
        Assert.Equal("own", contents.Read("My text"));
        Assert.Equal(new byte[] { 1, 2 }, contents.Read("My/bytes;x"));
        Assert.Null(contents.Read("My object"));
    }

    [Theory]
    [InlineData("<b>größer</b>")]
    [InlineData("<html><body class='x'><b>größer</b></body></html>")]
    [InlineData("<html><body><!--StartFragment--><b>größer</b><!--EndFragment--></body></html>")]
    public void Html_GetsAHeaderWhoseOffsetsCountBytes(string html)
    {
        string windows = ClipboardFormats.HtmlToWindows(html);

        byte[] bytes = Encoding.UTF8.GetBytes(windows);
        int start = Offset("StartFragment:");
        Assert.Equal("<b>größer</b>", Encoding.UTF8.GetString(bytes, start, Offset("EndFragment:") - start));
        Assert.Equal("<html", Encoding.UTF8.GetString(bytes, Offset("StartHTML:"), 5));
        Assert.Equal(bytes.Length, Offset("EndHTML:"));
        Assert.Equal(windows, ClipboardFormats.HtmlToWindows(windows));
        Assert.StartsWith("<html", ClipboardFormats.HtmlFromWindows(windows));

        int Offset(string name) => int.Parse(windows.AsSpan(windows.IndexOf(name, StringComparison.Ordinal) + name.Length, 10));
    }

    [Fact]
    public void Files_OfOtherProgramsAreRead()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                ["/tmp/a b", "/tmp/c"],
                ClipboardFormats.DecodeFiles("# a comment\r\nfile:///tmp/a%20b\r\nfile://host/tmp/c\nhttps://example.com/d\n"u8.ToArray()));
        }
    }

    internal static ClipboardCopy Copy(object? source, params (string Format, object Value)[] data) =>
        ClipboardCopy.Create(source, data.Select(static entry => KeyValuePair.Create(entry.Format, entry.Value)));

    private sealed class FakeClipboard : IClipboardBackend
    {
        internal IClipboardContents? Contents { get; set; }

        internal bool Takes { get; init; } = true;

        public bool TrySet(ClipboardCopy copy)
        {
            if (Takes)
            {
                Contents = copy;
            }

            return Takes;
        }

        public bool TryGet(out IClipboardContents? contents)
        {
            contents = Contents;
            return true;
        }
    }
}
