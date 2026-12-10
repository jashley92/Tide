using System.Reflection;
using AwesomeAssertions;
using Tide.Application.Actions;
using Tide.Application.Briefs;
using Tide.Application.Files;
using Tide.Application.Intake;
using Tide.Application.Security;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// Every public method on a service that reads or writes articles or actions checks the caller itself, so a page or
/// endpoint that forgets its policy still can't read or write (defense in depth, docs/architecture/security.md). Each
/// method is called by a signed-in user with no role, with blank arguments, and must refuse with
/// <see cref="ForbiddenException"/>. A method that doesn't is on <see cref="Reviewed"/>, with what it does instead
/// (pinned, so a change to that fails too) and why that's safe.
/// </summary>
public class ServiceCheckTests
{
    // The services probed, by name, each built on the test database.
    private static readonly Dictionary<string, Func<TestDb, object>> Built = new()
    {
        [nameof(Application.Articles.ArticleService)] = db => db.Articles(),
        [nameof(ActionService)] = db => db.Actions(),
        [nameof(TeamService)] = db => db.Teams(),
        [nameof(BriefService)] = db => db.Briefs(),
        [nameof(ActionFileService)] = db => db.ActionFiles(),
        [nameof(HandoffService)] = db => db.Handoffs(),
        [nameof(ScreenshotService)] = db => db.Screenshots(),
        [nameof(StoryArticleService)] = db => db.StoryArticles(),
        [nameof(OutreachService)] = db => db.Outreach(),
    };

    // Method (Type.Name) → what a caller with no role gets instead of ForbiddenException (null: an answer), and why
    // that's safe.
    private static readonly Dictionary<string, (Type? Outcome, string Why)> Reviewed = new()
    {
        // Answers about the caller or the settings, not about an article or action.
        [Key<ActionService>(nameof(ActionService.WorkersAsync))] = (null, "the caller's own working teams: none without WorkActions"),
        [Key<ActionService>(nameof(ActionService.SuggestedDueAsync))] = (null, "an SLA date from the saved targets; no action is read"),
        [Key<ActionService>(nameof(ActionService.TeamHasNoMembersAsync))] = (null, "whether a team has members, which the team list shows every signed-in reader"),
        [Key<TeamService>(nameof(TeamService.IsOutside))] = (null, "checks an address against the organization boundary; reads nothing"),
        [Key<TeamService>(nameof(TeamService.NotEmailed))] = (null, "explains a team the caller already holds; reads nothing"),
        [Key<TeamService>(nameof(TeamService.NewExternalForm))] = (null, "a blank form; reads nothing"),
        [Key<BriefService>(nameof(BriefService.IsPast))] = (null, "compares a date with today; reads nothing"),
        [Key<OutreachService>(nameof(OutreachService.FollowUpOn))] = (null, "a date from a message the caller already holds; reads nothing"),
        [Key<ActionFileService>(nameof(ActionFileService.ZipFirst))] = (typeof(NullReferenceException), "a rule on a row the caller already holds; reads nothing"),
        [Key<ActionFileService>(nameof(ActionFileService.Check))] = (null, "inspects uploads in memory before any save; reads and writes nothing"),
        [Key<ScreenshotService>(nameof(ScreenshotService.Discard))] = (null, "deletes files this request just wrote and never linked; called only after a refused save"),

        // A read that refuses by answering nothing (null), as a download does: the caller learns nothing either way.
        [Key<ScreenshotService>(nameof(ScreenshotService.OpenAsync))] = (null, "MaySeeAsync first; null when the caller may not see the file"),
        [Key<ScreenshotService>(nameof(ScreenshotService.OpenAttachmentAsync))] = (null, "null without ReadTeamEdition or WorkActions"),
        [Key<ActionFileService>(nameof(ActionFileService.OpenAsync))] = (null, "null unless ActionService.MayRead"),
        [Key<ScreenshotService>(nameof(ScreenshotService.WriteAttachmentsAsync))] = (null, "writes no row: the files are stored for a comment the caller's own check then saves or discards"),
        [Key<ActionFileService>(nameof(ActionFileService.AddAsync))] = (null, "no uploads is a no-op; RequireWorkAsync on the action otherwise"),

        // An id that names nothing is a no-op before the check; a real one is loaded and then checked.
        [Key<ActionService>(nameof(ActionService.RemoveChecklistItemAsync))] = (null, "no-op for an unknown item; RequireWork on its action otherwise"),
        [Key<ActionService>(nameof(ActionService.RemoveIndicatorAsync))] = (null, "no-op for an unknown indicator; WorkableAsync on its action otherwise"),
        [Key<OutreachService>(nameof(OutreachService.WithdrawAsync))] = (null, "no-op for an unknown email; OutreachActionAsync on its action otherwise"),

        // The probe passes an action's id for every id. These take the id of something on an action (a comment, a
        // checklist item, a hunt) or a team, load it, and then check: an unknown one is a 404 before the check, which
        // tells the caller nothing.
        [Key<ActionService>(nameof(ActionService.EditCommentAsync))] = (typeof(KeyNotFoundException), "OwnCommentAsync: the comment, then the caller's own comment on a workable action"),
        [Key<ActionService>(nameof(ActionService.DeleteCommentAsync))] = (typeof(KeyNotFoundException), "OwnCommentAsync, as EditCommentAsync"),
        [Key<ActionService>(nameof(ActionService.SetChecklistItemAsync))] = (typeof(KeyNotFoundException), "the item, then RequireWork on its action"),
        [Key<ActionService>(nameof(ActionService.SaveHuntTextAsync))] = (typeof(KeyNotFoundException), "WorkableHuntAsync: the hunt, then WorkableAsync on its action"),
        [Key<ActionService>(nameof(ActionService.RemoveHuntAsync))] = (typeof(KeyNotFoundException), "WorkableHuntAsync, as SaveHuntTextAsync"),
        [Key<ActionService>(nameof(ActionService.RecordUpdateAsync))] = (typeof(KeyNotFoundException), "a blank update names no action; then WorkableAsync on update.ActionId"),
        [Key<ActionFileService>(nameof(ActionFileService.DescribeAsync))] = (typeof(KeyNotFoundException), "the file, then RequireWorkAsync on its action"),
        [Key<ActionFileService>(nameof(ActionFileService.RemoveAsync))] = (typeof(KeyNotFoundException), "the file, then the check on its action"),
        [Key<OutreachService>(nameof(OutreachService.RecordReplyAsync))] = (typeof(KeyNotFoundException), "the email, then OutreachActionAsync on its action"),
        [Key<TeamService>(nameof(TeamService.SetRetiredAsync))] = (typeof(KeyNotFoundException), "the team, then RequireExternal or RequireAdmin by its kind"),

        // Blank arguments are refused as invalid before the action is loaded; a valid call goes through WorkableAsync.
        [Key<ActionService>(nameof(ActionService.SaveAsync))] = (typeof(ArgumentException), "a form with no id is refused; then WorkableAsync"),
        [Key<ActionService>(nameof(ActionService.ChangeOutcomeAsync))] = (typeof(ArgumentException), "an open status is refused; then WorkableAsync"),
        [Key<ActionService>(nameof(ActionService.AddHandWrittenHuntAsync))] = (typeof(ArgumentException), "an unknown dialect is refused; then WorkableAsync"),
        [Key<ActionService>(nameof(ActionService.RecordHuntResultAsync))] = (typeof(ArgumentException), "NotRun is refused; then WorkableHuntAsync"),
        [Key<OutreachService>(nameof(OutreachService.MarkSentAsync))] = (typeof(ArgumentException), "a blank recipient is refused; then OutreachActionAsync"),
        [Key<ActionService>(nameof(ActionService.CloseWithNoHitsAsync))] = (typeof(ArgumentException), "a zero window is refused; then WorkableHuntAsync"),
    };

