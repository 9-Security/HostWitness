using System;
using System.IO;
using WinDFIR.Agent;
using Xunit;

namespace WinDFIR.Tests;

public class AgentArgumentsTests
{
    private static AgentOptions Parse(params string[] args) => AgentArguments.Parse(args, _ => null);

    private static ArgumentException Rejects(params string[] args) =>
        Assert.Throws<ArgumentException>(() => Parse(args));

    [Fact]
    public void NoArguments_UsesDefaults()
    {
        var options = Parse();

        Assert.False(options.ShowHelp);
        Assert.Null(options.OutputDir);
        Assert.Equal(AgentArguments.DefaultCollectSeconds, options.CollectSeconds);
        Assert.Equal(AgentArguments.DefaultOfflineTimeoutSeconds, options.OfflineTimeoutSeconds);
        Assert.Null(options.ProviderFilter);
    }

    [Fact]
    public void PositionalAndOptions_AreParsed()
    {
        var options = Parse(@"C:\Collect", "90", "--etw", "--providers=eventlog,Net,ETW", "--evtx=a.evtx, b.evtx",
            "--repo=\\\\srv\\cases\\IR-1", "--offline-timeout=0", "--sigma=rules1,rules2", "--repo-allow-plaintext");

        Assert.Equal(@"C:\Collect", options.OutputDir);
        Assert.Equal(90, options.CollectSeconds);
        Assert.True(options.EnableEtw);
        Assert.True(options.ProviderFilter!.SetEquals(new[] { "EventLog", "Net", "ETW" }));
        Assert.Equal(new[] { "a.evtx", "b.evtx" }, options.EvtxFiles);
        Assert.Equal(@"\\srv\cases\IR-1", options.RepoPath);
        Assert.Equal(0, options.OfflineTimeoutSeconds);
        Assert.True(options.SigmaEnabled);
        Assert.Equal(new[] { "rules1", "rules2" }, options.SigmaFolders);
        Assert.True(options.RepoAllowPlaintext);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("-?")]
    [InlineData("/?")]
    [InlineData("--HELP")]
    public void HelpToken_ShowsHelpWithoutCollecting(string token)
    {
        // Help wins even next to arguments that would otherwise be rejected.
        var options = Parse(@"C:\out", token, "--bogus");

        Assert.True(options.ShowHelp);
        Assert.Null(options.OutputDir);
    }

    [Theory]
    [InlineData("--hlep")]
    [InlineData("--repo-token-fil=token.txt")]
    [InlineData("--providers")]
    [InlineData("-x")]
    public void UnknownOrIncompleteOption_IsRejected_NotTakenAsOutputFolder(string arg)
    {
        var ex = Rejects(arg);

        Assert.Contains(arg.Split('=')[0], ex.Message);
    }

    [Fact]
    public void MistypedTokenOption_DoesNotEchoTheSecret()
    {
        var ex = Rejects("--repo-tokn=s3cret-value-that-must-not-leak");

        Assert.Contains("--repo-tokn", ex.Message);
        Assert.DoesNotContain("s3cret", ex.Message);
    }

    [Theory]
    [InlineData("--repo")]
    [InlineData("--evtx")]
    [InlineData("--offline-timeout")]
    [InlineData("--repo-token-file")]
    public void ValueOptionWithoutValue_SaysWhatIsMissing(string name)
    {
        var ex = Rejects(name);

        Assert.Contains($"{name}=<value>", ex.Message);
    }

    [Theory]
    [InlineData("--repo=")]
    [InlineData("--repo=\"\"")]
    [InlineData("--evtx=")]
    [InlineData("--evtx=,")]
    [InlineData("--providers=")]
    [InlineData("--sigma=")]
    [InlineData("--sigma-check=")]
    [InlineData("--repo-token=")]
    public void EmptyValue_IsRejected(string arg) => Rejects(arg);

    [Theory]
    [InlineData("--etw=1")]
    [InlineData("--repo-allow-plaintext=yes")]
    public void FlagWithValue_IsRejected(string arg)
    {
        var ex = Rejects(arg);

        Assert.Contains("takes no value", ex.Message);
    }

    [Fact]
    public void UnknownProvider_IsRejectedWithValidNames()
    {
        var ex = Rejects("--providers=EventLog,Nett");

        Assert.Contains("Nett", ex.Message);
        Assert.Contains("OfflineHive", ex.Message);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("4000001")]
    public void InvalidCollectSeconds_IsRejected(string seconds)
    {
        var ex = Rejects(@"C:\out", seconds);

        Assert.Contains("collection seconds", ex.Message);
    }

    [Fact]
    public void ThirdPositionalArgument_IsRejected()
    {
        var ex = Rejects(@"C:\out", "60", "extra");

        Assert.Contains("extra", ex.Message);
    }

    [Theory]
    [InlineData("--offline-timeout=-1")]
    [InlineData("--offline-timeout=abc")]
    [InlineData("--offline-timeout=4000001")]
    public void InvalidOfflineTimeout_IsRejected(string arg) => Rejects(arg);

    [Fact]
    public void TokenFile_IsRead_AndEmptyFileRejected()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "  token-from-file \r\n");
            Assert.Equal("token-from-file", Parse($"--repo-token-file={file}").RepoToken);

            File.WriteAllText(file, "   ");
            Assert.Contains("empty", Rejects($"--repo-token-file={file}").Message);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void HttpRepoWithoutToken_TakesTheEnvironmentVariable()
    {
        var options = AgentArguments.Parse(new[] { "--repo=https://intake.example:8443/" },
            name => name == IntakeCommand.TokenEnvironmentVariable ? " env-token " : null);

        Assert.Equal("env-token", options.RepoToken);
    }

    [Fact]
    public void FileSystemRepo_IgnoresTheEnvironmentVariable()
    {
        var options = AgentArguments.Parse(new[] { @"--repo=D:\cases" }, _ => "env-token");

        Assert.Null(options.RepoToken);
    }

    [Fact]
    public void ProviderKeys_MatchThoseTheAgentBuilds()
    {
        // Program.BuildProviders checks these names; a key added there must be accepted here too.
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "WinDFIR.Agent", "Program.cs"));
        var used = System.Text.RegularExpressions.Regex.Matches(source, "IncludeProvider\\(\"(\\w+)\"")
            .Select(m => m.Groups[1].Value).Append("ETW").Distinct().OrderBy(k => k).ToArray();

        Assert.Equal(used, AgentArguments.ProviderKeys.OrderBy(k => k).ToArray());
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WinDFIR.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("WinDFIR.sln not found above the test output folder.");
    }
}
