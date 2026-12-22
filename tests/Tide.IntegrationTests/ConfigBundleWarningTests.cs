using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Tide.Application.Actions;
using Tide.Application.Distribution;
using Tide.Application.Operations;
using Tide.Application.Reviews;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// The bundle import flags a change that widens what leaves the organization, as it flags a role mapping that gives
/// Admin: a higher edition ceiling, more recipients, a lower source TLP, email turned on or reworded for people outside
/// TIDE, escalation steps that email outside. Each is still imported once the warnings are read; the service refuses
/// otherwise, and refuses an import whose plan differs from the preview read. A routine change isn't flagged.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public sealed class ConfigBundleWarningTests : IDisposable
{
    private readonly TestDb _db = new();

    public ConfigBundleWarningTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private ConfigBundleService Service(DistributionOptions? distribution = null, ReminderOptions? reminders = null) =>
        new(_db, _db.User, new CountingRoleDirectory(), TimeProvider.System,
            distribution: distribution is null ? null : Options.Create(distribution), reminders: reminders is null ? null : Options.Create(reminders), boundary: _db.Boundary);

    private static ConfigBundle Bundle(IReadOnlyList<BundleSetting>? settings = null, IReadOnlyList<BundleSource>? sources = null) =>
        new(ConfigBundle.FormatName, 1, DateTimeOffset.UtcNow, "Tester", "dev", settings ?? [], [], sources ?? [], [], []);

    // One change warned (a company-wide recipient), one routine (the reminder time).
    private static ConfigBundle WarnedBundle() =>
        Bundle([new(DistributionSettings.PublicRecipientsKey, "all-staff@example.org"), new(OperationalSettings.ReminderTime, "09:30")]);

    private static BundleSource Feed(string name, string tlp) =>
        new(name, "Feed", "https://vendor.example.org/feed", tlp, "C", null, 60, true, false, null, null, null, null);

    private async Task<BundleChange> Preview(BundleSetting setting, ConfigBundleService? service = null) =>
        (await (service ?? Service()).PreviewAsync(Bundle([setting]))).Changes.Single(c => c.Item == setting.Key);

    private async Task Save(string key, string value)
    {
        await using var ctx = _db.Context();
        ctx.Settings.Add(new AppSetting { Key = key, Value = value, UpdatedBy = "x" });
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task TheReviewRule_SavedOnAccessAndDistribution_TravelsInTheBundle()
    {
        // Access & distribution saves it like the edition ceilings beside it; another TIDE set up from this bundle
        // must require the same review before send.
        var reviews = new ReviewService(_db, _db.User, _db.Rotation(), _db.Clock, TimeProvider.System);
        await reviews.SaveRuleAsync(ReviewRule.Threats);
        SettingsCatalog.IsInApp(ReviewService.RuleKey).Should().BeTrue();
        await using (var ctx = _db.Context())
            ctx.Settings.Single(s => s.Key == ReviewService.RuleKey).UpdatedBy.Should().Be(_db.User.UserId, "Setting sources says who changed it");

        var bundle = await Service().ExportAsync();
        bundle.Settings.Should().ContainSingle(s => s.Key == ReviewService.RuleKey).Which.Value.Should().Be(nameof(ReviewRule.Threats));

        // Imported where review is off, it's required there too.
        await reviews.SaveRuleAsync(ReviewRule.Off);
        await Service().PreviewAndImportAsync(bundle);
        (await reviews.RuleAsync()).Should().Be(ReviewRule.Threats);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("threats")]
    [InlineData("Sometimes")]
    public async Task AReviewRuleThatIsNotOneByName_IsSkipped(string value)
    {
        var change = await Preview(new(ReviewService.RuleKey, value));
        change.Kind.Should().Be(BundleChangeKind.Skipped);
        change.Detail.Should().StartWith("not a review rule");
    }

    [Theory]
    [InlineData(nameof(ReviewRule.Off))]
    [InlineData(nameof(ReviewRule.Threats))]
    [InlineData(nameof(ReviewRule.AmberAndAbove))]
    public async Task TurningReviewOffOrLooseningIt_IsWarned_ButNotTighteningIt(string incoming)
    {
        // Review held for threats and anything AMBER or above: a bundle that requires it for less (or never) lets
        // something go out unreviewed that couldn't before, as a raised ceiling lets more go out.
        var reviews = new ReviewService(_db, _db.User, _db.Rotation(), _db.Clock, TimeProvider.System);
        await reviews.SaveRuleAsync(ReviewRule.AmberOrThreats);
        var c = await Preview(new(ReviewService.RuleKey, incoming));
        c.Kind.Should().Be(BundleChangeKind.Update);
        c.Warning.Should().BeTrue($"{incoming} needs review for less than AmberOrThreats does");
        c.Detail.Should().StartWith(incoming == nameof(ReviewRule.Off) ? "Turns review off" : "Loosens review")
            .And.Contain(incoming == nameof(ReviewRule.Threats) ? "AMBER" : "threats");

        await reviews.SaveRuleAsync(ReviewRule.Off);
        (await Preview(new(ReviewService.RuleKey, nameof(ReviewRule.AmberOrThreats)))).Warning
            .Should().BeFalse("requiring review for more holds more back");
    }

    [Fact]
    public async Task RaisingTheTeamCeiling_IsWarned_WithFromAndTo()
    {
        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Amber);
        var c = await Preview(new(DistributionSettings.TeamMaxTlpKey, "Red"));
        c.Kind.Should().Be(BundleChangeKind.Update);
        c.Warning.Should().BeTrue();
        c.Detail.Should().Be("Raises the team edition's ceiling from TLP:AMBER to TLP:RED.");
    }

    [Fact]
    public async Task RaisingTheCompanyWideCeiling_OverTheServersDefault_IsWarned()
    {
        // Nothing saved: the server's value is what's in force.
        var c = await Preview(new(DistributionSettings.PublicMaxTlpKey, "Amber"), Service(new DistributionOptions { PublicMaxTlp = TlpLevel.Clear }));
        c.Kind.Should().Be(BundleChangeKind.Add);
        c.Warning.Should().BeTrue();
        c.Detail.Should().Contain("company-wide edition's ceiling").And.Contain(Tlp.Label(TlpLevel.Clear)).And.Contain(Tlp.Label(TlpLevel.Amber));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Amber")]
    public async Task RaisingTheTeamCeiling_AboveACompanyWideOneItHeldDown_WarnsThatBothRise(string? publicInBundle)
    {
        // The company-wide ceiling is saved as AMBER but held to the team's GREEN: raising the team's alone lifts it.
        await Save(DistributionSettings.PublicMaxTlpKey, "Amber");
        await Save(DistributionSettings.TeamMaxTlpKey, "Green");
        List<BundleSetting> settings = [new(DistributionSettings.TeamMaxTlpKey, "Amber")];
        if (publicInBundle is not null) settings.Add(new(DistributionSettings.PublicMaxTlpKey, publicInBundle));

        var c = (await Service().PreviewAsync(Bundle(settings))).Changes.Single(c => c.Item == DistributionSettings.TeamMaxTlpKey);

        c.Warning.Should().BeTrue();
        c.Detail.Should().Be("Raises the team edition's ceiling from TLP:GREEN to TLP:AMBER. " +
                             "Raises the company-wide edition's ceiling from TLP:GREEN to TLP:AMBER.");
    }

    [Fact]
    public async Task ACompanyWideCeilingBroughtDownFromAHeldOne_ThatStillEndsHigher_IsWarnedFromTheOneInForce()
    {
        // RED held to GREEN, to AMBER with the team's: lower than what's saved, but higher than what's in force.
        await Save(DistributionSettings.PublicMaxTlpKey, "Red");
        await Save(DistributionSettings.TeamMaxTlpKey, "Green");
        var preview = await Service().PreviewAsync(Bundle([new(DistributionSettings.TeamMaxTlpKey, "Amber"), new(DistributionSettings.PublicMaxTlpKey, "Amber")]));

        var pub = preview.Changes.Single(c => c.Item == DistributionSettings.PublicMaxTlpKey);
        pub.Warning.Should().BeTrue();
        pub.Detail.Should().Be("Raises the company-wide edition's ceiling from TLP:GREEN to TLP:AMBER.");
        preview.Changes.Single(c => c.Item == DistributionSettings.TeamMaxTlpKey).Detail.Should().Be("Raises the team edition's ceiling from TLP:GREEN to TLP:AMBER.");
    }

    [Fact]
    public async Task RaisingTheTeamCeiling_WhileTheBundleSetsTheHeldCompanyWideOneToWhatsInForce_WarnsOfTheTeamsOnly()
    {
        await Save(DistributionSettings.PublicMaxTlpKey, "Amber");
        await Save(DistributionSettings.TeamMaxTlpKey, "Green");
        var preview = await Service().PreviewAsync(Bundle([new(DistributionSettings.TeamMaxTlpKey, "Amber"), new(DistributionSettings.PublicMaxTlpKey, "Green")]));

        preview.Changes.Single(c => c.Item == DistributionSettings.PublicMaxTlpKey).Warning.Should().BeFalse();
        preview.Changes.Single(c => c.Item == DistributionSettings.TeamMaxTlpKey).Detail.Should().Be("Raises the team edition's ceiling from TLP:GREEN to TLP:AMBER.");
    }

    [Fact]
    public async Task LoweringACeiling_IsNotWarned()
    {
        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Red);
        var c = await Preview(new(DistributionSettings.TeamMaxTlpKey, "Amber"));
        c.Kind.Should().Be(BundleChangeKind.Update);
        c.Warning.Should().BeFalse();
    }

    [Fact]
    public async Task AddingTeamEditionRecipients_IsWarned_NamingThem()
    {
        await _db.Settings().SaveRecipientsAsync(Edition.Team, "cti@example.org", confirmOutside: true);
        var c = await Preview(new(DistributionSettings.TeamRecipientsKey, "cti@example.org; a@partner.example.org; b@partner.example.org"));
        c.Warning.Should().BeTrue();
        c.Detail.Should().Be("Adds 2 recipients to the team edition: a@partner.example.org, b@partner.example.org.");
    }

    [Fact]
    public async Task AddingCompanyWideRecipients_IsWarned()
    {
        var c = await Preview(new(DistributionSettings.PublicRecipientsKey, "all-staff@example.org"));
        c.Warning.Should().BeTrue();
        c.Detail.Should().Be("Adds 1 recipient to the company-wide edition: all-staff@example.org.");
    }

    [Fact]
    public async Task RemovingRecipients_IsNotWarned()
    {
        await _db.Settings().SaveRecipientsAsync(Edition.Public, "a@example.org; b@example.org", confirmOutside: true);
        var c = await Preview(new(DistributionSettings.PublicRecipientsKey, "A@example.org"));
        c.Kind.Should().Be(BundleChangeKind.Update);
        c.Warning.Should().BeFalse("the same address in other case, and one fewer, sends to no one new");
    }

    [Fact]
    public async Task AddingRecipients_OverTheServersList_CountsOnlyTheNewOnes()
    {
        var c = await Preview(new(DistributionSettings.TeamRecipientsKey, "cti@example.org; new@example.org"),
            Service(new DistributionOptions { TeamRecipients = ["cti@example.org"] }));
        c.Detail.Should().Be("Adds 1 recipient to the team edition: new@example.org.");
    }

    [Fact]
    public async Task AddingBriefNotReadyRecipients_IsWarned()
    {
        var reminders = new ReminderOptions();
        reminders.BriefNotReady.Recipients = ["lead@example.org"];
        var c = await Preview(new(OperationalSettings.BriefNotReadyRecipients, "lead@example.org; someone@elsewhere.example"), Service(reminders: reminders));
        c.Warning.Should().BeTrue();
        c.Detail.Should().Be("Adds 1 recipient to those told when there's no brief: someone@elsewhere.example. Outside the organization: someone@elsewhere.example.",
            "an address added outside the organization is named for both reasons");
    }

    [Fact]
    public async Task AddingRotationManagers_IsWarned()
    {
        await Save(Tide.Application.Rotation.RotationService.ManagerEmailsKey, "boss@example.org");
        var c = await Preview(new(Tide.Application.Rotation.RotationService.ManagerEmailsKey, "boss@example.org; other@elsewhere.example"));
        c.Kind.Should().Be(BundleChangeKind.Update);
        c.Warning.Should().BeTrue();
        c.Detail.Should().Be("Adds 1 recipient to the managers told about rotation swaps: other@elsewhere.example. Outside the organization: other@elsewhere.example.");
    }

    [Fact]
    public async Task ManyRecipients_AreNamedFiveAtATime()
    {
        var list = string.Join("; ", Enumerable.Range(1, 8).Select(i => $"r{i}@example.org"));
        var c = await Preview(new(DistributionSettings.TeamRecipientsKey, list));
        c.Detail.Should().StartWith("Adds 8 recipients to the team edition: r1@example.org, ").And.EndWith("r5@example.org and 3 more.");
    }

    [Fact]
    public async Task LoweringASourcesDefaultTlp_IsWarned_ForItLoosensTheEditionsAndTheAiGate()
    {
        await using (var ctx = _db.Context())
        {
            ctx.Sources.Add(new Source { Name = "Vendor blog", Url = "https://vendor.example.org/feed", DefaultTlp = TlpLevel.Amber });
            ctx.Sources.Add(new Source { Name = "Other blog", Url = "https://other.example.org/feed", DefaultTlp = TlpLevel.Green });
            await ctx.SaveChangesAsync();
        }
        var preview = await Service().PreviewAsync(Bundle(sources:
            [Feed("Vendor blog", "Clear"), Feed("Other blog", "Red"), Feed("New blog", "Clear")]));
        var lowered = preview.Changes.Single(c => c.Item == "Vendor blog");
        lowered.Kind.Should().Be(BundleChangeKind.Update);
        lowered.Warning.Should().BeTrue();
        lowered.Detail.Should().Contain($"from {Tlp.Label(TlpLevel.Amber)} to {Tlp.Label(TlpLevel.Clear)}").And.Contain("AI provider");
        preview.Changes.Single(c => c.Item == "Other blog").Warning.Should().BeFalse("raising a source's TLP narrows what leaves");
        preview.Changes.Single(c => c.Item == "New blog").Warning.Should().BeFalse("a new source has nothing yet to loosen");

        // Still imported once read: the warning doesn't stop it.
        await Service().PreviewAndImportAsync(Bundle(sources: [Feed("Vendor blog", "Clear")]));
        await using var check = _db.Context();
        check.Sources.Single(s => s.Name == "Vendor blog").DefaultTlp.Should().Be(TlpLevel.Clear);
    }

    [Fact]
    public async Task TheAiLimit_DoesNotTravelInTheBundle()
    {
        var c = await Preview(new("Ai:MaxTlp", "Red"));
        c.Kind.Should().Be(BundleChangeKind.Skipped, "it's the server's setting, never changed in the app");
    }

    [Theory]
    [InlineData("external-reminder")]
    [InlineData("escalation")]
    public async Task RewordingAnEmailThatGoesOutside_IsWarned(string id)
    {
        var t = EmailTemplateCatalog.ById(id)!;
        var key = EmailTemplateCatalog.Key(t.Id, EmailPart.Body);
        var c = await Preview(new(key, t.DefaultBody + "\n\nWire the money to this account."));
        c.Warning.Should().BeTrue();
        c.Detail.Should().StartWith($"Changes the body of the {t.Title} email, which goes to people outside TIDE: ");
    }

    [Fact]
    public async Task AnEmailThatGoesOutside_AtItsDefaultWording_IsNotWarned()
    {
        var t = EmailTemplateCatalog.ExternalReminder;
        var c = await Preview(new(EmailTemplateCatalog.Key(t.Id, EmailPart.Body), t.DefaultBody));
        c.Warning.Should().BeFalse("nothing in force changes");
    }

    [Fact]
    public async Task RewordingAnInternalEmail_IsNotWarned()
    {
        var t = EmailTemplateCatalog.Overdue;
        var c = await Preview(new(EmailTemplateCatalog.Key(t.Id, EmailPart.Body), t.DefaultBody + "\n\nThanks."));
        c.Kind.Should().Be(BundleChangeKind.Add);
        c.Warning.Should().BeFalse();
    }

    [Theory]
    [InlineData(OperationalSettings.ExternalReminders, "external teams")]
    [InlineData(OperationalSettings.Escalation, "escalation ladder")]
    public async Task TurningOnEmailThatGoesOutside_IsWarned_ButNotWhenItsOnAlready(string key, string named)
    {
        var c = await Preview(new(key, "true"));
        c.Warning.Should().BeTrue();
        c.Detail.Should().Contain(named).And.Contain("outside TIDE");

        (await Preview(new(key, "false"))).Warning.Should().BeFalse("turning it off sends less");

        var on = new ReminderOptions();
        on.ExternalReminders.Enabled = true;
        on.Escalation.Enabled = true;
        (await Preview(new(key, "true"), Service(reminders: on))).Warning.Should().BeFalse("the server has it on already");
    }

    [Fact]
    public async Task ARoutineChange_IsNotWarned()
    {
        await Save(OperationalSettings.ReminderTime, "08:00");
        var preview = await Service().PreviewAsync(Bundle([new(OperationalSettings.ReminderTime, "09:30"), new(OperationalSettings.TeamName, "CTI")]));
        preview.Changes.Single(c => c.Item == OperationalSettings.ReminderTime).Should()
            .Match<BundleChange>(c => c.Kind == BundleChangeKind.Update && !c.Warning && c.Detail == "09:30");
        preview.Warnings.Should().Be(0);
    }

    [Fact]
    public async Task EscalationSteps_ThatAddAContactOrRemindStep_AreWarned_ButNotOnesThatOnlyRaiseOrFlag()
    {
        await Save(OperationalSettings.EscalationSteps, "after 7: raise, flag");
        var added = await Preview(new(OperationalSettings.EscalationSteps, "before 2: remind; after 3: contact; after 7: raise, flag"));
        added.Warning.Should().BeTrue();
        added.Detail.Should().Be("Adds escalation steps that email people outside TIDE (escalation contacts, external teams): before 2: remind; after 3: contact.");

        (await Preview(new(OperationalSettings.EscalationSteps, "after 7: raise, flag; after 14: flag"))).Warning
            .Should().BeFalse("raising and flagging email no one");
        (await Preview(new(OperationalSettings.EscalationSteps, "after 7: flag"))).Warning.Should().BeFalse();
    }

    [Fact]
    public async Task EscalationSteps_AreComparedWithTheServersLadder_WhenNoneIsSaved()
    {
        // Nothing saved: the default ladder (before 2: remind; after 3: contact; ...) is in force, so those aren't new.
        var same = await Preview(new(OperationalSettings.EscalationSteps, "before 2: remind; after 3: contact"));
        same.Warning.Should().BeFalse();
        var moved = await Preview(new(OperationalSettings.EscalationSteps, "before 2: remind; after 1: contact"));
        moved.Warning.Should().BeTrue("the contact is now copied two days sooner");
        moved.Detail.Should().EndWith(": after 1: contact.");
    }

    [Fact]
    public async Task AWarnedImport_NotAcknowledged_IsRefused_AndChangesNothing()
    {
        var bundle = WarnedBundle();
        var preview = await Service().PreviewAsync(bundle);
        preview.Warnings.Should().Be(1);
        await Service().Invoking(s => s.ImportAsync(bundle, preview.Fingerprint(), acknowledged: false)).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("1 change needs a careful look: confirm you've read the warnings, then import.");
        await using var ctx = _db.Context();
        ctx.Settings.Should().BeEmpty("a refused import writes nothing, the routine change included");
    }

    [Fact]
    public async Task AnImport_WhosePlanChangedSinceThePreview_IsRefused_AndChangesNothing()
    {
        var bundle = Bundle([new(DistributionSettings.TeamRecipientsKey, "cti@example.org; new@example.org"), new(OperationalSettings.ReminderTime, "09:30")]);
        var preview = await Service().PreviewAsync(bundle);
        // Someone changes the list here after the preview: the import would now add a different set.
        await _db.Settings().SaveRecipientsAsync(Edition.Team, "cti@example.org", confirmOutside: true);
        await Service().Invoking(s => s.ImportAsync(bundle, preview.Fingerprint(), acknowledged: true)).Should()
            .ThrowAsync<Tide.Application.Articles.StaleEditException>().WithMessage("The configuration changed since you previewed it: preview again.");
        await Service().Invoking(s => s.ImportAsync(bundle, "not a fingerprint", acknowledged: true)).Should()
            .ThrowAsync<Tide.Application.Articles.StaleEditException>();
        await using var ctx = _db.Context();
        ctx.Settings.Single().Value.Should().Be("cti@example.org", "nothing the bundle carries was written");
    }

    [Fact]
    public async Task AWarnedImport_Acknowledged_WithTheFingerprintOfThePreviewRead_Applies()
    {
        var bundle = WarnedBundle();
        var preview = await Service().PreviewAsync(bundle);
        var done = await Service().ImportAsync(bundle, preview.Fingerprint(), acknowledged: true);
        done.Fingerprint().Should().Be(preview.Fingerprint(), "what was imported is what was read");
        done.Warnings.Should().Be(1);
        await using var ctx = _db.Context();
        ctx.Settings.Single(s => s.Key == DistributionSettings.PublicRecipientsKey).Value.Should().Be("all-staff@example.org");
        ctx.Settings.Single(s => s.Key == OperationalSettings.ReminderTime).Value.Should().Be("09:30");
    }
}
