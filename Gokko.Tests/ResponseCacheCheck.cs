using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Gokko.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Gokko.Tests;

/// <summary>
/// 画面の API の応答のキャッシュ（ResponseCache）と、司令用管理画面の一覧での使い方。--data で見る。
///  ・期限の間は全員で共有し、同時に来た要求でも1回しか作らない。操作（GET 以外）のあとは作り直す
///  ・操作の応答を受け取った時点で、もう古い応答は返らない
///  ・gzip を受け付ける相手にだけ圧縮したものを返し、戻すと圧縮しないものと同じ。作り直したら、圧縮したものも新しくなる
///  ・キャッシュがあっても、合言葉・管理キー・ログインのない要求には返さない（一時フォルダに写したサーバーを起動して確かめる。数秒）
/// </summary>
public static class ResponseCacheCheck
{
    private const string Key = "cache-check";

    public static int Run()
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try
        {
            Cache(Need);
            Prepared(Need);
            Gzip(Need).GetAwaiter().GetResult();
            ClearBeforeResponse(Need).GetAwaiter().GetResult();
            Endpoints(Need).GetAwaiter().GetResult();
        }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"API の応答のキャッシュ: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static string Body(IResult r) => System.Text.Encoding.UTF8.GetString(((CachedJson)r).Json.Span);

    private static void Cache(Action<bool, string> need)
    {
        var cache = new ResponseCache(Microsoft.Extensions.Options.Options.Create(new Microsoft.AspNetCore.Http.Json.JsonOptions()));
        var count = 0;
        object Build() { Thread.Sleep(50); return new { n = Interlocked.Increment(ref count) }; }
        var long1 = TimeSpan.FromMinutes(1);

        var bodies = new string[8];
        var threads = Enumerable.Range(0, bodies.Length).Select(i => new Thread(() => bodies[i] = Body(cache.Get("a", long1, Build)))).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        need(count == 1 && bodies.Distinct().Count() == 1, $"同時に来た要求で {count} 回作った");
        cache.Clear();
        need(Body(cache.Get("a", long1, Build)) != bodies[0] && count == 2, "Clear のあとも古い応答を返す");
        cache.Get("a", TimeSpan.Zero, Build);
        need(count == 3, "期限が切れても作り直さない");

        // 作っている途中に Clear が来たら、その結果を残さない（操作の前の内容かもしれない）
        using var building = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var slow = new Thread(() => cache.Get("b", long1, () => { building.Set(); go.Wait(); return "古い"; }));
        slow.Start();
        building.Wait();
        var clear = new Thread(cache.Clear);
        clear.Start();
        go.Set();
        clear.Join();
        slow.Join();
        need(Body(cache.Get("b", long1, () => "new")) == "\"new\"", "作っている途中に Clear が来ると、古い応答が残る");

        count = 0;
        cache.GetVersioned("v", 1, Build);
        cache.GetVersioned("v", 1, Build);
        need(count == 1, "版が同じなのに作り直した");
        cache.GetVersioned("v", 2, Build);
        need(count == 2, "版が変わったのに作り直さない");
    }

    /// <summary>先に JSON にしておいた値（PreparedJson）が、そのまま JSON にしたものと同じ中身になること。</summary>
    private static void Prepared(Action<bool, string> need)
    {
        var value = new { Number = "回1007A", time = (string?)null, list = new[] { new { track = 1, name = "駅<&>\"" } } };
        var options = new Microsoft.AspNetCore.Http.Json.JsonOptions().SerializerOptions;
        need(JsonSerializer.Serialize<object>(new { a = 1, turn = new PreparedJson(value), b = 2 }, options) == JsonSerializer.Serialize<object>(new { a = 1, turn = value, b = 2 }, options),
            "PreparedJson が、元の値の JSON と違う");
    }

