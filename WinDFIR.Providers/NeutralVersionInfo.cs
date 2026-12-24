using System.Globalization;
using System.Runtime.InteropServices;

namespace WinDFIR.Providers;

/// <summary>Version strings of a PE file, read from its language-neutral resource.</summary>
internal sealed record NeutralVersionStrings(string Company, string OriginalFileName, string Description, string Product);

/// <summary>
/// Reads the version resource of the file itself rather than of its .mui satellite. Windows binaries keep their
/// localised strings in a .mui file per display language, and the plain version API (and FileVersionInfo) prefers it:
/// on a non-English system the description is translated and OriginalFileName ends in ".mui". Sysmon reports the
/// neutral values, and Sigma rules are written against them.
/// </summary>
internal static class NeutralVersionInfo
{
    private const uint FileVerGetNeutral = 0x02;

    /// <summary>US English with the Unicode and Windows-1252 code pages: tried when the file lists no translation.</summary>
    private static readonly string[] FallbackTranslations = { "040904B0", "040904E4", "000004B0" };

    /// <summary>The neutral strings, or null when the file has no readable version resource.</summary>
    public static NeutralVersionStrings? TryRead(string path)
    {
        var size = GetFileVersionInfoSizeExW(FileVerGetNeutral, path, out _);
        if (size == 0)
            return null;
        var block = Marshal.AllocHGlobal((int)size);
        try
        {
            if (!GetFileVersionInfoExW(FileVerGetNeutral, path, 0, size, block))
                return null;
            foreach (var translation in Translations(block))
            {
                string Read(string name) => QueryString(block, $@"\StringFileInfo\{translation}\{name}") ?? string.Empty;
                var original = Read("OriginalFilename");
                var description = Read("FileDescription");
                if (original.Length == 0 && description.Length == 0)
                    continue;
                return new NeutralVersionStrings(Read("CompanyName"), StripMui(original), description, Read("ProductName"));
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(block);
        }
    }

    /// <summary>"Cmd.Exe.MUI" → "Cmd.Exe": the name of the satellite is the name of the binary plus ".mui".</summary>
    public static string StripMui(string name) =>
        name.EndsWith(".mui", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private static IEnumerable<string> Translations(IntPtr block)
    {
        if (VerQueryValueW(block, @"\VarFileInfo\Translation", out var buffer, out var length) && length >= 4)
        {
            for (var offset = 0; offset + 4 <= length; offset += 4)
            {
                var language = (ushort)Marshal.ReadInt16(buffer, offset);
                var codePage = (ushort)Marshal.ReadInt16(buffer, offset + 2);
                yield return string.Create(CultureInfo.InvariantCulture, $"{language:X4}{codePage:X4}");
            }
        }
        foreach (var fallback in FallbackTranslations)
            yield return fallback;
    }

    private static string? QueryString(IntPtr block, string subBlock)
    {
        if (!VerQueryValueW(block, subBlock, out var buffer, out var length) || buffer == IntPtr.Zero || length == 0)
            return null;
        // length counts characters including the terminating NUL.
        return Marshal.PtrToStringUni(buffer, (int)length)?.TrimEnd('\0').Trim();
    }

    [DllImport("version.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileVersionInfoSizeExW(uint flags, string fileName, out uint handle);

    [DllImport("version.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileVersionInfoExW(uint flags, string fileName, uint handle, uint length, IntPtr data);

    [DllImport("version.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VerQueryValueW(IntPtr block, string subBlock, out IntPtr buffer, out uint length);
}
