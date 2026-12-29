using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>特発臨（司令用管理画面の「特発臨」の欄）の窓口。ダイヤグラムの操作と同じ入口（/api/dia・/api/admin・/api/dispatch）に置く。</summary>
public static class TokuhatsuRinjiEndpoints
{
    public sealed record CancelRequest(string? Number);
    public sealed record CarsRequest(string? Number, string? Text);

    public static void MapTokuhatsuRinji(RouteGroupBuilder g)
    {
        // 立てられる列車（駅の番線にいる列車）・立てた特発臨・行先にできる駅・種別
        g.MapGet("/rinji", (TokuhatsuRinji rinji, RailData rail, CarAssign cars) => Results.Ok(new
        {
            candidates = rinji.Candidates(),
            list = rinji.View(),
            // 編成を変えられる特発臨の、今の編成（unyo があれば、元の運行の編成）
            formations = rinji.Numbers().Select(n => (Number: n, Source: cars.RinjiSource(n, rinji.SourceUnyo(n)))).Where(x => x.Source != null)
                .Select(x => new { number = x.Number, rinji = x.Source!.Value.Rinji, unyo = x.Source.Value.Unyo, nagano = x.Source.Value.Nagano, parts = x.Source.Value.Parts }),
            depots = rinji.DepotView(), // 出庫できる車庫
            shunts = rinji.ShuntView(), // 駅ごとの構内入換
            types = TokuhatsuRinji.Types,
            stations = rail.ControlStations.Select(s => new { id = s.Id, name = s.Name, zone = rail.Line.ZoneOfStation(s.Id) })
        }));

        // スジの案（標準運転時分で時刻を引く）
        g.MapPost("/rinji/draft", (TokuhatsuRinji.Request req, TokuhatsuRinji rinji) =>
        {
            var (plan, error) = rinji.Draft(req);
            return error != null ? Results.BadRequest(new { message = error }) : Results.Ok(plan);
        });

        // 立てる
        g.MapPost("/rinji", (TokuhatsuRinji.Request req, TokuhatsuRinji rinji) =>
            rinji.Create(req) is { } error ? Results.BadRequest(new { message = error }) : Results.Ok(new { ok = true }));

        // 編成を変える: 出庫の特発臨は充てた編成、元の列車から立てた特発臨は元の運行の編成（ほかの運行は、車両部だけが変えられる）
        g.MapPost("/rinji/cars", (CarsRequest req, TokuhatsuRinji rinji, CarAssign cars, IncidentManager incidents) =>
        {
            void Apply(string number, List<string> sets) { rinji.ChangeSets(number, sets); cars.SyncRinji(rinji.DepotCars()); }
            var (changed, error) = cars.SetRinjiCars(req.Number, req.Text, rinji.SourceUnyo(req.Number), Apply);
            if (error != null) return Results.BadRequest(new { message = error });
            incidents.Note($"車両の割り当て（司令）: {changed} を {req.Text!.Trim()} にする（特発臨 {RailData.NormalizeTrain(req.Number)}）");
            return Results.Ok(new { ok = true });
        });

        // 取り消す
        g.MapPost("/rinji/cancel", (CancelRequest req, TokuhatsuRinji rinji) =>
            rinji.Cancel(req.Number) is { } error ? Results.BadRequest(new { message = error }) : Results.Ok(new { ok = true }));
    }
}
