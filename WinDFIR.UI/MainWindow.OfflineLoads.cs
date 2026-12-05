using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using WinDFIR.Core;
using WinDFIR.Providers;

namespace WinDFIR.UI;

/// <summary>Per-file outcome of the File ▸ Load ... offline loads: shown after each load and written to exports.</summary>
public partial class MainWindow
{
    /// <summary>Offline loads into the live session, written to the next export as <c>offlineSources</c>.</summary>
    private readonly List<OfflineSourceStatus> _offlineLoads = new();

    /// <summary>
    /// Records the load and returns text for the completion dialog listing any file that failed or lost records,
    /// with the icon to use (warning when evidence is incomplete).
    /// </summary>
    private string OfflineLoadNote(IOfflineSourceProvider provider, out MessageBoxImage icon)
    {
        var status = OfflineSourceManifest.FromCompletedRun(provider);
        _offlineLoads.Add(status);

        var problems = status.Files.Where(f => !f.IsComplete || f.Warning is not null).ToList();
        icon = status.AllFilesParsed ? MessageBoxImage.Information : MessageBoxImage.Warning;
        if (problems.Count == 0)
            return "";

        var text = new StringBuilder("\n\n");
        text.Append(status.AllFilesParsed ? "Notes:" : "INCOMPLETE — some evidence was not loaded:");
        foreach (var file in problems.Take(10))
            text.Append("\n• ").Append(TextSanitizer.ForDisplay(System.IO.Path.GetFileName(file.Path), 120)).Append(": ")
                .Append(TextSanitizer.ForDisplay(file.Error ?? file.Warning, 300))
                .Append($" ({file.Records:N0} record(s) loaded)");
        if (problems.Count > 10)
            text.Append($"\n• … {problems.Count - 10} more");
        return text.ToString();
    }
}
