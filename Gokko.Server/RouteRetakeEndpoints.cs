using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 進路の取り直し（司令用管理画面）: 自動進路構成が取った場内・出発の進路を取り消し、自動進路構成に今の指示で取り直させる（RouteEngine.Retake.cs）。
/// 列車が接近しているときは needConfirm を返す。画面で「通告は完了したか？」を確かめ、はいなら confirmed を付けて送り直す。
/// </summary>
public static class RouteRetakeEndpoints
{
    /// <param name="Train">列番。</param>
    /// <param name="Station">駅ID。</param>
    /// <param name="Kind">"arrive"（場内）・"depart"（出発）・"both"（両方。省くと両方）。</param>
    /// <param name="Confirmed">列車が接近していても取り消す（司令員が通告を済ませた）。</param>
    public sealed record RetakeRequest(string? Train, string? Station, string? Kind, bool Confirmed);

    /// <summary>司令用管理画面・管理画面・司令員の画面のグループ（認証はグループのもの）に足す。</summary>
    public static void MapRouteRetake(this RouteGroupBuilder g)
    {
        g.MapGet("/route/retake", (RouteEngine engine) => Results.Ok(engine.RetakeView()));

        g.MapPost("/route/retake", (RetakeRequest req, RouteEngine engine, IncidentManager incidents) =>
        {
            var r = engine.Retake(req.Train ?? "", req.Station ?? "", req.Kind ?? "both", req.Confirmed);
            if (r.Ok) incidents.Note($"{InstructionSource.Dispatcher.Label}: {r.Message}");
            return Results.Ok(new { ok = r.Ok, needConfirm = r.NeedConfirm, message = r.Message });
        });
    }
}
