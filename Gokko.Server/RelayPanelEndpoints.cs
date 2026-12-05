using System.Text;
using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>信号制御盤（relaypanel.html）の窓口。ログインした人は誰でも、てこ・ボタンを扱える。鍵は「信号扱い」の役職の人だけ。</summary>
public static class RelayPanelEndpoints
{
    public sealed record RelayOp(string? Op, string? Id, string? Dir);

    public static void MapRelayPanelEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/api/relay");

        // 盤を選ぶ画面の駅の一覧（連動装置のある駅を路線の順に。盤のデータがまだない駅は ready = false で「準備中」）
        g.MapGet("/stations", (RailData rail, GameData data, RelayPanels panels) =>
        {
            var ids = rail.Routes.Values.Select(r => r.StationId).Where(s => s != "").ToHashSet();
            var order = data.Line.StationIds.Where(ids.Contains).ToList();
            order.AddRange(ids.Except(order).Order());
            return Results.Ok(order.Select(id => new
            {
                id,
                name = panels.Get(id)?.Data.Name is { Length: > 0 } n ? n : data.Line.StationName(id),
                ready = panels.Get(id) is { Data.Screen: "" or "denshirendo" },
                screen = panels.Get(id)?.Data.Screen ?? "",   // "denshirendo" = 電子連動装置の駅（選ぶ画面は denshirendo.html を開く）
            }));
        });

        // 駅のデータ（絵の位置と連動のデータ）
        g.MapGet("/{st}/station", (string st, RelayPanels panels) =>
            panels.Get(st) is { } s ? Results.Text(s.DataJson, "application/json", Encoding.UTF8) : Results.NotFound(new { message = $"駅 {st} の盤はありません" }));

        // 盤の状態を1回だけ（試験・調べ用。中身は /events と同じ形）
        g.MapGet("/{st}/state", (string st, RelayPanels panels) =>
            panels.Get(st) is { } s ? Results.Text(s.Read(s.CurrentSeq).Json, "application/json", Encoding.UTF8) : Results.NotFound(new { message = $"駅 {st} の盤はありません" }));

        // 盤の状態を、変わるたびに送る（Server-Sent Events）。出来事（てこ・ボタン・鍵・転換・接近）は、音を鳴らすのに使う
        g.MapGet("/{st}/events", async (string st, HttpContext ctx, RelayPanels panels) =>
        {
            if (panels.Get(st) is not { } s) { ctx.Response.StatusCode = 404; return; }
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            var ct = ctx.RequestAborted;
            long seq = s.CurrentSeq, sent = -1;
            s.AddViewer();   // 見ている人がいる間だけ、盤が状態の JSON を作る
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var changed = s.Changed;
                    var (version, lastSeq, json) = s.Read(seq);
                    if (version != sent)
                    {
                        await ctx.Response.WriteAsync("data: " + json + "\n\n", ct);
                        sent = version;
                        seq = lastSeq;
                    }
                    else await ctx.Response.WriteAsync(": ping\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                    await Task.WhenAny(changed, Task.Delay(15000, ct));
                }
            }
            catch (OperationCanceledException) { }
            finally { s.RemoveViewer(); }
        });

        // 何駅かの盤の状態を、1本でまとめて送る（人間卒業モードの画面。区間の駅が多いので、駅ごとにつなぐとブラウザの同時接続の数を超える）。
        // ?st=TH76,TH75,… 。1件ずつ {"st":"駅ID","d":/events と同じ中身} で送る
        g.MapGet("/events", async (string? st, HttpContext ctx, RelayPanels panels) =>
        {
            var list = (st ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(id => panels.Get(id)).OfType<RelayStation>().DistinctBy(s => s.Data.Id).ToList();
            if (list.Count == 0) { ctx.Response.StatusCode = 404; return; }
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            var ct = ctx.RequestAborted;
            var seq = list.Select(s => s.CurrentSeq).ToArray();
            var sent = list.Select(_ => -1L).ToArray();
            foreach (var s in list) s.AddViewer();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var changed = list.Select(s => s.Changed).ToList();
                    var any = false;
                    for (var i = 0; i < list.Count; i++)
                    {
                        var (version, lastSeq, json) = list[i].Read(seq[i]);
                        if (version == sent[i]) continue;
                        await ctx.Response.WriteAsync("data: {\"st\":" + System.Text.Json.JsonSerializer.Serialize(list[i].Data.Id) + ",\"d\":" + json + "}\n\n", ct);
                        sent[i] = version;
                        seq[i] = lastSeq;
                        any = true;
                    }
                    if (!any) await ctx.Response.WriteAsync(": ping\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                    await Task.WhenAny(Task.WhenAny(changed), Task.Delay(15000, ct));
                }
            }
            catch (OperationCanceledException) { }
            finally { foreach (var s in list) s.RemoveViewer(); }
        });

        // 操作。鍵は、ヘッダー X-Crew-Token（社員番号でログインした合い札）の人に役職があるときだけ
        g.MapPost("/{st}/op", (string st, RelayOp req, HttpRequest http, RelayPanels panels, CrewRoster crew, IConfiguration config) =>
        {
            if (panels.Get(st) is not { } s) return Results.NotFound(new { ok = false, message = $"駅 {st} の盤はありません" });
            var crewId = crew.CrewIdOf(http);
            var keyAllowed = crewId != null && crew.HasRole(crewId, CrewRoster.RelayKeyRole);
            // 盤はログインした人だけが扱える（URL を直接開いた人が勝手に触らないように）。鍵は、さらに「信号扱い」の役職が要る
            if (crewId == null) return Results.Ok(new { ok = false, message = "盤を扱うには、社員番号でログインしてください" });
            // 試験用の在線置き（?test=1 の画面から送る）は、試験を許したサーバーか、管理キーを付けたときだけ
            if (req.Op == "occ" && !TestOccAllowed(http, config))
                return Results.Ok(new { ok = false, message = "試験用の在線置きは、サーバーの設定（Gokko:RelayPanelTestOcc）で許したときだけ使えます" });
            var error = s.Operate(req.Op ?? "", req.Id ?? "", req.Dir, keyAllowed, crewId);
            return Results.Ok(new { ok = error == null, message = error });
        });
    }

    /// <summary>
    /// 試験用の在線置きを許すか。設定 Gokko:RelayPanelTestOcc が true（試験のサーバー。環境変数なら Gokko__RelayPanelTestOcc=true）か、
    /// ヘッダー X-Admin-Key が管理キーと同じとき。本番では設定しないので、ログインしただけの人は在線を置けない。
    /// </summary>
    private static bool TestOccAllowed(HttpRequest http, IConfiguration config)
    {
        if (config.GetValue<bool>("Gokko:RelayPanelTestOcc")) return true;
        var adminKey = config["Gokko:AdminKey"];
        var given = http.Headers["X-Admin-Key"].ToString();
        return !string.IsNullOrEmpty(adminKey) && given.Length > 0
            && ServerOptions.SameSecret(given, adminKey);
    }
}
