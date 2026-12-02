using System.Globalization;
using System.Text;

namespace RentNearBy.Core.Models.Social;

public sealed record PlainTextResult(string Text, bool Masked, string? Error)
{
    public bool Ok => Error is null;
}

// The one pipeline of user free text (title, about, note, feedback, search text): NFC, control and zero-width characters
// stripped, emoji refused, then ContactMask. Only the cleaned text is ever stored.
public static class PlainText
{
    public const string ReasonEmoji = "emoji";
    public const string ReasonContact = "contact";
    public const string ReasonEmpty = "empty";
    public const string ReasonShort = "short";

    private const char VariationSelector16 = (char)0xFE0F;
    private const char KeycapMark = (char)0x20E3;

    // Error = null, or a TextNotAllowed reason. Line breaks survive only when keepLineBreaks is set (About).
    public static PlainTextResult Clean(string? input, bool keepLineBreaks = false)
    {
        if (string.IsNullOrWhiteSpace(input)) return new PlainTextResult(string.Empty, false, null);
        // Checked first: a lone surrogate would make Normalize throw.
        if (HasEmoji(input)) return new PlainTextResult(string.Empty, false, ReasonEmoji);
        var text = input.Normalize(NormalizationForm.FormC).Replace("\r\n", "\n");

        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c == '\n' && keepLineBreaks) sb.Append(c);
            else if (c is '\n' or '\r' or '\t') sb.Append(' ');
            else if (!char.IsControl(c)) sb.Append(c);
        }
        var (masked, wasMasked) = ContactMask.Apply(Collapse(sb.ToString(), keepLineBreaks));
        return new PlainTextResult(masked.Trim(), wasMasked, null);
    }

    // A short field (title, place name): a contact inside it is refused, never masked.
    public static PlainTextResult CleanStrict(string? input)
    {
        var r = Clean(input);
        if (!r.Ok) return r;
        return r.Masked || ContactMask.HasDigitRun(r.Text) ? new PlainTextResult(string.Empty, false, ReasonContact) : r;
    }

    public static bool HasEmoji(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is VariationSelector16 or KeycapMark) return true;
            if (char.IsSurrogate(c))
            {
                if (!char.IsHighSurrogate(c) || i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return true;
                if (IsEmojiCodePoint(char.ConvertToUtf32(c, text[i + 1]))) return true;
                i++;
                continue;
            }
            if (IsEmojiCodePoint(c)) return true;
        }
        return false;
    }

    // Text symbols that only turn into emoji with a variation selector (arrows, (c), (tm)) are caught by the selector check.
    private static bool IsEmojiCodePoint(int cp)
        => cp is >= 0x1F000 and <= 0x1FAFF
            or >= 0x2600 and <= 0x27BF
            or >= 0x2B00 and <= 0x2BFF
            or 0x231A or 0x231B
            or >= 0x23E9 and <= 0x23F3
            or >= 0x23F8 and <= 0x23FA
            or >= 0xE0020 and <= 0xE007F;

    private static string Collapse(string text, bool keepLineBreaks)
    {
        var sb = new StringBuilder(text.Length);
        var lastSpace = false;
        var breaks = 0;
        foreach (var c in text)
        {
            if (c == '\n' && keepLineBreaks)
            {
                if (++breaks <= 2) sb.Append(c);
                lastSpace = true;
                continue;
            }
            var space = char.IsWhiteSpace(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
            if (space)
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
                continue;
            }
            sb.Append(c);
            lastSpace = false;
            breaks = 0;
        }
        return sb.ToString();
    }
}