    private static async Task Gzip(Action<bool, string> need)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var cache = new ResponseCache(Microsoft.Extensions.Options.Options.Create(new Microsoft.AspNetCore.Http.Json.JsonOptions()));
        var value = "駅1";
        app.MapGet("/big", () => cache.Get("big", TimeSpan.FromMinutes(1), () => Enumerable.Repeat(value, 1000)));
        app.MapGet("/small", () => cache.Get("small", TimeSpan.FromMinutes(1), () => value));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) }; // 自動では gzip を頼まない・戻さない

        async Task<(string Encoding, string Vary, int Bytes, string Text)> Read(string path, string? accept)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            if (accept != null) req.Headers.TryAddWithoutValidation("Accept-Encoding", accept);
            using var res = await http.SendAsync(req);
            var body = await res.Content.ReadAsByteArrayAsync();
            var encoding = string.Join(",", res.Content.Headers.ContentEncoding);
            need(res.Content.Headers.ContentType?.ToString() == "application/json; charset=utf-8", $"{path} の Content-Type が違う");
            using var stream = encoding == "gzip" ? new System.IO.Compression.GZipStream(new MemoryStream(body), System.IO.Compression.CompressionMode.Decompress) : (Stream)new MemoryStream(body);
            using var reader = new StreamReader(stream);
            return (encoding, string.Join(",", res.Headers.Vary), body.Length, await reader.ReadToEndAsync());
        }

        var plain = await Read("/big", null);
        var zipped = await Read("/big", "gzip, deflate, br, zstd");
        need(plain.Encoding == "" && plain.Vary == "Accept-Encoding", "gzip を頼んでいないのに圧縮する・Vary がない");
        need(zipped.Encoding == "gzip" && zipped.Bytes < plain.Bytes && zipped.Text == plain.Text, "圧縮した応答が、圧縮しないものと違う");
        need((await Read("/big", "gzip;q=0")).Encoding == "", "gzip を断っているのに圧縮する");
        need((await Read("/small", "gzip")).Encoding == "", "小さい応答を圧縮する");
        value = "駅2";
        cache.Clear();
        need((await Read("/big", "gzip")).Text.Contains("駅2"), "作り直したあとも、前の圧縮した応答を返す");
        await app.StopAsync();
    }

    /// <summary>操作の応答が届いた時点で（操作の処理がまだ終わっていなくても）、キャッシュが捨ててあること。</summary>
    private static async Task ClearBeforeResponse(Action<bool, string> need)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var cache = new ResponseCache(Microsoft.Extensions.Options.Options.Create(new Microsoft.AspNetCore.Http.Json.JsonOptions()));
        var value = 0;
        var done = new TaskCompletionSource();
        app.Use((ctx, next) => LoadTimingExtensions.ClearCachesOnOperation(ctx, next, cache.Clear));
        app.MapGet("/value", () => cache.Get("value", TimeSpan.FromMinutes(1), () => value));
        app.MapPost("/value", async (HttpContext ctx) =>
        {
            value++;
            await ctx.Response.WriteAsync("ok");
            await ctx.Response.Body.FlushAsync();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        app.MapPost("/fail", string () => { value++; throw new InvalidOperationException(); });
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        need(await http.GetStringAsync("/value") == "0", "最初の応答が違う");
        using (await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/value"), HttpCompletionOption.ResponseHeadersRead))
        {
            need(await http.GetStringAsync("/value") == "1", "操作の応答が届いたあとに、操作の前の応答が返る");
            done.SetResult();
        }
        using (await http.PostAsync("/fail", null)) { }
        need(await http.GetStringAsync("/value") == "2", "操作が例外で終わると、操作の前の応答が残る");
        await app.StopAsync();
    }

    private static async Task Endpoints(Action<bool, string> need)
    {
        var temp = Directory.CreateTempSubdirectory("gokko-cache-");
        Process? server = null;
        try
        {
            CopyDir(AppContext.BaseDirectory, temp.FullName);
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "Data", TempTrains.FileName), JsonSerializer.Serialize(new
            {
                seq = 2,
                groups = new object[]
                {
                    new { id = "g1", name = "承認の組", status = TempTrains.Approved, trains = new[] { new { unyo = "", number = "1007A", cancel = CancelInfo.All } } },
                    new { id = "g2", name = "下書きの組", status = TempTrains.Draft, trains = Array.Empty<object>() },
                },
            }));
            var port = FreePort();
            server = Process.Start(new ProcessStartInfo("dotnet",
                $"Gokko.Server.dll --urls http://127.0.0.1:{port} --Gokko:Random:Enabled=false")
            {
                WorkingDirectory = temp.FullName, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                Environment = { ["Gokko__AdminKey"] = Key + "-admin", ["Gokko__DiaPassword"] = Key }, // このテストだけの値
            })!;
            server.OutputDataReceived += (_, _) => { };
            server.ErrorDataReceived += (_, _) => { };
            server.BeginOutputReadLine();
            server.BeginErrorReadLine();

            using var none = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var dia = new HttpClient { BaseAddress = none.BaseAddress };
            dia.DefaultRequestHeaders.Add("X-Dia-Key", Key);
            using var admin = new HttpClient { BaseAddress = none.BaseAddress };
            admin.DefaultRequestHeaders.Add("X-Admin-Key", Key + "-admin");
            for (var i = 0; ; i++)
            {
                try { using var r = await dia.GetAsync("/api/dia/load"); r.EnsureSuccessStatusCode(); break; }
                catch (HttpRequestException) when (i < 120 && !server.HasExited) { await Task.Delay(250); }
            }

            // 権限: 権限のある人の要求でキャッシュを作った直後に、権限のない要求を送る
            foreach (var path in new[] { "/api/dia/ai-trains", "/api/dia/diagram", "/api/dia/load", "/api/dia/temptrains", "/api/admin/ai-trains", "/api/admin/diagram", "/api/admin/load", "/api/dispatch/ai-trains" })
            {
                if (!path.StartsWith("/api/dispatch"))
                    using (var ok = await (path.StartsWith("/api/admin") ? admin : dia).GetAsync(path)) need(ok.IsSuccessStatusCode, $"{path} が {(int)ok.StatusCode} を返す");
                using var ng = await none.GetAsync(path);
                need(ng.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"{path} が、権限のない要求に {(int)ng.StatusCode} を返す");
            }

            // 操作の直後に読むと、操作のあとの内容が返る
            for (var i = 0; i < 20; i++)
            {
                var on = i % 2 == 0;
                await dia.GetStringAsync("/api/dia/ai-trains");
                using (var r = await admin.PostAsJsonAsync("/api/admin/ai-trains/mode", new { on })) r.EnsureSuccessStatusCode();
                need((await dia.GetFromJsonAsync<JsonElement>("/api/dia/ai-trains")).GetProperty("enabled").GetBoolean() == on, $"自動運転列車を{(on ? "アリ" : "ナシ")}にした直後に、前の内容が返る");
                using (var r = await dia.PostAsJsonAsync("/api/dia/temptrains", new { id = "g1", action = on ? "apply" : "cancel" })) r.EnsureSuccessStatusCode();
                var groups = (await dia.GetFromJsonAsync<JsonElement>("/api/dia/temptrains")).GetProperty("groups");
                need(groups.GetArrayLength() == 1, "臨時列車の一覧に、承認していないグループが出る");
                need(groups[0].GetProperty("cancels").EnumerateArray().Any(c => c.GetProperty("number").GetString() == "1007A"), "臨時列車の一覧に、運休の列車が出ない");
                need(groups[0].GetProperty("applied").GetBoolean() == on, $"臨時列車を{(on ? "適用" : "取消")}した直後に、前の内容が返る");
                await dia.GetStringAsync("/api/dia/diagram");
                using (var r = await dia.PostAsJsonAsync("/api/dia/mode", new { dia = on })) r.EnsureSuccessStatusCode();
                need((await dia.GetFromJsonAsync<JsonElement>("/api/dia/diagram")).GetProperty("diaMode").GetBoolean() == on, $"ダイヤ運転モードを{(on ? "アリ" : "ナシ")}にした直後のダイヤグラムに、前の内容が返る");
            }

            // 負荷は5秒ごとに測る。操作がなくても、測ったらキャッシュが新しくなり、グラフが使う項目がある
            var load = await dia.GetFromJsonAsync<JsonElement>("/api/dia/load");
            var first = load.GetProperty("current").GetRawText();
            for (var i = 0; i < 60; i++)
            {
                load = await dia.GetFromJsonAsync<JsonElement>("/api/dia/load");
                if (load.GetProperty("current").GetRawText() != first) break;
                await Task.Delay(200);
            }
            need(load.GetProperty("history").GetArrayLength() > 0 && load.GetProperty("current").GetRawText() != first, "負荷を測っても、応答が前のまま");
            if (load.GetProperty("history").GetArrayLength() > 0)
                foreach (var name in new[] { "cpuPercent", "processMb", "machineAvailableMb", "broadcastAvgMs", "broadcastMaxMs" })
                    need(load.GetProperty("history")[0].TryGetProperty(name, out _), $"負荷の履歴に {name} がない");
        }
        finally
        {
            if (server != null)
            {
                if (!server.HasExited) server.Kill(true);
                await server.WaitForExitAsync();
                server.Dispose();
            }
            try { temp.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    private static void CopyDir(string from, string to)
    {
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)));
    }
}
