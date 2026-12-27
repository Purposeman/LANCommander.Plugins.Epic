namespace LANCommander.Epic.Manifests;

/// <summary>
/// A 128-bit id as Epic writes it: four little-endian 32-bit words. Chunks and the chunk parts
/// that point at them are matched on it.
/// </summary>
public readonly record struct EpicGuid(uint A, uint B, uint C, uint D)
{
    /// <summary>All zeroes: no id, as a chunk with no encryption key has.</summary>
    public static EpicGuid Empty { get; } = default;

    /// <summary>True when every word is zero.</summary>
    public bool IsEmpty => A == 0 && B == 0 && C == 0 && D == 0;

    /// <summary>As Epic names it in chunk paths and secrets: <c>%08X</c> per word.</summary>
    public string ToHex() => $"{A:X8}{B:X8}{C:X8}{D:X8}";

    /// <summary>The words as stored, little endian.</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes.AsSpan(0), A);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), B);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), C);
        BitConverter.TryWriteBytes(bytes.AsSpan(12), D);
        return bytes;
    }

    /// <summary>Reads the 32-hex-digit form JSON manifests use, each word big endian.</summary>
    public static EpicGuid FromHex(string hex)
    {
        var bytes = Convert.FromHexString(hex);

        if (bytes.Length != 16)
            throw new FormatException($"'{hex}' is not a 128-bit id.");

        return new EpicGuid(
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(0)),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4)),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(12)));
    }

    /// <inheritdoc />
    public override string ToString() => $"{A:x8}-{B:x8}-{C:x8}-{D:x8}";
}

/// <summary>A chunk of the build: up to a megabyte of data that one or more files are cut from.</summary>
/// <param name="Guid">Its id, which chunk parts refer to.</param>
/// <param name="Hash">Epic's rolling hash of it, part of its download path.</param>
/// <param name="Sha1">SHA-1 of its uncompressed window; all zeroes when the manifest has none.</param>
/// <param name="Group">The group folder it is downloaded from.</param>
/// <param name="WindowSize">Its size uncompressed.</param>
/// <param name="FileSize">The size of the file to download.</param>
/// <param name="SecretGuid">The key it is encrypted with (manifest version 22 and later), empty when it is not.</param>
public sealed record ManifestChunk(
    EpicGuid Guid,
    ulong Hash,
    byte[] Sha1,
    byte Group,
    uint WindowSize,
    long FileSize,
    EpicGuid SecretGuid = default)
{
    /// <summary>Where it is downloaded from, relative to the build's base address.</summary>
    /// <param name="featureLevel">The manifest's feature level, which decides the folder.</param>
    public string PathFor(int featureLevel)
    {
        var folder = ChunkFolder(featureLevel);

        if (featureLevel >= 22)
        {
            var secret = SecretGuid.IsEmpty ? "plain" : Base64Url(SecretGuid.ToBytes());
            return $"{folder}/{secret}/{Group:D2}/{Base64Url(BitConverter.GetBytes(Hash))}_{Base64Url(Guid.ToBytes())}.chunk";
        }

        return $"{folder}/{Group:D2}/{Hash:X16}_{Guid.ToHex()}.chunk";
    }

    /// <summary>The chunk folder for a feature level, as the launcher picks it.</summary>
    public static string ChunkFolder(int featureLevel) => featureLevel switch
    {
        >= 22 => "ChunksV5",
        >= 15 => "ChunksV4",
        >= 6 => "ChunksV3",
        >= 3 => "ChunksV2",
        _ => "Chunks",
    };

    /// <summary>True when the manifest gives the chunk's SHA-1.</summary>
    public bool HasSha1 => Sha1.Any(b => b != 0);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>A piece of a file: <paramref name="Size"/> bytes from <paramref name="Offset"/> in a chunk.</summary>
public sealed record ChunkPart(EpicGuid Chunk, uint Offset, uint Size, long FileOffset);

/// <summary>A file of the build.</summary>
/// <param name="Path">Its path, with <c>/</c>.</param>
/// <param name="SymlinkTarget">Where it links to, when it is a link; empty otherwise.</param>
/// <param name="Sha1">SHA-1 of its contents.</param>
/// <param name="Flags">Epic's flags: read-only, compressed, executable.</param>
/// <param name="InstallTags">The optional parts of the game it belongs to; empty for the base game.</param>
/// <param name="Parts">The chunk pieces it is made of, in order.</param>
public sealed record ManifestFile(
    string Path,
    string SymlinkTarget,
    byte[] Sha1,
    byte Flags,
    IReadOnlyList<string> InstallTags,
    IReadOnlyList<ChunkPart> Parts)
{
    /// <summary>Read-only flag.</summary>
    public const byte ReadOnlyFlag = 0x1;

    /// <summary>Executable flag (Unix).</summary>
    public const byte ExecutableFlag = 0x4;

    /// <summary>Its size: the sum of its parts.</summary>
    public long Size { get; } = Parts.Sum(part => (long)part.Size);

    /// <summary>The SHA-1 as lower-case hex.</summary>
    public string Sha1Hex => Convert.ToHexStringLower(Sha1);
}

/// <summary>
/// A build of an Epic game: what it is, how it starts, and the files and chunks it is made of.
/// Read from the launcher's binary manifest or the older JSON one.
/// </summary>
public sealed record EpicManifest
{
    /// <summary>The manifest file's version.</summary>
    public required int Version { get; init; }

    /// <summary>The feature level, which decides the chunk folder; usually the same as <see cref="Version"/>.</summary>
    public required int FeatureLevel { get; init; }

    /// <summary>True when read from a JSON manifest.</summary>
    public bool IsJson { get; init; }

    /// <summary>The build's app name, often not the one the store uses.</summary>
    public required string AppName { get; init; }

    /// <summary>The build version, which the store's live version is compared with.</summary>
    public required string BuildVersion { get; init; }

    /// <summary>The program that starts the game, relative to its folder.</summary>
    public required string LaunchExe { get; init; }

    /// <summary>Arguments it starts with.</summary>
    public required string LaunchCommand { get; init; }

    /// <summary>Ids of the prerequisites the launcher installs.</summary>
    public IReadOnlyList<string> PrereqIds { get; init; } = [];

    /// <summary>The prerequisite installer's name, path in the build and arguments.</summary>
    public string PrereqName { get; init; } = "";

    /// <inheritdoc cref="PrereqName"/>
    public string PrereqPath { get; init; } = "";

    /// <inheritdoc cref="PrereqName"/>
    public string PrereqArgs { get; init; } = "";

    /// <summary>What the launcher runs when the game is uninstalled (version 21 and later).</summary>
    public string UninstallActionPath { get; init; } = "";

    /// <inheritdoc cref="UninstallActionPath"/>
    public string UninstallActionArgs { get; init; } = "";

    /// <summary>The chunks, by id.</summary>
    public required IReadOnlyDictionary<EpicGuid, ManifestChunk> Chunks { get; init; }

    /// <summary>The files, in the manifest's order.</summary>
    public required IReadOnlyList<ManifestFile> Files { get; init; }

    /// <summary>Fields the build or the launcher attached.</summary>
    public IReadOnlyDictionary<string, string> CustomFields { get; init; } = new Dictionary<string, string>();

    /// <summary>The size of the game: the sum of its files.</summary>
    public long Size => Files.Sum(file => file.Size);

    /// <summary>True when the build has a prerequisite installer.</summary>
    public bool HasPrerequisites => PrereqPath.Length > 0;
}
