using AwesomeAssertions;
using Tide.Application.Assist;
using Tide.Domain.Enums;

namespace Tide.UnitTests;

public class TlpMarkingsTests
{
    [Theory]
    [InlineData("TLP:AMBER", TlpLevel.Amber)]
    [InlineData("TLP: AMBER", TlpLevel.Amber)]
    [InlineData("TLP AMBER", TlpLevel.Amber)]
    [InlineData("tlp:amber", TlpLevel.Amber)]
    [InlineData("Tlp Amber", TlpLevel.Amber)]
    [InlineData("TLP:AMBER+STRICT", TlpLevel.AmberStrict)]
    [InlineData("tlp: amber + strict", TlpLevel.AmberStrict)]
    [InlineData("TLP:RED", TlpLevel.Red)]
    [InlineData("tlp red", TlpLevel.Red)]
    [InlineData("TLP:GREEN", TlpLevel.Green)]
    [InlineData("TLP:CLEAR", TlpLevel.Clear)]
    [InlineData("TLP:WHITE", TlpLevel.Clear)]
    [InlineData("TLP-AMBER", TlpLevel.Amber)]
    [InlineData("TLP_AMBER", TlpLevel.Amber)]
    [InlineData("TLP/AMBER", TlpLevel.Amber)]
    [InlineData("TLP:\tAMBER", TlpLevel.Amber)]
    [InlineData("TLP:AMBER + STRICT", TlpLevel.AmberStrict)]
    [InlineData("TLP:AMBER-STRICT", TlpLevel.AmberStrict)]
    [InlineData("TLP:AMBER_STRICT", TlpLevel.AmberStrict)]
    [InlineData("TLP:AMBER STRICT", TlpLevel.AmberStrict)]
    [InlineData("TLP:AMBERSTRICT", TlpLevel.AmberStrict)]
    [InlineData("TLP:AMBER+\tSTRICT", TlpLevel.AmberStrict)]
    [InlineData("TLP:AMBER+ STRICT", TlpLevel.AmberStrict)]
    [InlineData("TLP: RED", TlpLevel.Red)]
    public void EachMarkingForm_IsFound_InAnyCase(string marking, TlpLevel level)
    {
        var found = TlpMarkings.Highest($"Vendor advisory\n\n{marking}\nAttackers chained two flaws.");

        // Quoted as written, with any run of whitespace (a tab, a non-breaking space, a line wrap) shown as one space.
        found.Should().Be(new TlpMarking(level, string.Join(' ', marking.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 3));
    }

    [Fact]
    public void TheHighestMarking_Wins_AndTheFirstOfThatLevel_IsQuoted()
    {
        var text = "TLP:GREEN header\nbody\nTLP:AMBER+STRICT appendix\nTLP:AMBER\ntlp: amber+strict footer";

        TlpMarkings.Highest(text).Should().Be(new TlpMarking(TlpLevel.AmberStrict, "TLP:AMBER+STRICT", 3));
        TlpMarkings.Highest("TLP:AMBER cover, TLP:RED annex").Should().Be(new TlpMarking(TlpLevel.Red, "TLP:RED", 1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Attackers chained two flaws.")]
    [InlineData("The TLP standard has four levels.")]
    [InlineData("TLP:REDACTED")]
    [InlineData("STLP:AMBER")]
    [InlineData("TLPAMBER")]
    [InlineData("The colors are amber and red.")]
    public void TextWithoutAMarking_FindsNone(string? text) => TlpMarkings.Highest(text).Should().BeNull();

    [Fact]
    public void AMarkingInASubjectLine_OrWrappedAcrossLines_IsFound()
    {
        TlpMarkings.Highest("Subject: [TLP-AMBER] Ivanti advisory").Should().Be(new TlpMarking(TlpLevel.Amber, "TLP-AMBER", 1));
        TlpMarkings.Highest("Cover page\nTLP:AMBER+\nSTRICT\nBody").Should().Be(new TlpMarking(TlpLevel.AmberStrict, "TLP:AMBER+ STRICT", 2));
        TlpMarkings.Highest("TLP:AMBER strictly for partners").Should().Be(new TlpMarking(TlpLevel.Amber, "TLP:AMBER", 1));
    }

    [Fact]
    public void ALineEnding_InWindowsText_CountsOnce()
    {
        TlpMarkings.Highest("one\r\ntwo\r\nTLP:AMBER").Should().Be(new TlpMarking(TlpLevel.Amber, "TLP:AMBER", 3));
    }
}
