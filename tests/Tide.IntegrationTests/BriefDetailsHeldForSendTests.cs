using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// The presenter, title slide line and team note go out in the email as the running order does, so they are held
/// while a real send of the brief is with the relay or its outcome is unknown, as the running order is.
/// </summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class BriefDetailsHeldForSendTests : IDisposable
{
    private readonly TestDb _db = new();
    private static readonly DateOnly Day = new(2026, 10, 26);

    public BriefDetailsHeldForSendTests()
    {
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };
        _db.Email.Enabled = true;
    }

    public void Dispose() => _db.Dispose();

    private async Task<Guid> BriefWithASendOut(SendStatus status)
    {
        var id = await _db.Articles().CreateAsync("Held story", "Vendor", null, TlpLevel.Clear);
        var brief = await _db.Briefs().GetOrStartAsync(Day);
        await _db.Briefs().AddArticleAsync(brief.Id, id);
        await _db.Briefs().SetDetailsAsync(brief.Id, _db.User.UserId, "Test Analyst", "The line that went");
        await _db.Briefs().SetTeamNoteAsync(brief.Id, "The note that went");
        await using var ctx = _db.Context();
        ctx.BriefSends.Add(new BriefSend
        {
            BriefId = brief.Id, BriefDate = Day, Edition = Edition.Team, Status = status, IsTest = false, Ceiling = TlpLevel.Green,
            Marking = TlpLevel.Green, Subject = "Daily brief", Recipients = "soc@example.org", RecipientCount = 1,
            SentAtUtc = DateTimeOffset.UtcNow, SentById = "x", SentByName = "X", EmailHtml = "<p>brief</p>", WebHtml = "<p>brief</p>",
        });
        await ctx.SaveChangesAsync();
        return brief.Id;
    }

    [Theory]
    [InlineData(SendStatus.Sending)]
    [InlineData(SendStatus.Unknown)]
    public async Task DetailsAndTeamNote_AreHeld_WhileARealSendIsOutOrUnconfirmed(SendStatus status)
    {
        var brief = await BriefWithASendOut(status);

        var details = () => _db.Briefs().SetDetailsAsync(brief, "dev:sam", "Sam", "A new title slide line");
        var note = () => _db.Briefs().SetTeamNoteAsync(brief, "A new team note");
        await details.Should().ThrowAsync<InvalidOperationException>();
        await note.Should().ThrowAsync<InvalidOperationException>();

        await using var ctx = _db.Context();
        var row = await ctx.Briefs.AsNoTracking().SingleAsync(b => b.Id == brief);
        row.Intro.Should().Be("The line that went");
        row.AnalystName.Should().Be("Test Analyst");
        row.TeamNote.Should().Be("The note that went");
    }
}
