using WinDFIR.Providers;
using Xunit;

namespace WinDFIR.Tests;

public class EventLogOfflineEvtxTests
{
    [Theory]
    [InlineData(@"C:\evidence\Security.evtx", "Security")]
    [InlineData(@"Application.evtx", "Application")]
    // Exported operational channels encode '/' as '%4'.
    [InlineData(@"D:\case\Microsoft-Windows-PowerShell%4Operational.evtx", "Microsoft-Windows-PowerShell/Operational")]
    [InlineData(@"X:\x\Microsoft-Windows-Windows Defender%4Operational.evtx", "Microsoft-Windows-Windows Defender/Operational")]
    public void DeriveLogNameFromEvtxPath_DecodesChannelName(string path, string expected)
    {
        Assert.Equal(expected, EventLogProvider.DeriveLogNameFromEvtxPath(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void DeriveLogNameFromEvtxPath_FallsBackForBlank(string? path)
    {
        Assert.Equal("OfflineEvtx", EventLogProvider.DeriveLogNameFromEvtxPath(path));
    }

    [Fact]
    public void NewProvider_IsLiveByDefault()
    {
        var provider = new EventLogProvider();
        Assert.False(provider.IsOfflineMode);
        Assert.Empty(provider.EvtxFilePaths);
    }

    [Fact]
    public void AddEvtxFile_SwitchesToOfflineMode()
    {
        var provider = new EventLogProvider();
        provider.AddEvtxFile(@"C:\evidence\Security.evtx");

        Assert.True(provider.IsOfflineMode);
        Assert.Single(provider.EvtxFilePaths);
        Assert.Equal(@"C:\evidence\Security.evtx", provider.EvtxFilePaths[0]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AddEvtxFile_IgnoresBlankPaths(string? path)
    {
        var provider = new EventLogProvider();
        provider.AddEvtxFile(path!);

        Assert.False(provider.IsOfflineMode);
        Assert.Empty(provider.EvtxFilePaths);
    }

    // Offline evidence often comes from providers not installed on the analysis machine (e.g. Sysmon), where
    // LevelDisplayName throws; the level must then come from the standard table instead of dropping the record.
    [Theory]
    [InlineData((byte)0, "Information")]
    [InlineData((byte)1, "Critical")]
    [InlineData((byte)2, "Error")]
    [InlineData((byte)3, "Warning")]
    [InlineData((byte)4, "Information")]
    [InlineData((byte)5, "Verbose")]
    [InlineData((byte)16, "16")]
    public void StandardLevelName_MapsWinMetaLevels(byte level, string expected)
    {
        Assert.Equal(expected, EventLogProvider.StandardLevelName(level));
    }

    // Event payloads are attacker-influenced: an EventData value must not replace a System-derived field.
    [Theory]
    [InlineData("LogName", "EventData_LogName")]
    [InlineData("eventid", "EventData_eventid")]
    [InlineData("RecordId", "EventData_RecordId")]
    [InlineData("Property_3", "EventData_Property_3")]
    [InlineData("Image", "Image")]
    [InlineData("CommandLine", "CommandLine")]
    public void EventDataFieldName_PrefixesReservedNames(string name, string expected)
    {
        Assert.Equal(expected, EventLogProvider.EventDataFieldName(name));
    }

    [Fact]
    public void StandardLevelName_NullIsUnknown()
    {
        Assert.Equal("Unknown", EventLogProvider.StandardLevelName(null));
    }
}
