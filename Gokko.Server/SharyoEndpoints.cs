using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 車両部の画面（sharyo.html）の窓口（/api/sharyo）。ヘッダー X-Crew-Token にログインの合い札（乗務タブレットと同じログイン）で、役職「車両部」の人だけ。
/// 車両の変更（手で決める・修繕・休車・検査・回送・次の日の計画）は、すべてここから。司令用管理画面は見るだけ。
/// </summary>
public static class SharyoEndpoints
{
    public sealed record EarlyRequest(string? Set, string? Kind);
    public sealed record TrialRequest(string? Set, string? Unyo);
    public sealed record BookRequest(string? Set, int Day, string? Unyo); // 試運転の予約（Day は何日目か）
    public sealed record NoticeRequest(string? Date); // 通知の発行日（yyyy-MM-dd）
    public sealed record RinjiRequest(string? Number, string? Text); // 出庫の特発臨に充てる編成
    public sealed record PlanRequest(string? Unyo, string? Text);
    public sealed record WeekRequest(int Day, string? Set, string? Unyo, bool Remove);

    public static void MapSharyoEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/api/sharyo").AddEndpointFilter(async (ctx, next) =>
        {
            var crew = ctx.HttpContext.RequestServices.GetRequiredService<CrewRoster>();
            var token = ctx.HttpContext.Request.CrewToken();
            if (crew.UserOfToken(token) is not { } id) return CrewAuth.LoginExpired(token);
            if (!crew.HasRole(id, CrewRoster.RollingStockRole))
                return Results.Json(new { message = $"役職「{CrewRoster.RollingStockRole}」の人だけが使えます" }, statusCode: 403);
            return await next(ctx);
        });

        string Who(HttpContext ctx, CrewRoster crew) { var id = crew.CrewIdOf(ctx.Request)!; return $"車両部 {crew.InfoOf(id)?.Name ?? id}"; }

        g.MapGet("/me", (HttpContext ctx, CrewRoster crew) =>
        {
            var id = crew.CrewIdOf(ctx.Request)!;
            return Results.Ok(new { id, name = crew.InfoOf(id)?.Name ?? "" });
        });
        g.MapGet("/cars", (CarAssign cars) => Results.Ok(AdminEndpoints.CarsView(cars)));
        g.MapGet("/tomorrow", (CarAssign cars) => Results.Ok(new
        {
            rows = cars.Tomorrow().Select(r => new { unyo = r.Unyo, from = r.From, carry = r.Carry, canPlan = r.CanPlan, plan = r.Plan, why = r.Why, week = r.Week })
        }));
        // 今日の差し替え（text が空なら元に戻す）。次の日は、手で決めた車両から輪のとおりにつなぐ
        g.MapPost("/cars", (HttpContext ctx, AdminEndpoints.CarManualRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.SetManual(req.Unyo, req.Text) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note(string.IsNullOrWhiteSpace(req.Text) ? $"車両の割り当て（{Who(ctx, crew)}）: 運行{req.Unyo} を元に戻す" : $"車両の割り当て（{Who(ctx, crew)}）: 運行{req.Unyo} を {req.Text.Trim()} にする");
            return Results.Ok(new { ok = true });
        });
        // 出庫の特発臨に充てた編成を変える（両数は同じ）
        g.MapPost("/cars/rinji", (HttpContext ctx, RinjiRequest req, CarAssign cars, TokuhatsuRinji rinji, CrewRoster crew, IncidentManager incidents) =>
        {
            void Apply(string number, List<string> sets) { rinji.ChangeSets(number, sets); cars.SyncRinji(rinji.DepotCars()); }
            if (cars.SetRinji(req.Number, req.Text, Apply) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note($"車両の割り当て（{Who(ctx, crew)}）: 特発臨 {req.Number} を {req.Text!.Trim()} にする");
            return Results.Ok(new { ok = true });
        });
        // 検査の回送の運休（発車したあとでもよい）。編成は送り込み待ち・返却待ちに戻る
        g.MapPost("/cars/ferry/cancel", (HttpContext ctx, AdminEndpoints.CarManualRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.CancelFerry(req.Unyo) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note($"車両の割り当て（{Who(ctx, crew)}）: 回送の運行{req.Unyo} を運休");
            return Results.Ok(new { ok = true });
        });
        // 修繕（車両故障など）: その編成を days 日のあいだ車庫から出さない（0 で取り消し）
        g.MapPost("/cars/repair", (HttpContext ctx, AdminEndpoints.CarRepairRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.SetRepair(req.Set, req.Days) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note(req.Days > 0 ? $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} を修繕（{req.Days}日）" : $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の修繕を取り消す");
            return Results.Ok(new { ok = true });
        });
        // 休車（days は次の日からの日数。0 なら切り上げ・取り消し）。休車明けは試運転が済むまで運用に入れない
        g.MapPost("/cars/rest", (HttpContext ctx, AdminEndpoints.CarRepairRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.SetRest(req.Set, req.Days) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note(req.Days > 0 ? $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} を休車（{req.Days}日）" : $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の休車を終える");
            return Results.Ok(new { ok = true });
        });
        // 検査を早める（kind が空なら取り消す）。次にその編成が車庫で夜を越すときに入場する
        g.MapPost("/cars/early", (HttpContext ctx, EarlyRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.SetEarly(req.Set, req.Kind) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note(string.IsNullOrWhiteSpace(req.Kind) ? $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の検査を早めるのを取り消す" : $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の{req.Kind}を早める");
            return Results.Ok(new { ok = true });
        });
        // 修繕明け・重検明け・全検明けの編成を、今日の試運転の運行に充当する（unyo が空なら試運転待ちに戻す。線区の外で検査した編成は unyo が「試運転」）
        g.MapPost("/cars/trial", (HttpContext ctx, TrialRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.SetTrial(req.Set, req.Unyo) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note(string.IsNullOrWhiteSpace(req.Unyo) ? $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の試運転の充当を取り消す" : req.Unyo.Trim() == "試運転" ? $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} を検車区の試運転で返却待ちにする" : $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} を試運転（運行{req.Unyo}）に充当");
            return Results.Ok(new { ok = true });
        });
        // 江ノ原の試運転の予約・変更（unyo が空なら取り消す）。day は何日目か
        g.MapPost("/cars/trial/book", (HttpContext ctx, BookRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.BookTrial(req.Set, req.Day, req.Unyo) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note(string.IsNullOrWhiteSpace(req.Unyo) ? $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の試運転の予約を取り消す" : $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の試運転を予約（{req.Day}日目 運行{req.Unyo}）");
            return Results.Ok(new { ok = true });
        });
        // 検査の回送の予約・変更（unyo が空なら取り消す）。day は何日目か
        g.MapPost("/cars/ferry/book", (HttpContext ctx, BookRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.BookFerry(req.Set, req.Day, req.Unyo) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note(string.IsNullOrWhiteSpace(req.Unyo) ? $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の回送の予約を取り消す" : $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の回送を予約（{req.Day}日目 運行{req.Unyo}）");
            return Results.Ok(new { ok = true });
        });
        // 重要部・全般検査の回送に編成を充てる（unyo が空なら取り消す）
        g.MapPost("/cars/ferry", (HttpContext ctx, TrialRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.SetFerry(req.Set, req.Unyo) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note(string.IsNullOrWhiteSpace(req.Unyo) ? $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の回送の充当を取り消す" : $"車両の割り当て（{Who(ctx, crew)}）: {req.Set} を回送（運行{req.Unyo}）に充当");
            return Results.Ok(new { ok = true });
        });
        // 修繕明け・重検明け・全検明けの試運転の承認（車両部だけ。承認すると運用に戻る）
        g.MapPost("/cars/approve", (HttpContext ctx, TrialRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.ApproveTrial(req.Set) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note($"車両の割り当て（{Who(ctx, crew)}）: {req.Set} の試運転を承認");
            return Results.Ok(new { ok = true });
        });
        // 通知の号: 見るだけ（GET）と、保存するときに使う（POST）
        static IResult Notice(int? no) => no is { } n ? Results.Ok(new { no = n }) : Results.BadRequest(new { message = "発行日を入れてください" });
        g.MapGet("/notice", (string? date, NoticeNumbers numbers) => Notice(numbers.Next(date, false)));
        g.MapPost("/notice", (NoticeRequest req, NoticeNumbers numbers) => Notice(numbers.Next(req.Date, true)));
        g.MapGet("/depots", (CarAssign cars) => Results.Ok(cars.DepotFleet()));
        // 次の日の計画（text が空なら取り消す）
        g.MapPost("/cars/plan", (HttpContext ctx, PlanRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.SetPlan(req.Unyo, req.Text) is { } err) return Results.BadRequest(new { message = err });
            incidents.Note(string.IsNullOrWhiteSpace(req.Text) ? $"車両の割り当て（{Who(ctx, crew)}）: 運行{req.Unyo} の次の日の計画を取り消す" : $"車両の割り当て（{Who(ctx, crew)}）: 運行{req.Unyo} の次の日を {req.Text.Trim()} にする");
            return Results.Ok(new { ok = true });
        });
        // 週予定（編成ごとの7日分の運行番号の見込みと、入場・出場の予定）と、日ごとの差し替え
        g.MapGet("/week", (CarAssign cars) => Results.Ok(cars.Week()));
        g.MapPost("/week", (HttpContext ctx, WeekRequest req, CarAssign cars, CrewRoster crew, IncidentManager incidents) =>
        {
            if (cars.SetWeek(req.Day, req.Set, req.Unyo, req.Remove, Who(ctx, crew)) is { } err) return Results.BadRequest(new { message = err });
            var what = req.Remove ? " の差し替えを取り消す" : string.IsNullOrWhiteSpace(req.Unyo) ? " を予備に回す" : $" を運行{req.Unyo.Trim()} に充てる";
            incidents.Note($"車両の割り当て（{Who(ctx, crew)}）: 週予定 {cars.DateAfter(req.Day)}の {req.Set?.Trim()}{what}");
            return Results.Ok(new { ok = true });
        });
        g.MapGet("/boxes", (RailData rail, TempTrains temp, CarAssign cars, TokuhatsuRinji rinji) => Results.Ok(Boxes(rail, temp, cars, rinji)));
    }

    /// <summary>"HH:mm(:ss)" → 分（3時より前は翌日として 24時を足す）。</summary>
    private static int? Minutes(string? t)
    {
        if (string.IsNullOrEmpty(t) || t.Length < 5 || !int.TryParse(t[..2], out var h) || !int.TryParse(t.AsSpan(3, 2), out var m)) return null;
        var v = h * 60 + m;
        return h < 3 ? v + 1440 : v;
    }

    /// <summary>箱ダイヤの1本（連結中は、相手の運行の列車も入れる）。</summary>
    private sealed record BoxTrain(string Number, string Type, string Label, string From, string FromName, string Dep, int? DepTrack,
        string To, string ToName, string Arr, int? ArrTrack, string Dest, bool Trial, bool Rinji, bool Temp)
    {
        /// <summary>連結して、相手の運行の列車として走っている（相手の運行番号）。</summary>
        public string? CoupledTo { get; init; }
        /// <summary>この列車に、ほかの運行の車両が連結している（相手の運行番号）。</summary>
        public List<string> With { get; } = [];
    }

    /// <summary>
    /// 箱ダイヤ（運行番号ごとの列車の並び）: 列車ごとに、始発駅と終点（列の駅）・発車と到着の時刻・種別。
    /// 列の駅は、どれかの列車が始発・終点にする駅を、路線の並び（館浜方から）にしたもの。
    /// 「連＋列番」で連結し「解＋列番」で切り離す運行（30・32 など）は、その間に相手の運行の列車を入れ、相手の側にも印を付ける。
    /// </summary>
    private static object Boxes(RailData rail, TempTrains temp, CarAssign cars, TokuhatsuRinji rinji)
    {
        var order = temp.Stations.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var assigned = cars.All().List.ToDictionary(a => a.Unyo, a => a);
        var used = new HashSet<string>();
        static string Hm(string? t) => string.IsNullOrEmpty(t) ? "" : t[..Math.Min(5, t.Length)];
        var lists = new Dictionary<string, List<BoxTrain>>();
        var heads = new Dictionary<string, (string Out, string In)>();
        foreach (var grp in rail.Dia.Values.Where(d => d.Unyo != null && d.Stops.Count > 0).GroupBy(d => d.Unyo!))
        {
            var trains = grp.Select(d =>
            {
                var first = d.Stops.FirstOrDefault(s => s.StationId != null && order.ContainsKey(s.StationId));
                var last = d.Stops.LastOrDefault(s => s.StationId != null && order.ContainsKey(s.StationId));
                return (D: d, First: first, Last: last, Dep: Minutes(d.Stops[0].Dep ?? d.Stops[0].Arr));
            }).Where(x => x.First != null && x.Last != null).OrderBy(x => x.Dep ?? 9999).ToList();
            if (trains.Count == 0) continue;
            foreach (var t in trains) { used.Add(t.First!.StationId!); used.Add(t.Last!.StationId!); }
            lists[grp.Key] = trains.Select(t => new BoxTrain(t.D.Number, t.D.Type, t.D.TypeLabel,
                t.First!.StationId!, t.D.Stops[0].Name, Hm(t.First.Dep ?? t.First.Arr ?? t.D.Stops[0].Dep), t.First.Track,
                t.Last!.StationId!, t.D.Stops[^1].Name, Hm(t.Last.Arr ?? t.Last.Dep), t.Last.Track,
                t.D.Dest, RailData.IsTrial(t.D), rinji.IsRinji(t.D.Number), !rail.BaseDia.ContainsKey(t.D.Number))).ToList();
            heads[grp.Key] = (trains[0].D.Stops[0].Name, trains[^1].D.Dest.Length > 0 ? trains[^1].D.Dest : trains[^1].D.Stops[^1].Name);
        }
        // 連結: 「連777」から「解2076C」まで、相手の運行（777 の運行）の列車を入れる
        var where = lists.SelectMany(kv => kv.Value.Select((t, i) => (t.Number, Unyo: kv.Key, Index: i))).GroupBy(x => x.Number).ToDictionary(g => g.Key, g => g.First());
        foreach (var (u, list) in lists.ToList())
        {
            var result = new List<BoxTrain>();
            for (var i = 0; i < list.Count; i++)
            {
                result.Add(list[i]);
                if (!list[i].Number.StartsWith('連') || !where.TryGetValue(list[i].Number[1..], out var a) || a.Unyo == u) continue;
                var end = list.Skip(i + 1).FirstOrDefault(t => t.Number.StartsWith('解') && where.TryGetValue(t.Number[1..], out var b) && b.Unyo == a.Unyo);
                var last = end != null ? where[end.Number[1..]].Index : lists[a.Unyo].Count - 1;
                for (var j = a.Index; j <= last && j < lists[a.Unyo].Count; j++)
                {
                    var p = lists[a.Unyo][j];
                    result.Add(p with { CoupledTo = a.Unyo });
                    if (!p.With.Contains(u)) p.With.Add(u);
                }
            }
            lists[u] = result;
        }
        var unyos = lists.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer).Select(kv => new
        {
            unyo = kv.Key,
            sets = assigned.GetValueOrDefault(kv.Key) is { Parts.Count: > 0 } a ? a.Text + (a.Later.Length > 0 ? " → " + a.Later : "") : "",
            outFrom = heads[kv.Key].Out, // 出庫・最初に出る所（江原検・駒野 など）
            inTo = heads[kv.Key].In,
            trains = kv.Value.Select(t => new
            {
                number = t.Number, type = t.Type, label = t.Label,
                from = t.From, fromName = t.FromName, dep = t.Dep, depTrack = t.DepTrack,
                to = t.To, toName = t.ToName, arr = t.Arr, arrTrack = t.ArrTrack,
                dest = t.Dest, trial = t.Trial, rinji = t.Rinji, temp = t.Temp,
                coupledTo = t.CoupledTo, with = t.With.ToList()
            })
        });
        var stations = temp.Stations.Where(s => used.Contains(s.Id)).Select(s => new { id = s.Id, name = s.Name, outside = rail.Line.ZoneOfStation(s.Id) < 0 });
        return new { stations, unyos };
    }
}
