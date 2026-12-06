using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinDFIR.Core.Index;

namespace WinDFIR.Core.Snapshot;

/// <summary>
/// Opening a snapshot for review: resolve the bundle once, verify its integrity, import it and assess its
/// collection trust, all against the same folder (a parent folder's manifest must not vouch for a child bundle).
/// Split in two steps so a host can ask the analyst about a failed or missing integrity check in between.
/// </summary>
public static class SnapshotOpenService
{
    /// <summary>The resolved bundle folder and the result of verifying it.</summary>
    public sealed record Verified(string FolderPath, SnapshotIntegrityVerificationResult Integrity)
    {
        /// <summary>Integrity was not verified, so the analyst should be asked before opening.</summary>
        public bool NeedsConfirmation => Integrity.Status != SnapshotIntegrityStatus.Verified;
    }

    /// <summary>A loaded snapshot with its trust report, or <see cref="IsEmpty"/> when it holds no events.</summary>
    public sealed record Loaded(string FolderPath, SnapshotActivityIndex? Index, CollectionTrustReport? TrustReport)
    {
        public bool IsEmpty => Index is null;
    }

    /// <summary>The warning shown before opening a snapshot that is not verified.</summary>
    public sealed record IntegrityPrompt(string Title, string Message);

    public const int MaxIssuesShown = 5;

    /// <summary>Resolves the bundle under <paramref name="folderPath"/> and verifies its integrity.</summary>
    public static async Task<Verified> VerifyAsync(string folderPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderPath);
        var bundle = SnapshotBundleLocator.Resolve(folderPath) ?? folderPath;
        var integrity = await SnapshotIntegrityVerifier.VerifyFolderAsync(bundle, cancellationToken);
        return new Verified(bundle, integrity);
    }

    /// <summary>
    /// Imports the verified bundle and assesses its trust (with the integrity status found in
    /// <see cref="VerifyAsync"/>). The trust report is built before the result is returned, so a host never holds
    /// a loaded timeline without its report.
    /// </summary>
    public static async Task<Loaded> LoadAsync(Verified verified, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verified);
        var index = await SnapshotImporter.LoadFromFolderAsync(verified.FolderPath, cancellationToken);
        if (index.EventCount == 0)
            return new Loaded(verified.FolderPath, null, null);
        var trust = CollectionTrustAssessor.AssessFolder(verified.FolderPath, verified.Integrity.Status);
        return new Loaded(verified.FolderPath, index, trust);
    }

    /// <summary>Title and text asking whether to open a snapshot whose integrity is not verified; null when verified.</summary>
    public static IntegrityPrompt? BuildIntegrityPrompt(SnapshotIntegrityVerificationResult integrity)
    {
        ArgumentNullException.ThrowIfNull(integrity);
        if (integrity.Status == SnapshotIntegrityStatus.Verified)
            return null;

        var unverified = integrity.Status == SnapshotIntegrityStatus.Unverified;
        var title = unverified ? "Snapshot Not Verified" : "Snapshot Integrity Failed";
        var intro = unverified ? "Snapshot integrity could not be verified." : "Snapshot integrity verification failed.";
        var issueLines = integrity.Issues.Count > 0
            ? string.Join("\n", integrity.Issues.Take(MaxIssuesShown).Select(issue => TextSanitizer.ForDisplay(issue, 500)))
            : "No details were reported.";
        var truncatedSuffix = integrity.Issues.Count > MaxIssuesShown
            ? $"\n...and {integrity.Issues.Count - MaxIssuesShown} more issue(s)."
            : string.Empty;
        return new IntegrityPrompt(title, $"{intro}\n\n{issueLines}{truncatedSuffix}\n\nOpen snapshot anyway?");
    }
}

