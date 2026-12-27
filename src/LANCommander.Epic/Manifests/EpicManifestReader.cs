using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LANCommander.Epic.Manifests;

/// <summary>
/// Reads Epic's build manifests: the binary format (versions 12 to 24, compressed or not,
/// encrypted from version 22) and the older JSON one.
/// </summary>
/// <remarks>
/// The layout follows Legendary's reader (<c>legendary/models/manifest.py</c>,
/// <c>json_manifest.py</c>). Each section starts with its size, so a section that carries more
/// than this reader knows is skipped to its end rather than misread.
/// </remarks>
public static class EpicManifestReader
{
    /// <summary>The binary manifest's magic number.</summary>
    public const uint Magic = 0x44BEC00C;

    /// <summary>Reads a manifest.</summary>
    /// <param name="data">The manifest as downloaded or as found in a game's <c>.egstore</c> folder.</param>
    /// <param name="secrets">
    /// Keys for an encrypted manifest, by key id (hex) as the manifest API returns them.
    /// </param>
    public static EpicManifest Read(ReadOnlySpan<byte> data, IReadOnlyDictionary<string, string>? secrets = null)
    {
        if (data.Length > 0 && data[0] == (byte)'{')
            return ReadJson(data);

        return ReadBinary(data, secrets ?? new Dictionary<string, string>());
    }

    /// <summary>Reads a manifest file.</summary>
    public static EpicManifest ReadFile(string path, IReadOnlyDictionary<string, string>? secrets = null) =>
        Read(File.ReadAllBytes(path), secrets);

    private static EpicManifest ReadBinary(ReadOnlySpan<byte> data, IReadOnlyDictionary<string, string> secrets)
    {
        if (data.Length < 41 || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic)
            throw new InvalidDataException("This is not an Epic manifest (no header magic).");

        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        var sizeUncompressed = BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        var sha1 = data.Slice(16, 20).ToArray();
        var storedAs = data[36];
        var version = BinaryPrimitives.ReadInt32LittleEndian(data[37..]);

        var secretGuid = EpicGuid.Empty;
        byte[] encryptionTag = [];

        if (version >= 22)
        {
            var header = new Cursor(data[..headerSize].ToArray()) { Position = 41 };
            secretGuid = header.Guid();
            encryptionTag = header.Bytes(16);
        }

        if (headerSize > data.Length)
            throw new InvalidDataException("The manifest is cut short.");

        var body = data[headerSize..].ToArray();

        if ((storedAs & 0x1) != 0)
        {
            body = Inflate(body, sizeUncompressed);

            if (!SHA1.HashData(body).AsSpan().SequenceEqual(sha1))
                throw new InvalidDataException("The manifest is damaged: its hash does not match.");
        }

        var cursor = new Cursor(body);
        var meta = ReadMeta(cursor);
        var chunks = ReadChunks(cursor, meta.FeatureLevel);
        var files = ReadFiles(cursor);
        var custom = ReadCustomFields(cursor);

        var manifest = new EpicManifest
        {
            Version = version,
            FeatureLevel = meta.FeatureLevel,
            AppName = meta.AppName,
            BuildVersion = meta.BuildVersion,
            LaunchExe = meta.LaunchExe,
            LaunchCommand = meta.LaunchCommand,
            PrereqIds = meta.PrereqIds,
            PrereqName = meta.PrereqName,
            PrereqPath = meta.PrereqPath,
            PrereqArgs = meta.PrereqArgs,
            UninstallActionPath = meta.UninstallPath,
            UninstallActionArgs = meta.UninstallArgs,
            Chunks = chunks,
            Files = files,
            CustomFields = custom,
        };

        if ((storedAs & 0x2) != 0)
            manifest = Decrypt(manifest, cursor, meta.FeatureLevel, secretGuid, encryptionTag, secrets);

        return manifest;
    }

    private sealed record Meta(
        int FeatureLevel, string AppName, string BuildVersion, string LaunchExe, string LaunchCommand,
        IReadOnlyList<string> PrereqIds, string PrereqName, string PrereqPath, string PrereqArgs,
        string UninstallPath, string UninstallArgs);

