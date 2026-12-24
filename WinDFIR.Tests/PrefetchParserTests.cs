using System.Text;
using WinDFIR.Providers.Parsers;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>Synthetic, uncompressed Prefetch files: layouts the real sample does not contain.</summary>
public class PrefetchParserTests
{
    private static readonly DateTime T0 = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    // Version 30+ has two file-information layouts; the metrics array offset at 0x54 tells them apart.
    [Theory]
    [InlineData(30, 0x130, 0xD0)] // 224-byte file information (early Windows 10)
    [InlineData(30, 0x128, 0xC8)] // 216-byte file information (later Windows 10)
    [InlineData(31, 0x128, 0xC8)] // Windows 11
    [InlineData(26, 0x130, 0xD0)] // Windows 8.1
    public void RunCount_IsReadFromTheLayoutsOwnOffset(int version, int metricsOffset, int runCountOffset)
    {
        var bytes = Header(version, metricsOffset);
        // The slot the other layout uses holds something else; it must not be taken for the count.
        BitConverter.GetBytes(3).CopyTo(bytes, runCountOffset == 0xC8 ? 0xD0 : 0xC8);
        BitConverter.GetBytes(137).CopyTo(bytes, runCountOffset);

        using var dir = new TempDir();
        var record = PrefetchParser.Parse(Write(dir, bytes));

        Assert.NotNull(record);
        Assert.Equal(137, record!.RunCount);
    }

    [Fact]
    public void RunTimes_KeepEveryFilledSlot_IncludingARepeatedTime()
    {
        var bytes = Header(31, 0x128);
        BitConverter.GetBytes(T0.AddMinutes(5).ToFileTimeUtc()).CopyTo(bytes, 0x80);
        BitConverter.GetBytes(T0.ToFileTimeUtc()).CopyTo(bytes, 0x88);
        BitConverter.GetBytes(T0.ToFileTimeUtc()).CopyTo(bytes, 0x90); // Windows sometimes repeats a slot
        BitConverter.GetBytes(2).CopyTo(bytes, 0xC8);

        using var dir = new TempDir();
        var record = PrefetchParser.Parse(Write(dir, bytes))!;

        Assert.Equal(new[] { T0.AddMinutes(5), T0, T0 }, record.RunTimesUtc);
    }

    internal static byte[] Header(int version, int metricsOffset)
    {
        var bytes = new byte[0x200];
        BitConverter.GetBytes(version).CopyTo(bytes, 0x00);
        Encoding.ASCII.GetBytes("SCCA").CopyTo(bytes, 0x04);
        Encoding.Unicode.GetBytes("TOOL.EXE").CopyTo(bytes, 0x10);
        BitConverter.GetBytes(metricsOffset).CopyTo(bytes, 0x54);
        return bytes;
    }

    private static string Write(TempDir dir, byte[] bytes)
    {
        var path = Path.Combine(dir.Path, "TOOL.EXE-12345678.pf");
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
