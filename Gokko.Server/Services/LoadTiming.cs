using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Services;

/// <summary>
/// ハブの呼び出し（在線の報告・音声など）1回ごとの時間を、種類ごとに ServerLoad へ記録する（どこが重いかを見るため）。
/// </summary>
public sealed class HubTiming(ServerLoad load) : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext ctx, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await next(ctx);
        }
        finally
        {
            load.RecordWork($"{ctx.Hub.GetType().Name}.{ctx.HubMethodName}", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}

public static class LoadTimingExtensions
{
    /// <summary>
    /// 操作（GET・HEAD 以外）なら、キャッシュしている応答を clear で捨てる（◆をずらしたのが、次に読んだときにすぐ見えるように）。
    /// 応答を送り始める直前に捨てる: 送ったあとだと、操作した画面がすぐ読み直したときに、操作の前の応答が返ることがある。
    /// 応答を送り始めたあとの変更や、処理が例外で終わったときのために、最後にもう一度捨てる。
    /// </summary>
    public static async Task ClearCachesOnOperation(HttpContext ctx, RequestDelegate next, Action clear)
    {
        if (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
        {
            await next(ctx);
            return;
        }

        ctx.Response.OnStarting(() =>
        {
            clear();
            return Task.CompletedTask;
        });
        try { await next(ctx); }
        finally { clear(); }
    }

    /// <summary>
    /// 画面の API（HTTP）1回ごとの時間を、道筋（"GET /api/diaview/diagram" など）ごとに ServerLoad へ記録する。
    /// つなぎっぱなしのもの（ハブの WebSocket・信号制御盤の text/event-stream）は、待っている時間が長いだけなので数えない。
    /// 静的ファイルは "GET (ファイル)" にまとめる。
    /// </summary>
    public static void UseLoadTiming(this WebApplication app, ServerLoad load, ResponseCache cache)
    {
        app.Use(async (ctx, next) =>
        {
            var started = Stopwatch.GetTimestamp();
            await ClearCachesOnOperation(ctx, next, () =>
            {
                // 作り置き（RouteEngine.View）を先に捨てる。逆の順だと、間に来た要求が古い作り置きから作った応答を、キャッシュに入れ直す
                ctx.RequestServices.GetRequiredService<RouteEngine>().ClearViews();
                cache.Clear();
            });

            if (ctx.WebSockets.IsWebSocketRequest) return;
            if (ctx.Response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true) return;
            var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            if (route != null && !route.StartsWith('/')) route = "/" + route;
            load.RecordWork($"{ctx.Request.Method} {route ?? "(ファイル)"}", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        });
    }
}