    private static Meta ReadMeta(Cursor cursor)
    {
        var start = cursor.Position;
        var size = cursor.UInt32();
        var dataVersion = cursor.Byte();
        var featureLevel = (int)cursor.UInt32();
        _ = cursor.Byte(); // is file data: only very old, chunkless manifests
        _ = cursor.UInt32(); // app id, usually 0
        var appName = cursor.FString();
        var buildVersion = cursor.FString();
        var launchExe = cursor.FString();
        var launchCommand = cursor.FString();

        var prereqIds = new List<string>();
        for (var count = cursor.UInt32(); count > 0; count--)
            prereqIds.Add(cursor.FString());

        var prereqName = cursor.FString();
        var prereqPath = cursor.FString();
        var prereqArgs = cursor.FString();

        if (dataVersion >= 1)
            _ = cursor.FString(); // build id

        var uninstallPath = "";
        var uninstallArgs = "";

        if (dataVersion >= 2)
        {
            uninstallPath = cursor.FString();
            uninstallArgs = cursor.FString();
        }

        cursor.Position = start + (int)size;

        return new Meta(featureLevel, appName, buildVersion, launchExe, launchCommand, prereqIds,
            prereqName, prereqPath, prereqArgs, uninstallPath, uninstallArgs);
    }

    private static Dictionary<EpicGuid, ManifestChunk> ReadChunks(Cursor cursor, int featureLevel)
    {
        var start = cursor.Position;
        var size = cursor.UInt32();
        _ = cursor.Byte(); // version
        var count = (int)cursor.UInt32();

        // Stored column by column: every guid, then every hash, and so on.
        var guids = cursor.Column(count, c => c.Guid());
        var hashes = cursor.Column(count, c => c.UInt64());
        var shas = cursor.Column(count, c => c.Bytes(20));
        var groups = cursor.Column(count, c => c.Byte());
        var windows = cursor.Column(count, c => c.UInt32());
        var fileSizes = cursor.Column(count, c => c.Int64());
        var secrets = featureLevel >= 22 ? cursor.Column(count, c => c.Guid()) : new EpicGuid[count];

        cursor.Position = start + (int)size;

        var chunks = new Dictionary<EpicGuid, ManifestChunk>(count);

        for (var i = 0; i < count; i++)
            chunks[guids[i]] = new ManifestChunk(guids[i], hashes[i], shas[i], groups[i], windows[i], fileSizes[i], secrets[i]);

        return chunks;
    }

    private static List<ManifestFile> ReadFiles(Cursor cursor)
    {
        var start = cursor.Position;
        var size = cursor.UInt32();
        var version = cursor.Byte();
        var count = (int)cursor.UInt32();

        var names = cursor.Column(count, c => c.FString());
        var links = cursor.Column(count, c => c.FString());
        var shas = cursor.Column(count, c => c.Bytes(20));
        var flags = cursor.Column(count, c => c.Byte());
        var tags = cursor.Column(count, c =>
        {
            var list = new List<string>();
            for (var n = c.UInt32(); n > 0; n--)
                list.Add(c.FString());
            return (IReadOnlyList<string>)list;
        });

        var parts = cursor.Column(count, c =>
        {
            var list = new List<ChunkPart>();
            long offset = 0;

            for (var n = c.UInt32(); n > 0; n--)
            {
                var partStart = c.Position;
                var partSize = c.UInt32();
                var guid = c.Guid();
                var chunkOffset = c.UInt32();
                var length = c.UInt32();

                list.Add(new ChunkPart(guid, chunkOffset, length, offset));
                offset += length;
                c.Position = partStart + (int)partSize;
            }

            return (IReadOnlyList<ChunkPart>)list;
        });

        // MD5 and MIME type (version 1), SHA-256 (version 2) are not needed here; the section
        // size takes the cursor past them.
        _ = version;
        cursor.Position = start + (int)size;

        var files = new List<ManifestFile>(count);

        for (var i = 0; i < count; i++)
            files.Add(new ManifestFile(names[i], links[i], shas[i], flags[i], tags[i], parts[i]));

        return files;
    }

    private static Dictionary<string, string> ReadCustomFields(Cursor cursor)
    {
        var fields = new Dictionary<string, string>();

        if (cursor.Remaining < 9)
            return fields;

        var start = cursor.Position;
        var size = cursor.UInt32();
        _ = cursor.Byte();
        var count = (int)cursor.UInt32();

        var keys = cursor.Column(count, c => c.FString());
        var values = cursor.Column(count, c => c.FString());

        for (var i = 0; i < count; i++)
            fields[keys[i]] = values[i];

        cursor.Position = start + (int)size;

        return fields;
    }

