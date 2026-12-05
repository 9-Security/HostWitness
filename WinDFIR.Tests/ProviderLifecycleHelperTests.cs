using WinDFIR.Core.Entities;
using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

public class ProviderLifecycleHelperTests
{
    [Fact]
    public async Task StartProvidersAsync_RollbackStopsStartedProviders_WhenCancellationFiresBeforeLaterStart()
    {
        var cts = new CancellationTokenSource();
        var events = new List<string>();
        var providers = new IProvider[]
        {
            new TestProvider(
                "first",
                onStart: () =>
                {
                    events.Add("start:first");
                    cts.Cancel();
                },
                onStop: () => events.Add("stop:first")),
            new TestProvider("second", throwIfCanceledBeforeStart: true)
        };

        var exception = await Assert.ThrowsAsync<ProviderStartException>(() => ProviderLifecycleHelper.StartProvidersAsync(providers, cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(exception.StartException);
        Assert.Equal(new[] { "start:first", "stop:first" }, events);
    }

    [Fact]
    public async Task StartProvidersAsync_RollsBackStartedProviders_WhenLaterStartFails()
    {
        var events = new List<string>();
        var providers = new IProvider[]
        {
            new TestProvider("first", onStart: () => events.Add("start:first"), onStop: () => events.Add("stop:first")),
            new TestProvider("second", onStart: () => throw new InvalidOperationException("boom"))
        };

        var exception = await Assert.ThrowsAsync<ProviderStartException>(() => ProviderLifecycleHelper.StartProvidersAsync(providers));

        Assert.Equal("boom", exception.StartException.Message);
        Assert.Empty(exception.StopExceptions);
        Assert.Equal(new[] { "start:first", "stop:first" }, events);
    }

    [Fact]
    public async Task StopProvidersAsync_StopsProvidersInReverseOrder_AndCollectsFailures()
    {
        var events = new List<string>();
        var providers = new IProvider[]
        {
            new TestProvider("first", onStop: () => events.Add("stop:first")),
            new TestProvider("second", onStop: () => throw new InvalidOperationException("stop-fail")),
            new TestProvider("third", onStop: () => events.Add("stop:third"))
        };

        var exceptions = await ProviderLifecycleHelper.StopProvidersAsync(providers);

        Assert.Equal(new[] { "stop:third", "stop:first" }, events);
        var exception = Assert.Single(exceptions);
        Assert.Contains("second", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<InvalidOperationException>(exception.InnerException);
    }

    [Fact]
    public async Task WaitForOfflineSources_ReportsCompletedProvider()
    {
        var provider = new OfflineTestProvider("evtx", new[] { @"C:\case\Security.evtx" }, Task.CompletedTask);

        var status = Assert.Single(await ProviderLifecycleHelper.WaitForOfflineSourcesAsync(new IProvider[] { provider }, null));

        Assert.True(status.Completed);
        Assert.False(status.TimedOut);
        Assert.Null(status.Error);
        Assert.Equal(new[] { @"C:\case\Security.evtx" }, status.Sources);
    }

    [Fact]
    public async Task WaitForOfflineSources_WaitsPastSlowStartUntilParsingEnds()
    {
        var parsing = new TaskCompletionSource();
        var provider = new OfflineTestProvider("evtx", new[] { "a.evtx" }, parsing.Task);

        var wait = ProviderLifecycleHelper.WaitForOfflineSourcesAsync(new IProvider[] { provider }, null);
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);

        parsing.SetResult();
        Assert.True(Assert.Single(await wait).Completed);
    }

    [Fact]
    public async Task WaitForOfflineSources_TimeoutMarksIncomplete()
    {
        var never = new TaskCompletionSource();
        var provider = new OfflineTestProvider("srum", new[] { "SRUDB.dat" }, never.Task);

        var status = Assert.Single(await ProviderLifecycleHelper.WaitForOfflineSourcesAsync(
            new IProvider[] { provider }, TimeSpan.FromMilliseconds(50)));

        Assert.False(status.Completed);
        Assert.True(status.TimedOut);
    }

    [Fact]
    public async Task WaitForOfflineSources_FaultIsReportedNotThrown()
    {
        var provider = new OfflineTestProvider("bits", new[] { "qmgr.db" }, Task.FromException(new IOException("locked")));

        var status = Assert.Single(await ProviderLifecycleHelper.WaitForOfflineSourcesAsync(new IProvider[] { provider }, null));

        Assert.False(status.Completed);
        Assert.False(status.TimedOut);
        Assert.Equal("locked", status.Error);
    }

    [Fact]
    public async Task WaitForOfflineSources_IgnoresLiveAndNonOfflineProviders()
    {
        var providers = new IProvider[]
        {
            new TestProvider("live"),
            new OfflineTestProvider("evtx-live-mode", Array.Empty<string>(), new TaskCompletionSource().Task),
            new EventLogProvider()
        };

        Assert.Empty(await ProviderLifecycleHelper.WaitForOfflineSourcesAsync(providers, null));
    }

    [Fact]
    public void OfflineProviders_ExposeRegisteredFiles()
    {
        var eventLog = new EventLogProvider();
        Assert.Empty(eventLog.OfflineSourcePaths);
        eventLog.AddEvtxFile(@"C:\case\System.evtx");
        Assert.Single(eventLog.OfflineSourcePaths);
        Assert.True(eventLog.OfflineCompletion.IsCompleted); // not started yet

        var srum = new SrumProvider();
        srum.AddDatabase("SRUDB.dat");
        var bits = new BitsProvider();
        bits.AddDatabase("qmgr.db");
        var wmi = new WmiProvider();
        wmi.AddRepository("OBJECTS.DATA");
        Assert.All(new IOfflineSourceProvider[] { srum, bits, wmi }, p => Assert.Single(p.OfflineSourcePaths));
    }

    [Fact]
    public async Task WaitForOfflineSources_FailedFile_MakesStatusNotFullyParsed()
    {
        var provider = new OfflineTestProvider("evtx", new[] { "a.evtx", "b.evtx" }, Task.CompletedTask, new[]
        {
            new OfflineFileResult("a.evtx", 10, null, null),
            new OfflineFileResult("b.evtx", 3, "Corrupt or unreadable .evtx: bad chunk", null)
        });

        var status = Assert.Single(await ProviderLifecycleHelper.WaitForOfflineSourcesAsync(new IProvider[] { provider }, null));

        Assert.True(status.Completed);
        Assert.False(status.AllFilesParsed);
        Assert.Equal(3, status.Files.Single(f => f.Path == "b.evtx").Records);
    }

    [Fact]
    public async Task WaitForOfflineSources_SkippedRecords_MakeStatusIncomplete()
    {
        var provider = new OfflineTestProvider("evtx", new[] { "a.evtx" }, Task.CompletedTask, new[]
        {
            new OfflineFileResult("a.evtx", 10, null, "2 record(s) could not be decoded and were skipped.", RecordsSkipped: 2)
        });

        var status = Assert.Single(await ProviderLifecycleHelper.WaitForOfflineSourcesAsync(new IProvider[] { provider }, null));

        Assert.True(status.Files[0].Succeeded);
        Assert.False(status.Files[0].IsComplete);
        Assert.False(status.AllFilesParsed);
        var manifestFile = Assert.Single((List<Dictionary<string, object?>>)OfflineSourceManifest.Build(new[] { status })[0]["files"]!);
        Assert.Equal(2L, manifestFile["recordsSkipped"]);
    }

    [Fact]
    public void MergeFileResults_ReportsUnreachedFilesAndDeduplicates()
    {
        var merged = ProviderLifecycleHelper.MergeFileResults(
            new[] { "A.evtx", "a.evtx", "b.evtx" },
            new[] { new OfflineFileResult("a.evtx", 5, null, null) },
            completed: false);

        Assert.Equal(2, merged.Count);
        Assert.True(merged[0].Succeeded);
        Assert.Equal("b.evtx", merged[1].Path);
        Assert.Equal("Not reached before parsing stopped.", merged[1].Error);
    }

    [Fact]
    public async Task RefreshFileResults_PicksUpResultRecordedOnStop()
    {
        var results = new List<OfflineFileResult>();
        var provider = new OfflineTestProvider("evtx", new[] { "big.evtx" }, new TaskCompletionSource().Task, results);

        var statuses = await ProviderLifecycleHelper.WaitForOfflineSourcesAsync(new IProvider[] { provider }, TimeSpan.FromMilliseconds(30));
        Assert.Equal("Not reached before parsing stopped.", statuses[0].Files[0].Error);

        results.Add(new OfflineFileResult("big.evtx", 1234, "Stopped before the end of the file.", null));
        var refreshed = ProviderLifecycleHelper.RefreshFileResults(statuses, new IProvider[] { provider });

        var file = Assert.Single(refreshed[0].Files);
        Assert.Equal(1234, file.Records);
        Assert.Equal("Stopped before the end of the file.", file.Error);
        Assert.True(refreshed[0].TimedOut);
    }

    private sealed class OfflineTestProvider : IOfflineSourceProvider
    {
        public OfflineTestProvider(string name, IReadOnlyList<string> sources, Task completion, IReadOnlyList<OfflineFileResult>? results = null)
        {
            Name = name;
            OfflineSourcePaths = sources;
            OfflineCompletion = completion;
            OfflineFileResults = results ?? sources.Select(p => new OfflineFileResult(p, 1, null, null)).ToList();
        }

        public string Name { get; }
        public IReadOnlyList<string> OfflineSourcePaths { get; }
        public Task OfflineCompletion { get; }
        public IReadOnlyList<OfflineFileResult> OfflineFileResults { get; }

        public event EventHandler<ActivityEvent>? EventProduced
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestProvider : IProvider
    {
        private readonly Action? _onStart;
        private readonly Action? _onStop;
        private readonly bool _throwIfCanceledBeforeStart;

        public TestProvider(string name, Action? onStart = null, Action? onStop = null, bool throwIfCanceledBeforeStart = false)
        {
            Name = name;
            _onStart = onStart;
            _onStop = onStop;
            _throwIfCanceledBeforeStart = throwIfCanceledBeforeStart;
        }

        public string Name { get; }

        public event EventHandler<ActivityEvent>? EventProduced
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            if (_throwIfCanceledBeforeStart)
                cancellationToken.ThrowIfCancellationRequested();
            _onStart?.Invoke();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            _onStop?.Invoke();
            return Task.CompletedTask;
        }
    }
}

