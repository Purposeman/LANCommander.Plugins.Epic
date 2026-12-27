namespace LANCommander.Plugins.Epic.Storage;

/// <summary>An administrator's verdict on a game after trying it: it is not DRM-free.</summary>
public sealed record EpicTestMark
{
    public string AppName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    /// <summary>What happened when it was tried, in the administrator's words; optional.</summary>
    public string? Note { get; init; }
    public DateTimeOffset MarkedOn { get; init; }
}

/// <summary>
/// Games the administrator has tested and found not DRM-free. Epic's own flags can't tell in
/// advance (many games carry the EOS SDK without needing the launcher), so the result of a test
/// is kept here, by app name, and survives refreshing the library and re-importing.
/// </summary>
public sealed class EpicTestMarkStore(EpicPluginPaths paths)
{
    private readonly Lock _lock = new();
    private Dictionary<string, EpicTestMark>? _marks;

    public event Action? Changed;

    public EpicTestMark? Get(string appName)
    {
        lock (_lock)
            return Marks.GetValueOrDefault(appName);
    }

    public IReadOnlyDictionary<string, EpicTestMark> GetAll()
    {
        lock (_lock)
            return new Dictionary<string, EpicTestMark>(Marks);
    }

    public void Mark(string appName, string title, string? note)
    {
        lock (_lock)
        {
            Marks[appName] = new EpicTestMark
            {
                AppName = appName,
                Title = title,
                Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
                MarkedOn = DateTimeOffset.UtcNow,
            };

            Save();
        }

        Changed?.Invoke();
    }

    public void Unmark(string appName)
    {
        lock (_lock)
        {
            if (!Marks.Remove(appName))
                return;

            Save();
        }

        Changed?.Invoke();
    }

    private void Save() => JsonFile.Write(paths.TestMarks, Marks, EpicJsonContext.Default.DictionaryStringEpicTestMark);

    private Dictionary<string, EpicTestMark> Marks
        => _marks ??= JsonFile.Read(paths.TestMarks, EpicJsonContext.Default.DictionaryStringEpicTestMark) ?? [];
}
