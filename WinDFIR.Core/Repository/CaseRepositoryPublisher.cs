using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace WinDFIR.Core.Repository;

/// <summary>
/// Publishes a finished snapshot bundle to a case repository (filesystem path or HTTP intake URL) for both hosts:
/// creates the sink, owns its <see cref="HttpClient"/>, turns any failure into a failed outcome, and words the
/// result once, so the Agent console and the UI dialog report the same thing.
/// </summary>
public static class CaseRepositoryPublisher
{
    /// <summary>Longest issue or error text kept (it can come from a remote intake server).</summary>
    public const int MaxIssueLength = 500;

    /// <summary>The outcome of one publish.</summary>
    /// <param name="Succeeded">Published, or already present in the repository.</param>
    /// <param name="Result">The sink's result; null when the sink could not be created or threw.</param>
    /// <param name="Summary">One line describing what happened.</param>
    /// <param name="Issues">Why it failed (sanitized); empty on success.</param>
    public sealed record Outcome(bool Succeeded, BundlePublishResult? Result, string Summary, IReadOnlyList<string> Issues);

    /// <param name="target">Repository: an http(s):// intake URL or a filesystem path.</param>
    /// <param name="token">Intake bearer token (HTTP only).</param>
    /// <param name="bundleFolder">The bundle, or a parent holding a single <c>snapshot_*</c> child.</param>
    /// <param name="allowPlaintextToken">Allow sending the token over http:// to another machine.</param>
    /// <param name="onPublishing">Told where the bundle is going, once the target is understood.</param>
    public static async Task<Outcome> PublishAsync(
        string target,
        string? token,
        string bundleFolder,
        bool allowPlaintextToken = false,
        Action<string>? onPublishing = null,
        IProgress<BundlePublishProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        HttpClient? httpClient = null;
        try
        {
            var sink = ArtifactSinkFactory.Create(target, token, out httpClient, allowPlaintextToken);
            onPublishing?.Invoke(Clean(sink.Describe()));
            var result = await sink.PublishBundleAsync(bundleFolder, progress, cancellationToken).ConfigureAwait(false);
            return FromResult(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new Outcome(false, null, "Publish failed.", new[] { Clean(ex.Message) });
        }
        finally
        {
            httpClient?.Dispose();
        }
    }

    /// <summary>Words a sink result (pure; the counts and paths come from the sink).</summary>
    public static Outcome FromResult(BundlePublishResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Status switch
        {
            BundlePublishStatus.Published => new Outcome(true, result,
                $"Published to {Clean(result.DestinationPath)} ({result.FilesCopied} file(s) copied, " +
                $"{result.FilesSkipped} already present, {result.BytesCopied:N0} bytes).",
                Array.Empty<string>()),
            BundlePublishStatus.AlreadyPresent => new Outcome(true, result,
                $"Already present in the repository (collectionId {Clean(result.CollectionId)}); nothing to do.",
                Array.Empty<string>()),
            _ => new Outcome(false, result, "Publish failed.",
                result.Issues.Count > 0 ? result.Issues.Select(Clean).ToList() : new List<string> { "No details were reported." })
        };
    }

    private static string Clean(string? text) => TextSanitizer.ForDisplay(text, MaxIssueLength);
}
