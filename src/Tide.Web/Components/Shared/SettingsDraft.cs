namespace Tide.Web.Components.Shared;

/// <summary>
/// An administration page's settings as loaded, beside what its fields hold now: which are changed and not saved (a
/// SettingField's mark), how many (PageSaveBar), and the loaded values a save sends with them, so another
/// administrator's change to the rest stands. The page gives the values its fields hold, keyed by configuration key, and
/// its time boxes by the key each sets: one cleared or half typed counts as changed, as it isn't what's saved.
/// <code>
/// private SettingsDraft _draft = default!;
/// _draft = new(Values, () => new Dictionary&lt;string, TimeBox?&gt; { [key] = Box }); _draft.Load();   // once the fields are filled
/// &lt;TimeBox @ref="Box" @key="_draft.Generation" ... /&gt;
/// await Settings.SaveAsync(_draft.Now, loaded: _draft.Loaded);
/// </code>
/// </summary>
public sealed class SettingsDraft(Func<IReadOnlyDictionary<string, string?>> values,
    Func<IReadOnlyDictionary<string, TimeBox?>>? timeBoxes = null)
{
    /// <summary>The values as the page last loaded or saved them; null until it has loaded them, and until then nothing
    /// counts as changed: a page that renders while it reads them (between its awaits) shows no save bar for the fields
    /// still empty.</summary>
    public IReadOnlyDictionary<string, string?>? Loaded { get; private set; }

    /// <summary>The values the fields hold now.</summary>
    public IReadOnlyDictionary<string, string?> Now => values();

    /// <summary>Goes up at each whole load: the page's time boxes take it as their key, so a load (a discard, say) makes
    /// them afresh and one cleared or half typed shows the loaded time again.</summary>
    public int Generation { get; private set; }

    /// <summary>Takes what the fields hold now as the loaded values: after a load or a save.</summary>
    public void Load()
    {
        _drawn = null;
        Loaded = new Dictionary<string, string?>(values());
        Generation++;
        _replaced = [.. (timeBoxes?.Invoke().Values ?? []).OfType<TimeBox>()];
    }

    // The boxes a load is making afresh: until the render puts the new ones in their place, the page still holds these,
    // and one cleared or half typed mustn't count as a change in that render (Discard would otherwise leave the bar up).
    private HashSet<TimeBox> _replaced = [];

    /// <summary>Takes what the fields hold now for <paramref name="keys"/> as loaded, the rest as they were: after one part
    /// of the page is saved, so what's typed and not saved in another still counts as changed.</summary>
    public void Load(IEnumerable<string> keys)
    {
        _drawn = null;
        var now = Now;
        var loaded = new Dictionary<string, string?>(Loaded ?? now);
        foreach (var key in keys) loaded[key] = now.GetValueOrDefault(key);
        Loaded = loaded;
    }

    /// <summary>Whether <paramref name="key"/> is changed and not saved.</summary>
    public bool IsChanged(string key) => Loaded is { } loaded && Changed(key, Now.GetValueOrDefault(key), loaded, timeBoxes?.Invoke());

    // The fields as this render draws them, read once for all its rows rather than once a row: the values only change in
    // an event handler, between renders. PageSaveBar starts each render's afresh (NewRender), as the page that draws the
    // rows draws it too.
    private (IReadOnlyDictionary<string, string?> Values, IReadOnlyDictionary<string, TimeBox?>? Boxes)? _drawn;

    /// <summary>A render of the page is starting: the rows read the fields afresh.</summary>
    public void NewRender() => _drawn = null;

    /// <summary>Whether <paramref name="key"/> is changed and not saved, as the fields were when this render began: a
    /// SettingField's mark. Elsewhere (a save, a count in a handler) use <see cref="IsChanged"/>.</summary>
    public bool IsChangedAsDrawn(string key)
    {
        if (Loaded is not { } loaded) return false;
        var (values, boxes) = _drawn ??= (Now, timeBoxes?.Invoke());
        return Changed(key, values.GetValueOrDefault(key), loaded, boxes);
    }

    /// <summary>How many of the values are changed and not saved.</summary>
    public int Count => CountChanged(_ => true);

    /// <summary>How many of the values whose keys <paramref name="which"/> picks are changed and not saved: a section's,
    /// for its row in a list.</summary>
    public int CountChanged(Func<string, bool> which)
    {
        if (Loaded is not { } loaded) return 0;
        var boxes = timeBoxes?.Invoke();
        return Now.Count(kv => which(kv.Key) && Changed(kv.Key, kv.Value, loaded, boxes));
    }

    /// <summary>A section's row text with its changes not saved before it, when it has any.</summary>
    public static string WithUnsaved(int changed, string what) => changed > 0 ? $"{Ui.Plural(changed, "change")} not saved · {what}" : what;

    private bool Changed(string key, string? now, IReadOnlyDictionary<string, string?> loaded, IReadOnlyDictionary<string, TimeBox?>? boxes) =>
        now != loaded.GetValueOrDefault(key) || (boxes?.GetValueOrDefault(key) is { Whole: false } box && !_replaced.Contains(box));

    /// <summary>
    /// The save bar's Save on a page whose parts save through different services: each part with a setting changed is
    /// saved in turn, and a refused one doesn't stop the rest, so what can be saved is. True only if every one saved.
    /// Each part's save loads its own keys once saved (<see cref="Load(IEnumerable{string})"/>).
    /// </summary>
    public async Task<bool> SaveChangedAsync(params (IEnumerable<string> Keys, Func<Task<bool>> Save)[] parts)
    {
        var saved = true;
        foreach (var (keys, save) in parts)
            if (keys.Any(IsChanged)) saved &= await save();
        return saved;
    }
}
