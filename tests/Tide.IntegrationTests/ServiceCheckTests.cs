using System.Reflection;
using AwesomeAssertions;
using Tide.Application.Actions;
using Tide.Application.Security;

namespace Tide.IntegrationTests;

/// <summary>
/// Every public method on a service that reads or writes articles or actions checks the caller itself, so a page or
/// endpoint that forgets its policy still can't read or write (defense in depth, docs/architecture/security.md). Each
/// method is called by a signed-in user with no role, with blank arguments, and must refuse with
/// <see cref="ForbiddenException"/> before it does anything else. A method that answers without a check is on
/// <see cref="Reviewed"/> with the reason it's safe.
/// </summary>
public class ServiceCheckTests
{
    // Type.Method â†’ why it's safe to answer a caller with no permission.
    private static readonly Dictionary<string, string> Reviewed = new()
    {
        // Answers about the caller or the settings, not about an article or action.
        ["ActionService.WorkersAsync"] = "the caller's own working teams: none without WorkActions",
        ["ActionService.SuggestedDueAsync"] = "an SLA date from the saved targets; no action is read",
        ["ActionService.TeamHasNoMembersAsync"] = "whether a team has members, which the team list already shows every signed-in reader",
        ["TeamService.IsOutside"] = "checks an address against the organization boundary; reads nothing",
        ["TeamService.NotEmailed"] = "explains a team the caller already holds; reads nothing",
        ["TeamService.NewExternalForm"] = "a blank form; reads nothing",

        // An id that names nothing is a no-op, before the check; a real one is loaded and then checked (RequireWork).
        ["ActionService.RemoveChecklistItemAsync"] = "no-op for an unknown item; RequireWork on its action otherwise",
        ["ActionService.RemoveIndicatorAsync"] = "no-op for an unknown indicator; WorkableAsync on its action otherwise",

        // The probe passes an action's id for every id. These take the id of something on an action (a comment, a
        // checklist item, a hunt, a team), load it, and then check the action it's on: an unknown one is a 404 before
        // the check, which tells the caller nothing.
        ["ActionService.EditCommentAsync"] = "OwnCommentAsync: the comment, then the caller's own comment on a workable action",
        ["ActionService.DeleteCommentAsync"] = "OwnCommentAsync, as EditCommentAsync",
        ["ActionService.SetChecklistItemAsync"] = "the item, then RequireWork on its action",
        ["ActionService.SaveHuntTextAsync"] = "WorkableHuntAsync: the hunt, then WorkableAsync on its action",
        ["ActionService.RemoveHuntAsync"] = "WorkableHuntAsync, as SaveHuntTextAsync",
        ["TeamService.SetRetiredAsync"] = "the team, then RequireExternal or RequireAdmin by its kind",

        // Blank arguments are refused as invalid before the action is loaded; a valid call goes through WorkableAsync.
        ["ActionService.SaveAsync"] = "a form with no id is refused; then WorkableAsync",
        ["ActionService.ChangeOutcomeAsync"] = "an open status is refused; then WorkableAsync",
        ["ActionService.RecordUpdateAsync"] = "an undefined status is refused, then WorkableAsync on update.ActionId",
        ["ActionService.AddHandWrittenHuntAsync"] = "an unknown dialect is refused; then WorkableAsync",
        ["ActionService.RecordHuntResultAsync"] = "NotRun is refused; then WorkableHuntAsync",
        ["ActionService.CloseWithNoHitsAsync"] = "a zero window is refused; then WorkableHuntAsync",
    };

    public static TheoryData<string> Services() => ["ArticleService", "ActionService", "TeamService"];

    [Theory]
    [MemberData(nameof(Services))]
    public async Task Every_public_method_refuses_a_caller_with_no_permission(string service)
    {
        using var db = new TestDb();
        // A real action to name, so a method that loads its action first still reaches its check.
        db.User.Roles = new HashSet<Domain.Enums.AppRole> { Domain.Enums.AppRole.Admin, Domain.Enums.AppRole.Analyst };
        var team = await db.Teams().AddAsync("Cyber Defense", null, null);
        var number = await db.Actions().CreateAsync(new ActionForm { Title = "Probe", TeamId = team });
        var id = (await db.Actions().GetAsync(number))!.Action.Id;
        db.User.Roles = new HashSet<Domain.Enums.AppRole>();
        object instance = service switch
        {
            "ArticleService" => db.Articles(),
            "ActionService" => db.Actions(),
            "TeamService" => db.Teams(),
            _ => throw new ArgumentOutOfRangeException(nameof(service))
        };

        var unchecked_ = new List<string>();
        foreach (var m in instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                     .Where(m => !m.IsSpecialName))
        {
            var name = $"{service}.{m.Name}";
            if (Reviewed.ContainsKey(name)) continue;
            var outcome = await CallAsync(instance, m, id);
            if (outcome is not ForbiddenException) unchecked_.Add($"{name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))}): {outcome?.GetType().Name ?? "answered"}");
        }
        string.Join(Environment.NewLine, unchecked_.Distinct()).Should().BeEmpty(
            "each method checks the caller's permission before anything else, or is listed in Reviewed with a reason");
    }

    [Fact]
    public void Every_reviewed_method_still_exists()
    {
        var types = new[] { typeof(Application.Articles.ArticleService), typeof(Application.Actions.ActionService), typeof(Application.Actions.TeamService) };
        Reviewed.Keys.Where(k => !types.Any(t => k.StartsWith(t.Name + ".", StringComparison.Ordinal)
            && t.GetMethods().Any(m => m.Name == k[(t.Name.Length + 1)..]))).Should().BeEmpty();
    }

    // What the call threw (unwrapped), or null when it answered.
    private static async Task<Exception?> CallAsync(object instance, MethodInfo m, Guid id)
    {
        try
        {
            var method = m.IsGenericMethodDefinition ? m.MakeGenericMethod(m.GetGenericArguments().Select(_ => typeof(object)).ToArray()) : m;
            var result = method.Invoke(instance, method.GetParameters().Select(p => Blank(p, id)).ToArray());
            if (result is Task t) await t;
            else if (result?.GetType() is { IsGenericType: true } vt && vt.GetGenericTypeDefinition() == typeof(ValueTask<>))
                await (Task)vt.GetMethod("AsTask")!.Invoke(result, null)!;
            return null;
        }
        catch (TargetInvocationException e) { return e.InnerException; }
        catch (Exception e) { return e; }
    }

    private static object? Blank(ParameterInfo p, Guid id)
    {
        var t = p.ParameterType;
        if (p.HasDefaultValue) return p.DefaultValue;
        if (t == typeof(string)) return "x";
        if (t == typeof(Guid) || t == typeof(Guid?)) return id;
        if (t == typeof(int) && p.Name == "number") return 1;
        if (t == typeof(CancellationToken)) return CancellationToken.None;
        if (t.IsArray) return Array.CreateInstance(t.GetElementType()!, 0);
        if (t.IsGenericType && t.GetGenericTypeDefinition() is var g
            && (g == typeof(IEnumerable<>) || g == typeof(IReadOnlyList<>) || g == typeof(IReadOnlyCollection<>) || g == typeof(IList<>) || g == typeof(List<>)))
            return Activator.CreateInstance(typeof(List<>).MakeGenericType(t.GetGenericArguments()));
        if (t.IsValueType) return Activator.CreateInstance(t);
        // A form or other plain class: an empty one, as a page would post.
        return t is { IsClass: true, IsAbstract: false } && t.GetConstructor(Type.EmptyTypes) is not null ? Activator.CreateInstance(t) : null;
    }
}
