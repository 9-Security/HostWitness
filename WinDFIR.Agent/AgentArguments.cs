using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WinDFIR.Core.Repository;

namespace WinDFIR.Agent;

/// <summary>Collection options parsed from the Agent's command line (everything except the <c>intake</c> subcommand).</summary>
internal sealed class AgentOptions
{
    public bool ShowHelp { get; set; }
    public string? OutputDir { get; set; }
    public int CollectSeconds { get; set; } = AgentArguments.DefaultCollectSeconds;
    public bool EnableEtw { get; set; }
    public HashSet<string>? ProviderFilter { get; set; }
    public List<string> EvtxFiles { get; } = new();
    public List<string> SrumFiles { get; } = new();
    public List<string> BitsFiles { get; } = new();
    public List<string> WmiFiles { get; } = new();
    public List<string> AmcacheFiles { get; } = new();
    /// <summary>Collected $MFT files to scan for staged executables and scripts.</summary>
    public List<string> MftFiles { get; } = new();
    /// <summary>Live volumes (drive letters) whose $MFT is read raw and scanned the same way.</summary>
    public List<char> MftVolumes { get; } = new();
    public string? RepoPath { get; set; }
    public string? RepoToken { get; set; }
    public bool RepoAllowPlaintext { get; set; }
    public bool SigmaEnabled { get; set; }
    public List<string> SigmaFolders { get; } = new();
    public string? SigmaCheckFolder { get; set; }
    public int OfflineTimeoutSeconds { get; set; } = AgentArguments.DefaultOfflineTimeoutSeconds;
}

/// <summary>
/// Parses the Agent's command line. Anything it does not recognise is an error, never a silent default: a mistyped
/// option (<c>--repo-token-fil=</c>, <c>--hlep</c>) used to become the output folder and start a collection.
/// </summary>
internal static class AgentArguments
{
    public const int DefaultCollectSeconds = 30;
    public const int DefaultOfflineTimeoutSeconds = 1800;
    /// <summary>Upper bound for both timers (<see cref="System.Threading.Tasks.Task.Delay(TimeSpan)"/> allows about 49.7 days).</summary>
    public const int MaxSeconds = 4_000_000;

    /// <summary>Keys accepted by <c>--providers=</c>; they match the names <c>Program.BuildProviders</c> checks.</summary>
    public static readonly IReadOnlyList<string> ProviderKeys = new[]
    {
        "Process", "Service", "ProcessCrossCheck", "Net", "EventLog", "RecentLnk", "JumpList", "BrowserHistory",
        "ScheduledTask", "PowerShellHistory", "StartupFolder", "Motw", "Amcache", "Registry", "OfflineHive", "ETW"
    };

    private static readonly string[] HelpTokens = { "--help", "-h", "-?", "/?" };

    /// <summary>Options that take a value; given without <c>=value</c> they get a specific message.</summary>
    private static readonly string[] ValueOptions =
    {
        "--providers", "--evtx", "--srum", "--bits", "--wmi", "--amcache", "--mft", "--repo", "--repo-token", "--repo-token-file",
        "--offline-timeout", "--sigma-check"
    };

    public const string Usage =
        """
        Usage: HostWitness.Agent.exe [output folder] [seconds] [options]
               HostWitness.Agent.exe --sigma-check=<rules folder>
               HostWitness.Agent.exe intake --help

        Collects with the same providers as the HostWitness UI for [seconds] (default 30), exports a snapshot to
        [output folder] (default .\AgentOutput) and optionally publishes it to a case repository.

        Options:
          --etw                          also run the ETW monitor
          --providers=<name,...>         run only these providers: Process, Service, ProcessCrossCheck, Net,
                                         EventLog, RecentLnk, JumpList, BrowserHistory, ScheduledTask,
                                         PowerShellHistory, StartupFolder, Motw, Amcache, Registry, OfflineHive, ETW
          --evtx=<file,...>              read exported .evtx files instead of the live event logs
          --srum=<file,...>              parse SRUDB.dat copies
          --bits=<file,...>              parse qmgr.db copies (not in the same run as --srum)
          --wmi=<file,...>               parse OBJECTS.DATA copies
          --amcache=<file,...>           read collected Amcache.hve copies instead of this host's
          --mft=<file or X:,...>         list executables/scripts in staging folders (Temp, Downloads, ...)
                                         from a collected $MFT, or from a live volume such as C: (admin)
          --offline-timeout=<seconds>    wait at most this long for offline files (default 1800, 0 = no limit)
          --repo=<folder or https URL>   publish the finished bundle to a case repository
          --repo-token-file=<file>       intake token for an https repository (or set HOSTWITNESS_INTAKE_TOKEN)
          --repo-token=<token>           same, but visible in the process list
          --repo-allow-plaintext         allow sending the token over http:// to another host
          --sigma[=<folder,...>]         scan with the built-in SigmaHQ rules (plus these rule folders)
          --sigma-check=<folder>         only check that a rule folder loads, then exit
          --help, -h, /?                 show this help and exit without collecting

        Exit codes: 0 success, 1 invalid arguments or failure (no valid snapshot), 2 provider stop failure,
        3 exported but publishing failed, 4 --sigma-check found unloadable rules, 5 exported but evidence incomplete.
        Full reference: the Remote Agent guide in the docs folder of the HostWitness repository.
        """;