    /// <summary>
    /// Decrypts the parts an encrypted manifest hides: the launch details and the file names.
    /// </summary>
    private static EpicManifest Decrypt(
        EpicManifest manifest,
        Cursor cursor,
        int featureLevel,
        EpicGuid secretGuid,
        byte[] tag,
        IReadOnlyDictionary<string, string> secrets)
    {
        if (featureLevel < 24)
            throw new InvalidDataException("The manifest is marked encrypted but carries no encrypted data.");

        if (!secrets.TryGetValue(secretGuid.ToHex(), out var key))
            throw new InvalidDataException($"The manifest is encrypted and its key ({secretGuid.ToHex()}) was not given.");

        // Encrypted data: size, version, then a block holding its header and the ciphertext
        var start = cursor.Position;
        var size = cursor.UInt32();
        _ = cursor.Byte();
        var block = new Cursor(cursor.Bytes((int)cursor.UInt32()));
        cursor.Position = start + (int)size;

        var headerStart = block.Position;
        var headerSize = block.UInt32();
        _ = block.UInt32();
        var storedAs = block.Byte();
        var uncompressed = (int)block.UInt32();
        _ = block.UInt32();
        var iv = block.Bytes((int)block.UInt32());
        block.Position = headerStart + (int)headerSize;

        var ciphertext = block.Bytes((int)block.UInt32());
        var plain = new byte[ciphertext.Length];

        using (var aes = new AesGcm(Convert.FromHexString(key), tag.Length))
            aes.Decrypt(iv, ciphertext, tag, plain);

        if ((storedAs & 0x1) != 0)
            plain = Inflate(plain, uncompressed);

        var hidden = new Cursor(plain);
        var launchExe = hidden.FString();
        var launchCommand = hidden.FString();

        var prereqIds = new List<string>();
        for (var count = hidden.UInt32(); count > 0; count--)
            prereqIds.Add(hidden.FString());

        var prereqName = hidden.FString();
        var prereqPath = hidden.FString();
        var prereqArgs = hidden.FString();
        var uninstallPath = hidden.FString();
        var uninstallArgs = hidden.FString();

        var files = manifest.Files
            .Select(file =>
            {
                var name = hidden.FString();
                var link = hidden.FString();
                return file with { Path = name, SymlinkTarget = link };
            })
            .ToList();

        return manifest with
        {
            LaunchExe = launchExe,
            LaunchCommand = launchCommand,
            PrereqIds = prereqIds,
            PrereqName = prereqName,
            PrereqPath = prereqPath,
            PrereqArgs = prereqArgs,
            UninstallActionPath = uninstallPath,
            UninstallActionArgs = uninstallArgs,
            Files = files,
        };
    }

