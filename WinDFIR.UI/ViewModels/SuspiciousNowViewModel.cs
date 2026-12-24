using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using WinDFIR.Core;
using WinDFIR.Core.Entities;
using WinDFIR.Core.Index;
using WinDFIR.Core.Triage;

namespace WinDFIR.UI.ViewModels;

/// <summary>One row of the Suspicious Now list.</summary>
public sealed class SuspiciousNowRow
{
    public SuspiciousNowRow(SuspiciousProcess process)
    {
        Process = process;
        ReasonsText = TextSanitizer.ForDisplay(string.Join("; ", process.Reasons.Select(r => r.Text)), 2048);
        ImagePath = TextSanitizer.ForDisplay(process.Facts.ImagePath, 1024);
        Name = TextSanitizer.ForDisplay(process.Name, 260);
    }

    public SuspiciousProcess Process { get; }
    public string LevelText => Process.Level.ToString().ToLowerInvariant();
    public int Score => Process.Score;
    public string Name { get; }
    public int Pid => Process.Facts.Pid;
    public string ReasonsText { get; }
    public string ImagePath { get; }
    public string UserName => TextSanitizer.ForDisplay(Process.UserName, 260);
    public string Signature => Process.Facts.Signature;
}

/// <summary>
/// The processes running at the time of the index, ranked by <see cref="SuspiciousProcesses"/>. Follows the index the
/// Timeline shows (live session or open snapshot).
/// </summary>
public class SuspiciousNowViewModel : BaseViewModel
{
    public const string NoProcessesReason =
        "No running processes recorded yet. The list is built from the Live Process provider; on a snapshot, from the processes it recorded.";
    public const string NothingStandsOutReason = "No running process matches any rule at this level. Choose \"All\" to see the low-scoring ones.";

    private IActivityIndex _index;
    private List<SuspiciousNowRow> _all = new();
    private SuspicionLevel _minLevel = SuspicionLevel.Medium;
    private string _filterText = string.Empty;
    private SuspiciousNowRow? _selected;
    private string _detailsText = string.Empty;
    private string _emptyReason = NoProcessesReason;
    private string _summaryText = string.Empty;
    private string? _refreshError;
    private int _runningCount;
    private long _evicted;
    private DateTime? _observedSince;
    private Task? _running;
    private volatile bool _refreshPending;

