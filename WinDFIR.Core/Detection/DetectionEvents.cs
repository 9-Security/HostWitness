using WinDFIR.Core.Detection.Sigma;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection;

/// <summary>
/// What counts as a HostWitness detection event: <c>Category = Detection</c> with a known <c>Detector</c> — a Sigma
/// rule match (<see cref="SigmaScanner"/>) or a built-in correlation hunt (<see cref="Hunts.HuntRunner"/>). Both carry
/// the same rule fields, so the Detections view, the Timeline ▲ markers and snapshots treat them alike.
/// </summary>
public static class DetectionEvents
{
    public const string DetectorCorrelation = "Correlation";

    /// <summary>True for any detection (Sigma or correlation), also after a snapshot round trip.</summary>
    public static bool IsDetection(ActivityEvent activityEvent) =>
        string.Equals(activityEvent.Category, SigmaScanner.DetectionCategory, StringComparison.Ordinal)
        && Detector(activityEvent) is SigmaScanner.DetectorSigma or DetectorCorrelation;

    /// <summary>True for a detection raised by a correlation hunt.</summary>
    public static bool IsCorrelation(ActivityEvent activityEvent) =>
        string.Equals(activityEvent.Category, SigmaScanner.DetectionCategory, StringComparison.Ordinal)
        && Detector(activityEvent) == DetectorCorrelation;

    private static string? Detector(ActivityEvent activityEvent) =>
        SigmaEventView.ToText(activityEvent.Fields.GetValueOrDefault(SigmaScanner.FieldDetector));
}