    private static EpicManifest ReadJson(ReadOnlySpan<byte> data)
    {
        using var document = JsonDocument.Parse(data.ToArray());
        var root = document.RootElement;

        string Text(string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

        var version = (int)Blob.Number(Text("ManifestFileVersion") is { Length: > 0 } v ? v : "013000000000");

        var chunks = new Dictionary<EpicGuid, ManifestChunk>();
        var sizes = root.GetProperty("ChunkFilesizeList");
        var hashes = root.GetProperty("ChunkHashList");
        var shas = root.TryGetProperty("ChunkShaList", out var shaList) ? shaList : default;
        var groups = root.GetProperty("DataGroupList");

        foreach (var entry in sizes.EnumerateObject())
        {
            var guid = EpicGuid.FromHex(entry.Name);
            var sha = shas.ValueKind == JsonValueKind.Object && shas.TryGetProperty(entry.Name, out var s)
                ? Convert.FromHexString(s.GetString()!)
                : new byte[20];

            chunks[guid] = new ManifestChunk(
                guid,
                Blob.Number(hashes.GetProperty(entry.Name).GetString()!),
                sha,
                (byte)Blob.Number(groups.GetProperty(entry.Name).GetString()!),
                1024 * 1024,
                (long)Blob.Number(entry.Value.GetString()!));
        }

        var files = new List<ManifestFile>();

        foreach (var file in root.GetProperty("FileManifestList").EnumerateArray())
        {
            byte flags = 0;

            if (file.TryGetProperty("bIsReadOnly", out var readOnly) && readOnly.ValueKind == JsonValueKind.True)
                flags |= 0x1;
            if (file.TryGetProperty("bIsCompressed", out var compressed) && compressed.ValueKind == JsonValueKind.True)
                flags |= 0x2;
            if (file.TryGetProperty("bIsUnixExecutable", out var executable) && executable.ValueKind == JsonValueKind.True)
                flags |= 0x4;

            var parts = new List<ChunkPart>();
            long offset = 0;

            foreach (var part in file.GetProperty("FileChunkParts").EnumerateArray())
            {
                var length = (uint)Blob.Number(part.GetProperty("Size").GetString()!);

                parts.Add(new ChunkPart(
                    EpicGuid.FromHex(part.GetProperty("Guid").GetString()!),
                    (uint)Blob.Number(part.GetProperty("Offset").GetString()!),
                    length,
                    offset));

                offset += length;
            }

            var tags = file.TryGetProperty("InstallTags", out var tagList) && tagList.ValueKind == JsonValueKind.Array
                ? tagList.EnumerateArray().Select(tag => tag.GetString() ?? "").ToList()
                : [];

            files.Add(new ManifestFile(
                file.GetProperty("Filename").GetString() ?? "",
                "",
                Blob.Bytes(file.GetProperty("FileHash").GetString()!, 20),
                flags,
                tags,
                parts));
        }

        var custom = new Dictionary<string, string>();

        if (root.TryGetProperty("CustomFields", out var fields) && fields.ValueKind == JsonValueKind.Object)
            foreach (var field in fields.EnumerateObject())
                custom[field.Name] = field.Value.ToString();

        return new EpicManifest
        {
            Version = version,
            FeatureLevel = version,
            IsJson = true,
            AppName = Text("AppNameString"),
            BuildVersion = Text("BuildVersionString"),
            LaunchExe = Text("LaunchExeString"),
            LaunchCommand = Text("LaunchCommand"),
            PrereqIds = root.TryGetProperty("PrereqIds", out var ids) && ids.ValueKind == JsonValueKind.Array
                ? ids.EnumerateArray().Select(id => id.GetString() ?? "").ToList()
                : [],
            PrereqName = Text("PrereqName"),
            PrereqPath = Text("PrereqPath"),
            PrereqArgs = Text("PrereqArgs"),
            Chunks = chunks,
            Files = files,
            CustomFields = custom,
        };
    }

    internal static byte[] Inflate(byte[] data, int expectedSize)
    {
        using var input = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream(Math.Max(expectedSize, 0));

        input.CopyTo(output);

        return output.ToArray();
    }

    /// <summary>
    /// The JSON manifest's way of writing numbers and bytes: three decimal digits per byte,
    /// least significant first.
    /// </summary>
    internal static class Blob
    {
        public static byte[] Bytes(string blob, int length = 0)
        {
            var bytes = new byte[Math.Max(length, blob.Length / 3)];

            for (var i = 0; i < blob.Length / 3 && i < bytes.Length; i++)
                bytes[i] = (byte)int.Parse(blob.AsSpan(i * 3, 3));

            return bytes;
        }

        public static ulong Number(string blob)
        {
            ulong value = 0;

            for (var i = 0; i < blob.Length / 3 && i < 8; i++)
                value |= (ulong)int.Parse(blob.AsSpan(i * 3, 3)) << (8 * i);

            return value;
        }
    }

    /// <summary>A position in a byte array, reading Epic's little-endian fields.</summary>
    internal sealed class Cursor(byte[] data)
    {
        public int Position { get; set; }

        public int Remaining => data.Length - Position;

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || Position + count > data.Length)
                throw new InvalidDataException("The manifest ends too early.");

            var span = data.AsSpan(Position, count);
            Position += count;
            return span;
        }

        public byte Byte() => Take(1)[0];

        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        public ulong UInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

        public byte[] Bytes(int count) => Take(count).ToArray();

        public EpicGuid Guid() => new(UInt32(), UInt32(), UInt32(), UInt32());

        /// <summary>
        /// Unreal's string: a length, then the characters and a terminator; a negative length
        /// means UTF-16.
        /// </summary>
        public string FString()
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(Take(4));

            if (length == 0)
                return "";

            if (length < 0)
            {
                var bytes = Take(-length * 2);
                return Encoding.Unicode.GetString(bytes[..^2]);
            }

            var text = Take(length);
            return Encoding.UTF8.GetString(text[..^1]);
        }

        public T[] Column<T>(int count, Func<Cursor, T> read)
        {
            var values = new T[count];

            for (var i = 0; i < count; i++)
                values[i] = read(this);

            return values;
        }
    }
}
