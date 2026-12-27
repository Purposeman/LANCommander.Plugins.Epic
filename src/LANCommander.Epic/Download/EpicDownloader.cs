using System.Collections.Concurrent;
using System.Security.Cryptography;
using LANCommander.Epic.Api;
using LANCommander.Epic.Manifests;

namespace LANCommander.Epic.Download;

/// <summary>How far a download has got.</summary>
public sealed record EpicDownloadProgress(long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string? CurrentFile);

/// <summary>How to download.</summary>
public sealed class EpicDownloadOptions
{
    /// <summary>Files assembled at once; each fetches the chunks it needs.</summary>
    public int Parallelism { get; init; } = 8;

    /// <summary>Tries per chunk, across the CDNs, before giving up.</summary>
    public int Attempts { get; init; } = 4;

    /// <summary>Keep files already in place whose SHA-1 matches.</summary>
    public bool Resume { get; init; } = true;

    /// <summary>
    /// Where chunks wait until the last file that needs them is written. Next to the destination
    /// (<c>&lt;destination&gt;.chunks</c>) when not set, so that it never ends up in the game.
    /// </summary>
    public string? ChunkDirectory { get; init; }
}

/// <summary>
/// Downloads a build's files: fetches the chunks they are cut from, once each, and writes every
/// file from its parts, checking its SHA-1.
/// </summary>
/// <remarks>
/// <para>
/// Files are written in the manifest's order, which follows the chunk stream, so a chunk is
/// usually used by files written close together. A chunk is kept on disk only until the last
/// file that needs it is written, which keeps the extra space small.
/// </para>
/// <para>A file already in place with the right SHA-1 is kept, so a broken-off download resumes.</para>
/// </remarks>
public sealed class EpicDownloader(HttpClient http)
{
    /// <summary>Downloads <paramref name="files"/> of <paramref name="build"/> into <paramref name="destination"/>.</summary>
    public async Task DownloadAsync(
        GameBuild build,
        IReadOnlyList<ManifestFile> files,
        string destination,
        EpicDownloadOptions? options = null,
        IProgress<EpicDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new EpicDownloadOptions();

        var root = Path.GetFullPath(destination);
        var chunkDirectory = Path.GetFullPath(options.ChunkDirectory ?? root.TrimEnd(Path.DirectorySeparatorChar) + ".chunks");
        var manifest = build.Manifest;
        var total = files.Sum(file => file.Size);
        long bytesDone = 0;
        var filesDone = 0;

        void Report(long bytes, bool finished, string? name)
        {
            var done = Interlocked.Add(ref bytesDone, bytes);
            var count = finished ? Interlocked.Increment(ref filesDone) : Volatile.Read(ref filesDone);
            progress?.Report(new EpicDownloadProgress(done, total, count, files.Count, name));
        }

        Directory.CreateDirectory(root);

        // Files in place already need none of their chunks.
        var pending = new List<(ManifestFile File, string Target)>();

        foreach (var file in files)
        {
            var target = Path.GetFullPath(Path.Combine(root, file.Path.Replace('\\', '/')));

            // A manifest path can't be allowed to write outside the destination.
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException($"{file.Path} is outside the download folder.");

            if (options.Resume && await IsInPlaceAsync(target, file, cancellationToken))
                Report(file.Size, true, file.Path);
            else
                pending.Add((file, target));
        }

        if (pending.Count == 0)
            return;

        // How many of the files still to write use each chunk
        var uses = new ConcurrentDictionary<EpicGuid, int>();

        foreach (var (file, _) in pending)
            foreach (var chunk in file.Parts.Select(part => part.Chunk).Distinct())
                uses.AddOrUpdate(chunk, 1, (_, count) => count + 1);

        Directory.CreateDirectory(chunkDirectory);

        var cache = new ConcurrentDictionary<EpicGuid, Lazy<Task<string>>>();

        Task<string> Chunk(EpicGuid guid) => cache.GetOrAdd(
            guid,
            id => new Lazy<Task<string>>(() => FetchChunkAsync(build, id, chunkDirectory, options.Attempts, cancellationToken))).Value;

        void Done(ManifestFile file)
        {
            foreach (var guid in file.Parts.Select(part => part.Chunk).Distinct())
            {
                if (uses.AddOrUpdate(guid, 0, (_, count) => count - 1) > 0)
                    continue;

                if (cache.TryRemove(guid, out var entry) && entry.IsValueCreated && entry.Value.IsCompletedSuccessfully)
                    TryDelete(entry.Value.Result);
            }
        }

        try
        {
            await Parallel.ForEachAsync(
                pending,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Parallelism), CancellationToken = cancellationToken },
                async (item, token) =>
                {
                    var (file, target) = item;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                    var part = target + ".part";
                    long written = 0;

                    try
                    {
                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);

                        await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                        {
                            var buffer = new byte[1 << 16];

                            foreach (var piece in file.Parts)
                            {
                                var chunkPath = await Chunk(piece.Chunk);

                                await using var input = new FileStream(chunkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
                                input.Position = piece.Offset;

                                var left = (int)piece.Size;

                                while (left > 0)
                                {
                                    var read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, left)), token);

                                    if (read == 0)
                                        throw new InvalidDataException($"Chunk {piece.Chunk} is shorter than {file.Path} needs.");

                                    hash.AppendData(buffer, 0, read);
                                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                                    left -= read;
                                    written += read;
                                    Report(read, false, file.Path);
                                }
                            }
                        }

