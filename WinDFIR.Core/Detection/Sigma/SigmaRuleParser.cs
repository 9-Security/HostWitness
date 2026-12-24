using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>
/// Parses and compiles one Sigma rule document. Input may come from an untrusted folder, so YAML anchors and
/// aliases are refused (alias expansion can blow up exponentially), node count is bounded, and every
/// unsupported construct raises <see cref="SigmaRuleException"/> instead of being approximated.
/// </summary>
internal static class SigmaRuleParser
{
    private const int MaxYamlNodes = 100_000;

    /// <summary>Real rules nest a handful of levels; deep nesting would overflow YamlDotNet's recursive loader.</summary>
    private const int MaxYamlDepth = 64;

    /// <summary>Longest search-identifier name accepted (names are matched by 'N of' patterns).</summary>
    internal const int MaxIdentifierLength = 256;

    public static SigmaRule Parse(string yaml, string sourcePath, SigmaRuleOrigin origin)
    {
        PrecheckYaml(yaml);

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException ex)
        {
            throw new SigmaRuleException($"Invalid YAML: {ex.Message}");
        }

        if (stream.Documents.Count != 1)
            throw new SigmaRuleException("Multi-document rule files (rule collections) are not supported.");
        if (stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new SigmaRuleException("Rule is not a YAML mapping.");

        var type = Scalar(root, "type");
        if (!string.IsNullOrEmpty(type))
            throw new SigmaRuleException($"Rule type '{type}' (correlation/filter) is not supported.");

        var title = Scalar(root, "title");
        if (string.IsNullOrWhiteSpace(title))
            throw new SigmaRuleException("Rule has no title.");

        var status = Scalar(root, "status");
        if (status is "deprecated" or "unsupported")
            throw new SigmaRuleException($"Rule status is '{status}'.");

        if (Child(root, "logsource") is not YamlMappingNode logsource)
            throw new SigmaRuleException("Rule has no logsource.");
        var target = SigmaLogSource.Resolve(Scalar(logsource, "product"), Scalar(logsource, "category"), Scalar(logsource, "service"));

        if (Child(root, "detection") is not YamlMappingNode detection)
            throw new SigmaRuleException("Rule has no detection section.");

        var id = Scalar(root, "id");
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var condition = CompileDetection(detection, fields);
        return new SigmaRule
        {
            Id = string.IsNullOrWhiteSpace(id) ? sourcePath : id.Trim(),
            Title = title.Trim(),
            Status = status,
            Description = Scalar(root, "description")?.Trim(),
            Author = Scalar(root, "author")?.Trim(),
            Level = ParseLevel(Scalar(root, "level")),
            Tags = ScalarList(root, "tags"),
            References = ScalarList(root, "references"),
            FalsePositives = ScalarList(root, "falsepositives"),
            SourcePath = sourcePath,
            Origin = origin,
            Target = target,
            Condition = condition,
            Category = Scalar(logsource, "category")?.Trim().ToLowerInvariant(),
            Fields = fields
        };
    }

    /// <summary>Rejects anchors/aliases and oversized documents before building the representation model.</summary>
    private static void PrecheckYaml(string yaml)
    {
        var parser = new Parser(new StringReader(yaml));
        var nodes = 0;
        var depth = 0;
        try
        {
            while (parser.MoveNext())
            {
                switch (parser.Current)
                {
                    case AnchorAlias:
                        throw new SigmaRuleException("YAML aliases are not allowed in rules.");
                    case NodeEvent node when !node.Anchor.IsEmpty:
                        throw new SigmaRuleException("YAML anchors are not allowed in rules.");
                    case MappingEnd:
                    case SequenceEnd:
                        depth--;
                        break;
                    case NodeEvent node:
                        if (++nodes > MaxYamlNodes)
                            throw new SigmaRuleException($"Rule has more than {MaxYamlNodes} YAML nodes.");
                        if (node is MappingStart or SequenceStart && ++depth > MaxYamlDepth)
                            throw new SigmaRuleException($"Rule nests YAML deeper than {MaxYamlDepth} levels.");
                        break;
                }
            }
        }
        catch (YamlException ex)
        {
            throw new SigmaRuleException($"Invalid YAML: {ex.Message}");
        }
    }

    private static SigmaConditionNode CompileDetection(YamlMappingNode detection, HashSet<string> fields)
    {
        var selections = new Dictionary<string, SigmaSelection>(StringComparer.Ordinal);
        YamlNode? conditionNode = null;

        foreach (var (keyNode, valueNode) in detection.Children)
        {
            var key = (keyNode as YamlScalarNode)?.Value;
            if (string.IsNullOrEmpty(key))
                throw new SigmaRuleException("Detection has a non-text key.");
            if (key == "condition")
            {
                conditionNode = valueNode;
                continue;
            }
            if (key == "timeframe")
                continue; // Only meaningful with aggregations, which are rejected in the condition.
            if (key.Length > MaxIdentifierLength)
                throw new SigmaRuleException($"Search identifier name is longer than {MaxIdentifierLength} characters.");

            selections[key] = new SigmaSelection(key, CompileSelection(key, valueNode, fields));
        }

        if (selections.Count == 0)
            throw new SigmaRuleException("Detection has no search identifiers.");

        return conditionNode switch
        {
            YamlScalarNode scalar when !string.IsNullOrWhiteSpace(scalar.Value) =>
                SigmaConditionParser.Parse(scalar.Value!, selections),
            YamlSequenceNode list when list.Children.Count > 0 =>
                new SigmaAnyCondition(list.Children
                    .Select(c => c is YamlScalarNode s && !string.IsNullOrWhiteSpace(s.Value)
                        ? SigmaConditionParser.Parse(s.Value!, selections)
                        : throw new SigmaRuleException("Condition list contains a non-text item."))
                    .ToArray()),
            _ => throw new SigmaRuleException("Detection has no condition.")
        };
    }

