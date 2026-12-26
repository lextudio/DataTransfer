using System.Collections.Concurrent;
using LeXtudio.UI.Hosting;
using Xunit;

namespace LeXtudio.UI.Tests;

/// <summary>The public API over a backend of the test's own, so the clipboard of the user stays as it is.</summary>
[Collection("clipboard")]
public sealed class SystemClipboardTests
{
    private readonly FakeHost _host = new();

    public SystemClipboardTests() => ClipboardHost.UseHost(_host);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WhatWasSetIsRead()
    {
        byte[] own = [1, 2, 3];
        string file = OperatingSystem.IsWindows() ? @"C:\Temp\a b.txt" : "/tmp/a b.txt";
        Assert.True(await SystemClipboard.SetAsync(new ClipboardContent
        {
            Text = "text", Html = "<b>x</b>", Files = [file], Png = HostingTests.Png, Data = { ["Mine"] = own, [ClipboardFormat.Csv] = "a,b"u8.ToArray() },
        }, Token));

        ClipboardSnapshot now = SystemClipboard.Current;
        Assert.True(now.IsCurrent);
        Assert.True(now.Contains(ClipboardFormat.Text));
        Assert.True(now.Contains(ClipboardFormat.Image));
        Assert.True(now.Contains("PNG"));
        Assert.False(now.Contains(ClipboardFormat.Rtf));
        Assert.Equal("text", await now.GetTextAsync(Token));
        Assert.Equal("<b>x</b>", await now.GetHtmlAsync(Token));
        Assert.Equal([file], (await now.GetFilesAsync(Token))!);
        Assert.Equal(HostingTests.Png, await now.GetBytesAsync(ClipboardFormat.Image, Token));
        Assert.Equal(own, await now.GetBytesAsync("Mine", Token));
        Assert.Equal("a,b"u8.ToArray(), await now.GetBytesAsync(ClipboardFormat.Csv, Token));
        Assert.Null(await now.GetBytesAsync("Yours", Token));

        Assert.True(await SystemClipboard.ClearAsync(Token));
        Assert.False(now.IsCurrent);
        Assert.Null(await now.GetTextAsync(Token));
        Assert.Empty(SystemClipboard.Current.Formats);
    }

    [Fact]
    public async Task ARefusedCopyIsStillHere()
    {
        _host.Takes = false;

        Assert.False(await SystemClipboard.SetTextAsync("mine", Token));

        Assert.Equal("mine", await SystemClipboard.Current.GetTextAsync(Token));
    }

    [Fact]
    public async Task ReadingDoesNotWaitForAProgramThatHangsOnceItIsCancelled()
    {
        using ManualResetEventSlim answer = new();
        _host.Contents = new HangingContents(answer);
        using CancellationTokenSource cancellation = new(TimeSpan.FromMilliseconds(100));

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await SystemClipboard.Current.GetTextAsync(cancellation.Token));
        }
        finally
        {
            answer.Set();
        }
    }

    [Fact]
    public async Task ChangedRunsWhereItWasAddedAndNothingIsWatchedWithoutAHandler()
    {
        Assert.False(_host.IsWatched);
        QueueContext context = new();
        TaskCompletionSource<SynchronizationContext?> raised = new(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler handler = (_, _) => raised.TrySetResult(SynchronizationContext.Current);
        SynchronizationContext? before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        SystemClipboard.Changed += handler;
        SynchronizationContext.SetSynchronizationContext(before);
        Assert.True(_host.IsWatched);

        // Another host, as when the first window opens after somebody subscribed.
        FakeHost other = new();
        ClipboardHost.UseHost(other);
        Assert.False(_host.IsWatched);
        Assert.True(other.IsWatched);
        other.Tell();
        context.RunOne();
        Assert.Same(context, await raised.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));

        SystemClipboard.Changed -= handler;
        Assert.False(other.IsWatched);
    }

    [Fact]
    public async Task ARefusedCopyIsAChangeToo()
    {
        _host.Takes = false;
        TaskCompletionSource raised = new(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler handler = (_, _) => raised.TrySetResult();
        SystemClipboard.Changed += handler;
        try
        {
            await SystemClipboard.SetTextAsync("mine", Token);
            await raised.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        }
        finally
        {
            SystemClipboard.Changed -= handler;
        }
    }

    [Fact]
    public void WhatTheBackendCannotTakeIsNotShared()
    {
        Assert.True(SystemClipboard.CanShare(ClipboardFormat.Text));
        Assert.False(SystemClipboard.CanShare(ClipboardFormat.Image));
        Assert.Equal(ClipboardFeatures.ReadAnytime, SystemClipboard.Features);
    }

    private sealed class HangingContents(ManualResetEventSlim answer) : IClipboardContents
    {
        public IReadOnlyCollection<string> Types => [ClipboardFormats.Text];

        public byte[]? Read(string type)
        {
            answer.Wait();
            return null;
        }
    }

    private sealed class QueueContext : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _queue = [];

        public override void Post(SendOrPostCallback callback, object? state) => _queue.Add(() => callback(state));

        internal void RunOne()
        {
            SynchronizationContext? before = Current;
            SetSynchronizationContext(this);
            try
            {
                Assert.True(_queue.TryTake(out Action? action, TimeSpan.FromSeconds(5)));
                action();
            }
            finally
            {
                SetSynchronizationContext(before);
            }
        }
    }

    private sealed class FakeHost : IClipboardBackend
    {
        private Action? _changed;

        internal IClipboardContents? Contents { get; set; }

        internal bool Takes { get; set; } = true;

        internal bool IsWatched => _changed is not null;

        public ClipboardFeatures Features => ClipboardFeatures.ReadAnytime;

        public bool CanTake(string type) => type != ClipboardFormats.Png;

        public void Watch(Action? changed) => _changed = changed;

        internal void Tell() => _changed!();

        public bool TrySet(ClipboardCopy copy)
        {
            if (Takes)
            {
                Contents = copy.Data.Count == 0 ? null : copy;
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