                        var actual = hash.GetHashAndReset();

                        if (!actual.AsSpan().SequenceEqual(file.Sha1))
                            throw new InvalidDataException($"{file.Path} came out wrong (SHA-1 {Convert.ToHexStringLower(actual)[..12]}…, expected {file.Sha1Hex[..12]}…).");

                        File.Move(part, target, overwrite: true);
                        Report(0, true, file.Path);
                    }
                    catch
                    {
                        Report(-written, false, file.Path);
                        TryDelete(part);
                        throw;
                    }

                    Done(file);
                });
        }
        finally
        {
            TryDeleteDirectory(chunkDirectory);
        }
    }

    /// <summary>
    /// Downloads a chunk, checks it, and writes its uncompressed window to the chunk folder.
    /// Each try goes to the next CDN.
    /// </summary>
    private async Task<string> FetchChunkAsync(GameBuild build, EpicGuid guid, string directory, int attempts, CancellationToken cancellationToken)
    {
        if (!build.Manifest.Chunks.TryGetValue(guid, out var chunk))
            throw new InvalidDataException($"The manifest has no chunk {guid}.");

        var relative = chunk.PathFor(build.Manifest.FeatureLevel);
        var target = Path.Combine(directory, guid.ToHex() + ".bin");
        var bases = build.Location.BaseUrls;

        if (bases.Count == 0)
            throw new InvalidOperationException("The build has no address to download chunks from.");

        for (var attempt = 0; ; attempt++)
        {
            var url = $"{bases[attempt % bases.Count]}/{relative}";

            try
            {
                using var request = EpicHttp.Get(url, accessToken: null);
                using var response = await http.SendAsync(request, cancellationToken);

                if (!response.IsSuccessStatusCode)
                    throw new EpicApiException($"Downloading chunk {guid}: {new Uri(url).Host} answered {(int)response.StatusCode}.", response.StatusCode);

                var data = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                var window = EpicChunkReader.ReadData(data, build.Location.Secrets);

                if (chunk.HasSha1 && !SHA1.HashData(window).AsSpan().SequenceEqual(chunk.Sha1))
                    throw new InvalidDataException($"Chunk {guid} arrived damaged.");

                var temporary = target + ".part";
                await File.WriteAllBytesAsync(temporary, window, cancellationToken);
                File.Move(temporary, target, overwrite: true);

                return target;
            }
            catch (Exception ex) when (attempt + 1 < Math.Max(1, attempts) && ex is not OperationCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, attempt + 1)), cancellationToken);
            }
        }
    }

    /// <summary>True when the file is in place with the right size and SHA-1.</summary>
    public static async Task<bool> IsInPlaceAsync(string path, ManifestFile file, CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(path);

        if (!info.Exists || info.Length != file.Size)
            return false;

        await using var stream = info.OpenRead();
        var hash = await SHA1.HashDataAsync(stream, cancellationToken);

        return hash.AsSpan().SequenceEqual(file.Sha1);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
