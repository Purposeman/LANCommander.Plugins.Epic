using System.Text.Json;
using LANCommander.Epic.Manifests;

namespace LANCommander.Epic.Tests;

/// <summary>
/// The manifests from Kaktus's library, read here and compared with what Legendary read from the
/// same files (<c>Fixtures/expected.json</c>).
/// </summary>
public class ManifestTests
{
    private static readonly JsonElement Expected =
        JsonDocument.Parse(File.ReadAllText(Fixture("expected.json"))).RootElement;

    internal static string Fixture(string path) => Path.Combine(AppContext.BaseDirectory, "Fixtures", path);

    public static TheoryData<string> Manifests() => new(Expected.EnumerateObject().Select(entry => entry.Name));

    [Theory]
    [MemberData(nameof(Manifests))]
    public void Reads_every_manifest_as_legendary_does(string name)
    {
        var expected = Expected.GetProperty(name);
        var manifest = EpicManifestReader.ReadFile(Fixture($"manifests/{name}"));

        Assert.Equal(expected.GetProperty("json").GetBoolean(), manifest.IsJson);
        Assert.Equal(expected.GetProperty("version").GetInt32(), manifest.Version);
        Assert.Equal(expected.GetProperty("feature_level").GetInt32(), manifest.FeatureLevel);
        Assert.Equal(expected.GetProperty("app_name").GetString(), manifest.AppName);
        Assert.Equal(expected.GetProperty("build").GetString(), manifest.BuildVersion);
        Assert.Equal(expected.GetProperty("launch_exe").GetString(), manifest.LaunchExe);
        Assert.Equal(expected.GetProperty("launch_command").GetString(), manifest.LaunchCommand);
        Assert.Equal(expected.GetProperty("prereq_name").GetString(), manifest.PrereqName);
        Assert.Equal(expected.GetProperty("prereq_path").GetString(), manifest.PrereqPath);
        Assert.Equal(expected.GetProperty("prereq_args").GetString(), manifest.PrereqArgs);
        Assert.Equal(expected.GetProperty("prereq_ids").EnumerateArray().Select(id => id.GetString()), manifest.PrereqIds);
        Assert.Equal(expected.GetProperty("files").GetInt32(), manifest.Files.Count);
        Assert.Equal(expected.GetProperty("size").GetInt64(), manifest.Size);
        Assert.Equal(expected.GetProperty("chunks").GetInt32(), manifest.Chunks.Count);
        Assert.Equal(
            expected.GetProperty("first_paths").EnumerateArray().Select(path => path.GetString()),
            manifest.Files.Take(5).Select(file => file.Path));
        Assert.Equal(
            expected.GetProperty("custom_fields").EnumerateObject().ToDictionary(field => field.Name, field => field.Value.ToString()),
            manifest.CustomFields);

        // The file with the most parts
        var sample = expected.GetProperty("sample_file");
        var file = manifest.Files.Single(f => f.Path == sample.GetProperty("path").GetString());

        Assert.Equal(sample.GetProperty("sha1").GetString(), file.Sha1Hex);
        Assert.Equal(sample.GetProperty("size").GetInt64(), file.Size);
        Assert.Equal(sample.GetProperty("flags").GetInt32(), file.Flags);
        Assert.Equal(sample.GetProperty("part_count").GetInt32(), file.Parts.Count);

        foreach (var (part, want) in file.Parts.Zip(sample.GetProperty("parts").EnumerateArray()))
        {
            Assert.Equal(want[0].GetString(), part.Chunk.ToString());
            Assert.Equal(want[1].GetUInt32(), part.Offset);
            Assert.Equal(want[2].GetUInt32(), part.Size);
        }

        // Every part points at a chunk the manifest has
        Assert.All(manifest.Files.SelectMany(f => f.Parts), part => Assert.True(manifest.Chunks.ContainsKey(part.Chunk)));

        // The first chunk, and where it is downloaded from
        var chunkExpected = expected.GetProperty("sample_chunk");
        var chunk = manifest.Chunks.Values.Single(c => c.Guid.ToString() == chunkExpected.GetProperty("guid").GetString());

        Assert.Equal(chunkExpected.GetProperty("hash").GetUInt64(), chunk.Hash);
        Assert.Equal(chunkExpected.GetProperty("sha1").GetString(), Convert.ToHexStringLower(chunk.Sha1));
        Assert.Equal(chunkExpected.GetProperty("group").GetInt32(), chunk.Group);
        Assert.Equal(chunkExpected.GetProperty("window").GetUInt32(), chunk.WindowSize);
        Assert.Equal(chunkExpected.GetProperty("file_size").GetInt64(), chunk.FileSize);
        Assert.Equal(chunkExpected.GetProperty("path").GetString(), chunk.PathFor(manifest.FeatureLevel));
    }

