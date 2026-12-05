using System.Reflection;
using System.Text;
using System.Text.Json;

namespace WinDFIR.Core.Detection.Sigma;

/// <summary>Provenance of the built-in rule set (from the embedded <c>ruleset.json</c>).</summary>
public sealed record SigmaBuiltInInfo(string Source, string Release, string Commit, string License, string RuleBaseUrl, int RuleCount);

/// <summary>A loaded collection of compiled Sigma rules plus every file that could not be loaded.</summary>
public sealed class SigmaRuleSet
{
    /// <summary>Largest rule file read; most rules are a few KB, hash-list rules a few hundred KB.</summary>
    public const int MaxRuleFileBytes = 1024 * 1024;

    /// <summary>Most rule files read from one folder.</summary>
    public const int MaxRuleFilesPerFolder = 20_000;

    private const string ResourcePrefix = "sigma/";
    private const string BuiltInInfoResource = "sigma/ruleset.json";

    private SigmaRuleSet(IReadOnlyList<SigmaRule> rules, IReadOnlyList<SigmaRuleLoadIssue> issues,
        SigmaBuiltInInfo? builtIn, IReadOnlyList<string> folders, IReadOnlyList<SigmaRule> overridden)
    {
        Rules = rules;
        Issues = issues;
        BuiltIn = builtIn;
        Folders = folders;
        OverriddenBuiltInRules = overridden;
    }

    public IReadOnlyList<SigmaRule> Rules { get; }
    public IReadOnlyList<SigmaRuleLoadIssue> Issues { get; }

    /// <summary>Null when the built-in set was not requested.</summary>
    public SigmaBuiltInInfo? BuiltIn { get; }

    public IReadOnlyList<string> Folders { get; }

    /// <summary>
    /// Built-in rules replaced by a user rule with the same id. Reported in scan summaries and the manifest,
    /// because a replacement can weaken or disable a built-in detection.
    /// </summary>
    public IReadOnlyList<SigmaRule> OverriddenBuiltInRules { get; }

    /// <summary>
    /// Loads the built-in rules (when <paramref name="includeBuiltIn"/>) and every <c>*.yml</c>/<c>*.yaml</c> under
    /// <paramref name="folders"/>. A user rule with the same id as a built-in rule replaces it.
    /// </summary>
    public static SigmaRuleSet Load(bool includeBuiltIn, IEnumerable<string>? folders = null)
    {
        var byId = new Dictionary<string, SigmaRule>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<SigmaRuleLoadIssue>();
        SigmaBuiltInInfo? builtIn = null;
        var overridden = new List<SigmaRule>();

        if (includeBuiltIn)
        {
            builtIn = ReadBuiltInInfo();
            foreach (var (path, yaml) in ReadBuiltInRules())
            {
                var rule = AddRule(yaml, path, SigmaRuleOrigin.BuiltIn, byId, issues, overridden);
                if (rule is not null && !string.IsNullOrEmpty(builtIn?.RuleBaseUrl))
                    rule.Url = builtIn.RuleBaseUrl + path;
            }
        }

        var folderList = folders?.Where(f => !string.IsNullOrWhiteSpace(f)).Select(Path.GetFullPath).ToList() ?? new List<string>();
        foreach (var folder in folderList)
        {
            if (!Directory.Exists(folder))
            {
                issues.Add(new SigmaRuleLoadIssue(folder, SigmaRuleOrigin.UserFolder, "Folder does not exist."));
                continue;
            }

            foreach (var file in EnumerateRuleFiles(folder, issues))
            {
                var relative = Path.GetRelativePath(folder, file);
                string yaml;
                try
                {
                    if (new FileInfo(file).Length > MaxRuleFileBytes)
                    {
                        issues.Add(new SigmaRuleLoadIssue(relative, SigmaRuleOrigin.UserFolder, $"File is larger than {MaxRuleFileBytes / 1024} KB."));
                        continue;
                    }
                    yaml = File.ReadAllText(file, Encoding.UTF8);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    issues.Add(new SigmaRuleLoadIssue(relative, SigmaRuleOrigin.UserFolder, $"Cannot read file: {ex.Message}"));
                    continue;
                }
                AddRule(yaml, relative, SigmaRuleOrigin.UserFolder, byId, issues, overridden);
            }
        }

        var rules = byId.Values.OrderBy(r => r.SourcePath, StringComparer.OrdinalIgnoreCase).ToList();
        return new SigmaRuleSet(rules, issues, builtIn, folderList, overridden);
    }

