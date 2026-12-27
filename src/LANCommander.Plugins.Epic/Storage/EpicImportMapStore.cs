namespace LANCommander.Plugins.Epic.Storage;

/// <summary>Which LANCommander game an Epic product was last imported as.</summary>
public sealed record EpicImportRecord
{
    public string AppName { get; init; } = string.Empty;
    /// <summary>The game's catalog item, which its DLC name as their main game.</summary>
    public string? CatalogItemId { get; init; }
    public Guid GameId { get; init; }
    public string Title { get; init; } = string.Empty;
    /// <summary>Epic's build version imported; a different live build means an update.</summary>
    public string? Version { get; init; }
    public DateTimeOffset ImportedOn { get; init; }
}

/// <summary>
/// Remembers which game each Epic product was imported as, so that importing it again updates that
/// game with a new version instead of adding a second one.
/// </summary>
public sealed class EpicImportMapStore(EpicPluginPaths paths)
{
    private readonly Lock _lock = new();
    private Dictionary<string, EpicImportRecord>? _records;

    public event Action? Changed;

    public EpicImportRecord? Get(string appName)
    {
        lock (_lock)
            return Records.GetValueOrDefault(appName);
    }

    public IReadOnlyDictionary<string, EpicImportRecord> GetAll()
    {
        lock (_lock)
            return new Dictionary<string, EpicImportRecord>(Records);
    }

    public void Record(EpicImportRecord record)
    {
        lock (_lock)
        {
            Records[record.AppName] = record;

            JsonFile.Write(paths.Imports, Records, EpicJsonContext.Default.DictionaryStringEpicImportRecord);
        }

        Changed?.Invoke();
    }

    private Dictionary<string, EpicImportRecord> Records
        => _records ??= JsonFile.Read(paths.Imports, EpicJsonContext.Default.DictionaryStringEpicImportRecord) ?? [];
}
