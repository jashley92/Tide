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

        f.Repaired.Should().Be("{\n  \"bottomLine\": \"The vendor said \\\"patch now\\\" on Monday.\",\n  \"bullets\": []\n}");
        f.Escaped.Should().Equal(answer.IndexOf("\"patch", StringComparison.Ordinal), answer.IndexOf("\" on", StringComparison.Ordinal));
        f.RepairNote.Should().Be("Escaped 2 quote marks, on line 2. Check the answer again.");
        using var doc = AnswerJson.Parse(f.Repaired!);
        doc.RootElement.GetProperty("bottomLine").GetString().Should().Be("The vendor said \"patch now\" on Monday.");
    }

    [Fact]
    public void AQuoteFollowedByACommaInTheText_IsStillPartOfIt_WhenNoValueFollowsTheComma()
    {
        const string answer = """{ "bullets": [ { "text": "It said "stop", then left.", "sources": [1], "quote": "stop" } ] }""";

        var f = FaultOf(answer);

        using var doc = AnswerJson.Parse(f.Repaired!);
        doc.RootElement.GetProperty("bullets")[0].GetProperty("text").GetString().Should().Be("It said \"stop\", then left.");
        doc.RootElement.GetProperty("bullets")[0].GetProperty("sources")[0].GetInt32().Should().Be(1, "the structure around it is kept");
    }

    [Fact]
    public void ALineBreakWrittenRawInAText_IsNamed_AndEscapedByTheRepair()
    {
        const string answer = "{ \"whyItMatters\": \"First line.\nSecond line.\" }";

        var f = FaultOf(answer);

        f.Message.Should().Contain("Line 1, column 31: a line break inside a text").And.Contain("\\n");
        (f.Marked, f.Repaired, f.RepairNote).Should().Be(("\n", "{ \"whyItMatters\": \"First line.\\nSecond line.\" }", "Escaped 1 line break, on line 1. Check the answer again."));
    }

    [Fact]
    public void AnAnswerCutOff_SaysSo_WithNoRepair()
    {
        var f = FaultOf("{ \"bottomLine\": \"Done.\", \"bullets\": [ { \"text\": \"One\"");

        f.Message.Should().Contain("stops before its JSON is finished").And.Contain("pasted whole");
        f.Repaired.Should().BeNull();
    }

    [Fact]
    public void AMissingComma_IsPlacedAndExplained_WithNoRepair()
    {
        const string answer = "{\n  \"bottomLine\": \"Done.\"\n  \"bullets\": []\n}";

        var f = FaultOf(answer);

        (f.Line, f.Column).Should().Be((3, 3), "where the next name starts, with no comma before it");
        f.Message.Should().Contain("Is a comma missing");
        f.Repaired.Should().BeNull("there's nothing TIDE can be sure of");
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
    public void BothCopiedPrompts_AskForEscapedQuotesAndLineBreaks()
    {
        AnswerJson.Rules.Should().Contain("write a double quote as \\\" and a line break as \\n").And.EndWith("It must fit this JSON schema:");
        ProsePrompt.ForCopy(new ProseInput(Tide.Domain.Enums.AiDraftKind.TitleLine, "the daily brief", [], [])).Should().Contain(AnswerJson.Rules);
        DraftPrompt.ForCopy(new DraftInput("Ivanti flaws chained", [new DraftSource("SecurityWeek", "The page text.", "fetched by TIDE")], "Feed summary.", [], [], [])).Should().Contain(AnswerJson.Rules);
    }
}
