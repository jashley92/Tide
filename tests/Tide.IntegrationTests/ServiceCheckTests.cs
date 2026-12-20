using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Actions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Distribution;
using Tide.Application.Exports;
using Tide.Application.Files;
using Tide.Application.Intake;
using Tide.Application.Reviews;
using Tide.Application.Search;
using Tide.Application.Security;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// Every public method on a service that reads or writes articles or actions checks the caller itself, so a page or
/// endpoint that forgets its policy still can't read or write (defense in depth, docs/architecture/security.md). Each
/// method is called by a signed-in user with no role, with arguments that name real rows (an action, its comment,
/// checklist item, indicator, hunt, file and email; an article; a team; a webhook) and pass validation, so it gets as far as its
/// check, and must refuse with <see cref="ForbiddenException"/>. A method that checks nothing because it reads and
/// writes nothing of the kind is on <see cref="Reviewed"/>, with what it does instead (pinned) and why that's safe.
/// Static methods aren't probed: they hold no database or file store, so they read only what they're handed.
/// </summary>
public class ServiceCheckTests
{
    // The services probed, by name, each built on the test database.
    private static readonly Dictionary<string, Func<TestDb, object>> Built = new()
    {
        [nameof(ArticleService)] = db => db.Articles(),
        [nameof(ActionService)] = db => db.Actions(),
        [nameof(TeamService)] = db => db.Teams(),
        [nameof(BriefService)] = db => db.Briefs(),
        [nameof(MeetingService)] = db => db.Meetings(),
        [nameof(ActionFileService)] = db => db.ActionFiles(),
        [nameof(HandoffService)] = db => db.Handoffs(),
        [nameof(ScreenshotService)] = db => db.Screenshots(),
        [nameof(StoryService)] = db => db.Stories(),
        [nameof(StoryArticleService)] = db => db.StoryArticles(),
        [nameof(OutreachService)] = db => db.Outreach(),
        [nameof(SearchService)] = db => db.Search(),
        [nameof(RelatedService)] = db => db.Related(),
        [nameof(ExportService)] = db => db.Exports(),
        [nameof(Application.Assist.AiQualityService)] = db => db.AiQuality(),
        [nameof(Application.Api.ApiService)] = db => db.Api(),
        [nameof(DistributionService)] = db => db.Distribution(),
        [nameof(CorrectionService)] = db => db.Corrections(),
        [nameof(Application.Settings.DistributionSettings)] = db => db.Settings(),
        [nameof(Application.Api.WebhookService)] = db => db.Webhooks(),
        [nameof(ReviewService)] = db => new ReviewService(db, db.User, db.Rotation(), db.Clock, TimeProvider.System),
        [nameof(ArticleHandoffService)] = db => new ArticleHandoffService(db, db.User, db.Clock, db.Email,
            Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }), db.Settings(), db.EmailTemplates),
    };

    // Method (Type.Name(parameter types)) → what a caller with no role gets instead of ForbiddenException (null: an
    // answer), and why that's safe. Only methods that read and write nothing the caller doesn't already hold.
    // Method (Type.Name(parameter types)) → what a caller with no role gets instead of ForbiddenException, and why
    // that's safe: an answer (null), or nothing (Nothing: null or an empty list, which is how a download refuses). Only
    // methods that read and write nothing the caller doesn't already hold, or that refuse by answering nothing.
    private static readonly Dictionary<string, (Type? Outcome, string Why)> Reviewed = new()
    {
        ["ActionService.WorkersAsync(CancellationToken)"] = (null, "the caller's own working teams: none without WorkActions"),
        ["ActionService.SuggestedDueAsync(Priority, ActionKind, Nullable`1, CancellationToken)"] = (null, "an SLA date from the saved targets and the team's own; no action is read"),
        ["ActionService.TeamHasNoMembersAsync(Guid, CancellationToken)"] = (null, "whether a team has members, which the team list shows every signed-in reader"),
        ["TeamService.IsOutside(String)"] = (null, "checks an address against the organization boundary; reads nothing"),
        ["TeamService.NotEmailed(Team)"] = (null, "explains a team the caller already holds; reads nothing"),
        ["TeamService.NewExternalForm()"] = (null, "a blank form; reads nothing"),
        ["BriefService.IsPast(DateOnly)"] = (null, "compares a date with today; reads nothing"),
        ["MeetingService.CanAddAttendees(Guid)"] = (null, "whether the caller holds a seat in a live meeting, in memory; false without one"),
        ["MeetingService.CanRemoveAttendee(MeetingAttendee)"] = (null, "as CanAddAttendees, for a row the caller already holds"),
        ["OutreachService.FollowUpOn(OutreachMessage)"] = (null, "a date from a message the caller already holds; reads nothing"),
        ["ReviewService.RuleAsync(CancellationToken)"] = (null, "the review rule, a setting every analyst page shows; no article is read"),
        ["ReviewService.AskedOfMeAsync(CancellationToken)"] = (typeof(Nothing), "none without WriteArticles"),
        ["ActionFileService.ZipFirst(ActionFileRow)"] = (null, "a rule on a row the caller already holds; reads nothing"),
        ["ActionFileService.Check(IReadOnlyList`1)"] = (null, "inspects uploads in memory before any save; reads and writes nothing"),
        ["DistributionService.TestAddressAsync(CancellationToken)"] = (null, "the caller's own email address, where a test copy would go; no one else's"),
        ["DistributionService.SendBlocked(DateOnly, Brief, Boolean)"] = (null, "a rule on a brief the caller already holds, the date and whether its meeting is live; reads nothing"),
        ["DistributionService.MeetingLive(Guid)"] = (null, "whether a brief's meeting is running, in memory; false without one, and says nothing of the brief"),
        ["WebhookService.AnyEnabledAsync(CancellationToken)"] = (null, "whether any webhook is on, for the job's schedule; no address, event or content is read"),
        ["WebhookService.DeliverDueAsync(CancellationToken)"] = (null, "the background job, which has no user: it posts only what each webhook is set to, to its own address, held to its ceiling"),

        // Downloads refuse by answering nothing, so a refused caller can't tell a file it may not see from no file.
        ["ScreenshotService.OpenAsync(Guid, String, CancellationToken)"] = (typeof(Nothing), "MaySeeAsync first; null when the caller may not see the file"),
        ["ScreenshotService.OpenAttachmentAsync(Guid, CancellationToken)"] = (typeof(Nothing), "null without ReadTeamEdition or WorkActions"),
        ["ActionFileService.OpenAsync(Guid, Nullable`1, CancellationToken)"] = (typeof(Nothing), "null unless ActionService.MayRead"),
    };

    // A refusal by answering nothing: null, or an empty list.
    private sealed class Nothing;

    public static TheoryData<string> Services() => [.. Built.Keys];

    [Theory]
    [MemberData(nameof(Services))]
    public async Task Every_public_method_refuses_a_caller_with_no_permission(string service)
    {
        using var db = new TestDb();
        var rows = await Rows.SeedAsync(db);
        db.User.Roles = new HashSet<AppRole>();

        var instance = Built[service](db);
        var wrong = new List<string>();
        foreach (var m in instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                     .Where(m => !m.IsSpecialName && !m.IsGenericMethodDefinition))
        {
            var key = Describe(service, m);
            var expected = Reviewed.TryGetValue(key, out var r) ? r.Outcome : typeof(ForbiddenException);
            var outcome = await CallAsync(instance, m, rows);
            if (outcome != expected && !(expected is null && outcome == typeof(Nothing))) wrong.Add($"{key}: {outcome?.Name ?? "answered"}, expected {expected?.Name ?? "an answer"}");
        }
        string.Join(Environment.NewLine, wrong).Should().BeEmpty(
            "each method checks the caller's permission first, or is listed in Reviewed with what it does instead and why");
    }

    [Fact]
    public void Every_reviewed_method_is_still_probed()
    {
        using var db = new TestDb();
        var methods = Built.SelectMany(b => b.Value(db).GetType()
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Select(m => Describe(b.Key, m))).ToHashSet();
        Reviewed.Keys.Where(k => !methods.Contains(k)).Should().BeEmpty("a Reviewed entry names a method that's still there");
    }

    private static string Describe(string service, MethodInfo m) =>
        $"{service}.{m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})";

    // The type of what the call threw; Nothing when it answered null or an empty list; null when it answered.
    private static async Task<Type?> CallAsync(object instance, MethodInfo m, Rows rows)
    {
        try
        {
            var result = m.Invoke(instance, m.GetParameters().Select(p => rows.Argument(p)).ToArray());
            if (result is Task t)
            {
                await t;
                result = t.GetType().IsGenericType ? t.GetType().GetProperty("Result")!.GetValue(t) : t;
            }
            return result is null || result is System.Collections.ICollection { Count: 0 } ? typeof(Nothing) : null;
        }
        catch (TargetInvocationException e) { return e.InnerException!.GetType(); }
        catch (Exception e) { return e.GetType(); }
    }

    /// <summary>Real rows for the probe to name, made by an administrator, and arguments that pass validation.</summary>
    private sealed record Rows(Guid Team, Guid Action, int Number, Guid Comment, Guid Item, Guid Indicator, Guid Hunt,
        Guid File, Guid Message, Guid Article, Guid Webhook)
    {
        public static async Task<Rows> SeedAsync(TestDb db)
        {
            db.User.Roles = new HashSet<AppRole> { AppRole.Admin, AppRole.Analyst };
            var team = await db.Teams().AddAsync("Cyber Defense", null, null);
            var actions = db.Actions();
            var number = await actions.CreateAsync(new ActionForm { Title = "Probe", Kind = ActionKind.Outreach, TeamId = team });
            var action = (await actions.GetAsync(number))!.Action.Id;
            await actions.AddCommentAsync(action, "A comment");
            await actions.AddChecklistItemAsync(action, "A step");
            await actions.AddIndicatorsAsync(action, [new IndicatorForm { Type = IndicatorType.FileName, Value = "probe.exe" }]);
            var hunt = (await actions.AddHandWrittenHuntAsync(action, "kql", "DeviceProcessEvents")).Id;
            var file = (await db.ActionFiles().AddAsync(action, [new ActionFileUpload("probe.txt", [1, 2, 3])])).Single().FileId;
            var message = (await db.Outreach().MarkSentAsync(action, new OutreachSend { To = "psirt@vendor.example", Subject = "x", Body = "x" })).Id;
            var article = await db.Articles().CreateAsync("Probe article", "Vendor", null, TlpLevel.Green);
            var webhook = (await db.Webhooks().AddAsync("https://hooks.example.org/probe", [Application.Api.WebhookService.ActionRaised])).Id;
            await using var c = db.Context();
            return new Rows(team, action, number,
                await c.ActionComments.Where(x => x.ActionId == action).Select(x => x.Id).SingleAsync(),
                await c.ActionChecklistItems.Where(x => x.ActionId == action).Select(x => x.Id).SingleAsync(),
                await c.ActionIndicators.Where(x => x.ActionId == action).Select(x => x.Id).SingleAsync(),
                hunt, file, message, article, webhook);
        }

        // The row a parameter names, by its name; then a value that passes validation, by its type.
        public object? Argument(ParameterInfo p)
        {
            var t = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
            var name = p.Name!.ToLowerInvariant();
            if (t == typeof(Guid))
                return name switch
                {
                    "commentid" => Comment,
                    "itemid" => Item,
                    "indicatorid" => Indicator,
                    "huntid" => Hunt,
                    "fileid" or "evidencefileid" => File,
                    "messageid" => Message,
                    "articleid" => Article,
                    "teamid" or "toteamid" => Team,
                    "id" when p.Member.DeclaringType?.Name.StartsWith("Article", StringComparison.Ordinal) == true => Article,
                    "id" when p.Member.DeclaringType == typeof(TeamService) => Team,
                    "id" when p.Member.DeclaringType == typeof(OutreachService) => Message,
                    "id" when p.Member.DeclaringType == typeof(Application.Api.WebhookService) => Webhook,
                    "editversion" => p.ParameterType == typeof(Guid?) ? null : Guid.NewGuid(),
                    _ => Action,
                };
            if (t == typeof(int))
                return name switch { "number" or "actionnumber" => Number, "windowdays" or "days" or "take" or "by" => 1, _ => p.HasDefaultValue ? p.DefaultValue : 1 };
            if (p.HasDefaultValue) return p.DefaultValue;
            if (t == typeof(string)) return name == "dialect" ? "kql" : "x";
            if (t == typeof(CancellationToken)) return CancellationToken.None;
            if (t == typeof(ActionStatus)) return name == "at" ? ActionStatus.Done : ActionStatus.InProgress;
            if (t == typeof(ActionOutcome)) return ActionOutcome.None;
            if (t == typeof(HuntResult)) return HuntResult.Hits;
            if (t == typeof(ActionForm)) return new ActionForm { Id = Action, Title = "Probe", TeamId = Team };
            if (t == typeof(TeamUpdate)) return new TeamUpdate { ActionId = Action, Status = ActionStatus.InProgress };
            if (t == typeof(Application.Api.ApiMetricEntry)) return new Application.Api.ApiMetricEntry("x", new DateOnly(2026, 1, 5), 1, null);
            if (t == typeof(Application.Api.ApiProposal)) return new Application.Api.ApiProposal("x", "https://example.org/a", null);
            if (t == typeof(IReadOnlyList<ActionFileUpload>)) return new List<ActionFileUpload> { new("probe.txt", [1, 2, 3]) };
            if (t == typeof(Func<Guid, string>)) return (Func<Guid, string>)(id => $"/files/{id}");
            if (t == typeof(OutreachSend))return new OutreachSend { To = "psirt@vendor.example", Subject = "x", Body = "x" };
            if (t.IsGenericType && (t.GetGenericArguments().Length == 1 ? typeof(List<>) : typeof(Dictionary<,>))
                    .MakeGenericType(t.GetGenericArguments()) is var empty && t.IsAssignableFrom(empty))
                return t.GetGenericArguments() is [var e] && e == typeof(Guid) ? new List<Guid> { Action } : Activator.CreateInstance(empty);
            if (t.IsValueType) return Activator.CreateInstance(t);
            if (t is not { IsClass: true, IsAbstract: false } || t == typeof(object)) return null;
            // A row the caller holds (a record with no blank constructor): its fields left empty.
            return t.GetConstructor(Type.EmptyTypes) is not null ? Activator.CreateInstance(t) : RuntimeHelpers.GetUninitializedObject(t);
        }
    }
}
