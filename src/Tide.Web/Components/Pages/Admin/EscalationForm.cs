using System.Globalization;
using Tide.Application.Actions;

namespace Tide.Web.Components.Pages.Admin;

/// <summary>Before, on or after the due date: how a ladder step's "when" is chosen on the page.</summary>
public enum StepWhen
{
    Before = 0,
    Due = 1,
    After = 2,
}

/// <summary>One step of the ladder as Teams &amp; SLA edits it: a number of business days, before, on or after the due
/// date, and a box for each thing on the menu (<see cref="EscalationLadder.Menu"/>).</summary>
public sealed class StepRow
{
    public int Days { get; set; }
    public StepWhen When { get; set; } = StepWhen.After;
    public EscalationDoes Does { get; set; }

    public bool Has(EscalationDoes d) => Does.HasFlag(d);

    /// <summary>Ticks or unticks one thing it does.</summary>
    public void Set(EscalationDoes d, bool on) => Does = on ? Does | d : Does & ~d;

    public static StepRow From(EscalationStep s) => new()
    {
        Days = Math.Abs(s.Offset),
        When = s.Offset switch { < 0 => StepWhen.Before, 0 => StepWhen.Due, _ => StepWhen.After },
        Does = s.Does,
    };

    /// <summary>Business days from the due date: negative before it.</summary>
    public int Offset => When switch { StepWhen.Before => -Days, StepWhen.Due => 0, _ => Days };

    /// <summary>The step as the setting stores it. Days below 0 are written as typed ("before -2: remind"), for the
    /// setting's check to refuse when saved, not turned round into a step on the other side of the due date.</summary>
    public string Text => Days < 0 && When != StepWhen.Due
        ? string.Create(CultureInfo.InvariantCulture, $"{(When == StepWhen.Before ? "before" : "after")} {Days}: {EscalationLadder.WordsOf(Does)}")
        : new EscalationStep(Offset, Does).Text;
}

/// <summary>
/// The escalation ladder as Teams &amp; SLA edits it: on or off, which actions it climbs, and its steps in order (added,
/// removed and moved here; checked when saved, by the setting's own check).
/// </summary>
public sealed class EscalationForm
{
    public bool On { get; set; }
    public EscalationScope Scope { get; set; }
    public List<StepRow> Steps { get; private set; } = [];

    /// <summary>Why the saved steps don't read (a hand-edited server value), until the steps are edited here: the form
    /// then shows none, and saving leaves the saved value as it is rather than writing an empty ladder over it.</summary>
    public string? Unreadable { get; private set; }

    public static EscalationForm From(EscalationOptions o)
    {
        var form = new EscalationForm { On = o.Enabled, Scope = o.Scope };
        try { form.Steps = [.. EscalationLadder.Parse(o.Steps).Select(StepRow.From)]; }
        catch (ArgumentException ex) { form.Unreadable = ex.Message; }
        return form;
    }

    /// <summary>Whether another step may be added (<see cref="EscalationLadder.MaxSteps"/>).</summary>
    public bool CanAdd => Steps.Count < EscalationLadder.MaxSteps;

    /// <summary>A new step after the last: a business day after the latest one so far, doing nothing yet.</summary>
    public void Add()
    {
        if (!CanAdd) return;
        Unreadable = null;
        var last = Steps.Count == 0 ? 0 : Steps.Max(s => s.Offset);
        Steps.Add(new StepRow { When = StepWhen.After, Days = Math.Clamp(last + 1, 1, EscalationLadder.MaxDays) });
    }

    public void Remove(StepRow row) => Steps.Remove(row);

    /// <summary>Moves a step up (-1) or down (1) the list.</summary>
    public void Move(StepRow row, int by)
    {
        var at = Steps.IndexOf(row);
        var to = at + by;
        if (at < 0 || to < 0 || to >= Steps.Count) return;
        (Steps[at], Steps[to]) = (Steps[to], Steps[at]);
    }

    /// <summary>Back to the defaults (<see cref="EscalationLadder.Defaults"/>).</summary>
    public void UseDefaults() => (Steps, Unreadable) = ([.. EscalationLadder.Defaults.Select(StepRow.From)], null);

    /// <summary>Replaces saved steps that don't read with none, on purpose.</summary>
    public void ClearUnreadable() => (Steps, Unreadable) = ([], null);

    /// <summary>The steps as the setting stores them, or null to leave the saved ones as they are (they don't read and
    /// haven't been replaced here). It never throws, as the page reads it on every render: a step that can't be saved is
    /// written too, and the setting's check refuses it.</summary>
    public string? StepsText() => Unreadable is not null ? null : string.Join("; ", Steps.Select(s => s.Text));

    /// <summary>The ladder's scopes and how the page names them.</summary>
    public static readonly IReadOnlyList<(EscalationScope Scope, string Text)> Scopes =
    [
        (EscalationScope.All, "All actions"),
        (EscalationScope.PartsOnly, "Only parts of a split"),
        (EscalationScope.ExternalOnly, "Only external teams' actions"),
    ];
}
