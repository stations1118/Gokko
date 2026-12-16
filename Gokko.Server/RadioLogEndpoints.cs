using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 列車無線の交信の記録（radio-log.html）。ログインした乗務員なら誰でも聞ける（録っているのは、モニターでも聞ける共通通話・一斉通告だけ）。
/// ヘッダー X-Crew-Token にログインの合い札（乗務タブレットと同じログイン）。
/// ゴミ箱: 入れるのは設定 RadioLog:TrashRoles の役職の人（空ならログインした人なら誰でも）。ゴミ箱を見る・聞く・戻す・完全に消すのは役職「管理者」だけ。
/// </summary>
public static class RadioLogEndpoints
{
    private const string CrewIdKey = "RadioLogCrewId";

    /// <summary>交信の記録を止めていて、一覧も見せないときは、画面・API（道に radio-log を含むもの）を、無いものとして返す。静的ファイルより前に置く。</summary>
    public static void UseRadioLogSwitch(this WebApplication app, RadioLogOptions options)
    {
        if (options.Enabled || options.ListOnly) return;
        app.Use((ctx, next) =>
        {
            if (ctx.Request.Path.Value?.Contains("radio-log", StringComparison.OrdinalIgnoreCase) != true) return next(ctx);
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });
    }

    public static void MapRadioLogEndpoints(this WebApplication app, RadioLogOptions options)
    {
        var log = app.MapGroup("/api/radio-log").AddEndpointFilter(async (ctx, next) =>
        {
            var crew = ctx.HttpContext.RequestServices.GetRequiredService<CrewRoster>();
            if (crew.CrewIdOf(ctx.HttpContext.Request) is not { } id)
                return Results.Json(new { message = "ログインが切れました。ログインし直してください" }, statusCode: 401);
            ctx.HttpContext.Items[CrewIdKey] = id;
            return await next(ctx);
        });

        // 止めている間は一覧だけ。音声・当時の在線・ゴミ箱の口は作らない。話した人や発話ごとの中身も返さない
        if (!options.Enabled)
        {
            if (!options.ListOnly) return;
            log.MapGet("/days", (RadioRecorder rec) => new { days = rec.Days(), enabled = false, listOnly = true });
            log.MapGet("/list", (string? date, RadioRecorder rec) =>
                date != null && RadioRecorder.IsDate(date)
                    ? Results.Ok(rec.List(date).Select(e => new { e.Date, e.StartUtc, e.Start, e.GameStart, e.Kind, e.Dispatcher, e.DispatcherName, e.Train, e.Trains, e.DurationMs }))
                    : Results.BadRequest(new { message = "日付が正しくありません" }));
            return;
        }

        static string IdOf(HttpContext http) => (string)http.Items[CrewIdKey]!;
        static bool CanTrash(HttpContext http, CrewRoster crew, RadioRecorder rec) =>
            rec.Options.TrashRoles is not { Length: > 0 } roles || roles.Any(r => crew.HasRole(IdOf(http), r));
        static bool IsAdmin(HttpContext http, CrewRoster crew) => crew.HasRole(IdOf(http), CrewRoster.AdminRole);

        // 日ごとの件数と、記録の容量（ゴミ箱の分も含む）。ゴミ箱に入れられるか・ゴミ箱を見られるか
        log.MapGet("/days", (HttpContext http, RadioRecorder rec, CrewRoster crew) => new
        {
            days = rec.Days(),
            usedBytes = rec.UsedBytes(),
            maxBytes = (long)rec.Options.MaxMegabytes * 1024 * 1024,
            keepDays = rec.Options.KeepDays,
            enabled = rec.Options.Enabled,
            listOnly = false,
            lowDisk = rec.LowDisk,
            canTrash = CanTrash(http, crew, rec),
            admin = IsAdmin(http, crew),
            trashCount = IsAdmin(http, crew) ? rec.TrashCount() : 0,
            trashHumanHours = rec.Options.TrashHumanHours,
            trashAutoHours = rec.Options.TrashAutoHours
        });

        // その日の交信（目録）
        log.MapGet("/list", (string? date, RadioRecorder rec) =>
            date != null && RadioRecorder.IsDate(date) ? Results.Ok(rec.List(date)) : Results.BadRequest(new { message = "日付が正しくありません" }));

        // 交信の音声（Opus のパケットの並び。形は RadioRecorder を参照）
        log.MapGet("/{date}/{id}/audio", (string date, string id, RadioRecorder rec) =>
            rec.FileOf(date, id, ".rlog") is { } path ? Results.File(path, "application/octet-stream") : Results.NotFound());

        // 当時の在線の写し（[{ ms, s: /api/tid/state と同じ形（出発順序の表なし） }]。gzip のまま渡し、ブラウザに展開させる）
        log.MapGet("/{date}/{id}/tid", (string date, string id, RadioRecorder rec, HttpContext http) => Tid(rec.FileOf(date, id, ".tid.json.gz"), http));

        // ゴミ箱に入れる（一覧から外す。管理者は戻せる）
        log.MapPost("/{date}/{id}/trash", (string date, string id, HttpContext http, RadioRecorder rec, CrewRoster crew) =>
        {
            if (!CanTrash(http, crew, rec))
                return Results.Json(new { message = $"ゴミ箱に入れられるのは、役職「{string.Join("」「", rec.Options.TrashRoles)}」の人だけです" }, statusCode: 403);
            var me = IdOf(http);
            return rec.Trash(date, id, me, crew.InfoOf(me)?.Name ?? "") is { } error ? Results.BadRequest(new { message = error }) : Results.Ok(new { ok = true });
        });

        // ---- ゴミ箱の中（管理者だけ） ----
        var trash = log.MapGroup("/trash").AddEndpointFilter(async (ctx, next) =>
        {
            var crew = ctx.HttpContext.RequestServices.GetRequiredService<CrewRoster>();
            if (!IsAdmin(ctx.HttpContext, crew))
                return Results.Json(new { message = "ゴミ箱は、役職「管理者」の人だけが開けます" }, statusCode: 403);
            return await next(ctx);
        });
        trash.MapGet("", (RadioRecorder rec) => rec.TrashList());
        trash.MapGet("/{date}/{id}/audio", (string date, string id, RadioRecorder rec) =>
            rec.FileOf(date, id, ".rlog", true) is { } path ? Results.File(path, "application/octet-stream") : Results.NotFound());
        trash.MapGet("/{date}/{id}/tid", (string date, string id, RadioRecorder rec, HttpContext http) => Tid(rec.FileOf(date, id, ".tid.json.gz", true), http));
        trash.MapPost("/{date}/{id}/restore", (string date, string id, RadioRecorder rec) =>
            rec.Restore(date, id) is { } error ? Results.BadRequest(new { message = error }) : Results.Ok(new { ok = true }));
        trash.MapDelete("/{date}/{id}", (string date, string id, RadioRecorder rec) =>
            rec.Purge(date, id) is { } error ? Results.BadRequest(new { message = error }) : Results.Ok(new { ok = true }));
    }

    private static IResult Tid(string? path, HttpContext http)
    {
        if (path == null) return Results.NotFound();
        http.Response.Headers.ContentEncoding = "gzip";
        return Results.File(path, "application/json");
    }
}
