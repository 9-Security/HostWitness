using System.Text.RegularExpressions;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>A compiled node of a Sigma <c>condition</c> expression.</summary>
internal abstract class SigmaConditionNode
{
    public abstract bool Evaluate(SigmaEventView ev);
}

/// <summary>A named search identifier (selection) of the rule's <c>detection</c> section.</summary>
internal sealed class SigmaSelection : SigmaConditionNode
{
    private readonly Func<SigmaEventView, bool> _predicate;

    public SigmaSelection(string name, Func<SigmaEventView, bool> predicate)
    {
        Name = name;
        _predicate = predicate;
    }

    public string Name { get; }

    public override bool Evaluate(SigmaEventView ev) => _predicate(ev);
}

/// <summary>
/// Parses a Sigma condition: identifiers, <c>and</c>, <c>or</c>, <c>not</c>, parentheses, and
/// <c>1 of</c>/<c>any of</c>/<c>all of</c> over an identifier pattern (<c>*</c> wildcard) or <c>them</c>
/// (every identifier not starting with <c>_</c>). Precedence: not &gt; and &gt; or. Aggregations
/// (<c>| count() ...</c>) are not supported and are rejected.
/// </summary>
internal sealed class SigmaConditionParser
{
    private static readonly Regex TokenPattern = new(
        @"\s*(?:(?<lp>\()|(?<rp>\))|(?<word>[A-Za-z0-9_*.\-]+)|(?<bad>\S))",
        RegexOptions.CultureInvariant);

    /// <summary>Bounds keep a hostile condition from overflowing the stack (recursive descent) or growing without limit.</summary>
    private const int MaxDepth = 64;
    private const int MaxTokens = 10_000;

    private readonly IReadOnlyDictionary<string, SigmaSelection> _selections;
    private readonly List<string> _tokens;
    private int _position;
    private int _depth;

    private SigmaConditionParser(string condition, IReadOnlyDictionary<string, SigmaSelection> selections)
    {
        _selections = selections;
        _tokens = Tokenize(condition);
    }

    public static SigmaConditionNode Parse(string condition, IReadOnlyDictionary<string, SigmaSelection> selections)
    {
        if (condition.Contains('|'))
            throw new SigmaRuleException("Aggregation conditions ('|') are not supported.");

        var parser = new SigmaConditionParser(condition, selections);
        if (parser._tokens.Count == 0)
            throw new SigmaRuleException("Empty condition.");

        var node = parser.ParseOr();
        if (parser._position != parser._tokens.Count)
            throw new SigmaRuleException($"Unexpected '{parser._tokens[parser._position]}' in condition.");
        return node;
    }

    private static List<string> Tokenize(string condition)
    {
        var tokens = new List<string>();
        foreach (Match match in TokenPattern.Matches(condition))
        {
            if (tokens.Count >= MaxTokens)
                throw new SigmaRuleException($"Condition has more than {MaxTokens} tokens.");
            if (match.Groups["bad"].Success)
                throw new SigmaRuleException($"Unexpected character '{match.Groups["bad"].Value}' in condition.");
            tokens.Add(match.Groups["lp"].Success ? "(" : match.Groups["rp"].Success ? ")" : match.Groups["word"].Value);
        }
        return tokens;
    }

    private string? Peek() => _position < _tokens.Count ? _tokens[_position] : null;

    private bool IsKeyword(string? token, string keyword) =>
        token is not null && string.Equals(token, keyword, StringComparison.OrdinalIgnoreCase);

    private string Next()
    {
        if (_position >= _tokens.Count)
            throw new SigmaRuleException("Condition ends unexpectedly.");
        return _tokens[_position++];
    }

    // and/or chains become one n-ary node (not a chain of binary nodes), so evaluation depth stays bounded by
    // the parenthesis/not depth, which is capped.
    private SigmaConditionNode ParseOr()
    {
        var terms = new List<SigmaConditionNode> { ParseAnd() };
        while (IsKeyword(Peek(), "or"))
        {
            _position++;
            terms.Add(ParseAnd());
        }
        return terms.Count == 1 ? terms[0] : new AnyNode(terms.ToArray());
    }