    [Fact]
    public void Delores_starts_from_its_exe_and_needs_nothing_else()
    {
        var manifest = EpicManifestReader.ReadFile(Fixture("manifests/fe6c485736bc4ed48c835290ce48099b.manifest"));

        Assert.Equal("1.0.89185-win", manifest.BuildVersion);
        Assert.Equal("Delores.exe", manifest.LaunchExe);
        Assert.Equal("", manifest.LaunchCommand);
        Assert.False(manifest.HasPrerequisites);
        Assert.Equal(14, manifest.Files.Count);
    }

    [Fact]
    public void Refuses_what_is_not_a_manifest()
    {
        Assert.Throws<InvalidDataException>(() => EpicManifestReader.Read("not a manifest"u8));
    }

    [Fact]
    public void Notices_a_damaged_manifest()
    {
        var data = File.ReadAllBytes(Fixture("manifests/fe6c485736bc4ed48c835290ce48099b.manifest"));
        data[^10] ^= 0xFF;

        Assert.ThrowsAny<Exception>(() => EpicManifestReader.Read(data));
    }

    [Fact]
    public void Reads_the_json_manifests_blob_numbers()
    {
        // Three decimal digits per byte, least significant first
        Assert.Equal(0x0Du, EpicManifestReader.Blob.Number("013000000000"));
        Assert.Equal(0x0001_0000u, EpicManifestReader.Blob.Number("000000001000"));
        Assert.Equal([0x08, 0x50, 0x11], EpicManifestReader.Blob.Bytes("008080017"));
    }
}

public class ChunkTests
{
    private static readonly JsonElement Expected =
        JsonDocument.Parse(File.ReadAllText(ManifestTests.Fixture("chunks/expected.json"))).RootElement;

    [Fact]
    public void Reads_a_compressed_chunk()
    {
        var data = File.ReadAllBytes(ManifestTests.Fixture("chunks/plain-v3.chunk"));
        var header = EpicChunkReader.ReadHeader(data);
        var window = EpicChunkReader.ReadData(data);

        Assert.Equal(3, header.Version);
        Assert.Equal(66, header.HeaderSize);
        Assert.Equal(new EpicGuid(0x11111111, 0x22222222, 0x33333333, 0x44444444), header.Guid);
        Assert.Equal(1024 * 1024, window.Length);
        Assert.Equal(Expected.GetProperty("sha1").GetString(), Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(window)));
        Assert.StartsWith(Expected.GetProperty("text").GetString()!, System.Text.Encoding.ASCII.GetString(window, 0, 100));
    }

    [Fact]
    public void Reads_an_encrypted_chunk_with_its_key()
    {
        var data = File.ReadAllBytes(ManifestTests.Fixture("chunks/encrypted-v4.chunk"));
        var secrets = Expected.GetProperty("secrets").EnumerateObject().ToDictionary(s => s.Name, s => s.Value.GetString()!);

        var window = EpicChunkReader.ReadData(data, secrets);

        Assert.Equal(4, EpicChunkReader.ReadHeader(data).Version);
        Assert.Equal(Expected.GetProperty("sha1").GetString(), Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(window)));
        Assert.Throws<InvalidDataException>(() => EpicChunkReader.ReadData(data));
    }
}
