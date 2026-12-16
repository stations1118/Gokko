using System.Text;
using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// サンドボックスサーバー（新機能を本番に載せる前に試すサーバー）の画面の印と、admin.html からの切り替え。
/// 切り替えられるのは管理キーを持っている人だけ（役職「管理者」の合い札では通さない）。
/// </summary>
public static class SandboxEndpoints
{
    public sealed record SwitchRequest(string? Action, string? Name, int? Connected);

    /// <summary>
    /// サンドボックスのとき、すべての画面（.html）に帯のスクリプトを差し込む。UseStaticFiles より先に呼ぶ。
    /// 画面のファイルは変えないので、新しい画面を足しても帯が付く。本番では何もしない。
    /// </summary>
    public static void UseSandboxMark(this WebApplication app, ServerOptions options)
    {
        if (!options.Sandbox.Enabled) return;
        app.Logger.LogWarning("サンドボックスとして動いています（{Title}・{Build}）", options.Sandbox.Title, options.Sandbox.Build);

        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            // はじめての人の申請・紐づけは本番でする（サンドボックスの名簿は、切り替えのたびに本番から写し直すので残らない）
            if (HttpMethods.IsPost(ctx.Request.Method) && path.StartsWith("/api/auth/discord/apply", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                await ctx.Response.WriteAsJsonAsync(new { message = "ここはサンドボックスです。申請・紐づけは本番でしてください。本番で済んだ人は、次にサンドボックスに切り替えたときから入れます" });
                return;
            }

            if (HttpMethods.IsGet(ctx.Request.Method) && path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                && app.Environment.WebRootFileProvider.GetFileInfo(path) is { Exists: true } file)
            {
                string html;
                await using (var s = file.CreateReadStream())
                using (var r = new StreamReader(s, Encoding.UTF8))
                    html = await r.ReadToEndAsync();
                ctx.Response.Headers.CacheControl = "no-cache";
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync(AddMark(html));
                return;
            }

            await next(ctx);
        });
    }

    internal static string AddMark(string html)
    {
        const string script = "<script src=\"/sandbox.js\" defer></script>";
        var at = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return at >= 0 ? html.Insert(at, script) : html + script;
    }

    public static void MapSandboxEndpoints(this WebApplication app, ServerOptions options)
    {
        // 画面の帯とクライアントが読む（誰でも。アドレスは入れない）。本番は enabled = false
        app.MapGet("/api/sandbox", (SandboxSwitch sw) => Results.Ok(new
        {
            enabled = options.Sandbox.Enabled,
            title = options.Sandbox.Title,
            build = options.Sandbox.Build,
            secondsLeft = options.Sandbox.Enabled && sw.Read()?.EndsAt is { } end ? Math.Max(0, (int)(end - DateTimeOffset.UtcNow).TotalSeconds) : (int?)null
        }));

        var g = app.MapGroup("/api/admin/switch").AddEndpointFilter((ctx, next) => AdminEndpoints.RequireAdminKey(options, ctx, next));

        g.MapGet("", (SandboxSwitch sw, ConnectedClients connected) =>
        {
            var state = sw.Read();
            return Results.Ok(new
            {
                available = sw.Available && state != null,
                inSandbox = options.Sandbox.Enabled,
                title = options.Sandbox.Title,
                connected = connected.Count,
                connectedText = connected.Text(),
                state,
                otherUrl = options.Sandbox.Enabled ? options.Switch.MainUrl : options.Switch.SandboxUrl
            });
        });

        g.MapPost("", (SwitchRequest req, SandboxSwitch sw, ConnectedClients connected, IncidentManager incidents, ILoggerFactory loggers) =>
        {
            if (!sw.Available || sw.Read() is not { } state)
                return Results.Json(new { message = "このサーバーでは切り替えを使えません（VM 側の用意がありません）" }, statusCode: 503);
            if (state.Busy) return Results.Json(new { message = "いま切り替えています。終わるまで待ってください" }, statusCode: 409);

            var name = "";
            switch (req.Action)
            {
                case "sandbox":
                    if (options.Sandbox.Enabled) return Results.BadRequest(new { message = "先に本番に戻してください" });
                    if (state.Sandboxes.FirstOrDefault(b => b.Name == req.Name) is not { } box) return Results.BadRequest(new { message = "そのサンドボックスは載っていません" });
                    name = box.Name;
                    break;
                case "main":
                case "extend":
                    if (!options.Sandbox.Enabled) return Results.BadRequest(new { message = "いま動いているのは本番です" });
                    break;
                default:
                    return Results.BadRequest(new { message = "操作が違います" });
            }

            // 確認せずに人を切らない: 押した人が見た人数より増えていたら断って、今の人数を返す（画面が確かめ直す）
            var now = connected.Count;
            if (req.Action != "extend" && now > (req.Connected ?? 0))
                return Results.Json(new { message = $"いま {now}人（{connected.Text()}）がつながっています。確かめてからもう一度押してください", connected = now, connectedText = connected.Text() }, statusCode: 409);

            sw.Request(req.Action!, name, req.Connected ?? 0);
            var what = req.Action switch { "sandbox" => $"サンドボックス（{name}）に切り替え", "main" => "本番に戻す", _ => "サンドボックスの時間を1時間延長" };
            loggers.CreateLogger("Gokko.Server.Switch").LogWarning("切り替えの依頼: {What}（接続中 {Count}人）", what, now);
            incidents.Note($"切り替えの依頼: {what}（接続中 {now}人）");
            return Results.Ok(new { ok = true });
        });
    }
}
