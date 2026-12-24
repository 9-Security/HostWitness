using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>
/// One compiled <c>field|modifiers: values</c> item of a Sigma selection. Values are OR-ed unless the
/// <c>all</c> modifier is present. Matching is case-insensitive unless <c>cased</c> is given (regexes are
/// case-sensitive unless the <c>i</c> sub-modifier is given), following the Sigma specification.
/// </summary>
internal sealed class SigmaFieldMatcher
{
    /// <summary>
    /// Upper bound on backtracking regex evaluation per value; rules can come from untrusted folders (ReDoS).
    /// </summary>
    internal static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Backstop for the linear-time (NonBacktracking) engine. It cannot blow up, but its first match on a long value
    /// builds the automaton and can take a few hundred ms on a loaded CPU; the strict ReDoS bound would then drop
    /// the value unmatched (a missed detection), so this only guards against pathological cases.
    /// </summary>
    internal static readonly TimeSpan LinearRegexTimeout = TimeSpan.FromSeconds(5);

    private static readonly string[] WindashVariants = { "-", "/", "–", "—", "―" };
    private static readonly Regex WindashPosition = new(@"(?<=^|\s)-", RegexOptions.CultureInvariant);

    private readonly Func<string?, SigmaEventView, bool>[] _valueMatchers;
    private readonly bool _all;

    private SigmaFieldMatcher(string fieldName, Func<string?, SigmaEventView, bool>[] valueMatchers, bool all, bool? exists)
    {
        FieldName = fieldName;
        _valueMatchers = valueMatchers;
        _all = all;
        Exists = exists;
    }

    public string FieldName { get; }

    /// <summary>Other fields the values name (the <c>fieldref</c> modifier compares against another field).</summary>
    public IReadOnlyList<string> ReferencedFields { get; private init; } = Array.Empty<string>();

    /// <summary>Set for the <c>exists</c> modifier: the field must (true) or must not (false) be present.</summary>
    public bool? Exists { get; }

    public bool Matches(SigmaEventView ev)
    {
        if (Exists.HasValue)
            return ev.HasField(FieldName) == Exists.Value;

        var value = ev.GetField(FieldName);
        if (_all)
        {
            foreach (var matcher in _valueMatchers)
            {
                if (!matcher(value, ev))
                    return false;
            }
            return _valueMatchers.Length > 0;
        }

        foreach (var matcher in _valueMatchers)
        {
            if (matcher(value, ev))
                return true;
        }
        return false;
    }

    /// <summary>Compiles <paramref name="fieldSpec"/> (<c>Field|mod1|mod2</c>) with its YAML scalar values.</summary>
    /// <param name="values">Scalar values; null for YAML null.</param>
    public static SigmaFieldMatcher Compile(string fieldSpec, IReadOnlyList<string?> values)
    {
        var parts = fieldSpec.Split('|');
        var fieldName = parts[0].Trim();
        if (fieldName.Length == 0)
            throw new SigmaRuleException($"Empty field name in '{fieldSpec}'.");

        var modifiers = new List<string>();
        for (var i = 1; i < parts.Length; i++)
            modifiers.Add(parts[i].Trim().ToLowerInvariant());

        var all = false;
        var cased = false;
        var regexOptions = RegexOptions.None;
        string? compare = null;            // contains | startswith | endswith | re | cidr | gt | gte | lt | lte | exists | fieldref
        var transforms = new List<string>(); // applied in order: wide/utf16*, base64, base64offset, windash

        foreach (var modifier in modifiers)
        {
            switch (modifier)
            {
                case "all": all = true; break;
                case "cased": cased = true; break;
                case "i": regexOptions |= RegexOptions.IgnoreCase; break;
                case "m": regexOptions |= RegexOptions.Multiline; break;
                case "s": regexOptions |= RegexOptions.Singleline; break;
                case "wide":
                case "utf16le":
                case "utf16be":
                case "utf16":
                case "base64":
                case "base64offset":
                case "windash":
                    transforms.Add(modifier);
                    break;
                case "contains":
                case "startswith":
                case "endswith":
                case "re":
                case "cidr":
                case "gt":
                case "gte":
                case "lt":
                case "lte":
                case "exists":
                case "fieldref":
                    compare = CombineComparison(compare, modifier, fieldName);
                    break;
                default:
                    throw new SigmaRuleException($"Unsupported modifier '{modifier}' on '{fieldName}'.");
            }
        }

        if (compare == "exists")
        {
            if (values.Count != 1 || !bool.TryParse(values[0], out var mustExist))
                throw new SigmaRuleException($"'exists' on '{fieldName}' needs a single true/false value.");
            return new SigmaFieldMatcher(fieldName, Array.Empty<Func<string?, SigmaEventView, bool>>(), all: false, exists: mustExist);
        }

        if (values.Count == 0)
            throw new SigmaRuleException($"Field '{fieldName}' has no values.");

        var matchers = new List<Func<string?, SigmaEventView, bool>>();
        foreach (var raw in values)
        {
            if (raw is null)
            {
                if (transforms.Count > 0 || compare is not null)
                    throw new SigmaRuleException($"null value with modifiers on '{fieldName}'.");
                matchers.Add(static (v, _) => string.IsNullOrEmpty(v));
                continue;
            }

            foreach (var expanded in ApplyTransforms(raw, transforms))
                matchers.Add(CompileComparison(fieldName, expanded, compare, cased, regexOptions, transforms.Count > 0));
        }

        return new SigmaFieldMatcher(fieldName, matchers.ToArray(), all, exists: null)
        {
            ReferencedFields = compare?.StartsWith("fieldref", StringComparison.Ordinal) == true
                ? values.Where(v => v is not null).Select(v => v!.Trim()).ToArray()
                : Array.Empty<string>()
        };
    }

