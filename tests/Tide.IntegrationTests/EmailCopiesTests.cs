using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tide.Application.Actions;
using Tide.Application.Distribution;
using Tide.Application.Org;
using Tide.Domain.Enums;
using Tide.Infrastructure.Notifications;
using Tide.TestSupport;
using Tide.Web.Components.Pages.Admin;

namespace Tide.IntegrationTests;

/// <summary>
/// Standing copies on the email templates: what an administrator may save (and what's refused or asked about), how they
/// join each email on its way out, and that a copy the relay refuses never costs the email its recipients.
/// </summary>
[Trait(Areas.Trait, Areas.Distribution)]
public class EmailCopiesTests : IDisposable
{
    private readonly TestDb _db = new();

    public EmailCopiesTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private static readonly string DueSoon = EmailTemplateCatalog.DueSoon.Id, External = EmailTemplateCatalog.ExternalReminder.Id;

    [Fact]
    public async Task AdminsSaveCopies_ChecksEachAddress_AndAskBeforeCopyingOutsideTheOrganization()
    {
        var admin = _db.EmailTemplateAdmin();
        admin.HomeDomain.Should().Be("example.org", "the sending address's domain");

        await admin.SaveCopiesAsync(DueSoon, "soc-lead@example.org", "records@mail.example.org;  records@MAIL.example.org");
        admin.Copies(DueSoon).Should().BeEquivalentTo(new TemplateCopies(["soc-lead@example.org"], ["records@mail.example.org"]), "a subdomain is inside; each address once");

        await FluentActions.Invoking(() => admin.SaveCopiesAsync(DueSoon, "not an address", null)).Should().ThrowAsync<ArgumentException>().WithMessage("*isn't an email address*");
        await FluentActions.Invoking(() => admin.SaveCopiesAsync(DueSoon, null, "a@example.org b@example.org c@example.org d@example.org e@example.org f@example.org"))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*at most 5*");

        // Outside the organization: asked, naming the address; saved only once confirmed.
        var asked = await FluentActions.Invoking(() => admin.SaveCopiesAsync(DueSoon, null, "partner@isac.example")).Should().ThrowAsync<OutsideCopiesException>();
        asked.Which.Outside.Should().Equal("partner@isac.example");
        asked.Which.Message.Should().Contain("outside example.org");
        admin.Copies(DueSoon).Bcc.Should().ContainSingle().Which.Should().Be("records@mail.example.org", "nothing changed until it's confirmed");
        await admin.SaveCopiesAsync(DueSoon, null, "partner@isac.example", confirmOutside: true);
        admin.Copies(DueSoon).Should().BeEquivalentTo(new TemplateCopies([], ["partner@isac.example"]));

        // An email to people outside TIDE takes blind copies only.
        await FluentActions.Invoking(() => admin.SaveCopiesAsync(External, "soc-lead@example.org", null)).Should().ThrowAsync<ArgumentException>().WithMessage("*use Blind copy*");
        await admin.SaveCopiesAsync(External, null, "soc-lead@example.org");
        admin.Copies(External).Bcc.Should().Equal("soc-lead@example.org");

        // Blank clears them.
        await admin.SaveCopiesAsync(DueSoon, " ", "");
        admin.Copies(DueSoon).Any.Should().BeFalse();
    }

    [Fact]
    public async Task SavingATemplatesCc_KeepsAColleaguesNewerBcc_AndABccTheyChangedSinceIsRefused()
    {
        var admin = _db.EmailTemplateAdmin();
        await admin.SaveCopiesAsync(DueSoon, "lead@example.org", null);
        var opened = admin.Copies(DueSoon);   // one administrator opens the template's copies

        // Meanwhile a colleague adds a compliance mailbox, outside the organization and confirmed, to its BCC.
        await admin.SaveCopiesAsync(DueSoon, "lead@example.org", "compliance@isac.example", confirmOutside: true, loaded: admin.Copies(DueSoon));

        // The first changes only the CC: the colleague's BCC, and its confirmation, stand.
        await admin.SaveCopiesAsync(DueSoon, "lead@example.org; deputy@example.org", "", loaded: opened);
        admin.Copies(DueSoon).Should().BeEquivalentTo(new TemplateCopies(["lead@example.org", "deputy@example.org"], ["compliance@isac.example"]));
        _db.EmailCopies.ConfirmedOutside(DueSoon).Should().Equal("compliance@isac.example");

        // A BCC changed on the page that the colleague has changed since is refused, not written over theirs.
        await FluentActions.Invoking(() => admin.SaveCopiesAsync(DueSoon, "lead@example.org; deputy@example.org", "records@example.org", loaded: opened))
            .Should().ThrowAsync<Tide.Application.Articles.StaleEditException>();
        admin.Copies(DueSoon).Bcc.Should().Equal("compliance@isac.example");
    }

