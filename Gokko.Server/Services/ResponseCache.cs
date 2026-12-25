using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Gokko.Server.Services;

/// <summary>
/// 何人もの画面が同じものを短い間隔で読みに来る API の答えを、少しのあいだ使い回す。
/// ダイヤグラム（/diagram）は開いている画面ごとに1秒に1回読まれ、毎回すべての列車の見込みを計算し直していた。
/// 答えは JSON にしたバイト列で持つ（同じものを何度も JSON にしない。JSON にしている最中に中身が変わることもない）。
/// gzip で圧縮したものも一緒に持つ（<see cref="CachedJson"/>）。前段の Caddy は、圧縮していない応答を、読みに来た画面ごとに圧縮し直す。
/// </summary>
public sealed class ResponseCache(IOptions<JsonOptions> json)
{
    private sealed class Entry
    {
        public readonly object Gate = new();
        public CachedJson? Body;
        public long At;
        public long Version;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly JsonSerializerOptions _options = json.Value.SerializerOptions;

    /// <summary>使い回している答えを捨てる（GET 以外の要求のあと。◆をずらしたなどの操作が、次に読んだときにすぐ見えるように）。</summary>
    public void Clear()
    {
        foreach (var e in _entries.Values)
            lock (e.Gate) e.Body = null;
    }

    /// <summary>
    /// key の答え。version が前と同じ間はそれを使い回し、変わったら build で作り直す（大きくて、めったに変わらない答え用。
    /// key ごとに1つしか持たない。Clear のあとも作り直す）。
    /// </summary>
    public IResult GetVersioned(string key, long version, Func<object> build)
    {
        var e = _entries.GetOrAdd(key, _ => new Entry());
        lock (e.Gate)
        {
            if (e.Body == null || e.Version != version)
            {
                e.Body = new CachedJson(JsonSerializer.SerializeToUtf8Bytes(build(), _options));
                e.Version = version;
            }

            return e.Body;
        }
    }

    /// <summary>key の答え。ttl より新しいものがあればそれを、なければ build で作り直す（同時に来た人は、1人が作るのを待つ）。</summary>
    public IResult Get(string key, TimeSpan ttl, Func<object> build)
    {
        var e = _entries.GetOrAdd(key, _ => new Entry());
        lock (e.Gate)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (e.Body == null || System.Diagnostics.Stopwatch.GetElapsedTime(e.At, now) >= ttl)
            {
                e.Body = new CachedJson(JsonSerializer.SerializeToUtf8Bytes(build(), _options));
                e.At = now;
            }

            return e.Body;
        }
    }
}

/// <summary>
/// JSON の応答1つ。gzip を受け付ける相手には圧縮したものを返す。圧縮は、初めて要るときに1回だけする
/// （<see cref="ResponseCache"/> が作り直すまで、読みに来た全員で使い回す）。
/// </summary>
public sealed class CachedJson(byte[] json) : IResult
{
    /// <summary>これより小さい応答は圧縮しない（減る量がわずか）。</summary>
    private const int MinGzipBytes = 512;

    // 毎秒作り直すものなので、速さを優先する
    private readonly Lazy<byte[]> _gzip = new(() =>
    {
        using var buffer = new MemoryStream(json.Length / 4);
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest)) gzip.Write(json);
        return buffer.ToArray();
    });

    /// <summary>圧縮していない JSON（UTF-8）。</summary>
    public ReadOnlyMemory<byte> Json => json;

    public async Task ExecuteAsync(HttpContext ctx)
    {
        var body = json;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
        if (json.Length >= MinGzipBytes && AcceptsGzip(ctx.Request))
        {
            body = _gzip.Value;
            ctx.Response.Headers.ContentEncoding = "gzip";
        }
        ctx.Response.ContentLength = body.Length;
        await ctx.Response.Body.WriteAsync(body, ctx.RequestAborted);
    }

    private static bool AcceptsGzip(HttpRequest request) =>
        request.GetTypedHeaders().AcceptEncoding.Any(e => e.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && e.Quality != 0);
}
