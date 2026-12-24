namespace WinDFIR.Core;

/// <summary>
/// Makes untrusted text (host file names, exception messages, event payloads, manifest values) safe to print to a
/// console or show in a report: control characters (including ESC, CR/LF and C1) and bidirectional formatting
/// characters are replaced with a space, so the text cannot forge extra lines, move the cursor or reorder what
/// the reader sees.
/// </summary>
public static class TextSanitizer
{
    /// <summary>Returns <paramref name="text"/> with unsafe characters replaced, cut to <paramref name="maxLength"/> characters.</summary>
    public static string ForDisplay(string? text, int maxLength = int.MaxValue)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var length = Math.Min(text.Length, Math.Max(0, maxLength));
        var cut = length < text.Length;
        var clean = string.Create(length, text, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = IsUnsafe(source[i]) ? ' ' : source[i];
        });
        return cut ? clean + "…" : clean;
    }

    /// <summary>
    /// Control characters, the Unicode line and paragraph separators (U+2028, U+2029: not control characters, but a text
    /// box breaks the line there) and bidirectional formatting characters.
    /// </summary>
    public static bool IsUnsafe(char c) =>
        char.IsControl(c) ||
        c is '\u2028' or '\u2029' ||
        c is '‎' or '‏' or '؜' ||
        (c >= '‪' && c <= '‮') ||
        (c >= '⁦' && c <= '⁩');
}
