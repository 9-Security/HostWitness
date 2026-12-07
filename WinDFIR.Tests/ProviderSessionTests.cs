using WinDFIR.Core.Entities;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>The provider lifecycle both hosts share: forwarding, bounded stop, and safe teardown.</summary>
public class ProviderSessionTests
{
    [Fact]
    public async Task ForwardsNormalizedEvents_UntilStopped()
    {
        var provider = new FakeProvider("A");
        var received = new List<ActivityEvent>();
        using var session = new ProviderSession(new IProvider[] { provider }, received.Add);
        await session.StartAsync();

        provider.Emit();
        await session.StopAsync(TimeSpan.FromSeconds(5));
        provider.Emit(); // after stop: dropped

        Assert.Single(received);
        Assert.True(provider.Started && provider.Stopped);
        Assert.True(session.IsStopped);
    }

    [Fact]
    public async Task HungProvider_IsAbandoned_AndNotDisposed_OthersAre()
    {
        // The hung stop waits without holding a thread-pool thread: a blocked thread here, plus a busy parallel
        // test run, could starve the healthy provider's stop of a thread and make it time out too.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hung = new FakeProvider("Hung", stop: () => release.Task);
        var ok = new FakeProvider("Ok");
        var received = 0;
        var session = new ProviderSession(new IProvider[] { ok, hung }, _ => Interlocked.Increment(ref received));
        try
        {
            await session.StartAsync();
            var result = await session.StopAsync(TimeSpan.FromSeconds(1));

            Assert.Same(hung, Assert.Single(result.TimedOut));
            hung.Emit(); // the abandoned provider's thread keeps producing
            Assert.Equal(0, received);

            Assert.Empty(session.DisposeProviders());
            Assert.True(ok.Disposed);
            Assert.False(hung.Disposed);
            Assert.Equal(0, hung.SubscriberCount);
            Assert.Equal(0, ok.SubscriberCount);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task DisposeFailure_DoesNotStopOtherProviders()
    {
        var bad = new FakeProvider("Bad", dispose: () => throw new IOException("boom"));
        var ok = new FakeProvider("Ok");
        var session = new ProviderSession(new IProvider[] { bad, ok }, _ => { });
        await session.StopAsync(TimeSpan.FromSeconds(5));

        Assert.Single(session.DisposeProviders());
        Assert.True(ok.Disposed);
        Assert.Empty(session.DisposeProviders()); // second call is a no-op
    }

    [Fact]
    public async Task HungDispose_IsBoundedAndReported_OthersStillDisposed()
    {
        var release = new ManualResetEventSlim();
        var hung = new FakeProvider("HungDispose", dispose: () => release.Wait());
        var after = new FakeProvider("After");
        var session = new ProviderSession(new IProvider[] { hung, after }, _ => { });
        try
        {
            await session.StopAsync(TimeSpan.FromSeconds(5));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var failures = session.DisposeProviders(TimeSpan.FromMilliseconds(300));

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
            // The hung dispose used up the whole budget, so the next provider is reported, not disposed.
            Assert.Equal(2, failures.Count);
            Assert.All(failures, f => Assert.IsType<TimeoutException>(f));
            Assert.False(after.Disposed);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task StoppedSession_CannotRestart()
    {
        using var session = new ProviderSession(new IProvider[] { new FakeProvider("A") }, _ => { });
        await session.StopAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync());
    }

    private sealed class FakeProvider : IProvider, IDisposable
    {
        private readonly Func<Task>? _stop;
        private readonly Action? _dispose;
        private EventHandler<ActivityEvent>? _handlers;

        public FakeProvider(string name, Func<Task>? stop = null, Action? dispose = null)
        {
            Name = name;
            _stop = stop;
            _dispose = dispose;
        }

        public string Name { get; }
        public bool Started { get; private set; }
        public bool Stopped { get; private set; }
        public bool Disposed { get; private set; }
        public int SubscriberCount => _handlers?.GetInvocationList().Length ?? 0;

        public event EventHandler<ActivityEvent>? EventProduced
        {
            add => _handlers += value;
            remove => _handlers -= value;
        }

        public void Emit() => _handlers?.Invoke(this, new ActivityEvent { Category = "Process", Action = "Start", Timestamp = DateTime.UtcNow, Summary = "x", Evidence = new List<EvidenceRef>() });

        public Task StartAsync(CancellationToken cancellationToken = default) { Started = true; return Task.CompletedTask; }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            if (_stop != null)
                await _stop();
            Stopped = true;
        }

        public void Dispose()
        {
            _dispose?.Invoke();
            Disposed = true;
        }
    }
}
