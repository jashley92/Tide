using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// <see cref="Tlp.Within(TlpLevel, TlpLevel)"/> and its siblings run inside a query, and produce the SQL the hand-written
/// comparison did, on each provider: the context rewrites the call before EF translates it.
/// </summary>
public class TlpQueryTests
{
    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task The_helpers_translate_to_the_comparison_they_replace(string provider)
    {
        using var db = new TestDb(provider: provider);
        await using var ctx = db.Context();
        var ceiling = TlpLevel.Amber;

        Sql(ctx.Articles.Where(a => Tlp.Within(a.Tlp, ceiling))).Should().Be(Sql(ctx.Articles.Where(a => a.Tlp <= ceiling)));
        Sql(ctx.Articles.Where(a => Tlp.Above(a.Tlp, ceiling))).Should().Be(Sql(ctx.Articles.Where(a => a.Tlp > ceiling)));
        Sql(ctx.Articles.Where(a => Tlp.Below(a.Tlp, ceiling))).Should().Be(Sql(ctx.Articles.Where(a => a.Tlp < ceiling)));
        Sql(ctx.Articles.Where(a => Tlp.AtLeast(a.Tlp, ceiling))).Should().Be(Sql(ctx.Articles.Where(a => a.Tlp >= ceiling)));

        // An action's marking is its article's, or none: unmarked is within.
        var marked = ctx.Actions.Select(a => a.Article == null ? (TlpLevel?)null : a.Article.Tlp);
        Sql(marked.Where(t => Tlp.Within(t, ceiling))).Should().Be(Sql(marked.Where(t => t == null || t <= ceiling)));
        Sql(marked.Where(t => Tlp.Above(t, ceiling))).Should().Be(Sql(marked.Where(t => t > ceiling)));

        // And they run.
        (await ctx.Articles.AnyAsync(a => Tlp.Within(a.Tlp, ceiling))).Should().BeFalse();
        (await marked.AnyAsync(t => Tlp.Within(t, ceiling))).Should().BeFalse();
    }

    private static string Sql<T>(IQueryable<T> q) => q.ToQueryString();
}
