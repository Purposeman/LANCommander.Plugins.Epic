using System.Text.Json.Serialization;

namespace LANCommander.Plugins.Epic.Jobs;

/// <summary>Where an import has got to.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EpicImportStage>))]
public enum EpicImportStage
{
    Queued,
    Resolving,
    Downloading,
    Packaging,
    Importing,
    Completed,
    Failed,
    Cancelled,
}

public static class EpicImportStageExtensions
{
    /// <summary>True once an import has stopped, for whatever reason.</summary>
    public static bool IsFinished(this EpicImportStage stage)
        => stage is EpicImportStage.Completed or EpicImportStage.Failed or EpicImportStage.Cancelled;

    /// <summary>True while an import is waiting or running.</summary>
    public static bool IsActive(this EpicImportStage stage) => !stage.IsFinished();
}

/// <summary>What an administrator asked to import.</summary>
/// <param name="AccountId">The linked account that owns the game.</param>
/// <param name="AppName">Epic's id for the game (its app name), also the game's External ID.</param>
/// <param name="Namespace">The catalog namespace the game is in.</param>
/// <param name="CatalogItemId">The game's catalog item.</param>
/// <param name="Title">The game's title in the library.</param>
/// <param name="StorageLocationId">Archive storage location to import into, or the default.</param>
public sealed record EpicImportRequest(
    Guid AccountId,
    string AppName,
    string Namespace,
    string CatalogItemId,
    string Title,
    Guid? StorageLocationId);

/// <summary>An import as it stands at one moment.</summary>
public sealed record EpicImportJobSnapshot
{
    public Guid Id { get; init; }
    public Guid AccountId { get; init; }
    public string AppName { get; init; } = string.Empty;
    public string Namespace { get; init; } = string.Empty;
    public string CatalogItemId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public Guid? StorageLocationId { get; init; }

    public EpicImportStage Stage { get; init; }

    /// <summary>Progress through the current stage between 0 and 1, or null when it cannot be told.</summary>
    public double? Progress { get; init; }

    public long BytesCompleted { get; init; }
    public long BytesTotal { get; init; }

    /// <summary>Download speed, while downloading.</summary>
    public double? BytesPerSecond { get; init; }

    /// <summary>What the current stage is doing, for display.</summary>
    public string? Message { get; init; }

    public List<string> Warnings { get; init; } = [];
    public string? Error { get; init; }

    /// <summary>Epic's build version being imported, once resolved.</summary>
    public string? VersionId { get; init; }

    /// <summary>The game imported, once complete.</summary>
    public Guid? GameId { get; init; }

    public DateTimeOffset CreatedOn { get; init; }
    public DateTimeOffset? StartedOn { get; init; }
    public DateTimeOffset? CompletedOn { get; init; }

    /// <summary>True when this and <paramref name="other"/> import the same game.</summary>
    public bool Duplicates(EpicImportJobSnapshot other) => AppName == other.AppName;
}

/// <summary>What a finished import produced.</summary>
public sealed record EpicImportOutcome(Guid GameId, string? Version, IReadOnlyList<string> Warnings);

/// <summary>Raised when an import cannot go ahead, with a message fit to show the administrator.</summary>
public sealed class EpicImportException(string message, Exception? inner = null) : Exception(message, inner);
