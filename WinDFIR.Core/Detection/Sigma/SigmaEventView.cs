using System.Globalization;
using System.Text.Json;
using WinDFIR.Core.Entities;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>
/// Presents an <see cref="ActivityEvent"/> produced by the event log provider under Sigma's Windows field names.
/// The provider stores each record's named <c>EventData</c> values under their own names (Image, CommandLine,
/// TargetObject, ...), which are the names Sigma rules use; only the System-level fields are renamed here.
/// </summary>
internal sealed class SigmaEventView
{
    /// <summary>Sigma's System-level field names and where the event log provider stores them.</summary>
    private static readonly Dictionary<string, string> SystemFieldAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EventID"] = "EventId",
        ["Channel"] = "LogName",
        ["Provider_Name"] = "Source",
        ["Computer"] = "MachineName"
    };

    private readonly ActivityEvent _event;
    private readonly SigmaScanCounters _counters;
    private Dictionary<string, string?>? _caseInsensitiveFields;

    public SigmaEventView(ActivityEvent activityEvent, SigmaScanCounters counters)
    {
        _event = activityEvent;
        _counters = counters;
        Channel = ToText(activityEvent.Fields.GetValueOrDefault("LogName"));
        EventId = int.TryParse(ToText(activityEvent.Fields.GetValueOrDefault("EventId")), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    public ActivityEvent Event => _event;

    public string? Channel { get; }

    public int? EventId { get; }

    /// <summary>Rule field name → event field name for the log source alternative being evaluated.</summary>
    public IReadOnlyDictionary<string, string>? FieldMap { get; set; }

    public string? GetField(string sigmaName)
    {
        var name = Resolve(sigmaName);
        if (_event.Fields.TryGetValue(name, out var exact))
            return ToText(exact);

        _caseInsensitiveFields ??= _event.Fields
            .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => ToText(g.First().Value), StringComparer.OrdinalIgnoreCase);
        return _caseInsensitiveFields.GetValueOrDefault(name);
    }

    public bool HasField(string sigmaName) => GetField(sigmaName) is not null;

    /// <summary>Every field value as text, for keyword (field-less) search.</summary>
    public IEnumerable<string> AllValues()
    {
        foreach (var value in _event.Fields.Values)
        {
            var text = ToText(value);
            if (!string.IsNullOrEmpty(text))
                yield return text;
        }
    }

    public void ReportRegexTimeout() => _counters.RegexTimeouts++;

    private string Resolve(string sigmaName)
    {
        if (FieldMap is not null && FieldMap.TryGetValue(sigmaName, out var mapped))
            return mapped;
        return SystemFieldAliases.TryGetValue(sigmaName, out var alias) ? alias : sigmaName;
    }

    /// <summary>Field values may be strings, numbers, or JsonElements (from an imported snapshot).</summary>
    internal static string? ToText(object? value) => value switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement e => e.GetRawText(),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };
}

/// <summary>Mutable counters shared by one scan.</summary>
internal sealed class SigmaScanCounters
{
    public int RegexTimeouts { get; set; }
}
