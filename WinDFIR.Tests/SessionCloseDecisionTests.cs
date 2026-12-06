using System.Windows;
using WinDFIR.UI;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>Closing saves the session only when the analyst says Yes (no more restore prompt on every launch).</summary>
public class SessionCloseDecisionTests
{
    [Theory]
    [InlineData(true, MessageBoxResult.Yes, "Save")]
    [InlineData(true, MessageBoxResult.No, "Clear")]
    [InlineData(true, MessageBoxResult.Cancel, "KeepOpen")]
    [InlineData(true, MessageBoxResult.None, "Clear")] // dialog dismissed without an answer: do not save
    [InlineData(false, MessageBoxResult.None, "KeepSaved")] // empty timeline: not asked, so nothing is deleted
    public void Decide(bool hasEvents, MessageBoxResult answer, string expected)
    {
        Assert.Equal(expected, MainWindow.DecideSessionCloseAction(hasEvents, answer).ToString());
    }
}