    /// <summary>
    /// Parses <paramref name="args"/>. Throws <see cref="ArgumentException"/> for anything not understood (unknown
    /// option, option without its value, empty value, unknown provider, extra or invalid positional argument);
    /// reading a <c>--repo-token-file</c> can throw an I/O exception.
    /// </summary>
    public static AgentOptions Parse(IReadOnlyList<string> args, Func<string, string?>? getEnvironmentVariable = null)
    {
        var options = new AgentOptions();
        if (args.Any(a => HelpTokens.Contains(a.Trim(), StringComparer.OrdinalIgnoreCase)))
        {
            options.ShowHelp = true;
            return options;
        }

        var positional = new List<string>();
        foreach (var raw in args)
        {
            var arg = raw.Trim();
            if (arg.Length == 0)
                continue;
            if (!arg.StartsWith('-'))
            {
                positional.Add(arg);
                continue;
            }
            if (positional.Count == 1 && int.TryParse(arg, out _))
                throw new ArgumentException($"Invalid collection seconds '{arg}': expected 1 to {MaxSeconds}.");
            ApplyOption(options, arg);
        }

        if (positional.Count > 2)
            throw new ArgumentException($"Unexpected argument '{positional[2]}': only [output folder] and [seconds] are positional. Options start with --.");
        if (positional.Count > 0)
            options.OutputDir = positional[0];
        if (positional.Count > 1)
        {
            if (!int.TryParse(positional[1], out var seconds) || seconds < 1 || seconds > MaxSeconds)
                throw new ArgumentException($"Invalid collection seconds '{positional[1]}': expected 1 to {MaxSeconds}.");
            options.CollectSeconds = seconds;
        }

        if (options.RepoToken is null && options.RepoPath is not null && ArtifactSinkFactory.IsHttpTarget(options.RepoPath))
        {
            var fromEnvironment = (getEnvironmentVariable ?? Environment.GetEnvironmentVariable)(IntakeCommand.TokenEnvironmentVariable)?.Trim();
            if (!string.IsNullOrEmpty(fromEnvironment))
                options.RepoToken = fromEnvironment;
        }

        return options;
    }

    private static void ApplyOption(AgentOptions options, string arg)
    {
        var equals = arg.IndexOf('=');
        var name = equals < 0 ? arg : arg[..equals];
        var value = equals < 0 ? null : arg[(equals + 1)..].Trim().Trim('"');

        switch (name.ToLowerInvariant())
        {
            case "--etw" when value is null:
                options.EnableEtw = true;
                return;
            case "--repo-allow-plaintext" when value is null:
                options.RepoAllowPlaintext = true;
                return;
            case "--sigma":
                options.SigmaEnabled = true;
                if (value is not null)
                    options.SigmaFolders.AddRange(List(name, value).Select(f => f.Trim('"')));
                return;
        }

        if (value is null)
        {
            if (ValueOptions.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"Option {name} needs a value: {name}=<value>.");
            throw new ArgumentException($"Unknown option '{name}'. Run with --help for the list of options.");
        }

        switch (name.ToLowerInvariant())
        {
            case "--etw":
            case "--repo-allow-plaintext":
                throw new ArgumentException($"Option {name} takes no value.");
            case "--providers":
                var keys = List(name, value);
                var unknown = keys.Where(k => !ProviderKeys.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
                if (unknown.Count > 0)
                    throw new ArgumentException($"Unknown provider(s) in --providers: {string.Join(", ", unknown)}. Valid names: {string.Join(", ", ProviderKeys)}.");
                options.ProviderFilter = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
                return;
            case "--evtx":
                options.EvtxFiles.AddRange(List(name, value));
                return;
            case "--srum":
                options.SrumFiles.AddRange(List(name, value));
                return;
            case "--bits":
                options.BitsFiles.AddRange(List(name, value));
                return;
            case "--wmi":
                options.WmiFiles.AddRange(List(name, value));
                return;
            case "--amcache":
                options.AmcacheFiles.AddRange(List(name, value));
                return;
            case "--mft":
                foreach (var item in List(name, value))
                {
                    if (IsDriveLetter(item))
                        options.MftVolumes.Add(char.ToUpperInvariant(item[0]));
                    else
                        options.MftFiles.Add(item);
                }
                return;
            case "--repo":
                options.RepoPath = NonEmpty(name, value);
                return;
            case "--repo-token":
                options.RepoToken = NonEmpty(name, value);
                return;
            case "--repo-token-file":
                // Preferred over --repo-token: a token in a file is not visible in the process list.
                var file = NonEmpty(name, value);
                var token = File.ReadAllText(file).Trim();
                if (token.Length == 0)
                    throw new ArgumentException($"The token file '{file}' is empty.");
                options.RepoToken = token;
                return;
            case "--offline-timeout":
                if (!int.TryParse(value, out var timeout) || timeout < 0 || timeout > MaxSeconds)
                    throw new ArgumentException($"Invalid --offline-timeout '{value}': expected 0 (no limit) to {MaxSeconds} seconds.");
                options.OfflineTimeoutSeconds = timeout;
                return;
            case "--sigma-check":
                options.SigmaCheckFolder = NonEmpty(name, value);
                return;
            default:
                // Only the name is echoed: the value of a mistyped --repo-token=... is a secret.
                throw new ArgumentException($"Unknown option '{name}'. Run with --help for the list of options.");
        }
    }

    private static string NonEmpty(string name, string value) =>
        value.Length > 0 ? value : throw new ArgumentException($"Option {name} needs a value: {name}=<value>.");

    /// <summary>"C:" or "C:\" names a volume; anything else is a file path.</summary>
    private static bool IsDriveLetter(string item) =>
        item.Length is 2 or 3 && char.IsAsciiLetter(item[0]) && item[1] == ':' && (item.Length == 2 || item[2] == '\\');

    private static string[] List(string name, string value)
    {
        var items = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Length > 0 ? items : throw new ArgumentException($"Option {name} needs a value: {name}=<value>[,<value>...].");
    }
}