    [Fact]
    public async Task TheArchiveCopy_IsOneAddressInsideTheOrganization_Only()
    {
        var admin = _db.EmailTemplateAdmin();
        await admin.SaveArchiveAsync("tide-archive@example.org", loaded: null);
        admin.Archive.Should().Be("tide-archive@example.org");
        await FluentActions.Invoking(() => admin.SaveArchiveAsync("records@elsewhere.example", loaded: null)).Should().ThrowAsync<ArgumentException>().WithMessage("*must be inside example.org*");
        await FluentActions.Invoking(() => admin.SaveArchiveAsync("a@example.org; b@example.org", loaded: null)).Should().ThrowAsync<ArgumentException>().WithMessage("*at most 1 address*");
        await FluentActions.Invoking(() => _db.EmailTemplateAdmin(from: null).SaveArchiveAsync("tide-archive@example.org", loaded: null))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*set Email:From*", "with no domain known, nothing is inside it");
        await admin.SaveArchiveAsync("", loaded: admin.Archive);
        admin.Archive.Should().BeNull();
    }

    [Fact]
    public void ACopy_CantArriveInAConfigurationBundle()
    {
        Tide.Application.Operations.ConfigBundleService.SettingProblem(new Tide.Application.Operations.BundleSetting(EmailCopyRules.ArchiveKey, "x@example.org"))
            .Should().NotBeNull("an import can't add a copy nobody confirmed");
        Tide.Application.Operations.ConfigBundleService.SettingProblem(new Tide.Application.Operations.BundleSetting(EmailCopyRules.Key(DueSoon, bcc: true), "x@elsewhere.example"))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task OnlyAnAdministrator_ChangesCopies()
    {
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };
        await FluentActions.Invoking(() => _db.EmailTemplateAdmin().SaveCopiesAsync(DueSoon, null, "x@example.org")).Should().ThrowAsync<Tide.Application.Security.ForbiddenException>();
        await FluentActions.Invoking(() => _db.EmailTemplateAdmin().SaveArchiveAsync("x@example.org", loaded: null)).Should().ThrowAsync<Tide.Application.Security.ForbiddenException>();
    }

    [Fact]
    public async Task EachEmail_CarriesItsTemplatesCopies_AndTheArchive_BlindOnlyForOneThatGoesOutside_AndNoOneTwice()
    {
        var admin = _db.EmailTemplateAdmin();
        await admin.SaveCopiesAsync(DueSoon, "lead@example.org", "records@example.org");
        await admin.SaveArchiveAsync("archive@example.org", loaded: null);
        var sender = new CopyingEmailSender(_db.Email, _db.EmailCopies);

        await sender.SendAsync(new OutgoingEmail(["robin@example.org", "lead@example.org"], "s", "<p>h</p>", "t", []) { Template = DueSoon });
        var due = _db.Email.Sent.Last();
        due.Cc.Should().BeEmpty("the lead is already a recipient");
        due.Bcc.Should().Equal("records@example.org", "archive@example.org");

        // Saved as CC before the rule, or however: an email to people outside TIDE gets every copy blind.
        await sender.SendAsync(new OutgoingEmail(["noc@provider.example"], "s", "<p>h</p>", "t", []) { Template = External });
        _db.Email.Sent.Last().Should().Match<OutgoingEmail>(e => e.Cc.Count == 0 && e.Bcc.SequenceEqual(new[] { "archive@example.org" }));

        // A brief's edition names no template: the archive only.
        await sender.SendAsync(new OutgoingEmail(["all-staff@example.org"], "s", "<p>h</p>", "t", []));
        _db.Email.Sent.Last().Bcc.Should().Equal("archive@example.org");

        var (cc, bcc) = EmailCopyRules.For(new OutgoingEmail(["x@example.org"], "s", "h", "t", []) { Template = External },
            new TemplateCopies(["internal@example.org"], []), null);
        cc.Should().BeEmpty();
        bcc.Should().Equal("internal@example.org");
    }

