using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LANCommander.Epic.Manifests;

/// <summary>
/// Reads a downloaded chunk file: a header, then the data, compressed and from header version 4
/// possibly encrypted.
/// </summary>
/// <remarks>Follows Legendary's <c>legendary/models/chunk.py</c>.</remarks>
public static class EpicChunkReader
{
    /// <summary>The chunk file's magic number.</summary>
    public const uint Magic = 0xB1FE3AA2;

    /// <summary>The header of a chunk file.</summary>
    public sealed record ChunkHeader(
        int Version,
        int HeaderSize,
        int DataSize,
        EpicGuid Guid,
        ulong Hash,
        byte StoredAs,
        byte[]? Sha1,
        int UncompressedSize,
        EpicGuid SecretGuid,
        byte[]? EncryptionTag);

    /// <summary>Reads a chunk file's header.</summary>
    public static ChunkHeader ReadHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 41 || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic)
            throw new InvalidDataException("This is not an Epic chunk (no header magic).");

        var version = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        var dataSize = BinaryPrimitives.ReadInt32LittleEndian(data[12..]);

        if (headerSize > data.Length)
            throw new InvalidDataException("The chunk is cut short.");

        var cursor = new EpicManifestReader.Cursor(data[..headerSize].ToArray()) { Position = 16 };
        var guid = cursor.Guid();
        var hash = cursor.UInt64();
        var storedAs = cursor.Byte();

        byte[]? sha1 = null;
        var uncompressed = 1024 * 1024;
        var secret = EpicGuid.Empty;
        byte[]? tag = null;

        if (version >= 2)
        {
            sha1 = cursor.Bytes(20);
            _ = cursor.Byte(); // hash type
        }

        if (version >= 3)
            uncompressed = (int)cursor.UInt32();

        if (version >= 4)
        {
            secret = cursor.Guid();
            tag = cursor.Bytes(16);
        }

        if (cursor.Position != headerSize)
            throw new InvalidDataException("The chunk's header is not the size it says.");

        return new ChunkHeader(version, headerSize, dataSize, guid, hash, storedAs, sha1, uncompressed, secret, tag);
    }

    /// <summary>Reads a chunk file into its uncompressed window.</summary>
    /// <param name="data">The chunk file.</param>
    /// <param name="secrets">Keys for encrypted chunks, by key id (hex).</param>
    public static byte[] ReadData(ReadOnlySpan<byte> data, IReadOnlyDictionary<string, string>? secrets = null)
    {
        var header = ReadHeader(data);
        var payload = data.Slice(header.HeaderSize, Math.Min(header.DataSize, data.Length - header.HeaderSize)).ToArray();

        if ((header.StoredAs & 0x2) != 0)
        {
            if (header.EncryptionTag is null || header.Sha1 is null)
                throw new InvalidDataException("The chunk is marked encrypted but has no key id.");

            if (secrets is null || !secrets.TryGetValue(header.SecretGuid.ToHex(), out var key))
                throw new InvalidDataException($"The chunk is encrypted and its key ({header.SecretGuid.ToHex()}) was not given.");

            var plain = new byte[payload.Length];

            using (var aes = new AesGcm(Convert.FromHexString(key), header.EncryptionTag.Length))
                aes.Decrypt(header.Sha1.AsSpan(0, 12), payload, header.EncryptionTag, plain);

            payload = plain;
        }

        if ((header.StoredAs & 0x1) != 0)
            payload = EpicManifestReader.Inflate(payload, header.UncompressedSize);

        return payload;
    }
}