    /// <summary>Compiles a keyword (field-less) value: matches when any field value contains it.</summary>
    public static Func<SigmaEventView, bool> CompileKeyword(string keyword)
    {
        var pattern = SigmaWildcard.Compile(keyword, SigmaWildcard.Mode.Contains, cased: false);
        return ev =>
        {
            foreach (var value in ev.AllValues())
            {
                if (pattern.IsMatch(value, ev))
                    return true;
            }
            return false;
        };
    }

    /// <summary>
    /// Merges a comparison modifier into the one already seen. Only <c>fieldref</c> combines with
    /// contains/startswith/endswith (in either order); any other pair is a conflict.
    /// </summary>
    private static string CombineComparison(string? current, string modifier, string fieldName)
    {
        if (current is null)
            return modifier;
        if (current == "fieldref" && modifier is "contains" or "startswith" or "endswith")
            return "fieldref|" + modifier;
        if (modifier == "fieldref" && current is "contains" or "startswith" or "endswith")
            return "fieldref|" + current;
        throw new SigmaRuleException($"Conflicting modifiers '{current}' and '{modifier}' on '{fieldName}'.");
    }

    /// <summary>
    /// Compiles a field-less keyword list with modifiers (<c>'|all': [...]</c>): each keyword is searched in
    /// every field value; with <c>all</c> every keyword must be found, otherwise any one.
    /// </summary>
    public static Func<SigmaEventView, bool> CompileKeywordList(string spec, IReadOnlyList<string?> values)
    {
        var all = false;
        foreach (var modifier in spec.Split('|').Skip(1).Select(m => m.Trim().ToLowerInvariant()))
        {
            switch (modifier)
            {
                case "all": all = true; break;
                case "contains": break; // keywords already match as substrings
                default: throw new SigmaRuleException($"Unsupported keyword modifier '{modifier}'.");
            }
        }

        if (values.Count == 0 || values.Any(v => v is null))
            throw new SigmaRuleException($"Keyword list '{spec}' needs non-null values.");
        var keywords = values.Select(v => CompileKeyword(v!)).ToArray();
        return all ? ev => keywords.All(k => k(ev)) : ev => keywords.Any(k => k(ev));
    }

    private static IEnumerable<string> ApplyTransforms(string value, List<string> transforms)
    {
        IEnumerable<string> current = new[] { value };
        Func<string, byte[]>? encode = null;
        foreach (var transform in transforms)
        {
            switch (transform)
            {
                case "wide":
                case "utf16le":
                    encode = Encoding.Unicode.GetBytes;
                    break;
                case "utf16be":
                    encode = Encoding.BigEndianUnicode.GetBytes;
                    break;
                case "utf16":
                    // UTF-16LE with a byte-order mark; the other encodings carry no BOM.
                    encode = v => new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes(v)).ToArray();
                    break;
                case "base64":
                {
                    var bytesOf = encode ?? Encoding.UTF8.GetBytes;
                    current = current.Select(v => Convert.ToBase64String(bytesOf(v))).ToList();
                    encode = null;
                    break;
                }
                case "base64offset":
                {
                    var bytesOf = encode ?? Encoding.UTF8.GetBytes;
                    current = current.SelectMany(v => Base64Offsets(bytesOf(v))).ToList();
                    encode = null;
                    break;
                }
                case "windash":
                    current = current.SelectMany(Windash).Distinct(StringComparer.Ordinal).ToList();
                    break;
            }
        }

