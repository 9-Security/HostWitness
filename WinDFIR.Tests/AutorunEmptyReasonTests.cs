using WinDFIR.UI.ViewModels;
using Xunit;

namespace WinDFIR.Tests;

public class AutorunEmptyReasonTests
{
    private static readonly AutorunSourceStatus NoSource = new(IsAdministrator: false, LiveRegistryEnabled: false, RawHiveSourceCount: 0);

    [Fact]
    public void EntriesShown_NoReason()
    {
        Assert.Equal(string.Empty, AutorunViewModel.BuildEmptyReason(NoSource, unfilteredCount: 3, shownCount: 3, filterActive: false));
    }

    [Fact]
    public void FilterHidesEverything_SaysFilterAndTotal()
    {
        var reason = AutorunViewModel.BuildEmptyReason(NoSource, unfilteredCount: 1234, shownCount: 0, filterActive: true);
        Assert.Contains("filter", reason);
        Assert.Contains("1,234", reason);
    }

    [Fact]
    public void NotAdmin_NoLiveRegistry_NoRawHives_ExplainsHowToGetData()
    {
        var reason = AutorunViewModel.BuildEmptyReason(NoSource, unfilteredCount: 0, shownCount: 0, filterActive: false);
        Assert.Contains("Administrator", reason);
        Assert.Contains("raw hive", reason);
        Assert.Contains("live registry", reason);
    }

    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(false, false, 1)]
    public void SomeSourceAvailable_DoesNotBlamePrivileges(bool admin, bool live, int raw)
    {
        var reason = AutorunViewModel.BuildEmptyReason(new AutorunSourceStatus(admin, live, raw), 0, 0, filterActive: false);
        Assert.DoesNotContain("Restart as Administrator", reason);
        Assert.Contains("No autorun entries found", reason);
    }

    [Fact]
    public void UnknownSource_FallsBackToGenericMessage()
    {
        var reason = AutorunViewModel.BuildEmptyReason(null, 0, 0, filterActive: false);
        Assert.Contains("No autorun entries found", reason);
    }
}
