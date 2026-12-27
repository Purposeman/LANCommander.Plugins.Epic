namespace LANCommander.Plugins.Epic.Storage;

/// <summary>Holds the plugin's settings and persists them.</summary>
public sealed class EpicSettingsStore(EpicPluginPaths paths)
{
    private readonly Lock _lock = new();
    private EpicPluginSettings? _settings;

    public EpicPluginSettings Current
    {
        get
        {
            lock (_lock)
                return _settings ??= JsonFile.Read(paths.Settings, EpicJsonContext.Default.EpicPluginSettings)
                                     ?? new EpicPluginSettings();
        }
    }

    /// <summary>The scratch directory imports should use.</summary>
    public string WorkDirectory
        => string.IsNullOrWhiteSpace(Current.WorkDirectory) ? paths.DefaultWork : Current.WorkDirectory;

    public void Save(EpicPluginSettings settings)
    {
        var normalized = settings with
        {
            MaxConcurrentImports = Math.Clamp(settings.MaxConcurrentImports, 1, 8),
            DownloadParallelism = Math.Clamp(settings.DownloadParallelism, 1, 16),
            WorkDirectory = string.IsNullOrWhiteSpace(settings.WorkDirectory) ? null : settings.WorkDirectory.Trim(),
            RuntimePackId = settings.RuntimePackId == Guid.Empty ? null : settings.RuntimePackId,
            Compression = Enum.IsDefined(settings.Compression) && settings.Compression != System.IO.Compression.CompressionLevel.SmallestSize
                ? settings.Compression
                : System.IO.Compression.CompressionLevel.Fastest,
            Platform = string.IsNullOrWhiteSpace(settings.Platform) ? EpicPluginSettings.DefaultPlatform : settings.Platform.Trim(),
            ReportLocation = Enum.IsDefined(settings.ReportLocation) ? settings.ReportLocation : EpicReportLocation.File,
            Redistributables = (settings.Redistributables ?? [])
                .Where(id => id != Guid.Empty && id != settings.RuntimePackId)
                .Distinct()
                .ToList(),
        };

        lock (_lock)
        {
            JsonFile.Write(paths.Settings, normalized, EpicJsonContext.Default.EpicPluginSettings);

            _settings = normalized;
        }
    }
}
