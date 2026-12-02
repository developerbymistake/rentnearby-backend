using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Outings.Model;

public class PlainTextTests
{
    private static string Cp(params int[] codePoints) => string.Concat(codePoints.Select(char.ConvertFromUtf32));

    [Fact]
    public void EmptyAndBlank_AreEmptyAndValid()
    {
        Assert.Equal(string.Empty, PlainText.Clean(null).Text);
        Assert.True(PlainText.Clean("   ").Ok);
        Assert.Equal(string.Empty, PlainText.Clean("   ").Text);
    }

    [Fact]
    public void Whitespace_IsTrimmedAndCollapsed()
        => Assert.Equal("Hello world !", PlainText.Clean("  Hello   world\t! ").Text);

    [Fact]
    public void LineBreaks_BecomeSpaces_UnlessKept()
    {
        Assert.Equal("a b", PlainText.Clean("a\r\nb").Text);
        Assert.Equal("a\nb", PlainText.Clean("a\nb", keepLineBreaks: true).Text);
    }

    [Fact]
    public void KeptLineBreaks_AreCappedAtOneEmptyLine()
        => Assert.Equal("a\n\nb", PlainText.Clean("a\n\n\n\n\nb", keepLineBreaks: true).Text);

    [Fact]
    public void ControlCharacters_AreStripped()
        => Assert.Equal("ab", PlainText.Clean("a" + (char)7 + (char)0 + "b").Text);

    [Fact]
    public void ZeroWidthCharacters_AreStripped_NotRefused()
    {
        var r = PlainText.Clean("a" + Cp(0x200B) + Cp(0x200D) + Cp(0xFEFF) + "b");
        Assert.True(r.Ok);
        Assert.Equal("ab", r.Text);
    }

    [Fact]
    public void Text_IsNormalisedToNfc()
    {
        var r = PlainText.Clean("Cafe" + Cp(0x0301));
        Assert.Equal("Caf" + Cp(0xE9), r.Text);
    }

    [Theory]
    [InlineData(0x1F389)]
    [InlineData(0x1F600)]
    [InlineData(0x2764)]
    [InlineData(0x2B50)]
    [InlineData(0x231A)]
    [InlineData(0x1F1EE)]
    [InlineData(0x1FAE0)]
    public void Emoji_AreRefused(int codePoint)
    {
        var r = PlainText.Clean("Trip " + Cp(codePoint));
        Assert.False(r.Ok);
        Assert.Equal(PlainText.ReasonEmoji, r.Error);
        Assert.Equal(string.Empty, r.Text);
    }

    [Fact]
    public void EmojiSequences_AreRefused()
    {
        Assert.Equal(PlainText.ReasonEmoji, PlainText.Clean("1" + Cp(0xFE0F, 0x20E3)).Error);
        Assert.Equal(PlainText.ReasonEmoji, PlainText.Clean("ok " + Cp(0x2194, 0xFE0F)).Error);
        Assert.Equal(PlainText.ReasonEmoji, PlainText.Clean(Cp(0x1F468, 0x200D, 0x1F469)).Error);
    }

    [Fact]
    public void LoneSurrogate_IsRefused()
        => Assert.Equal(PlainText.ReasonEmoji, PlainText.Clean("a" + (char)0xD83C + "b").Error);

    [Fact]
    public void PlainSymbolsAndOtherScripts_Pass()
    {
        Assert.True(PlainText.Clean("Delhi -> Manali " + Cp(0x2192) + " Kaza, 5 km & 20%").Ok);
        var hindi = Cp(0x0928, 0x092E, 0x0938, 0x094D, 0x0924, 0x0947);
        var r = PlainText.Clean(hindi);
        Assert.True(r.Ok);
        Assert.Equal(hindi, r.Text);
        Assert.True(PlainText.Clean("Rs " + Cp(0x20B9) + "500 each").Ok);
    }

    [Fact]
    public void ContactData_IsMasked()
    {
        var r = PlainText.Clean("call me on 98765 43210 tonight");
        Assert.True(r.Ok);
        Assert.True(r.Masked);
        Assert.Contains(ContactMask.Mark, r.Text);
        Assert.DoesNotContain("98765", r.Text);
    }

    [Fact]
    public void Strict_RefusesContactData_InsteadOfMasking()
    {
        Assert.Equal(PlainText.ReasonContact, PlainText.CleanStrict("Ride 9876543210").Error);
        Assert.Equal(PlainText.ReasonContact, PlainText.CleanStrict("mail a@b.com").Error);
        Assert.True(PlainText.CleanStrict("Nainital 2026").Ok);
    }

    [Fact]
    public void Strict_KeepsTheEmojiReason()
        => Assert.Equal(PlainText.ReasonEmoji, PlainText.CleanStrict("Trip " + Cp(0x1F389)).Error);
}
