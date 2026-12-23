using WinDFIR.Core;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Snapshot;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>A read blocked in I/O must not hang the stop step forever (Agent --offline-timeout is cooperative).</summary>
public class ProviderStopTimeoutTests
{
    [Fact]
    public async Task HungStop_IsAbandonedAfterTimeout_OthersStillStop()
    {
        var release = new ManualResetEventSlim();
        var hung = new StopProvider("Hung", _ => { release.Wait(); return Task.CompletedTask; }); // blocks synchronously
        var ok = new StopProvider("Ok", _ => Task.CompletedTask);
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // Each stop runs on a pool task, so the timeout must also cover scheduling when the pool is busy
            // (other tests run in parallel); 200 ms was too tight for the healthy provider under load.
            var result = await ProviderLifecycleHelper.StopProvidersAsync(new IProvider[] { ok, hung }, TimeSpan.FromMilliseconds(1500));

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
            Assert.Same(hung, Assert.Single(result.TimedOut));
            Assert.Empty(result.Failures);
            Assert.True(ok.Stopped);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task SeveralHungStops_AreBoundedByTotalTimeout()
    {
        var release = new ManualResetEventSlim();
        var hung = Enumerable.Range(0, 5)
            .Select(i => new StopProvider($"Hung{i}", _ => { release.Wait(); return Task.CompletedTask; }))
            .ToArray();
        var ok = new StopProvider("Ok", _ => Task.CompletedTask);
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // Per provider 2 s would be 10 s in turn; the total budget caps it at 0.5 s plus the late-stop grace.
            var result = await ProviderLifecycleHelper.StopProvidersAsync(
                new IProvider[] { ok }.Concat(hung).ToArray(), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(500));

            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(500) + ProviderLifecycleHelper.LateStopGrace + TimeSpan.FromSeconds(2),
                $"took {watch.Elapsed}");
            Assert.Equal(hung.Length, result.TimedOut.Count);
            Assert.Empty(result.Failures);
            Assert.True(ok.Stopped); // asked late, but it stops within the grace
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task FailedStop_IsReportedAsFailureNotTimeout()
    {
        var bad = new StopProvider("Bad", _ => throw new IOException("boom"));
        var result = await ProviderLifecycleHelper.StopProvidersAsync(new IProvider[] { bad }, TimeSpan.FromSeconds(5));
        Assert.Single(result.Failures);
        Assert.Empty(result.TimedOut);
    }

    [Fact]
    public void ClosedGate_DropsLateEvents()
    {
        var gate = new ProviderEventGate();
        var kept = new List<int>();
        Assert.True(gate.TryForward(1, kept.Add));
        gate.Close();
        Assert.False(gate.TryForward(2, kept.Add));
        Assert.Equal(new[] { 1 }, kept);
    }

    [Fact]
    public async Task Close_WaitsForEventBeingForwarded()
    {
        var gate = new ProviderEventGate();
        var inside = new ManualResetEventSlim();
        var finish = new ManualResetEventSlim();
        var forwarded = false;
        var producer = Task.Run(() => gate.TryForward(0, _ => { inside.Set(); finish.Wait(); forwarded = true; }));
        Assert.True(inside.Wait(TimeSpan.FromSeconds(5)));

        var close = Task.Run(gate.Close);
        await Task.Delay(100);
        Assert.False(close.IsCompleted); // still forwarding
        finish.Set();
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(forwarded);
        Assert.True(await producer);
    }

    [Theory]
    [InlineData("""{ "complete": true, "providersAbandoned": [ "EventLogProvider" ] }""", CollectionTrustLevel.Red)]
    [InlineData("""{ "complete": true, "providersAbandoned": [] }""", CollectionTrustLevel.Green)]
    public void TrustSignal_ReflectsAbandonedProviders(string manifest, CollectionTrustLevel expected)
    {
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Provider shutdown");
        Assert.Equal(expected, signal.Level);
    }

    [Fact]
    public void TrustSignal_HeadlessWithoutShutdownRecord_IsUnknown()
    {
        const string manifest = """{ "complete": true, "preflight": { "executionContext": "agent_headless" } }""";
        var signal = Assert.Single(CollectionTrustAssessor.AssessManifestJson(manifest).Signals, s => s.Name == "Provider shutdown");
        Assert.True(signal.IsUnknown);
    }

    private sealed class StopProvider : IProvider
    {
        private readonly Func<CancellationToken, Task> _stop;
        public StopProvider(string name, Func<CancellationToken, Task> stop) { Name = name; _stop = stop; }
        public string Name { get; }
        public bool Stopped { get; private set; }
        public event EventHandler<ActivityEvent>? EventProduced { add { } remove { } }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task StopAsync(CancellationToken cancellationToken = default) { await _stop(cancellationToken); Stopped = true; }
    }
}