    /// <param name="observedSince">Start of the live session for the live index (restored events are ignored); null for a snapshot.</param>
    public SuspiciousNowViewModel(IActivityIndex index, DateTime? observedSince = null)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        _observedSince = observedSince;
    }

    public ObservableCollection<SuspiciousNowRow> Rows { get; } = new();

    /// <summary>Hide processes below this level.</summary>
    public SuspicionLevel MinLevel
    {
        get => _minLevel;
        set
        {
            if (SetProperty(ref _minLevel, value))
                Rebuild();
        }
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value ?? string.Empty))
                Rebuild();
        }
    }

    public SuspiciousNowRow? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
            {
                DetailsText = value is null ? string.Empty : FormatDetails(value.Process);
                OnPropertyChanged(nameof(HasSelection));
            }
        }
    }

    public bool HasSelection => _selected is not null;

    public string DetailsText
    {
        get => _detailsText;
        private set => SetProperty(ref _detailsText, value);
    }

    public string EmptyReason
    {
        get => _emptyReason;
        private set => SetProperty(ref _emptyReason, value);
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    /// <summary>Switch to another index (open/close snapshot) and reload.</summary>
    public void SetIndex(IActivityIndex index, DateTime? observedSince = null)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        _observedSince = observedSince;
        Refresh();
    }

    public void Refresh() => _ = RefreshAsync();

    /// <summary>Re-ranks off the UI thread; a call during a refresh queues one more pass.</summary>
    public Task RefreshAsync()
    {
        if (_running is { IsCompleted: false })
        {
            _refreshPending = true;
            return _running;
        }
        return _running = RefreshLoopAsync();
    }

    private async Task RefreshLoopAsync()
    {
        do
        {
            _refreshPending = false;
            var index = _index;
            var since = _observedSince;
            try
            {
                var (ranked, running) = await Task.Run(() =>
                {
                    var processes = index.GetEventsByCategory("Process").ToList();
                    var result = SuspiciousProcesses.Rank(processes, index.GetEventsByCategory("Network").ToList(),
                        index.GetEventsByCategory("Anomaly").ToList(), since);
                    return (result, SuspiciousProcesses.CountRunning(processes, since));
                });
                _all = ranked.Select(p => new SuspiciousNowRow(p)).ToList();
                _runningCount = running;
                _evicted = index is IActivityIndexChangeFeed feed ? feed.EvictedEvents : 0;
                _refreshError = null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Keep the last list, and say it is stale instead of failing silently.
                _refreshError = TextSanitizer.ForDisplay(ex.Message, 300);
            }
            Rebuild();
        } while (_refreshPending);
    }

    private void Rebuild()
    {
        var keep = _selected?.Process.Key;
        var filtered = _all.Where(r => r.Process.Level >= _minLevel && Matches(r)).ToList();
        Rows.Clear();
        foreach (var row in filtered)
            Rows.Add(row);
        Selected = keep is null ? null : filtered.FirstOrDefault(r => r.Process.Key == keep);

        EmptyReason = filtered.Count > 0 ? string.Empty : _runningCount == 0 && _all.Count == 0 ? NoProcessesReason : NothingStandsOutReason;
        var high = _all.Count(r => r.Process.Level == SuspicionLevel.High);
        var medium = _all.Count(r => r.Process.Level == SuspicionLevel.Medium);
        SummaryText = FormatSummary(_runningCount, high, medium, _all.Count - high - medium, filtered.Count, _evicted, _refreshError);
    }

    internal static string FormatSummary(int running, int high, int medium, int low, int shown, long evicted, string? refreshError)
    {
        var text = $"{running:N0} running process(es): {high} high, {medium} medium, {low} low. Showing {shown}. Leads to check, not verdicts.";
        // Start events are emitted once, so they are the oldest in the index and the first to be evicted.
        if (evicted > 0)
            text += $" The index dropped {evicted:N0} old event(s) at its size limit; processes that started long ago may be missing.";
        if (refreshError is not null)
            text += $" Last refresh failed ({refreshError}); the list may be out of date.";
        return text;
    }

    private bool Matches(SuspiciousNowRow row)
    {
        if (_filterText.Length == 0)
            return true;
        return row.Name.Contains(_filterText, StringComparison.OrdinalIgnoreCase)
               || row.ImagePath.Contains(_filterText, StringComparison.OrdinalIgnoreCase)
               || row.ReasonsText.Contains(_filterText, StringComparison.OrdinalIgnoreCase)
               || row.Pid.ToString().Equals(_filterText, StringComparison.Ordinal);
    }

    internal static string FormatDetails(SuspiciousProcess p)
    {
        var text = new StringBuilder();
        // Every value comes from the host (process names, paths, command lines): cleaned per line, so a crafted
        // value cannot forge extra lines such as a fake reason.
        void Line(string label, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                text.AppendLine($"{label,-15}{TextSanitizer.ForDisplay(value, 4096)}");
        }

        text.AppendLine($"{TextSanitizer.ForDisplay(p.Name, 260)} (PID {p.Facts.Pid}): score {p.Score}, {p.Level}");
        text.AppendLine();
        text.AppendLine("Why it is listed");
        foreach (var reason in p.Reasons)
            text.AppendLine($"  +{reason.Weight}  {TextSanitizer.ForDisplay(reason.Text, 1024)}");
        text.AppendLine();
        Line("Image:", p.Facts.ImagePath);
        Line("Command line:", p.Facts.CommandLine);
        Line("Parent:", p.Facts.ParentImagePath);
        Line("User:", p.UserName);
        Line("Integrity:", p.Facts.Integrity);
        Line("Signature:", p.Publisher.Length > 0 ? $"{p.Facts.Signature} ({p.Publisher})" : p.Facts.Signature);
        if (p.Key.CreateTime != default)
            Line("Started (UTC):", p.Key.CreateTime.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        return text.ToString();
    }
}
