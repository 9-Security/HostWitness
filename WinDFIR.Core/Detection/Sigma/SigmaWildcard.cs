using System.Text;
using System.Text.RegularExpressions;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>A compiled Sigma string value.</summary>
internal interface ISigmaPattern
{
    /// <param name="ev">The event being evaluated, used to report a regex timeout.</param>
    bool IsMatch(string value, SigmaEventView ev);
}

/// <summary>
/// Sigma string values: <c>*</c> matches any sequence and <c>?</c> one character; <c>\*</c>, <c>\?</c> and
/// <c>\\</c> are literal; any other backslash is literal. Values without wildcards compile to plain string
/// comparisons, the rest to an anchored, time-limited regex.
/// </summary>
internal static class SigmaWildcard
{
    internal enum Mode
    {
        Equals,
        Contains,
        StartsWith,
        EndsWith
    }

    public static ISigmaPattern Compile(string value, Mode mode, bool cased)
    {
        var regex = new StringBuilder();
        var literal = new StringBuilder();
        var hasWildcard = false;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\\' && i + 1 < value.Length && value[i + 1] is '*' or '?' or '\\')
            {
                literal.Append(value[i + 1]);
                regex.Append(Regex.Escape(value[i + 1].ToString()));
                i++;
            }
            else if (c == '*')
            {
                hasWildcard = true;
                regex.Append(".*");
            }
            else if (c == '?')
            {
                hasWildcard = true;
                regex.Append('.');
            }
            else
            {
                literal.Append(c);
                regex.Append(Regex.Escape(c.ToString()));
            }
        }

        if (!hasWildcard)
            return CompileLiteral(literal.ToString(), mode, cased);

        var body = regex.ToString();
        var anchored = mode switch
        {
            Mode.Contains => body,
            Mode.StartsWith => "^" + body,
            Mode.EndsWith => body + @"\z",
            _ => "^" + body + @"\z"
        };
        // NonBacktracking runs in time linear in the input, so a wildcard-heavy rule or a padded field value
        // cannot make matching blow up; the timeout stays as a backstop.
        var options = RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        if (!cased)
            options |= RegexOptions.IgnoreCase;
        return new RegexPattern(new Regex(anchored, options, SigmaFieldMatcher.LinearRegexTimeout));
    }

    public static ISigmaPattern CompileLiteral(string value, Mode mode, bool cased) =>
        new LiteralPattern(value, mode, cased ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private sealed class LiteralPattern : ISigmaPattern
    {
        private readonly string _value;
        private readonly Mode _mode;
        private readonly StringComparison _comparison;

        public LiteralPattern(string value, Mode mode, StringComparison comparison)
        {
            _value = value;
            _mode = mode;
            _comparison = comparison;
        }

        public bool IsMatch(string value, SigmaEventView ev) => _mode switch
        {
            Mode.Contains => value.Contains(_value, _comparison),
            Mode.StartsWith => value.StartsWith(_value, _comparison),
            Mode.EndsWith => value.EndsWith(_value, _comparison),
            _ => string.Equals(value, _value, _comparison)
        };
    }

    private sealed class RegexPattern : ISigmaPattern
    {
        private readonly Regex _regex;

        public RegexPattern(Regex regex) => _regex = regex;

        public bool IsMatch(string value, SigmaEventView ev)
        {
            try
            {
                return _regex.IsMatch(value);
            }
            catch (RegexMatchTimeoutException)
            {
                ev.ReportRegexTimeout();
                return false;
            }
        }
    }
}