        if (encode is not null)
            throw new SigmaRuleException("An encoding modifier (wide/utf16) must be followed by base64 or base64offset.");
        return current;
    }

    /// <summary>The three base64 renderings of <paramref name="bytes"/> at stream offsets 0, 1 and 2 (Sigma <c>base64offset</c>).</summary>
    private static IEnumerable<string> Base64Offsets(byte[] bytes)
    {
        int[] startTrim = { 0, 2, 3 };
        int[] endTrim = { 0, 3, 2 };
        for (var shift = 0; shift < 3; shift++)
        {
            var padded = new byte[shift + bytes.Length];
            Array.Fill(padded, (byte)' ', 0, shift);
            Array.Copy(bytes, 0, padded, shift, bytes.Length);
            var encoded = Convert.ToBase64String(padded);
            var end = encoded.Length - endTrim[(bytes.Length + shift) % 3];
            var start = startTrim[shift];
            if (end > start)
                yield return encoded[start..end];
        }
    }

    private static IEnumerable<string> Windash(string value)
    {
        foreach (var variant in WindashVariants)
            yield return WindashPosition.Replace(value, variant);
    }

    private static Func<string?, SigmaEventView, bool> CompileComparison(
        string fieldName, string value, string? compare, bool cased, RegexOptions regexOptions, bool literal)
    {
        switch (compare)
        {
            case "re":
                return CompileRegex(fieldName, value, regexOptions);
            case "cidr":
                return CompileCidr(fieldName, value);
            case "gt":
            case "gte":
            case "lt":
            case "lte":
                return CompileNumeric(fieldName, value, compare);
            case null:
            case "contains":
            case "startswith":
            case "endswith":
            {
                var mode = compare switch
                {
                    "contains" => SigmaWildcard.Mode.Contains,
                    "startswith" => SigmaWildcard.Mode.StartsWith,
                    "endswith" => SigmaWildcard.Mode.EndsWith,
                    _ => SigmaWildcard.Mode.Equals
                };
                // Encoded (base64/windash) values are literal strings: wildcards do not survive encoding.
                var pattern = literal
                    ? SigmaWildcard.CompileLiteral(value, mode, cased)
                    : SigmaWildcard.Compile(value, mode, cased);
                return (v, ev) => v is not null && pattern.IsMatch(v, ev);
            }
            default:
                if (compare.StartsWith("fieldref", StringComparison.Ordinal))
                    return CompileFieldRef(value, compare, cased);
                throw new SigmaRuleException($"Unsupported comparison '{compare}' on '{fieldName}'.");
        }
    }

    private static Func<string?, SigmaEventView, bool> CompileRegex(string fieldName, string pattern, RegexOptions options)
    {
        Regex regex;
        try
        {
            // Prefer the linear-time engine; constructs it cannot run (backreferences, lookarounds, atomic
            // groups) fall back to the backtracking engine, bounded per value by RegexTimeout.
            try
            {
                regex = new Regex(pattern, options | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, LinearRegexTimeout);
            }
            catch (NotSupportedException)
            {
                regex = new Regex(pattern, options | RegexOptions.CultureInvariant, RegexTimeout);
            }
        }
        catch (ArgumentException ex)
        {
            throw new SigmaRuleException($"Invalid regex on '{fieldName}': {ex.Message}");
        }

        return (v, ev) =>
        {
            if (v is null)
                return false;
            try
            {
                return regex.IsMatch(v);
            }
            catch (RegexMatchTimeoutException)
            {
                ev.ReportRegexTimeout();
                return false;
            }
        };
    }

    private static Func<string?, SigmaEventView, bool> CompileCidr(string fieldName, string value)
    {
        var slash = value.IndexOf('/');
        if (slash < 0 || !IPAddress.TryParse(value[..slash], out var network)
            || !int.TryParse(value[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix))
        {
            throw new SigmaRuleException($"Invalid CIDR '{value}' on '{fieldName}'.");
        }

        var networkBytes = network.GetAddressBytes();
        if (prefix > networkBytes.Length * 8)
            throw new SigmaRuleException($"Invalid CIDR prefix '{value}' on '{fieldName}'.");

        return (v, _) =>
        {
            if (v is null || !IPAddress.TryParse(v.Trim(), out var address))
                return false;
            if (address.IsIPv4MappedToIPv6 && networkBytes.Length == 4)
                address = address.MapToIPv4();
            var bytes = address.GetAddressBytes();
            if (bytes.Length != networkBytes.Length)
                return false;

            var fullBytes = prefix / 8;
            for (var i = 0; i < fullBytes; i++)
            {
                if (bytes[i] != networkBytes[i])
                    return false;
            }
            var remainingBits = prefix % 8;
            if (remainingBits == 0)
                return true;
            var mask = (byte)(0xFF << (8 - remainingBits));
            return (bytes[fullBytes] & mask) == (networkBytes[fullBytes] & mask);
        };
    }

    private static Func<string?, SigmaEventView, bool> CompileNumeric(string fieldName, string value, string compare)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold))
            throw new SigmaRuleException($"'{compare}' on '{fieldName}' needs a number.");

        return (v, _) =>
        {
            if (v is null || !double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var actual))
                return false;
            return compare switch
            {
                "gt" => actual > threshold,
                "gte" => actual >= threshold,
                "lt" => actual < threshold,
                _ => actual <= threshold
            };
        };
    }

    private static Func<string?, SigmaEventView, bool> CompileFieldRef(string otherField, string compare, bool cased)
    {
        var comparison = cased ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return (v, ev) =>
        {
            var other = ev.GetField(otherField);
            if (v is null || other is null)
                return false;
            return compare switch
            {
                "fieldref|contains" => v.Contains(other, comparison),
                "fieldref|startswith" => v.StartsWith(other, comparison),
                "fieldref|endswith" => v.EndsWith(other, comparison),
                _ => string.Equals(v, other, comparison)
            };
        };
    }
}