    private static string Key<T>(string method) => $"{typeof(T).Name}.{method}";

    public static TheoryData<string> Services() => [.. Built.Keys];

    [Theory]
    [MemberData(nameof(Services))]
    public async Task Every_public_method_refuses_a_caller_with_no_permission(string service)
    {
        using var db = new TestDb();
        // A real action to name, so a method that loads its action first still reaches its check.
        db.User.Roles = new HashSet<AppRole> { AppRole.Admin, AppRole.Analyst };
        var team = await db.Teams().AddAsync("Cyber Defense", null, null);
        var number = await db.Actions().CreateAsync(new ActionForm { Title = "Probe", TeamId = team });
        var id = (await db.Actions().GetAsync(number))!.Action.Id;
        db.User.Roles = new HashSet<AppRole>();

        var instance = Built[service](db);
        var wrong = new List<string>();
        foreach (var m in instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName))
        {
            var expected = Reviewed.TryGetValue($"{service}.{m.Name}", out var r) ? r.Outcome : typeof(ForbiddenException);
            var outcome = (await CallAsync(instance, m, id))?.GetType();
            if (outcome != expected) wrong.Add($"{Describe(service, m)}: {outcome?.Name ?? "answered"}, expected {expected?.Name ?? "an answer"}");
        }
        string.Join(Environment.NewLine, wrong).Should().BeEmpty(
            "each method checks the caller's permission first, or is listed in Reviewed with what it does instead and why");
    }

    private static string Describe(string service, MethodInfo m) =>
        $"{service}.{m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})";

    // What the call threw, or null when it answered.
    private static async Task<Exception?> CallAsync(object instance, MethodInfo m, Guid id)
    {
        try
        {
            if (m.Invoke(instance, m.GetParameters().Select(p => Blank(p, id)).ToArray()) is Task t) await t;
            return null;
        }
        catch (TargetInvocationException e) { return e.InnerException; }
        catch (Exception e) { return e; }
    }

    // A blank argument, as a careless page might pass: the probe's action for any id, empty lists and forms.
    private static object? Blank(ParameterInfo p, Guid id)
    {
        var t = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
        if (p.HasDefaultValue) return p.DefaultValue;
        if (t == typeof(string)) return "x";
        if (t == typeof(Guid)) return id;
        if (t == typeof(CancellationToken)) return CancellationToken.None;
        if (t.IsGenericType && (t.GetGenericArguments().Length == 1 ? typeof(List<>) : typeof(Dictionary<,>))
                .MakeGenericType(t.GetGenericArguments()) is var empty && t.IsAssignableFrom(empty))
            return Activator.CreateInstance(empty);
        if (t.IsValueType) return Activator.CreateInstance(t);
        return t is { IsClass: true, IsAbstract: false } && t.GetConstructor(Type.EmptyTypes) is not null ? Activator.CreateInstance(t) : null;
    }
}
