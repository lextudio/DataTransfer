using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using LeXtudio.UI.Hosting;
using Xunit;

namespace LeXtudio.UI.Tests;

/// <summary>What OLE calls during a drag, called by the tests: a real drag needs a mouse.</summary>
public sealed unsafe class WindowsDragTests
{
    private static void SkipElsewhere() => Assert.SkipUnless(OperatingSystem.IsWindows(), "OLE is Windows'.");

    [Fact]
    public void Drop_FillsTheDataThatTheTargetGotOnEntry()
    {
        SkipElsewhere();
        ClipboardData? first = null;
        var steps = new List<DropStep>();
        string? text = null, own = null, late = "not read";
        byte[]? image = null;
        IDropTarget target = new WindowsDropTarget(0, step =>
        {
            steps.Add(step.Step);
            // As Windows Forms does: one object from the entry to the drop.
            first ??= step.Data;
            Assert.Same(first, step.Data);
            step.Effect = DropEffects.Copy;
            if (step.Step == DropStep.Drop)
            {
                text = first.Read("UnicodeText") as string;
                own = first.Read("Mine") as string;
                image = first.Read("Bitmap") as byte[];
            }
        });

        // Two objects with the same contents, as OLE has them for a drag from another process.
        nint entry = Drag(), drop = Drag();
        try
        {
            uint effect = 3;
            target.DragEnter(entry, 1, default, &effect);
            Assert.Equal(1u, effect);
            effect = 3;
            target.DragOver(1, default, &effect);
            Assert.Equal(1u, effect);
            effect = 3;
            target.Drop(drop, 0, default, &effect);
            Assert.Equal(1u, effect);
            late = first!.Read("UnicodeText") as string;
        }
        finally
        {
            Marshal.Release(entry);
            Marshal.Release(drop);
        }

        Assert.Equal([DropStep.Enter, DropStep.Over, DropStep.Drop], steps);
        Assert.Equal("Größe 建置", text);
        Assert.Equal("eigen ü", own);
        Assert.Equal(HostingTests.Png, image);
        Assert.Null(late);
    }

    [Fact]
    public void Target_ThatRefusesSaysNone()
    {
        SkipElsewhere();
        IDropTarget target = new WindowsDropTarget(0, static step => step.Effect = DropEffects.None);
        nint data = Drag();
        try
        {
            uint effect = 3;
            target.DragEnter(data, 1, default, &effect);
            Assert.Equal(0u, effect);
            effect = 3;
            target.DragOver(1, default, &effect);
            Assert.Equal(0u, effect);
            Assert.Equal(0, target.DragLeave());
        }
        finally
        {
            Marshal.Release(data);
        }
    }

    [Theory]
    [InlineData(2, 16)]
    [InlineData(8, 1)]
    [InlineData(17, 1)]
    public void Picture_IsThereInEveryForm(int format, int medium)
    {
        SkipElsewhere();
        IDataObject data = new WindowsDragData(HostingTests.Copy(null, ("Bitmap", HostingTests.Png)));
        WindowsDragging.FormatEtc wanted = WindowsDragging.FormatEtc.Of((uint)format);
        Assert.Equal((uint)medium, wanted.Medium);
        Assert.Equal(0, data.QueryGetData(&wanted));
        WindowsDragging.StgMedium result;
        Assert.Equal(0, data.GetData(&wanted, &result));
        try
        {
            Assert.Equal((uint)medium, result.Medium);
            byte[]? png = medium == WindowsDragging.AsBitmap
                ? WindowsImage.FromBitmap(result.Memory)
                : WindowsImage.FromDib(WindowsClipboard.Copy(result.Memory)!);
            Assert.NotNull(png);
            Assert.Equal(WindowsImage.ToDib(HostingTests.Png)!.AsSpan(4, 8), WindowsImage.ToDib(png)!.AsSpan(4, 8));
        }
        finally
        {
            WindowsDragging.ReleaseStgMedium(&result);
        }
    }

    private static nint Drag() => (nint)ComInterfaceMarshaller<IDataObject>.ConvertToUnmanaged(new WindowsDragData(
        HostingTests.Copy(null, ("UnicodeText", "Größe 建置"), ("Mine", "eigen ü"), ("Bitmap", HostingTests.Png))));
}
