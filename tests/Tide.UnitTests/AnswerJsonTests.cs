using AwesomeAssertions;
using Tide.Application.Assist;

namespace Tide.UnitTests;

public class AnswerJsonTests
{
    private static AnswerJsonFault FaultOf(string answer) =>
        FluentActions.Invoking(() => AnswerJson.Parse(answer)).Should().Throw<AnswerJsonException>().Which.Fault;

    [Fact]
    public void AQuoteMarkInsideAText_IsPointedAt_WithItsLineAndColumn_AndCanBeEscaped()
    {
        const string answer = "{\n  \"bottomLine\": \"The vendor said \"patch now\" on Monday.\",\n  \"bullets\": []\n}";

        var f = FaultOf(answer);

        f.Index.Should().Be(answer.IndexOf("\"patch", StringComparison.Ordinal), "the first quote mark that ends the text early");
        (f.Line, f.Column, f.Length, f.Marked).Should().Be((2, 34, 1, "\""));
        f.Message.Should().StartWith("The answer isn't valid JSON. Line 2, column 34: a quote mark inside a text ends the text early")
            .And.Contain("\\\"").And.Contain("TIDE can escape all 2 quote marks for you.");
        (f.Before + f.Marked + f.After).Should().Be("\"bottomLine\": \"The vendor said \"patch now\" on Monday.\",", "the line, trimmed, split at the mark");

        f.Repair!.Answer.Should().Be("{\n  \"bottomLine\": \"The vendor said \\\"patch now\\\" on Monday.\",\n  \"bullets\": []\n}");
        f.Repair!.Spots.Should().Equal(answer.IndexOf("\"patch", StringComparison.Ordinal), answer.IndexOf("\" on", StringComparison.Ordinal));
        f.Repair!.Note.Should().Be("Escaped 2 quote marks, on line 2. Check the answer again.");
        using var doc = AnswerJson.Parse(f.Repair!.Answer);
        doc.RootElement.GetProperty("bottomLine").GetString().Should().Be("The vendor said \"patch now\" on Monday.");
    }

    [Fact]
    public void AQuoteFollowedByACommaInTheText_IsStillPartOfIt_WhenNoValueFollowsTheComma()
    {
        const string answer = """{ "bullets": [ { "text": "It said "stop", then left.", "sources": [1], "quote": "stop" } ] }""";

        var f = FaultOf(answer);

        using var doc = AnswerJson.Parse(f.Repair!.Answer);
        doc.RootElement.GetProperty("bullets")[0].GetProperty("text").GetString().Should().Be("It said \"stop\", then left.");
        doc.RootElement.GetProperty("bullets")[0].GetProperty("sources")[0].GetInt32().Should().Be(1, "the structure around it is kept");
    }

    [Fact]
    public void ALineBreakWrittenRawInAText_IsNamed_AndEscapedByTheRepair()
    {
        const string answer = "{ \"whyItMatters\": \"First line.\nSecond line.\" }";

        var f = FaultOf(answer);

        f.Message.Should().Contain("Line 1, column 31: a line break inside a text").And.Contain("\\n");
        (f.Marked, f.Repair?.Answer, f.Repair?.Note).Should().Be(("\n", "{ \"whyItMatters\": \"First line.\\nSecond line.\" }", "Escaped 1 line break, on line 1. Check the answer again."));
    }

    [Fact]
    public void AnAnswerCutOff_SaysSo_WithNoRepair()
    {
        var f = FaultOf("{ \"bottomLine\": \"Done.\", \"bullets\": [ { \"text\": \"One\"");

        f.Message.Should().Contain("stops before its JSON is finished").And.Contain("pasted whole");
        f.Repair.Should().BeNull();
    }

    [Fact]
    public void AMissingComma_IsPlacedAndExplained_WithNoRepair()
    {
        const string answer = "{\n  \"bottomLine\": \"Done.\"\n  \"bullets\": []\n}";

        var f = FaultOf(answer);

        (f.Line, f.Column).Should().Be((3, 3), "where the next name starts, with no comma before it");
        f.Message.Should().Contain("Is a comma missing");
        f.Repair.Should().BeNull("there's nothing TIDE can be sure of");
    }

    [Fact]
    public void ColumnsCountCharacters_NotBytes()
    {
        // Each é is two bytes in UTF-8; the reader counts bytes, the box counts characters.
        const string answer = "{ \"bottomLine\": \"Café, résumé\" x }";

        var f = FaultOf(answer);

        f.Index.Should().Be(answer.IndexOf('x'));
        f.Marked.Should().Be("x");
    }

    [Fact]
    public void AFencedAnswer_IsPlacedInTheTextAsPasted()
    {
        const string answer = "Here you go:\n```json\n{ \"bottomLine\": \"Done\" \"bullets\": [] }\n```";

        var f = FaultOf(answer);

        f.Line.Should().Be(3);
        f.Index.Should().Be(answer.IndexOf("\"bullets", StringComparison.Ordinal));
    }

    [Fact]
    public void NoObjectAtAll_IsRefusedWithoutAPlace()
    {
        var f = FaultOf("I can't help with that.");

        (f.Index, f.Message).Should().Be((-1, "The answer isn't the JSON TIDE asked for: there's no { in it. Run the prompt again, or check it was pasted whole."));
    }