    [Fact]
    public async Task ARefusedCopy_NeverCostsTheEmailItsRecipients_AndARefusedRecipientIsStillAFailure()
    {
        var mail = new OutgoingEmail(["soc@example.org"], "s", "<p>h</p>", "t", []) { Bcc = ["gone@example.org"] };
        using (var relay = new MisbehavingSmtpServer(MisbehavingSmtpServer.Fault.RefuseOneRecipient) { Refuse = "gone@example.org" })
        {
            var result = await Sender(relay.Port).SendAsync(mail);
            result.Should().Be(new EmailSendResult(EmailSendStatus.Sent) { RefusedCopies = 1 }, "the email went to its recipient");
            relay.DataReceived.Should().Be(1);
        }
        using (var relay = new MisbehavingSmtpServer(MisbehavingSmtpServer.Fault.RefuseOneRecipient) { Refuse = "soc@example.org" })
        {
            var result = await Sender(relay.Port).SendAsync(mail);
            result.Status.Should().Be(EmailSendStatus.Failed, "its one recipient was refused: only the copy got it");
            result.RefusedCopies.Should().Be(0);
        }
    }

    [Fact]
    public async Task AReminderWhoseRecipientIsRefused_ReachesItsCopiesOnce_AndIsStillTriedAgainForItsRecipient()
    {
        var clock = new OrgClock(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(2026, 11, 20, 14, 0, 0, TimeSpan.Zero)));
        var team = await _db.Teams().AddAsync("Vulnerability Management", null, "vm@example.org");
        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch it", TeamId = team, DueDate = clock.Today.AddDays(-3) });
        var admin = _db.EmailTemplateAdmin();
        await admin.SaveCopiesAsync(EmailTemplateCatalog.Overdue.Id, "lead@example.org", null);
        await admin.SaveArchiveAsync("archive@example.org", loaded: null);
        using var relay = new MisbehavingSmtpServer(MisbehavingSmtpServer.Fault.RefuseOneRecipient) { Refuse = "vm@example.org" };
        var sender = new CopyingEmailSender(Sender(relay.Port), _db.EmailCopies);
        var options = new ReminderOptions { Overdue = { Enabled = true } };
        int Took(string address) => relay.Taken.Count(t => t.Contains(address, StringComparison.OrdinalIgnoreCase));

        for (var poll = 0; poll < 3; poll++)
            (await _db.Reminders(options, clock, sender: sender).RunDueAsync()).Failed.Should().ContainSingle("Diagnostics shows the refusal at every poll");

        Took("archive@example.org").Should().Be(1, "it has the email: a retry goes without it");
        Took("lead@example.org").Should().Be(1);

        // A changed email is another one: its copies get it.
        await _db.Actions().CreateAsync(new ActionForm { Title = "Rotate the keys", TeamId = team, DueDate = clock.Today.AddDays(-2) });
        await _db.Reminders(options, clock, sender: sender).RunDueAsync();
        Took("archive@example.org").Should().Be(2);

        // The mailbox is back: the next poll reaches it.
        relay.Refuse = null;
        (await _db.Reminders(options, clock, sender: sender).RunDueAsync()).Sent.Should().Be(1);
        Took("vm@example.org").Should().Be(1);
        Took("archive@example.org").Should().Be(2);
    }

    private static EmailSender Sender(int port) =>
        new(new StaticOptionsMonitor<EmailOptions>(new EmailOptions
        {
            Enabled = true, SmtpHost = "127.0.0.1", SmtpPort = port, EnableSsl = false, From = "tide@example.org", SmtpTimeoutSeconds = 5,
        }), NullLogger<EmailSender>.Instance, new OutboundCircuit());
}

