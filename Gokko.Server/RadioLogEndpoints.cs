using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 列車無線の交信の記録（radio-log.html）。ログインした乗務員なら誰でも聞ける（録っているのは、モニターでも聞ける共通通話・一斉通告だけ）。
/// ヘッダー X-Crew-Token にログインの合い札（乗務タブレットと同じログイン）。
/// </summary>
public static class RadioLogEndpoints
{
    public static void MapRadioLogEndpoints(this WebApplication app)
    {
        var log = app.MapGroup("/api/radio-log").AddEndpointFilter(async (ctx, next) =>
        {
            var crew = ctx.HttpContext.RequestServices.GetRequiredService<CrewRoster>();
            if (crew.UserOfToken(ctx.HttpContext.Request.Headers["X-Crew-Token"].ToString()) is null)
                return Results.Json(new { message = "ログインが切れました。社員番号とパスワードでログインし直してください" }, statusCode: 401);
            return await next(ctx);
        });

        // 日ごとの件数と、記録の容量
        log.MapGet("/days", (RadioRecorder rec) => new
        {
            days = rec.Days(),
            usedBytes = rec.UsedBytes(),
            maxBytes = (long)rec.Options.MaxMegabytes * 1024 * 1024,
            keepDays = rec.Options.KeepDays,
            enabled = rec.Options.Enabled,
            lowDisk = rec.LowDisk
        });

        // その日の交信（目録）
        log.MapGet("/list", (string? date, RadioRecorder rec) =>
            date != null && RadioRecorder.IsDate(date) ? Results.Ok(rec.List(date)) : Results.BadRequest(new { message = "日付が正しくありません" }));

        // 交信の音声（Opus のパケットの並び。形は RadioRecorder を参照）
        log.MapGet("/{date}/{id}/audio", (string date, string id, RadioRecorder rec) =>
            rec.FileOf(date, id, ".rlog") is { } path ? Results.File(path, "application/octet-stream") : Results.NotFound());

        // 当時の在線の写し（[{ ms, s: /api/tid/state と同じ形（出発順序の表なし） }]。gzip のまま渡し、ブラウザに展開させる）
        log.MapGet("/{date}/{id}/tid", (string date, string id, RadioRecorder rec, HttpContext http) =>
        {
            if (rec.FileOf(date, id, ".tid.json.gz") is not { } path) return Results.NotFound();
            http.Response.Headers.ContentEncoding = "gzip";
            return Results.File(path, "application/json");
        });
    }
}
