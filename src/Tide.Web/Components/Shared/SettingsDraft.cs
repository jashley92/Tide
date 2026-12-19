namespace Tide.Web.Components.Shared;

/// <summary>
/// An administration page's settings as loaded, beside what its fields hold now: which are changed and not saved (a
/// SettingField's mark), how many (PageSaveBar), and the loaded values a save sends with them, so another
/// administrator's change to the rest stands. The page gives the values its fields hold, keyed by configuration key.
/// <code>
/// private SettingsDraft _draft = default!;
/// _draft = new(Values); _draft.Load();   // once the fields are filled
/// await Settings.SaveAsync(_draft.Now, loaded: _draft.Loaded);
/// </code>
/// </summary>
public sealed class SettingsDraft(Func<IReadOnlyDictionary<string, string?>> values)
{
    /// <summary>The values as the page last loaded or saved them.</summary>
    public IReadOnlyDictionary<string, string?> Loaded { get; private set; } = new Dictionary<string, string?>();

    /// <summary>The values the fields hold now.</summary>
    public IReadOnlyDictionary<string, string?> Now => values();

    /// <summary>Takes what the fields hold now as the loaded values: after a load or a save.</summary>
    public void Load() => Loaded = new Dictionary<string, string?>(values());

    /// <summary>Whether <paramref name="key"/> is changed and not saved.</summary>
    public bool IsChanged(string key) => Now.GetValueOrDefault(key) != Loaded.GetValueOrDefault(key);

    /// <summary>How many of the values are changed and not saved.</summary>
    public int Count => Now.Count(kv => kv.Value != Loaded.GetValueOrDefault(kv.Key));
}
