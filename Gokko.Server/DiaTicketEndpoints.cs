using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 運転通告券（D4）の窓口。タブレット（tablet.html。クライアントのタブレットの窓も同じ）が、その乗務員の列車あての通告を読み、［受領］を送る。
/// 司令用管理画面・管理画面は、受領を <c>/dia-notice-receipts</c> で確かめる（<see cref="MapDiaTicketReceipts"/>）。
/// </summary>
public static class DiaTicketEndpoints
{
    public sealed record TicketReceiveRequest(string? Train);

    public static void MapDiaTicketEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/api/tid/notices");

        // その人（X-Crew-Token）の列車と、タブレットに出している列車（train）あての運転通告券（新しい順）。
        // ログインしていなければ train の列車のものだけ（見るだけ。受領はできない）
        g.MapGet("", (HttpRequest http, string? train, CrewRoster crew, DiaTickets tickets) =>
        {
            var token = http.CrewToken();
            var id = crew.UserOfToken(token);
            if (token.Length > 0 && id == null) return Results.Json(new { message = "ログインが切れました。もう一度ログインしてください", logout = true }, statusCode: 401);
            var trains = tickets.TrainsOf(id, train);
            var mine = id == null ? new() : tickets.ReceiptsOf(id);
            return Results.Ok(new
            {
                canReceive = id != null,
                trains = trains.OrderBy(x => x, StringComparer.Ordinal),
                tickets = tickets.TicketsFor(trains).Select(n => DiaTickets.TicketView(n, mine.GetValueOrDefault(n.Number)))
            });
        });

        // ［受領］: だれが・いつ受け取ったかを残す（2度押しても最初のまま）
        g.MapPost("/{number}/receive", (HttpRequest http, string number, TicketReceiveRequest? req, CrewRoster crew, DiaTickets tickets) =>
        {
            if (crew.CrewIdOf(http) is not { } id) return CrewAuth.LoginRequired();
            crew.CrewActive(id);
            var (r, error) = tickets.Receive(number.Trim(), id, req?.Train);
            return r == null ? Results.BadRequest(new { message = error })
                : Results.Ok(new { ok = true, receipt = new { gameTime = r.GameTime.Length >= 5 ? r.GameTime[..5] : r.GameTime, at = r.Utc } });
        });
    }

    /// <summary>司令用管理画面・管理画面・司令員の画面のグループに、運転通告券の受領の一覧（day。省くと今の運転日）を足す。</summary>
    public static void MapDiaTicketReceipts(this RouteGroupBuilder g) =>
        g.MapGet("/dia-notice-receipts", (string? day, DiaTickets tickets) => Results.Ok(tickets.ReceiptView(day)));
}
