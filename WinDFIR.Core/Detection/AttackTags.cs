using System.Globalization;

namespace WinDFIR.Core.Detection;

/// <summary>
/// MITRE ATT&amp;CK tags of a Sigma rule, split by kind. Sigma writes them as <c>attack.execution</c> (tactic),
/// <c>attack.t1059.001</c> (technique), <c>attack.g0007</c> (group) and <c>attack.s0002</c> (software).
/// </summary>
public sealed class AttackTags
{
    /// <summary>
    /// Enterprise tactics in kill-chain order; used to sort tactic groups. ATT&amp;CK v18 split Defense Evasion into
    /// Stealth and Defense Impairment; SigmaHQ rules use both generations, so all three keep that position.
    /// </summary>
    public static readonly IReadOnlyList<string> TacticOrder = new[]
    {
        "reconnaissance", "resource-development", "initial-access", "execution", "persistence",
        "privilege-escalation", "defense-evasion", "stealth", "defense-impairment", "credential-access", "discovery",
        "lateral-movement", "collection", "command-and-control", "exfiltration", "impact"
    };

    private AttackTags(IReadOnlyList<string> tactics, IReadOnlyList<string> techniques, IReadOnlyList<string> groupsAndSoftware)
    {
        Tactics = tactics;
        Techniques = techniques;
        GroupsAndSoftware = groupsAndSoftware;
    }

    /// <summary>Tactic short names as written in the tag, lower case (e.g. <c>defense-evasion</c>).</summary>
    public IReadOnlyList<string> Tactics { get; }

    /// <summary>Technique IDs in MITRE form (e.g. <c>T1059.001</c>).</summary>
    public IReadOnlyList<string> Techniques { get; }

    /// <summary>Group and software IDs (e.g. <c>G0007</c>, <c>S0002</c>).</summary>
    public IReadOnlyList<string> GroupsAndSoftware { get; }

    public static AttackTags Parse(IEnumerable<string> tags)
    {
        var tactics = new List<string>();
        var techniques = new List<string>();
        var others = new List<string>();
        foreach (var raw in tags)
        {
            var tag = raw.Trim().ToLowerInvariant();
            if (!tag.StartsWith("attack.", StringComparison.Ordinal) || tag.Length == "attack.".Length)
                continue;
            var value = tag["attack.".Length..];
            if (IsId(value, 't'))
                AddOnce(techniques, value.ToUpperInvariant());
            else if (IsId(value, 'g') || IsId(value, 's'))
                AddOnce(others, value.ToUpperInvariant());
            else
                AddOnce(tactics, value);
        }
        return new AttackTags(tactics, techniques, others);
    }

    /// <summary><c>defense-evasion</c> → <c>Defense Evasion</c>, <c>command-and-control</c> → <c>Command and Control</c>.</summary>
    public static string TacticDisplayName(string tactic)
    {
        var words = tactic.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
            .Select((word, i) => i > 0 && word is "and" or "of" ? word : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(word));
        return string.Join(' ', words);
    }

    /// <summary>Kill-chain position of a tactic; unknown tactics sort after the known ones.</summary>
    public static int TacticRank(string tactic)
    {
        for (var i = 0; i < TacticOrder.Count; i++)
        {
            if (string.Equals(TacticOrder[i], tactic, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return TacticOrder.Count;
    }

    /// <summary>True for <c>t1059</c>, <c>t1059.001</c>, <c>g0007</c> style IDs with the given prefix.</summary>
    private static bool IsId(string value, char prefix)
    {
        if (value.Length < 5 || value[0] != prefix)
            return false;
        var dot = value.IndexOf('.');
        var main = dot < 0 ? value[1..] : value[1..dot];
        if (main.Length != 4 || !main.All(char.IsAsciiDigit))
            return false;
        if (dot < 0)
            return true;
        var sub = value[(dot + 1)..];
        return prefix == 't' && sub.Length == 3 && sub.All(char.IsAsciiDigit);
    }

    private static void AddOnce(List<string> list, string value)
    {
        if (!list.Contains(value))
            list.Add(value);
    }
}