/// <summary>Email templates, rendered in the real app: the archive copy above the list, each template's copies beside its editor.</summary>
[Trait(Areas.Trait, Areas.Distribution)]
public class EmailCopiesPageTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task TheEmailTemplatesPage_HasTheArchiveCopy_AndEachTemplatesCopies()
    {
        await using var r = await ComponentHarness.RenderAsync<EmailTemplatesAdmin>(app, "/admin/email-templates");
        var html = System.Net.WebUtility.HtmlDecode(await r.Html());
        html.Should().Contain("id=\"etpl-archive\"").And.Contain("Archive copy").And.Contain("blind-copied on every email TIDE sends")
            .And.Contain("id=\"etpl-cc\"").And.Contain("id=\"etpl-bcc\"").And.Contain("aren't carried in a configuration bundle");
    }

    [Fact]
    public async Task ColleaguesNewArchiveAndCopies_LeaveAnUntouchedPageSaved_AndTheirArchiveIsntReplacedOrRemovedFromIt()
    {
        await using var r = await ComponentHarness.RenderAsync<EmailTemplatesAdmin>(app, "/admin/email-templates");
        await r.HtmlOnce("Preview of the email");   // opened with no archive copy
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var colleague = scope.ServiceProvider.GetRequiredService<EmailTemplateService>();
        var inForce = app.Services.GetRequiredService<EmailCopyStore>();
        await colleague.SaveArchiveAsync("compliance-archive@example.org", loaded: null);
        await colleague.SaveCopiesAsync(EmailTemplateCatalog.All[0].Id, null, "records@example.org");

        await r.Click(p =>
        {
            p.ArchiveUnsaved.Should().BeFalse("nobody typed in the archive address here");
            p.CopiesUnsaved.Should().BeFalse("nobody typed in the copies here");
            return Task.CompletedTask;
        });

        await r.Click(p => { Archive.SetValue(p, "tide-archive@example.org"); return p.SaveArchive(); });
        inForce.Archive.Should().Be("compliance-archive@example.org", "a stale save is refused, not written over theirs");
        await r.Click(p => { typeof(ComponentBase).GetMethod("StateHasChanged", Private)!.Invoke(p, null); return Task.CompletedTask; });
        (await r.Html()).Should().Contain("Someone changed the archive address since you opened it");

        // The box left blank, as it opened: theirs stays, and is shown.
        await r.Click(p => { Archive.SetValue(p, ""); return p.SaveArchive(); });
        inForce.Archive.Should().Be("compliance-archive@example.org", "a box nobody changed removes nothing");
        await r.Click(p => { Archive.GetValue(p).Should().Be("compliance-archive@example.org"); return Task.CompletedTask; });

        // Now that this page has seen it, it can be taken out.
        await r.Click(p => { Archive.SetValue(p, ""); return p.SaveArchive(); });
        inForce.Archive.Should().BeNull();
    }

    [Fact]
    public async Task CopiesTypedAndNotSaved_AreKeptWhileAnotherTemplateIsShown_MarkedUnsaved()
    {
        await using var r = await ComponentHarness.RenderAsync<EmailTemplatesAdmin>(app, "/admin/email-templates");
        var (first, second) = (EmailTemplateCatalog.All[0].Id, EmailTemplateCatalog.All[1].Id);
        var bcc = typeof(EmailTemplatesAdmin).GetField("_bcc", Private)!;
        var select = typeof(EmailTemplatesAdmin).GetMethod("Select", Private)!;
        Task Show(string id) => r.Set(p =>
        {
            select.Invoke(p, [id]);
            typeof(ComponentBase).GetMethod("StateHasChanged", Private)!.Invoke(p, null);
        });

        await Show(first);
        await r.Set(p => bcc.SetValue(p, "typed@example.org"));
        await Show(second);
        ((string?)bcc.GetValue(r.Component)).Should().NotContain("typed@example.org", "the other template's own copies are shown");
        r.Component.CopiesUnsaved.Should().BeFalse("nothing's typed for this one");
        r.Component.AnyUnsaved.Should().BeTrue("leaving the page would lose the first's copies");
        (await r.Html()).Should().Contain("Unsaved</span>", "the list marks the first");

        await Show(first);
        bcc.GetValue(r.Component).Should().Be("typed@example.org", "as its wording is kept");
        await r.Click(p => p.SaveCopies(false));
        app.Services.GetRequiredService<EmailCopyStore>().For(first).Bcc.Should().Equal("typed@example.org");
        r.Component.AnyUnsaved.Should().BeFalse("saved");
        await r.Set(p => bcc.SetValue(p, ""));
        await r.Click(p => p.SaveCopies(false));
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo Archive = typeof(EmailTemplatesAdmin).GetField("_archive", Private)!;
}
