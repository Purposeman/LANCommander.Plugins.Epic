using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using LANCommander.Epic.Manifests;

namespace LANCommander.Epic.Tests;

/// <summary>An HTTP server in a function, recording what was asked of it.</summary>
public sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> Bodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests)
            Requests.Add(request);

        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

        lock (Bodies)
            Bodies.Add(body);

        return respond(request);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Bytes(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };

    public static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
}

/// <summary>Writes chunk files the way Epic's CDN serves them (header version 3, zlib).</summary>
public static class ChunkWriter
{
    public const int Window = 1024 * 1024;

    public static byte[] Write(EpicGuid guid, byte[] data, ulong hash = 0)
    {
        var window = new byte[Window];
        data.CopyTo(window, 0);

        byte[] compressed;
        using (var output = new MemoryStream())
        {
            using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(window);
            compressed = output.ToArray();
        }

        var header = new byte[66];
        BinaryPrimitives.WriteUInt32LittleEndian(header, EpicChunkReader.Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), 66);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), compressed.Length);
        guid.ToBytes().CopyTo(header, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(32), hash);
        header[40] = 1;
        SHA1.HashData(window).CopyTo(header, 41);
        header[61] = 3;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(62), Window);

        return [.. header, .. compressed];
    }

    public static byte[] WindowSha1(byte[] data)
    {
        var window = new byte[Window];
        data.CopyTo(window, 0);
        return SHA1.HashData(window);
    }
}