    /// <summary>A rule set from already-compiled rules (tests and tooling).</summary>
    internal static SigmaRuleSet FromRules(IEnumerable<SigmaRule> rules) =>
        new(rules.ToList(), Array.Empty<SigmaRuleLoadIssue>(), null, Array.Empty<string>(), Array.Empty<SigmaRule>());

    /// <summary>Compiles one rule document; returns the reason instead of throwing when it is not supported.</summary>
    public static (SigmaRule? Rule, string? Error) TryParse(string yaml, string sourcePath, SigmaRuleOrigin origin)
    {
        try
        {
            return (SigmaRuleParser.Parse(yaml, sourcePath, origin), null);
        }
        catch (SigmaRuleException ex)
        {
            return (null, ex.Message);
        }
    }

    private static SigmaRule? AddRule(string yaml, string path, SigmaRuleOrigin origin,
        Dictionary<string, SigmaRule> byId, List<SigmaRuleLoadIssue> issues, List<SigmaRule> overridden)
    {
        var (rule, error) = TryParse(yaml, path, origin);
        if (rule is null)
        {
            issues.Add(new SigmaRuleLoadIssue(path, origin, error!));
            return null;
        }

        if (byId.TryGetValue(rule.Id, out var existing))
        {
            if (existing.Origin == SigmaRuleOrigin.BuiltIn && origin == SigmaRuleOrigin.UserFolder)
            {
                overridden.Add(existing);
            }
            else
            {
                issues.Add(new SigmaRuleLoadIssue(path, origin, $"Duplicate rule id {rule.Id} (also in {existing.SourcePath}); this copy is used."));
            }
        }
        byId[rule.Id] = rule;
        return rule;
    }

    private static IEnumerable<string> EnumerateRuleFiles(string folder, List<SigmaRuleLoadIssue> issues)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };
        var files = Directory.EnumerateFiles(folder, "*", options)
            .Where(f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            .Take(MaxRuleFilesPerFolder + 1)
            .ToList();
        if (files.Count > MaxRuleFilesPerFolder)
        {
            issues.Add(new SigmaRuleLoadIssue(folder, SigmaRuleOrigin.UserFolder,
                $"More than {MaxRuleFilesPerFolder} rule files; only the first {MaxRuleFilesPerFolder} were read."));
            files.RemoveAt(files.Count - 1);
        }
        return files;
    }

    private static IEnumerable<(string Path, string Yaml)> ReadBuiltInRules()
    {
        var assembly = typeof(SigmaRuleSet).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().OrderBy(n => n, StringComparer.Ordinal))
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                || !name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            yield return (name[ResourcePrefix.Length..].Replace('\\', '/'), ReadResource(assembly, name));
        }
    }

    private static SigmaBuiltInInfo? ReadBuiltInInfo()
    {
        var assembly = typeof(SigmaRuleSet).Assembly;
        if (assembly.GetManifestResourceInfo(BuiltInInfoResource) is null)
            return null;

        using var doc = JsonDocument.Parse(ReadResource(assembly, BuiltInInfoResource));
        var root = doc.RootElement;
        string Text(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var count = root.TryGetProperty("ruleCount", out var c) && c.TryGetInt32(out var n) ? n : 0;
        return new SigmaBuiltInInfo(Text("source"), Text("release"), Text("commit"), Text("license"), Text("ruleBaseUrl"), count);
    }

    private static string ReadResource(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource '{name}' is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