    private static Func<SigmaEventView, bool> CompileSelection(string name, YamlNode node, HashSet<string> fields)
    {
        switch (node)
        {
            case YamlMappingNode map:
                return CompileFieldMap(name, map, fields);

            case YamlSequenceNode list when list.Children.Count > 0 && list.Children.All(c => c is YamlMappingNode):
            {
                var alternatives = list.Children.Select(c => CompileFieldMap(name, (YamlMappingNode)c, fields)).ToArray();
                return ev => alternatives.Any(a => a(ev));
            }

            case YamlSequenceNode list when list.Children.Count > 0 && list.Children.All(c => c is YamlScalarNode):
            {
                var keywords = list.Children
                    .Select(c => ScalarValue((YamlScalarNode)c) ?? throw new SigmaRuleException($"'{name}' has a null keyword."))
                    .Select(SigmaFieldMatcher.CompileKeyword)
                    .ToArray();
                return ev => keywords.Any(k => k(ev));
            }

            case YamlScalarNode scalar when ScalarValue(scalar) is { } keyword:
                return SigmaFieldMatcher.CompileKeyword(keyword);

            default:
                throw new SigmaRuleException($"Search identifier '{name}' has an unsupported structure.");
        }
    }

    private static Func<SigmaEventView, bool> CompileFieldMap(string name, YamlMappingNode map, HashSet<string> fields)
    {
        if (map.Children.Count == 0)
            throw new SigmaRuleException($"Search identifier '{name}' is empty.");

        var matchers = new List<Func<SigmaEventView, bool>>();
        foreach (var (keyNode, valueNode) in map.Children)
        {
            var fieldSpec = (keyNode as YamlScalarNode)?.Value;
            if (string.IsNullOrWhiteSpace(fieldSpec))
                throw new SigmaRuleException($"'{name}' has an empty field name.");

            if (fieldSpec.StartsWith('|'))
            {
                matchers.Add(SigmaFieldMatcher.CompileKeywordList(fieldSpec, ScalarValues(name, fieldSpec, valueNode)));
                continue;
            }

            var values = ScalarValues(name, fieldSpec, valueNode);
            var matcher = SigmaFieldMatcher.Compile(fieldSpec, values);
            fields.Add(matcher.FieldName);
            fields.UnionWith(matcher.ReferencedFields);
            fields.UnionWith(HashAlgorithmFields(matcher.FieldName, values));
            matchers.Add(matcher.Matches);
        }

        var compiled = matchers.ToArray();
        return ev =>
        {
            foreach (var matcher in compiled)
            {
                if (!matcher(ev))
                    return false;
            }
            return true;
        };
    }

    /// <summary>
    /// Values of a <c>Hashes</c> field name their algorithm (<c>IMPHASH=...</c>, <c>SHA256=...</c>). Each one is
    /// recorded as a pseudo-field such as <c>Hashes.IMPHASH</c>, so a source that computes only some algorithms can
    /// tell which rules it can evaluate.
    /// </summary>
    internal static IEnumerable<string> HashAlgorithmFields(string fieldName, IReadOnlyList<string?> values)
    {
        if (!fieldName.Equals("Hashes", StringComparison.OrdinalIgnoreCase))
            yield break;
        foreach (var value in values)
        {
            var equals = value?.IndexOf('=') ?? -1;
            if (equals > 0)
                yield return "Hashes." + value![..equals].Trim().ToUpperInvariant();
        }
    }

    private static List<string?> ScalarValues(string name, string fieldSpec, YamlNode valueNode) => valueNode switch
    {
        YamlScalarNode scalar => new List<string?> { ScalarValue(scalar) },
        YamlSequenceNode list when list.Children.All(c => c is YamlScalarNode) =>
            list.Children.Select(c => ScalarValue((YamlScalarNode)c)).ToList(),
        _ => throw new SigmaRuleException($"Field '{fieldSpec}' in '{name}' has an unsupported value.")
    };

    /// <summary>YAML null (<c>null</c>, <c>~</c>, or nothing) as null; quoted strings are always text.</summary>
    private static string? ScalarValue(YamlScalarNode scalar)
    {
        if (scalar.Style == ScalarStyle.Plain && scalar.Value is null or "" or "~" or "null" or "Null" or "NULL")
            return null;
        return scalar.Value ?? string.Empty;
    }

    private static YamlNode? Child(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var node) ? node : null;

    private static string? Scalar(YamlMappingNode map, string key) => (Child(map, key) as YamlScalarNode)?.Value;

    private static IReadOnlyList<string> ScalarList(YamlMappingNode map, string key) => Child(map, key) switch
    {
        YamlSequenceNode list => list.Children.OfType<YamlScalarNode>()
            .Select(s => s.Value).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToList(),
        YamlScalarNode scalar when !string.IsNullOrWhiteSpace(scalar.Value) => new[] { scalar.Value!.Trim() },
        _ => Array.Empty<string>()
    };

    private static SigmaLevel ParseLevel(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "informational" => SigmaLevel.Informational,
        "low" => SigmaLevel.Low,
        "high" => SigmaLevel.High,
        "critical" => SigmaLevel.Critical,
        _ => SigmaLevel.Medium
    };
}
