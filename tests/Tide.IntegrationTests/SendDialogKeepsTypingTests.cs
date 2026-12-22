using System.Collections;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests;

/// <summary>What's typed in the brief page's opening note and title slide line, and not saved, while the Send dialog over
/// it ends the meeting, has a send refused by the relay, and finishes the brief.</summary>
[Trait(Areas.Trait, Areas.Distribution)]
public class SendDialogKeepsTypingTests(RefusingRelayApp app) : IClassFixture<RefusingRelayApp>
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static FieldInfo Field(string name) => typeof(BriefPage).GetField(name, Private)!;

    // The panel in the page's open Send dialog, wired to the page as the page wires it.
    private static DistributePanel Panel(ComponentHarness.Rendered<BriefPage> page)
    {
        var renderer = typeof(HtmlRenderer).GetField("_passiveHtmlRenderer", Private)!.GetValue(page.Renderer)!;
        var states = (IDictionary)typeof(Renderer).GetField("_componentStateById", Private)!.GetValue(renderer)!;
        return states.Values.Cast<ComponentState>().Select(s => s.Component).OfType<DistributePanel>().Single();
    }

    [Fact]
    public async Task EndingTheMeeting_OrARefusedSend_KeepsWhatsTypedOnThePage_AndFinishingTheBriefDropsIt()
    {
        var day = await SendBoth.DayAsync(app, held: false);
        await using var page = await ComponentHarness.RenderAsync<BriefPage>(app, "/", new() { ["Day"] = $"{day:yyyy-MM-dd}", ["AsToday"] = true });
        var (note, line) = (Field("_teamNote"), Field("_intro"));
        Brief Read() => (Brief)Field("_brief").GetValue(page.Component)!;
        void StaysTyped(string because)
        {
            note.GetValue(page.Component).Should().Be("- Typed and not saved", because);
            line.GetValue(page.Component).Should().Be("A line typed and not saved", because);
            page.Component.Unsaved.Should().BeTrue("leaving would still lose them");
        }
        await page.Set(p => { note.SetValue(p, "- Typed and not saved"); line.SetValue(p, "A line typed and not saved"); });
        await page.Press(p => p.AskSend());
        (await page.HtmlOnce("End the meeting")).Should().Contain("End the meeting");

        await page.Click(_ => Panel(page).EndMeeting());
        Read().Status.Should().Be(BriefStatus.Presented, "the page read the brief again");
        StaysTyped("the meeting was ended, and the brief can still be edited");

        await page.Click(async _ =>
        {
            var panel = Panel(page);
            panel.TickBoth(Edition.Team, true);
            panel.TickBoth(Edition.Public, true);
            (await panel.SendBoth()).Should().BeFalse();
        });
        app.Relay.Sent.Should().NotBeEmpty("the relay was asked, and refused it");
        StaysTyped("the send didn't go, and the brief can still be edited");

        // Finished, neither can be saved any more: the page is the brief as saved.
        await page.Click(_ => { Panel(page).NotSentReason("The relay is down"); return Panel(page).FinishNotSent(); });
        Read().Status.Should().Be(BriefStatus.Sent);
        note.GetValue(page.Component).Should().Be(Read().TeamNote);
        line.GetValue(page.Component).Should().Be(Read().Intro);
    }
}
