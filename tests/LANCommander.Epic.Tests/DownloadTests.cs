using System.Net;
using System.Security.Cryptography;
using LANCommander.Epic.Api;
using LANCommander.Epic.Download;
using LANCommander.Epic.Manifests;

namespace LANCommander.Epic.Tests;

public class DownloadTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("epic-download-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static readonly EpicGuid A = new(1, 2, 3, 4);
    private static readonly EpicGuid B = new(5, 6, 7, 8);

    private static readonly byte[] DataA = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();
    private static readonly byte[] DataB = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 13 + 1)).ToArray();

    /// <summary>
    /// A small build: one file across both chunks, one inside A, one empty; as Epic cuts files
    /// out of a shared chunk stream.
    /// </summary>
    private static GameBuild Build(params string[] bases)
    {
        static ManifestFile File(string path, params ChunkPart[] parts)
        {
            var content = parts.SelectMany(part => (part.Chunk == A ? DataA : DataB).Skip((int)part.Offset).Take((int)part.Size)).ToArray();
            return new ManifestFile(path, "", SHA1.HashData(content), 0, [], parts);
        }

        var manifest = new EpicManifest
        {
            Version = 17,
            FeatureLevel = 17,
            AppName = "Test",
            BuildVersion = "1.0",
            LaunchExe = "Game.exe",
            LaunchCommand = "",
            Chunks = new Dictionary<EpicGuid, ManifestChunk>
            {
                [A] = new(A, 0xAAAA, ChunkWriter.WindowSha1(DataA), 12, ChunkWriter.Window, 1000),
                [B] = new(B, 0xBBBB, ChunkWriter.WindowSha1(DataB), 34, ChunkWriter.Window, 1000),
            },
            Files =
            [
                File("Game.exe", new ChunkPart(A, 100_000, 200_000, 0), new ChunkPart(B, 0, 150_000, 200_000)),
                File("Data/small.dat", new ChunkPart(A, 0, 100_000, 0)),
                File("Data/empty.txt"),
            ],
        };

        return new GameBuild(manifest, [], new ManifestLocation([], bases, "", new Dictionary<string, string>(), false));
    }

    private static FakeHttpHandler Cdn(Func<string, string, HttpResponseMessage?>? before = null) => new(request =>
    {
        var url = request.RequestUri!.ToString();

        if (before?.Invoke(request.RequestUri.Host, url) is { } answer)
            return answer;

        return url switch
        {
            _ when url.EndsWith($"ChunksV4/12/000000000000AAAA_{A.ToHex()}.chunk") => FakeHttpHandler.Bytes(ChunkWriter.Write(A, DataA, 0xAAAA)),
            _ when url.EndsWith($"ChunksV4/34/000000000000BBBB_{B.ToHex()}.chunk") => FakeHttpHandler.Bytes(ChunkWriter.Write(B, DataB, 0xBBBB)),
            _ => FakeHttpHandler.NotFound(),
        };
    });

    [Fact]
    public async Task Writes_every_file_from_its_chunks_fetching_each_chunk_once()
    {
        var build = Build("https://cdn.example/Builds/x/default");
        var handler = Cdn();
        var target = Path.Combine(_directory, "game");
        var reports = new List<EpicDownloadProgress>();

        await new EpicDownloader(new HttpClient(handler)).DownloadAsync(
            build, build.Manifest.Files, target, new EpicDownloadOptions { Parallelism = 3 },
            new SyncProgress<EpicDownloadProgress>(reports.Add));

        Assert.Equal(DataA[100_000..300_000].Concat(DataB[..150_000]), File.ReadAllBytes(Path.Combine(target, "Game.exe")));
        Assert.Equal(DataA[..100_000], File.ReadAllBytes(Path.Combine(target, "Data", "small.dat")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(target, "Data", "empty.txt")));

        // A is used by two files but downloaded once; nothing is left behind
        Assert.Equal(2, handler.Requests.Count);
        Assert.False(Directory.Exists(target + ".chunks"));
        Assert.Empty(Directory.EnumerateFiles(target, "*.part", SearchOption.AllDirectories));

        var last = reports[^1];
        Assert.Equal(build.Manifest.Size, last.BytesTotal);
        Assert.Equal(last.BytesTotal, reports.Max(report => report.BytesDone));
    }

    [Fact]
    public async Task Keeps_files_already_in_place_and_fetches_only_what_the_rest_need()
    {
        var build = Build("https://cdn.example/Builds/x/default");
        var target = Path.Combine(_directory, "game");

        await new EpicDownloader(new HttpClient(Cdn())).DownloadAsync(build, build.Manifest.Files, target);

        // Game.exe broken, small.dat intact: only Game.exe's chunks are fetched again
        File.WriteAllBytes(Path.Combine(target, "Game.exe"), [1, 2, 3]);
        var handler = Cdn();

        await new EpicDownloader(new HttpClient(handler)).DownloadAsync(build, build.Manifest.Files, target);

        Assert.Equal(2, handler.Requests.Count);
        Assert.True(await EpicDownloader.IsInPlaceAsync(Path.Combine(target, "Game.exe"), build.Manifest.Files[0]));

        var none = Cdn();
        await new EpicDownloader(new HttpClient(none)).DownloadAsync(build, build.Manifest.Files, target);
        Assert.Empty(none.Requests);
    }

    [Fact]
    public async Task Moves_to_the_next_cdn_when_one_fails()
    {
        var build = Build("https://broken.example/b", "https://cdn.example/b");
        var handler = Cdn((host, _) => host == "broken.example" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null);

        await new EpicDownloader(new HttpClient(handler)).DownloadAsync(
            build, build.Manifest.Files, Path.Combine(_directory, "game"), new EpicDownloadOptions { Parallelism = 1 });

        Assert.Contains(handler.Requests, request => request.RequestUri!.Host == "broken.example");
        Assert.True(File.Exists(Path.Combine(_directory, "game", "Game.exe")));
    }

    [Fact]
    public async Task Refuses_a_damaged_chunk()
    {
        var build = Build("https://cdn.example/b");
        var handler = Cdn((_, url) => url.Contains(B.ToHex()) ? FakeHttpHandler.Bytes(ChunkWriter.Write(B, DataA, 0xBBBB)) : null);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new EpicDownloader(new HttpClient(handler)).DownloadAsync(
            build, build.Manifest.Files, Path.Combine(_directory, "game"), new EpicDownloadOptions { Attempts = 2 }));

        Assert.Contains("damaged", error.Message);
        Assert.False(File.Exists(Path.Combine(_directory, "game", "Game.exe")));
    }

    [Fact]
    public async Task Refuses_a_path_outside_the_folder()
    {
        var build = Build("https://cdn.example/b");
        var evil = build with
        {
            Manifest = build.Manifest with { Files = [build.Manifest.Files[1] with { Path = "../../escape.dat" }] },
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => new EpicDownloader(new HttpClient(Cdn())).DownloadAsync(
            evil, evil.Manifest.Files, Path.Combine(_directory, "game")));
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value)
        {
            lock (this)
                report(value);
        }
    }
}
