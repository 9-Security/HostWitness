using System;
using System.Collections.Generic;
using System.Linq;

namespace WinDFIR.Core.Snapshot;

/// <summary>
/// Decides what the analyst is told before a snapshot export: errors block it, warnings ask for confirmation.
/// Pure so the wording and the rules are testable; the host only shows the message.
/// </summary>
public static class SnapshotPreflightGate
{
    public enum Decision
    {
        /// <summary>Nothing to report; export.</summary>
        Proceed,

        /// <summary>Warnings: ask whether to continue.</summary>
        Confirm,

        /// <summary>Errors: tell the analyst and do not export.</summary>
        Block
    }

    /// <summary>What to do and, unless <see cref="Decision.Proceed"/>, the message to show.</summary>
    public sealed record Outcome(Decision Decision, string Message);

    public static Outcome Evaluate(PreflightReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.HasErrors)
            return new Outcome(Decision.Block, BuildMessage(report, includeContinuePrompt: false));

        var operational = OperationalWarnings(report);
        if (PreflightReportBuilder.MergeWarnings(report.Warnings, operational).Length == 0)
            return new Outcome(Decision.Proceed, string.Empty);
        return new Outcome(Decision.Confirm, BuildMessage(report, includeContinuePrompt: true, operational));
    }

    /// <summary>Export-time problems not already in the report's own warnings (output folder, space, VSS).</summary>
    public static List<string> OperationalWarnings(PreflightReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var warnings = new List<string>();
        if (report.OutputDirectoryWritable == false)
            warnings.Add("Output directory is not writable.");

        if (report.AvailableFreeSpaceBytes is { } free && free < report.MinimumRecommendedFreeSpaceBytes)
            warnings.Add($"Available free space is below the recommended minimum ({FormatBytes(free)} available).");

        if (report.UseVssSnapshots && !report.VssServiceRunning)
            warnings.Add("VSS-backed export is enabled, but the Volume Shadow Copy service is not running.");

        if (report.UseVssSnapshots && !report.IsAdministrator)
            warnings.Add("Administrator privileges are recommended for VSS-backed export.");
        return warnings;
    }

    public static string BuildMessage(
        PreflightReport report,
        bool includeContinuePrompt,
        IReadOnlyCollection<string>? additionalWarnings = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var lines = new List<string>();
        if (report.Errors.Length > 0)
        {
            lines.Add("Preflight errors:");
            lines.AddRange(report.Errors.Select(error => $"- {error}"));
        }

        var warnings = PreflightReportBuilder.MergeWarnings(report.Warnings, additionalWarnings);
        if (warnings.Length > 0)
        {
            if (lines.Count > 0)
                lines.Add(string.Empty);

            lines.Add("Preflight warnings:");
            lines.AddRange(warnings.Select(warning => $"- {warning}"));
        }

        if (!string.IsNullOrWhiteSpace(report.OutputDirectory))
        {
            if (lines.Count > 0)
                lines.Add(string.Empty);

            lines.Add($"Output directory: {report.OutputDirectory}");
        }

        if (includeContinuePrompt)
        {
            lines.Add(string.Empty);
            lines.Add("Continue export?");
        }

        return string.Join(Environment.NewLine, lines);
    }

    public static string FormatBytes(long value)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = value;
        var unitIndex = 0;
        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return $"{size:0.##} {units[unitIndex]}";
    }
}
