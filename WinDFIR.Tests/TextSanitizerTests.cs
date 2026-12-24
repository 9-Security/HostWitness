using WinDFIR.Core;
using Xunit;

namespace WinDFIR.Tests;

public class TextSanitizerTests
{
    [Theory]
    [InlineData("a\nb", "a b")]
    [InlineData("x\u001b[2Jy", "x [2Jy")]
    [InlineData("evil\u202Etxt.exe", "evil txt.exe")]
    [InlineData("\u2066a\u2069\u200F", " a  ")]
    [InlineData("C:\\Users\\a\tb", "C:\\Users\\a b")]
    [InlineData("\u0085next", " next")]
    [InlineData("a.exe\u2028ShimCache: b.exe\u2029", "a.exe ShimCache: b.exe ")]
    public void ForDisplay_ReplacesControlAndBidiCharacters(string input, string expected)
    {
        Assert.Equal(expected, TextSanitizer.ForDisplay(input));
    }

    [Fact]
    public void ForDisplay_CutsLongText()
    {
        Assert.Equal("abc…", TextSanitizer.ForDisplay("abcdef", 3));
        Assert.Equal("", TextSanitizer.ForDisplay(null));
    }
}

[Collection("CollectionWarnings")] // static queue: keep these tests from running in parallel with each other
public class CollectionWarningsTests
{
    [Fact]
    public void Add_IsBoundedSanitizedAndCounted()
    {
        _ = CollectionWarnings.SnapshotAndClear();
        for (var i = 0; i < CollectionWarnings.MaxMessages + 25; i++)
            CollectionWarnings.Add($"bad file {i}\n[forged line]" + new string('x', CollectionWarnings.MaxMessageLength));

        var messages = CollectionWarnings.SnapshotAndClear();

        Assert.True(messages.Length >= CollectionWarnings.MaxMessages);
        Assert.All(messages, m => Assert.DoesNotContain('\n', m));
        Assert.All(messages, m => Assert.True(m.Length <= CollectionWarnings.MaxMessageLength + 1));
        Assert.Contains("more warning(s) not kept", messages[^1]);
    }
}