    [Fact]
    public void AWindowsPath_WithBackslashesWrittenRaw_IsEscapedWhole_KeepingItsBackslashT()
    {
        const string answer = """{ "bottomLine": "Dropped in C:\temp\payload.dll", "whyItMatters": "Line one.\nLine two." }""";

        var f = FaultOf(answer);

        f.Message.Should().Contain("a backslash inside a text starts an escape; a backslash itself must be written \\\\ (as in C:\\\\Windows)")
            .And.Contain("TIDE can escape all 2 backslashes for you.");
        f.Index.Should().Be(answer.IndexOf("\\payload", StringComparison.Ordinal), "where the reader stopped: \\p starts no escape");
        f.Repair!.Label.Should().Be("Fix the escaping");
        using var doc = AnswerJson.Parse(f.Repair!.Answer);
        doc.RootElement.GetProperty("bottomLine").GetString().Should().Be("Dropped in C:\\temp\\payload.dll", "\\t in a path is a backslash and a t, not a tab");
        doc.RootElement.GetProperty("whyItMatters").GetString().Should().Be("Line one.\nLine two.", "a text with only good escapes keeps them");
    }

    [Fact]
    public void ATabWrittenRaw_IsNamed_AndEscaped()
    {
        var f = FaultOf("{ \"bottomLine\": \"A\tB\" }");

        f.Message.Should().Contain("a tab inside a text; inside JSON text it must be written \\t. TIDE can escape it for you.");
        (f.Repair?.Answer, f.Repair?.Note, f.Repair?.Label).Should().Be(("{ \"bottomLine\": \"A\\tB\" }", "Escaped 1 tab, on line 1. Check the answer again.", "Fix the escaping"));
    }

    [Fact]
    public void CurlyQuoteMarksRoundNamesAndTexts_AreStraightened_ButNotThoseInsideAText()
    {
        const string answer = "{ \u201CbottomLine\u201D: \u201CHe said \u201Chi\u201D to them.\u201D, \u201Cbullets\u201D: [] }";

        var f = FaultOf(answer);

        f.Message.Should().Contain("Line 1, column 3: a curly quote mark can't stand in for JSON's straight \" round a name or text")
            .And.Contain("TIDE can straighten all 6 curly quote marks for you.");
        (f.Repair?.Label, f.Repair?.Note).Should().Be(("Straighten the quotes", "Straightened 6 curly quote marks, on line 1. Check the answer again."));
        using var doc = AnswerJson.Parse(f.Repair!.Answer);
        doc.RootElement.GetProperty("bottomLine").GetString().Should().Be("He said \u201Chi\u201D to them.");

        using var fine = AnswerJson.Parse("{ \"bottomLine\": \"He said \u201Chi\u201D.\" }");
        fine.RootElement.GetProperty("bottomLine").GetString().Should().Be("He said \u201Chi\u201D.", "curly quote marks inside a straight-quoted text are just text");
    }

    [Fact]
    public void AQuoteMarkAndATab_AreFixedTogether_UnderOneButton()
    {
        var f = FaultOf("{ \"bottomLine\": \"A \"b\"\tB\" }");

        (f.Repair?.Label, f.Repair?.Note).Should().Be(("Fix the escaping", "Escaped 2 quote marks and 1 tab, on line 1. Check the answer again."));
    }

    [Theory]
    [InlineData("{ // the summary\n  \"bottomLine\": \"Done.\" }")]
    [InlineData("{ /* the summary */ \"bottomLine\": \"Done.\", }")]
    public void CommentsAndTrailingCommas_SomeToolsAddDespiteThePrompt_AreLetPass(string answer)
    {
        using var doc = AnswerJson.Parse(answer);

        doc.RootElement.GetProperty("bottomLine").GetString().Should().Be("Done.");
    }

    [Fact]
    public void ABackslashThatStartsNoEscape_WithOtherTroubleTooSoNoRepair_IsStillNamed()
    {
        // The raw "x" after the text keeps any repair from parsing, so the reason comes from the place itself.
        var f = FaultOf("{ \"bottomLine\": \"C:\\qa\" x }");

        f.Message.Should().Contain("a backslash inside a text starts an escape");
        f.Repair.Should().BeNull();
    }

    [Theory]
    [InlineData("{ \"bottomLine\": \"Done.\" }}", "}")]
    [InlineData("{ \"bottomLine\": \"A\" }\n{ \"bottomLine\": \"B\" }", "{")]
    public void MoreAfterTheObjectEnds_IsCalledExtra_NotCutOff(string answer, string marked)
    {
        var f = FaultOf(answer);

        f.Marked.Should().Be(marked);
        f.Message.Should().Contain("the JSON object has already ended here, so this is extra").And.NotContain("stops before");
        f.Index.Should().Be(answer.LastIndexOf(marked, StringComparison.Ordinal));
    }

    [Fact]
    public void BothCopiedPrompts_AskForEscapedQuotesAndLineBreaks()
    {
        AnswerJson.Rules.Should().Contain("write a double quote as \\\" and a line break as \\n").And.EndWith("It must fit this JSON schema:");
        ProsePrompt.ForCopy(new ProseInput(Tide.Domain.Enums.AiDraftKind.TitleLine, "the daily brief", [], [])).Should().Contain(AnswerJson.Rules);
        DraftPrompt.ForCopy(new DraftInput("Ivanti flaws chained", [new DraftSource("SecurityWeek", "The page text.", "fetched by TIDE")], "Feed summary.", [], [], [])).Should().Contain(AnswerJson.Rules);
    }
}
