using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Adversaries;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// Bug round 4 (articles: adversary profiles): a retired or merged profile brought back beside a live one of its name,
/// or still "merged into" another; a merge onto a profile retired meanwhile; "Link all" racing a colleague's tag.
/// </summary>
[Trait(Areas.Trait, Areas.Articles)]
public class ArticlesBugRound4Tests : IDisposable
{
    private readonly TestDb _db = new();

    public ArticlesBugRound4Tests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };

    public void Dispose() => _db.Dispose();

    private Task<Guid> Profile(string name, string? aliases = null) => _db.Adversaries().SaveAsync(new AdversaryForm { Name = name, Aliases = aliases });

    private async Task<Adversary> Read(Guid id)
    {
        await using var ctx = _db.Context();
        return await ctx.Adversaries.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    [Fact]
    public async Task ARetiredProfile_IsntBroughtBack_BesideALiveOneOfItsName()
    {
        // R4-1: a new profile may take a retired one's name; bringing the old one back then made two live profiles of one
        // name, and neither could be saved again ("already has a profile").
        var old = await Profile("Volt Typhoon");
        await _db.Adversaries().SetRetiredAsync(old, true);
        var fresh = await Profile("volt typhoon");

        await FluentActions.Invoking(() => _db.Adversaries().SetRetiredAsync(old, false)).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*already a live profile*");
        (await Read(old)).IsRetired.Should().BeTrue();

        await _db.Adversaries().SetRetiredAsync(fresh, true);
        await _db.Adversaries().SetRetiredAsync(old, false);
        (await Read(old)).IsRetired.Should().BeFalse("with the name free again, it comes back");
    }

    [Fact]
    public async Task AMergedProfileBroughtBack_IsNoLongerMergedIntoTheOther()
    {
        // R4-2: brought back, it kept its MergedIntoId: its page still said "Merged into …", and retired again it was
        // listed as Merged.
        var from = await Profile("Sandworm");
        var into = await Profile("Seashell Blizzard");
        await _db.Adversaries().MergeAsync(from, into);
        (await Read(from)).MergedIntoId.Should().Be(into);

        await _db.Adversaries().SetRetiredAsync(from, false);

        var back = await Read(from);
        (back.IsRetired, back.MergedIntoId).Should().Be((false, (Guid?)null));
        (await _db.Adversaries().GetAsync(from))!.MergedIntoName.Should().BeNull();
        await _db.Adversaries().SetRetiredAsync(from, true);
        (await Read(from)).MergedIntoId.Should().BeNull("retired again by hand, it's retired, not merged");
    }

    [Fact]
    public async Task AMergedProfileBroughtBack_TakesItsNamesBack_FromEveryProfileTheyWentTo()
    {
        // Brought back, its name stayed among the other's: two live profiles went by it, and both claimed its articles.
        var from = await Profile("Cozy Bear", "The Dukes");
        var into = await Profile("Midnight Blizzard", "Nobelium");
        var last = await Profile("APT29", "UNC2452");
        await _db.Adversaries().MergeAsync(from, into);
        await _db.Adversaries().MergeAsync(into, last);
        var before = await Read(last);
        before.Aliases.Should().Be("UNC2452; Midnight Blizzard; Nobelium; Cozy Bear; The Dukes");

        await _db.Adversaries().SetRetiredAsync(from, false);

        (await Read(from)).Aliases.Should().Be("The Dukes");
        var after = await Read(last);
        after.Aliases.Should().Be("UNC2452; Midnight Blizzard; Nobelium");
        after.EditVersion.Should().NotBe(before.EditVersion, "a form opened before can't put them back");
        (await Read(into)).Aliases.Should().Be("Nobelium", "it doesn't bring them back either, should it come back too");
        (await _db.Adversaries().AddByNameAsync("cozy bear")).Should().Be(from);
    }

    [Fact]
    public async Task AMergedProfileBroughtBack_TakesBackTheMitreIdTheMergeGave_SoAnImportFindsItAndNotTheOther()
    {
        // Brought back, its MITRE id stayed on the other too, and the next import could add its names there again.
        const string bundle = """
            { "type": "bundle", "objects": [ { "type": "intrusion-set", "name": "APT28", "aliases": ["APT28", "Fancy Bear", "Sofacy"],
              "external_references": [ { "source_name": "mitre-attack", "external_id": "G0007" } ] } ] }
            """;
        var into = await Profile("Sednit cluster");
        var last = await Profile("Pawn Storm");
        var from = await _db.Adversaries().SaveAsync(new AdversaryForm { Name = "APT28", Aliases = "Fancy Bear", MitreId = "G0007" });
        await _db.Adversaries().MergeAsync(from, into);
        await _db.Adversaries().MergeAsync(into, last);
        (await Read(last)).MitreId.Should().Be("G0007");

        await _db.Adversaries().SetRetiredAsync(from, false);
        await _db.Adversaries().SetRetiredAsync(into, false);

        (await Read(into)).MitreId.Should().BeNull();
        (await Read(last)).MitreId.Should().BeNull("it came by way of the one between");
        await _db.Adversaries().ImportMitreAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(bundle)));
        var back = await Read(from);
        (back.MitreId, back.Aliases).Should().Be(("G0007", "Fancy Bear; Sofacy"));
        (await Read(into)).Aliases.Should().BeNull();
        (await Read(last)).Aliases.Should().BeNull();
    }

    [Fact]
    public async Task AMergedProfileBroughtBack_LeavesTheOtherItsOwnMitreId()
    {
        var into = await _db.Adversaries().SaveAsync(new AdversaryForm { Name = "Sofacy", MitreId = "G0007" });
        var from = await _db.Adversaries().SaveAsync(new AdversaryForm { Name = "APT28", MitreId = "G0007" });
        await _db.Adversaries().MergeAsync(from, into);

        await _db.Adversaries().SetRetiredAsync(from, false);

        (await Read(into)).MitreId.Should().Be("G0007", "it had it before the merge");
    }

    [Fact]
    public async Task AMergedProfileBroughtBack_LeavesTheOtherTheNamesItHadBeforeTheMerge()
    {
        // Separate groups share aliases: undoing the merge took the shared one off the profile it was merged into.
        var from = await Profile("Ember Bear", "UAC-0056; Bleeding Bear");
        var into = await Profile("Saint Bear", "uac-0056; Lorec53");
        var last = await Profile("Storm-0587", "Bleeding Bear");
        await _db.Adversaries().MergeAsync(from, into);
        await _db.Adversaries().MergeAsync(into, last);

        await _db.Adversaries().SetRetiredAsync(from, false);

        (await Read(into)).Aliases.Should().Be("uac-0056; Lorec53");
        (await Read(last)).Aliases.Should().Be("Bleeding Bear; Saint Bear; uac-0056; Lorec53", "only what came from it goes");
        await _db.Adversaries().SetRetiredAsync(into, false);
        (await Read(last)).Aliases.Should().Be("Bleeding Bear");
    }

    [Fact]
    public async Task AMergedProfileBroughtBack_LeavesANameAnotherProfileMergedThereHasToo_UntilThatOneIsBack()
    {
        var first = await Profile("Ember Bear", "UAC-0056");
        var second = await Profile("Lorec Bear", "UAC-0056");
        var into = await Profile("Saint Bear");
        await _db.Adversaries().MergeAsync(first, into);
        await _db.Adversaries().MergeAsync(second, into);

        await _db.Adversaries().SetRetiredAsync(first, false);
        (await Read(into)).Aliases.Should().Be("UAC-0056; Lorec Bear");

        await _db.Adversaries().SetRetiredAsync(second, false);
        (await Read(into)).Aliases.Should().BeNull();
    }

    [Fact]
    public async Task AProfileMergedBeforeItsNamesWereRecorded_TakesAllOfThemBack()
    {
        var from = await Profile("Cozy Bear", "The Dukes");
        var into = await Profile("APT29", "UNC2452");
        await _db.Adversaries().MergeAsync(from, into);
        await using (var ctx = _db.Context())
            await ctx.Adversaries.Where(a => a.Id == from).ExecuteUpdateAsync(u => u.SetProperty(a => a.MergeGaveNames, (string?)null));

        await _db.Adversaries().SetRetiredAsync(from, false);

        (await Read(into)).Aliases.Should().Be("UNC2452");
    }

    [Fact]
    public async Task AProfileMergedBeforeItWasKept_BroughtBack_LeavesTheOtherItsMitreId()
    {
        // The other may have had the id all along: the old row can't say.
        var into = await _db.Adversaries().SaveAsync(new AdversaryForm { Name = "Sofacy", MitreId = "G0007" });
        var from = await _db.Adversaries().SaveAsync(new AdversaryForm { Name = "APT28", MitreId = "G0007" });
        await _db.Adversaries().MergeAsync(from, into);
        await using (var ctx = _db.Context())
            await ctx.Adversaries.Where(a => a.Id == from).ExecuteUpdateAsync(u => u.SetProperty(a => a.MergeGaveNames, (string?)null));

        await _db.Adversaries().SetRetiredAsync(from, false);

        (await Read(into)).MitreId.Should().Be("G0007");
    }

    [Fact]
    public async Task AMergeOntoAProfileRetiredMeanwhile_IsRefused()
    {
        // R4-3: the page offers the live profiles; one a colleague retired (or merged) since took the tags and names,
        // leaving them on a retired profile, with the merged one pointing at it.
        var from = await Profile("Charming Kitten");
        var into = await Profile("APT35");
        var article = await _db.Articles().CreateAsync("Phishing from Charming Kitten");
        await _db.Adversaries().TagArticleAsync(article, from);
        await _db.Adversaries().SetRetiredAsync(into, true);

        await FluentActions.Invoking(() => _db.Adversaries().MergeAsync(from, into)).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*Choose another*");

        (await Read(from)).IsRetired.Should().BeFalse();
        await using var ctx = _db.Context();
        (await ctx.ArticleAdversaries.SingleAsync()).AdversaryId.Should().Be(from, "the tag stayed where it was");

        await _db.Adversaries().SetRetiredAsync(into, false);
        await _db.Adversaries().SetRetiredAsync(from, true);
        await FluentActions.Invoking(() => _db.Adversaries().MergeAsync(from, into)).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*meanwhile*", "one already retired isn't merged either");
    }

    [Fact]
    public async Task LinkAll_RacingAColleaguesTag_TagsTheRest()
    {
        // R4-4: "Link all" read the tags, a colleague tagged one of the same articles, and the save failed on that tag's
        // key: nothing was linked and the analyst saw an error.
        var profile = await Profile("Midnight Blizzard");
        var first = await _db.Articles().CreateAsync("Midnight Blizzard password spraying");
        var second = await _db.Articles().CreateAsync("Midnight Blizzard OAuth apps");
        _db.BeforeSave = saving =>
        {
            if (!saving.ChangeTracker.Entries<ArticleAdversary>().Any(e => e.State == EntityState.Added)) return;
            _db.BeforeSave = null;
            using var ctx = _db.PlainContext();
            ctx.ArticleAdversaries.Add(new ArticleAdversary { ArticleId = first, AdversaryId = profile });
            ctx.SaveChanges();
        };

        // The link now runs in one serializable transaction, which a colleague's tag can't get into; this one, made on the
        // test's shared connection, does, and is rolled back with the failed save, so the retry may tag both. Either way the
        // link doesn't fail and both end tagged.
        (await _db.Adversaries().LinkAsync(profile, [first, second])).Should().BeInRange(1, 2);

        await using var check = _db.Context();
        (await check.ArticleAdversaries.Where(t => t.AdversaryId == profile).Select(t => t.ArticleId).ToListAsync())
            .Should().BeEquivalentTo([first, second]);
    }
}