    private SigmaConditionNode ParseAnd()
    {
        var terms = new List<SigmaConditionNode> { ParseNot() };
        while (IsKeyword(Peek(), "and"))
        {
            _position++;
            terms.Add(ParseNot());
        }
        return terms.Count == 1 ? terms[0] : new AllNode(terms.ToArray());
    }

    private SigmaConditionNode ParseNot()
    {
        if (IsKeyword(Peek(), "not"))
        {
            _position++;
            EnterNesting();
            var inner = ParseNot();
            _depth--;
            return new NotNode(inner);
        }
        return ParsePrimary();
    }

    private void EnterNesting()
    {
        if (++_depth > MaxDepth)
            throw new SigmaRuleException($"Condition nests deeper than {MaxDepth} levels.");
    }

    private SigmaConditionNode ParsePrimary()
    {
        var token = Next();
        if (token == "(")
        {
            EnterNesting();
            var inner = ParseOr();
            _depth--;
            if (Next() != ")")
                throw new SigmaRuleException("Missing ')' in condition.");
            return inner;
        }

        if ((token == "1" || IsKeyword(token, "any") || IsKeyword(token, "all")) && IsKeyword(Peek(), "of"))
        {
            _position++;
            var target = Next();
            var members = ResolveQuantifierTarget(target);
            return token == "1" || IsKeyword(token, "any") ? new AnyNode(members) : new AllNode(members);
        }

        if (token is ")" || IsKeyword(token, "and") || IsKeyword(token, "or") || IsKeyword(token, "of"))
            throw new SigmaRuleException($"Unexpected '{token}' in condition.");

        if (!_selections.TryGetValue(token, out var selection))
            throw new SigmaRuleException($"Condition references unknown identifier '{token}'.");
        return selection;
    }

    private SigmaConditionNode[] ResolveQuantifierTarget(string target)
    {
        IEnumerable<SigmaSelection> members;
        if (IsKeyword(target, "them"))
        {
            members = _selections.Values.Where(s => !s.Name.StartsWith('_'));
        }
        else
        {
            // Glob match without a regex: a backtracking regex built from rule text could hang the loader.
            members = _selections.Values.Where(s => GlobMatch(target, s.Name));
        }

        var resolved = members.Cast<SigmaConditionNode>().ToArray();
        if (resolved.Length == 0)
            throw new SigmaRuleException($"'of {target}' matches no identifier.");
        return resolved;
    }

    /// <summary>
    /// Matches <paramref name="name"/> against a pattern where <c>*</c> is any sequence (case-sensitive, like
    /// identifiers). Greedy two-pointer algorithm: O(pattern × name) worst case, no backtracking blow-up.
    /// </summary>
    internal static bool GlobMatch(string pattern, string name)
    {
        int p = 0, n = 0, starP = -1, starN = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                starP = p++;
                starN = n;
            }
            else if (p < pattern.Length && pattern[p] == name[n])
            {
                p++;
                n++;
            }
            else if (starP >= 0)
            {
                p = starP + 1;
                n = ++starN;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }

    private sealed class NotNode : SigmaConditionNode
    {
        private readonly SigmaConditionNode _inner;

        public NotNode(SigmaConditionNode inner) => _inner = inner;

        public override bool Evaluate(SigmaEventView ev) => !_inner.Evaluate(ev);
    }

    private sealed class AnyNode : SigmaConditionNode
    {
        private readonly SigmaConditionNode[] _members;

        public AnyNode(SigmaConditionNode[] members) => _members = members;

        public override bool Evaluate(SigmaEventView ev) => _members.Any(m => m.Evaluate(ev));
    }

    private sealed class AllNode : SigmaConditionNode
    {
        private readonly SigmaConditionNode[] _members;

        public AllNode(SigmaConditionNode[] members) => _members = members;

        public override bool Evaluate(SigmaEventView ev) => _members.All(m => m.Evaluate(ev));
    }
}

/// <summary>OR of several alternative conditions (a rule whose <c>condition</c> is a list).</summary>
internal sealed class SigmaAnyCondition : SigmaConditionNode
{
    private readonly SigmaConditionNode[] _conditions;

    public SigmaAnyCondition(SigmaConditionNode[] conditions) => _conditions = conditions;

    public override bool Evaluate(SigmaEventView ev) => _conditions.Any(c => c.Evaluate(ev));
}
