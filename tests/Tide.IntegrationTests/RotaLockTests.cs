using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Rotation;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;

namespace Tide.IntegrationTests;

/// <summary>
/// The owner's decision on the weekly rota: giving a week to someone else keeps the presenter of its days already
/// presented (presented, sent, or held and put back to ready); "Correct past days" changes them too, audited as a correction.
/// </summary>
[Trait(Areas.Trait, Areas.Rotation)]
public class RotaLockTests : IDisposable
{
    private readonly TestDb _db = new();
    private const string Robin = "dev:robin", Sam = "dev:sam";
    private readonly DateOnly _week;

    public RotaLockTests()
    {
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        // The rule follows the briefs, not the date, so a week ahead keeps the test the same on any day.
        _week = RotationService.WeekStart(_db.Clock.Today).AddDays(14);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task AWeekGivenByHand_WhileTheCycleIsBeingRefilled_IsKept_AsAnException()
    {
        using var db = new TestDb(connectionPerContext: true);
        db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        var r = db.Rotation();
        await r.AddMemberAsync(Robin, "Robin");
        await r.AddMemberAsync(Sam, "Sam");
        await r.AddMemberAsync("dev:alex", "Alex");
        await r.AddMemberAsync("dev:kim", "Kim");
        // The tenth week on is Alex's, and Kim's once Kim is moved before Alex: never Sam's by the cycle.
        var week = RotationService.WeekStart(db.Clock.Today).AddDays(7 * 10);
        Task<WeekSet>? byHand = null;
        // As the refill sets its first week, another administrator gives a later one to Sam. Waited for a moment only: it
        // may have to wait for the refill.
        db.Commands.Before(sql => sql.Contains("FROM \"RotationOverrides\"", StringComparison.Ordinal), () =>
        {
            byHand = Task.Run(() => db.Rotation().SetWeekAsync(week, Sam));
            Task.WaitAny([byHand], TimeSpan.FromSeconds(2));
        });

        await r.MoveMemberAsync("dev:kim", -1);
        byHand.Should().NotBeNull("the refill moved a week");
        await byHand!;

        var row = (await r.RotaAsync(week, 1)).Single();
        (row.AnalystId, row.IsException, row.CycleId).Should().Be((Sam, true, "dev:kim"));
    }

    // Sam's week: Monday presented, Tuesday sent, Wednesday held and put back to ready, Thursday a draft.
    private async Task<List<DateOnly>> SamsWeekPartlyPresented()
    {
        var r = _db.Rotation();
        await r.AddMemberAsync(Robin, "Robin");
        await r.AddMemberAsync(Sam, "Sam");
        await r.SetWeekAsync(_week, Sam);
        var days = Enumerable.Range(0, 5).Select(i => _week.AddDays(i)).ToList();
        var ids = new List<Guid>();
        foreach (var d in days.Take(4)) ids.Add((await _db.Briefs().GetOrStartAsync(d)).Id);
        await using var ctx = _db.Context();
        (await ctx.Briefs.SingleAsync(b => b.Id == ids[0])).Status = BriefStatus.Presented;
        (await ctx.Briefs.SingleAsync(b => b.Id == ids[1])).Status = BriefStatus.Sent;
        // Held and put back to ready: ended (its audit trail says so), then its times cleared; who attended kept.
        var reopened = await ctx.Briefs.SingleAsync(b => b.Id == ids[2]);
        reopened.PresentedAtUtc = DateTimeOffset.UtcNow;
        ctx.MeetingAttendees.Add(new MeetingAttendee { BriefId = ids[2], Name = "In the room" });
        await ctx.SaveChangesAsync();
        reopened.PresentedAtUtc = null;
        await ctx.SaveChangesAsync();
        return days;
    }

    [Fact]
    public async Task GivingTheWeekToSomeoneElse_KeepsThePresenterOfDaysAlreadyPresented_AndMovesTheRest()
    {
        var days = await SamsWeekPartlyPresented();

        var set = await _db.Rotation().SetWeekAsync(_week, Robin);

        set.Kept.Should().Equal((days[0], "Sam"), (days[1], "Sam"), (days[2], "Sam"));
        set.Corrected.Should().BeEmpty();
        var cal = await _db.Rotation().CalendarAsync(days[0], days[4]);
        cal.Select(d => d.AnalystName).Should().Equal("Sam", "Sam", "Sam", "Robin", "Robin");
        cal.Should().OnlyContain(d => d.RegularName == "Robin");
        cal.Take(3).Should().OnlyContain(d => !d.IsChanged, "a kept day isn't a swap or cover");
        (await _db.Briefs().GetAsync(days[3]))!.AnalystName.Should().Be("Robin", "a draft's brief follows the rota");

        // Back to Sam: the kept days are the week's again, and nothing is left kept.
        (await _db.Rotation().SetWeekAsync(_week, Sam)).Kept.Should().BeEmpty();
        await using var ctx = _db.Context();
        (await ctx.RotationOverrides.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ClearingTheWeek_StillKeepsWhoPresentedItsPresentedDays()
    {
        var days = await SamsWeekPartlyPresented();
        // Once the week's gone by: a coming one can't be left empty, as the cycle fills it.
        var local = _week.AddDays(9).ToDateTime(new TimeOnly(15, 0));
        var later = new Tide.Application.Org.OrgClock(Microsoft.Extensions.Options.Options.Create(new Tide.Application.Org.OrgOptions()),
            new TestClock(new DateTimeOffset(local, _db.Clock.Zone.GetUtcOffset(local))));

        (await _db.Rotation(later).SetWeekAsync(_week, null)).Kept.Should().HaveCount(3);

        (await _db.Rotation().CalendarAsync(days[0], days[4])).Select(d => d.AnalystName).Should().Equal("Sam", "Sam", "Sam", null, null);
    }

    [Fact]
    public async Task CorrectPastDays_ChangesThePresentedDaysToo_AndTheAuditLogSaysItWasACorrection()
    {
        var days = await SamsWeekPartlyPresented();
        await _db.Rotation().SetWeekAsync(_week, Robin);

        var set = await _db.Rotation().SetWeekAsync(_week, Robin, correctPastDays: true);

        set.Corrected.Should().Equal(days[0], days[1], days[2]);
        set.Kept.Should().BeEmpty();
        (await _db.Rotation().CalendarAsync(days[0], days[4])).Should().OnlyContain(d => d.AnalystName == "Robin");
        await using var ctx = _db.Context();
        var entry = await ctx.AuditLog.SingleAsync(e => e.EntityType == nameof(RotationWeek) && e.ChangesJson!.Contains("Correction"));
        entry.ChangesJson.Should().Contain("Presented days corrected").And.Contain(days[0].ToString("ddd MMM d", System.Globalization.CultureInfo.InvariantCulture));
        entry.UserName.Should().Be(_db.User.DisplayName);
    }

    // An older version let a meeting start before its brief's day and refused to end it, leaving people recorded as
    // attending (and notes) on a brief whose meeting hadn't been held. That isn't a meeting held: the day still follows
    // the rota. A past day's are: its meeting ran, ended or not.
    [Fact]
    public async Task AttendanceFromAMeetingStartedBeforeItsDay_DoesntKeepTheDay_ButAPastDaysDoes()
    {
        var r = _db.Rotation();
        await r.AddMemberAsync(Robin, "Robin");
        await r.AddMemberAsync(Sam, "Sam");
        var past = RotationService.WeekStart(_db.Clock.Today).AddDays(-14);
        await r.SetWeekAsync(_week, Sam);
        await r.SetWeekAsync(past, Sam);
        var early = (await _db.Briefs().GetOrStartAsync(_week)).Id;
        var ran = (await _db.Briefs().GetOrStartAsync(past)).Id;
        // A past day's whose only join was ahead of its day (MeetingService.JoinedBefore): its meeting never ran.
        var neverRan = (await _db.Briefs().GetOrStartAsync(past.AddDays(1))).Id;
        await using (var ctx = _db.Context())
        {
            foreach (var id in new[] { early, ran })
            {
                ctx.MeetingAttendees.Add(new MeetingAttendee { BriefId = id, UserId = Sam, Name = "Sam", JoinedAtUtc = DateTimeOffset.UtcNow });
                ctx.MeetingNotes.Add(new MeetingNote { BriefId = id, AuthorId = Sam, AuthorName = "Sam", AtUtc = DateTimeOffset.UtcNow, Text = "Started early" });
            }
            ctx.MeetingAttendees.Add(new MeetingAttendee { BriefId = neverRan, UserId = Sam, Name = "Sam", JoinedAtUtc = _db.Clock.MeetingStart(past).AddDays(-2) });
            await ctx.SaveChangesAsync();
        }

        (await r.SetWeekAsync(_week, Robin)).Kept.Should().BeEmpty("a meeting started before its day and never ended wasn't held");
        (await _db.Briefs().GetAsync(_week))!.AnalystName.Should().Be("Robin", "its brief follows the rota until its meeting");
        (await r.SetWeekAsync(past, Robin)).Kept.Should().Equal((past, "Sam"));
    }

    // A week nobody had: its day's brief is whoever opened it, and that's who presented a held day. Assigning the week,
    // or filling empty weeks in roster order, keeps them on it, as giving a week from one analyst to another does.
    [Fact]
    public async Task AssigningOrFillingAnEmptyWeek_KeepsWhoPresentedItsPresentedDays()
    {
        var r = _db.Rotation();
        // Straight in the database: adding Robin on the page would give Robin the empty weeks at once.
        await using (var ctx = _db.Context())
        {
            ctx.RotationMembers.Add(new RotationMember { UserId = Robin, DisplayName = "Robin" });
            await ctx.SaveChangesAsync();
        }
        var nextWeek = _week.AddDays(7);
        foreach (var d in new[] { _week, nextWeek })
        {
            var id = (await _db.Briefs().GetOrStartAsync(d)).Id;
            await using var ctx = _db.Context();
            (await ctx.Briefs.SingleAsync(b => b.Id == id)).Status = BriefStatus.Presented;
            await ctx.SaveChangesAsync();
        }

        await r.SetWeekAsync(_week, Robin);
        await r.KeepFilledAsync();

        (await r.PresenterAsync(_week))!.Value.Name.Should().Be(_db.User.DisplayName, "assigning an empty week keeps who presented its held day");
        (await r.PresenterAsync(nextWeek))!.Value.Name.Should().Be(_db.User.DisplayName, "filling an empty week keeps who presented its held day");
        (await r.PresenterAsync(_week.AddDays(1)))!.Value.Name.Should().Be("Robin", "a day not held follows the rota");
    }

    [Fact]
    public async Task ADayAnApprovedChangeMoved_StaysWithTheChange_EvenAsACorrection()
    {
        var days = await SamsWeekPartlyPresented();
        await using (var ctx = _db.Context())
        {
            var change = new RotationChange
            {
                Kind = RotationChangeKind.Cover, RequesterId = Sam, RequesterName = "Sam", PartnerId = "dev:kim", PartnerName = "Kim",
                GiveFrom = days[0], GiveTo = days[0], Status = RotationChangeStatus.Approved, CreatedById = Sam, CreatedByName = "Sam", CreatedAtUtc = DateTimeOffset.UtcNow,
            };
            ctx.RotationChanges.Add(change);
            ctx.RotationOverrides.Add(new RotationOverride { Date = days[0], AnalystId = "dev:kim", AnalystName = "Kim", ChangeId = change.Id });
            await ctx.SaveChangesAsync();
        }

        var set = await _db.Rotation().SetWeekAsync(_week, Robin, correctPastDays: true);

        set.Corrected.Should().Equal(days[1], days[2]);
        (await _db.Rotation().CalendarAsync(days[0], days[0]))[0].AnalystName.Should().Be("Kim");
    }
}

/// <summary>The admin rotation page saying which days a week change kept and why, and the one-step correction.</summary>
[Trait(Areas.Trait, Areas.Rotation)]
public class RotaLockPageTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task TheRotaPage_SaysWhichPresentedDaysWereKept_AndCorrectPastDaysIsOneDeliberateStep()
    {
        var robin = "dev:lock-robin";
        var sam = "dev:lock-sam";
        DateOnly week;
        await using (var admin = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            var rotation = admin.ServiceProvider.GetRequiredService<RotationService>();
            await rotation.AddMemberAsync(robin, "Robin Lock");
            await rotation.AddMemberAsync(sam, "Sam Lock");
            week = RotationService.WeekStart(rotation.Today).AddDays(91);
            await rotation.SetWeekAsync(week, sam);
            var brief = await admin.ServiceProvider.GetRequiredService<Tide.Application.Briefs.BriefService>().GetOrStartAsync(week);
            await using var ctx = await admin.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            (await ctx.Briefs.SingleAsync(b => b.Id == brief.Id)).Status = BriefStatus.Presented;
            await ctx.SaveChangesAsync();
        }
        await using var page = await ComponentHarness.RenderAsync<RotationAdmin>(app, "/admin/rotation");
        (await page.Html()).Should().Contain("<label class=\"form-check-label\" for=\"correct-past\">Correct past days</label>");

        await page.Click(p => p.SetWeek(week, robin));

        var monday = week.ToString("ddd MMM d", System.Globalization.CultureInfo.InvariantCulture);
        page.Component._weekNote.Should().Be($"Kept Sam Lock on {monday}: that day's brief was already presented. Tick Correct past days to change it too.");

        await page.Click(p => { p._correctPast = true; return p.SetWeek(week, robin); });

        page.Component._weekNote.Should().Be($"Corrected {monday}, already presented, to the new analyst. The audit log records the correction.");
        page.Component._correctPast.Should().BeFalse("a correction is one deliberate step, not a mode left on");
    }

    // As the note says: after a change kept a presented day, tick the box and choose the same person's cell again. This
    // week's is an exception, whose cell otherwise puts it back to the cycle; a past week's otherwise can't be chosen.
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ChoosingTheSamePersonsCell_WithCorrectPastDaysTicked_CorrectsThePresentedDays(int weeksAgo)
    {
        await using var admin = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var rotation = admin.ServiceProvider.GetRequiredService<RotationService>();
        await rotation.AddMemberAsync("dev:again-robin", "Robin Again");
        await rotation.AddMemberAsync("dev:again-sam", "Sam Again");
        var week = RotationService.WeekStart(rotation.Today).AddDays(-7 * weeksAgo);
        // Given to whoever the cycle doesn't give it, so this week's is an exception.
        var cycle = (await rotation.RotaAsync(week, 1))[0].CycleId;
        var (from, to, name) = cycle == "dev:again-robin" ? ("dev:again-robin", "dev:again-sam", "Sam Again") : ("dev:again-sam", "dev:again-robin", "Robin Again");
        await rotation.SetWeekAsync(week, from);
        var brief = await admin.ServiceProvider.GetRequiredService<Tide.Application.Briefs.BriefService>().GetOrStartAsync(week);
        await using (var ctx = await admin.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
        {
            (await ctx.Briefs.SingleAsync(b => b.Id == brief.Id)).Status = BriefStatus.Presented;
            await ctx.SaveChangesAsync();
        }
        if (admin.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>() is Microsoft.AspNetCore.Components.Routing.IHostEnvironmentNavigationManager nav)
            nav.Initialize("http://localhost/", "http://localhost/admin/rotation");
        using var page = new RecordingRenderer(admin.ServiceProvider);
        var component = await page.Mount<RotationAdmin>();
        if (weeksAgo > 0) await page.Click("Earlier weeks");
        var when = Tide.Application.Content.Words.MonthDayYear(week);

        await page.Click($"Give the week of {when} to {name}");
        component._weekNote.Should().StartWith("Kept ").And.Contain("Tick Correct past days");

        await page.Do(() => component._correctPast = true);
        await page.SetParameters([]);
        await page.Click($"{name} presents the week of {when}: choose to correct its past days");

        component._weekNote.Should().StartWith("Corrected ");
        component._correctPast.Should().BeFalse("the box clears after the change");
        (await rotation.RotaAsync(week, 1))[0].AnalystId.Should().Be(to);
        (await rotation.CalendarAsync(week, week))[0].AnalystName.Should().Be(name);
    }

    // A week's cell that's chosen but not saved (refused, or chosen while another change is still saving) leaves the week
    // as it was, and says why.
    [Fact]
    public async Task AWeekChangeThatIsntSaved_LeavesTheWeek_AndSaysWhy()
    {
        await using var admin = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var rotation = admin.ServiceProvider.GetRequiredService<RotationService>();
        await rotation.AddMemberAsync("dev:back-robin", "Robin Back");
        await rotation.AddMemberAsync("dev:back-sam", "Sam Back");
        var week = RotationService.WeekStart(rotation.Today).AddDays(7 * 14);
        var holder = (await rotation.CalendarAsync(week, week))[0].RegularId;
        var other = holder == "dev:back-robin" ? "dev:back-sam" : "dev:back-robin";
        // The page's save bar guards leaving it, which needs the address it's at.
        if (admin.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>() is Microsoft.AspNetCore.Components.Routing.IHostEnvironmentNavigationManager nav)
            nav.Initialize("http://localhost/", "http://localhost/admin/rotation");
        using var page = new RecordingRenderer(admin.ServiceProvider);
        var component = await page.Mount<RotationAdmin>();
        var toasts = admin.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>();

        await page.Dispatcher.InvokeAsync(() => component.SetWeek(week, "dev:not-in-the-rotation"));
        toasts.Toasts.Should().Contain(t => t.IsError && t.Message == "Add them to the rotation first.");

        // Chosen while another change is still saving (SQLite answers at once, so the page is held as saving).
        await page.Do(() => component._busy = true);
        await page.Dispatcher.InvokeAsync(() => component.SetWeek(week, other));
        toasts.Toasts.Should().Contain(t => t.IsError && t.Message == "The last change is still saving. Choose again once it's saved.");
        (await rotation.CalendarAsync(week, week))[0].RegularId.Should().Be(holder, "neither change was saved");
    }
}
