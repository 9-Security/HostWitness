using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;
using WinDFIR.Core;
using WinDFIR.Core.Repository;

namespace WinDFIR.Agent;

/// <summary>
/// <c>HostWitness.Agent.exe intake ...</c>: runs the HTTP evidence intake that collection clients publish to with
/// <c>--repo=https://...</c>. It receives bundles into a case repository folder until Ctrl+C.
/// <para>
/// The token is read from a file (<c>--token-file</c>) or the <see cref="TokenEnvironmentVariable"/> environment
/// variable, never from the command line, where other users of the machine could read it in the process list.
/// </para>
/// Exit codes: 0 = stopped normally (or --new-token / --help), 1 = configuration or startup error.
/// </summary>
internal static class IntakeCommand
{
    public const string TokenEnvironmentVariable = "HOSTWITNESS_INTAKE_TOKEN";

    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;

    public static async Task<int> RunAsync(string[] args)
    {
        Options options;
        try
        {
            options = Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(S(ex.Message));
            Console.Error.WriteLine("Run 'HostWitness.Agent.exe intake --help' for usage.");
            return 1;
        }

        if (options.ShowHelp)
        {
            PrintUsage();
            return 0;
        }
        if (options.NewToken)
        {
            Console.WriteLine(NewToken());
            return 0;
        }

        HttpListenerBundleIntakeServer server;
        BundleIntakeService service;
        try
        {
            if (string.IsNullOrEmpty(options.Repository) || string.IsNullOrEmpty(options.Prefix))
                throw new ArgumentException("intake needs --repo=<case repository folder> and --prefix=<listener URL>.");
            var token = ReadToken(options.TokenFile, options.NoAuth);
            Directory.CreateDirectory(options.Repository);
            service = new BundleIntakeService(options.Repository, intakeWorkDirectory: null, options.Limits);
            server = new HttpListenerBundleIntakeServer(service, options.Prefix, options.Server with { AuthToken = token });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Intake not started: " + S(ex.Message));
            return 1;
        }

        using (server)
        {
            server.Router.RequestHandled += Report;
            server.BackgroundError += ex => Console.Error.WriteLine("WARNING: " + S(ex.Message));
            server.StagingExpired += ids => Console.WriteLine($"Discarded {ids.Count} expired staged collection(s): {S(string.Join(", ", ids))}");
            try
            {
                server.Start();
            }
            catch (HttpListenerException ex)
            {
                Console.Error.WriteLine($"Intake not started: {S(ex.Message)} (error {ex.ErrorCode}).");
                Console.Error.WriteLine("A prefix other than localhost needs a URL reservation (netsh http add urlacl) or Administrator; " +
                                        "an https:// prefix needs a certificate bound to the port (netsh http add sslcert). See docs/CaseRepositoryIntake說明.md.");
                return 1;
            }

            PrintBanner(options, service, server);
            var stop = new TaskCompletionSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.TrySetResult();
            };
            await stop.Task;
            Console.WriteLine("Stopping intake...");
        }
        return 0;
    }

    private static void Report(IntakeAuditEntry entry)
    {
        // Quiet for routine traffic: refusals and completions only. Everything is in the audit log.
        if (entry.Status < 400 && entry.Action != "complete")
            return;
        var line = $"{entry.TimeUtc:yyyy-MM-dd HH:mm:ss}Z {entry.Client} {entry.Method} {entry.Action} " +
                   $"{entry.CollectionId} {entry.File} -> {entry.Status} {entry.Detail}";
        if (entry.Status >= 400)
            Console.Error.WriteLine(S(line));
        else
            Console.WriteLine(S(line));
    }

    private static void PrintBanner(Options options, BundleIntakeService service, HttpListenerBundleIntakeServer server)
    {
        var limits = service.Limits;
        var tls = options.Prefix!.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"Evidence intake listening on {S(options.Prefix)}");
        Console.WriteLine($"  Case repository: {S(Path.GetFullPath(options.Repository!))}");
        Console.WriteLine($"  Authentication:  {(options.NoAuth ? "OFF (--no-auth)" : "bearer token")}");
        Console.WriteLine($"  Transport:       {(tls ? "TLS" : "plain HTTP (token and evidence unencrypted)")}");
        Console.WriteLine($"  Limits:          {limits.MaxFileBytes / MiB:N0} MiB per file, {limits.MaxBundleBytes / GiB:N0} GiB and " +
                          $"{limits.MaxFilesPerBundle:N0} files per collection, {limits.MaxOpenBundles} open collections " +
                          $"({limits.MaxOpenBundlesPerClient} per address), uploads >= {limits.MinUploadBytesPerSecond / 1024} KiB/s, " +
                          $"{limits.MinFreeDiskBytes / GiB:N0} GiB kept free");
        Console.WriteLine($"  Requests:        {options.Server.RequestsPerMinutePerClient}/min per address, " +
                          $"{options.Server.MaxConcurrentRequests} at once; staging expires after {limits.StagingExpiry.TotalDays:0.#} days");
        Console.WriteLine($"  Audit log:       {S(server.AuditLogPath ?? "off")}");
        if (service.OpenBundleCount > 0)
            Console.WriteLine($"  Resuming {service.OpenBundleCount} staged collection(s) from a previous run.");
        Console.WriteLine("Press Ctrl+C to stop.");
    }

    private static string? ReadToken(string? tokenFile, bool noAuth)
    {
        if (noAuth)
        {
            if (tokenFile is not null)
                throw new ArgumentException("--no-auth and --token-file contradict each other.");
            return null;
        }

        string? token;
        if (tokenFile is not null)
        {
            token = File.ReadAllText(tokenFile).Trim();
            if (token.Length == 0)
                throw new ArgumentException($"The token file '{tokenFile}' is empty.");
        }
        else
        {
            token = Environment.GetEnvironmentVariable(TokenEnvironmentVariable)?.Trim();
            if (string.IsNullOrEmpty(token))
                throw new ArgumentException($"No intake token: pass --token-file=<file> or set {TokenEnvironmentVariable} " +
                                            "(create one with 'intake --new-token'), or pass --no-auth.");
        }
        return token;
    }

    /// <summary>A random 256-bit token, base64url-encoded (43 characters).</summary>
    internal static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static Options Parse(IReadOnlyList<string> args)
    {
        var options = new Options();
        var limits = new IntakeLimits();
        var server = new IntakeServerOptions();
        foreach (var raw in args)
        {
            var arg = raw.Trim();
            if (arg.Length == 0)
                continue;
            var (name, value) = Split(arg);
            switch (name)
            {
                case "--help" or "-h" or "/?": options.ShowHelp = true; break;
                case "--new-token": options.NewToken = true; break;
                case "--repo": options.Repository = Required(name, value); break;
                case "--prefix": options.Prefix = Required(name, value); break;
                case "--token-file": options.TokenFile = Required(name, value); break;
                case "--token":
                    throw new ArgumentException($"Do not pass the token on the command line (other users can read it in the process list); " +
                                                $"use --token-file=<file> or the {TokenEnvironmentVariable} environment variable.");
                case "--no-auth": options.NoAuth = true; server = server with { AllowAnonymous = true }; break;
                case "--allow-plaintext": server = server with { AllowPlaintext = true }; break;
                case "--audit-log": server = server with { AuditLogPath = Required(name, value) }; break;
                case "--max-file-mb": limits = limits with { MaxFileBytes = Number(name, value, 1, 1_048_576) * MiB }; break;
                case "--max-bundle-gb": limits = limits with { MaxBundleBytes = Number(name, value, 1, 65_536) * GiB }; break;
                case "--max-files": limits = limits with { MaxFilesPerBundle = (int)Number(name, value, 1, 1_000_000) }; break;
                case "--max-open": limits = limits with { MaxOpenBundles = (int)Number(name, value, 1, 100_000) }; break;
                case "--max-open-per-client": limits = limits with { MaxOpenBundlesPerClient = (int)Number(name, value, 1, 100_000) }; break;
                case "--min-rate-kb": limits = limits with { MinUploadBytesPerSecond = Number(name, value, 1, 1_048_576) * 1024 }; break;
                case "--min-free-gb": limits = limits with { MinFreeDiskBytes = Number(name, value, 0, 65_536) * GiB }; break;
                case "--staging-days": limits = limits with { StagingExpiry = TimeSpan.FromDays(Number(name, value, 1, 3650)) }; break;
                case "--rate": server = server with { RequestsPerMinutePerClient = (int)Number(name, value, 1, 1_000_000) }; break;
                case "--max-concurrent": server = server with { MaxConcurrentRequests = (int)Number(name, value, 1, 1024) }; break;
                default: throw new ArgumentException($"Unknown intake option '{arg}'.");
            }
        }

        options.Limits = limits;
        options.Server = server;
        return options;
    }

    private static (string Name, string? Value) Split(string arg)
    {
        var eq = arg.IndexOf('=');
        return eq < 0
            ? (arg.ToLowerInvariant(), null)
            : (arg[..eq].ToLowerInvariant(), arg[(eq + 1)..].Trim().Trim('"'));
    }

    private static string Required(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException($"{name} needs a value ({name}=...).") : value;

    private static long Number(string name, string? value, long min, long max)
    {
        if (!long.TryParse(Required(name, value), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            throw new ArgumentException($"{name} must be a whole number from {min} to {max}.");
        return n;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: HostWitness.Agent.exe intake --repo=<case repository folder> --prefix=<listener URL> [options]
                   HostWitness.Agent.exe intake --new-token

            Runs the HTTP evidence intake that collection clients publish to with --repo=<URL> --repo-token-file=<file>.

              --prefix=https://+:8443/   Listener URL. https:// needs a certificate bound to the port (netsh http add sslcert).
              --token-file=<file>        File holding the shared token (or set HOSTWITNESS_INTAKE_TOKEN).
              --new-token                Print a new random token and exit.
              --no-auth                  Accept requests without a token (trusted, isolated networks only).
              --allow-plaintext          Allow http:// on a prefix other machines can reach.
              --audit-log=<file>         Audit log (default <repo>\.intake\audit\intake-audit.jsonl).
              --max-file-mb=<n>          Largest file accepted (default 8192).
              --max-bundle-gb=<n>        Largest collection accepted (default 64).
              --max-files=<n>            Most files per collection (default 20000).
              --max-open=<n>             Most collections in progress at once (default 100).
              --max-open-per-client=<n>  Most collections in progress per client address (default 25).
              --min-rate-kb=<n>          Slowest upload accepted after 5 minutes, KiB/s (default 16).
              --min-free-gb=<n>          Free disk space always kept (default 2).
              --staging-days=<n>         Discard unfinished collections after this many idle days (default 7).
              --rate=<n>                 Requests per minute per client address (default 1200).
              --max-concurrent=<n>       Requests handled at once (default 16).
            """);
    }

    private static string S(string? text) => TextSanitizer.ForDisplay(text, 1000);

    internal sealed class Options
    {
        public bool ShowHelp { get; set; }
        public bool NewToken { get; set; }
        public string? Repository { get; set; }
        public string? Prefix { get; set; }
        public string? TokenFile { get; set; }
        public bool NoAuth { get; set; }
        public IntakeLimits Limits { get; set; } = new();
        public IntakeServerOptions Server { get; set; } = new();
    }
}
