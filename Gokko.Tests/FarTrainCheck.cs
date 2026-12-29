using System.Reflection;
using System.Text.Json;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 先の列車（出現前の一覧の60分より先）にダイヤグラムで指示を入れたときの決まり。サーバーは起動しない（数秒）。--data で見る。
/// ・指示の入った先の列車が、ダイヤグラムに出る。発車時刻をずらした駅から先の線も遅れる。走行順の一覧には入らない
/// ・12時間より先の列車を抑止して、外しても、すぐには出さない（時刻の差を ±12時間に収めて比べるので「もう過ぎた列車」と読んでいた）
/// ・入れた発車時刻は、ロープレ時刻を止めても・速さを変えても、同じロープレ時刻のまま
/// </summary>
public static class FarTrainCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"先の列車への指示: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Check(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-far-");
        try
        {
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            var central = new CentralControl(clock);
            var players = new PlayerRegistry(data, central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            var crew = new CrewRoster(temp.FullName);
            var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), crew, new EventStops());
            var ai = new AiTrains(dir, rail, players, clock, routes, central, log, crew, new DutyRosters(dir, rail), null!,
                new ProtectionRadio(data, players, null!, log), null!, StopMarkers.Load(dir, rail.BaseDia.Values.SelectMany(d => d.Stops).Select(s => s.Name)));
            central.SetDiaMode(true);
            clock.Set(new TimeSpan(8, 0, 0), true);
            ai.SetEnabled(true);
            var auto = typeof(AiTrains).GetMethod("AutoSpawn", BindingFlags.Instance | BindingFlags.NonPublic)!;
            void Spawn() => auto.Invoke(ai, [new HashSet<string>(), players.Snapshot().ToList(), new Dictionary<string, string>()]);
            JsonElement? Far(string number) => JsonSerializer.SerializeToElement(routes.DiagramView()).EnumerateArray()
                .Where(t => t.GetProperty("train").GetString() == number).Select(t => (JsonElement?)t).FirstOrDefault();
            bool Listed(string number) => ai.Pending.Any(p => p.Number == number);
            bool Running(string number) => players.Snapshot().Any(p => p.TrainNumber == number);

            // 始めの駅を from〜to 時に出て、進路を扱う駅をほかに2つ以上通る列車
            DiaTrain Pick(int from, int to) => rail.Dia.Values.OrderBy(t => t.Number, StringComparer.Ordinal).First(t => routes.FirstMarkStop(t) is var i && i >= 0 && !rail.IsIdleTrial(t)
                && TimeOf(t.Stops[i].Dep) is { } s && s >= from * 3600 && s < to * 3600
                && t.Stops.Skip(i + 1).Count(x => x.StationId != null && x.Dep != null && rail.Stations.TryGetValue(x.StationId, out var st) && st.RouteControl) >= 2);

            static double? TimeOf(string? hms) => hms?.Split(':') is [var h, var m, ..] ? int.Parse(h) * 3600 + int.Parse(m) * 60 : null;

            // 5時間先の列車: 指示を入れるまでは一覧に載せず、入れたら線と◆を返す
            var five = Pick(13, 14).Number;
            Spawn();
            need(Far(five) == null && routes.FarTrain(five) != null, $"指示のない先の列車 {five} は、一覧には載せず、1本だけ読める");
            var before = JsonSerializer.SerializeToElement(routes.FarTrain(five)!);
            var mark = before.GetProperty("markers").EnumerateArray().Skip(1).First(m => m.GetProperty("draggable").GetBoolean());
            var station = mark.GetProperty("stationId").GetString()!;
            var at = mark.GetProperty("leaveAt").GetDateTime().AddMinutes(20);
            central.SetOpenAt(five, station, at, InstructionSource.Dispatcher);
            Spawn();
            need(!Listed(five), $"先の列車 {five} は、指示を入れても出現前の一覧（走行順に入る）には入らない");
            var after = Far(five);
            need(after is { } a && a.GetProperty("far").GetBoolean(), $"指示を入れた先の列車 {five} が、ダイヤグラムに出る");
            double End(JsonElement t) => t.GetProperty("forecast").EnumerateArray().Last().GetProperty("t").GetDateTime().Subtract(DateTime.UtcNow).TotalMinutes;
            if (after is { } late) need(End(late) - End(before) > 10, $"発車時刻をずらした駅から先の線も遅れる（{End(late) - End(before):0.0}分）");

            // 発車時刻は、時計を止めても・速さを変えても同じロープレ時刻
            string At() => clock.TextAt(central.OpenAt(five, station)!.Value);
            bool Same(string a, string b) => Math.Abs((TimeSpan.Parse(a) - TimeSpan.Parse(b)).TotalSeconds) <= 1;
            var text = At();
            clock.SetRunning(false);
            Thread.Sleep(2500);
            need(Same(At(), text), $"時計を止めても、発車時刻は {text} のまま（{At()}）");
            clock.SetSpeed(8);
            clock.SetRunning(true);
            Thread.Sleep(300);
            need(Same(At(), text), $"速さを変えて再開しても、発車時刻は {text} のまま（{At()}）");
            clock.SetSpeed(1);
            need(Same(At(), text), $"速さを戻しても、発車時刻は {text} のまま（{At()}）");

            // 始発の時刻を過ぎて、走っていない列車（遅れで消した・早く走り終えた列車）: 指示が残っていても、一覧に出さない。
            // 出すと、始めの駅から今発車する列車として線を引き、見込みが何十分も飛ぶ（CI の「臨時停車と打ち切り」の 681D）。
            // ここでは Spawn を呼ばないので、five は走っても、出現前の一覧に入ってもいない
            var fiveDia = rail.Dia[five];
            var begin = TimeSpan.FromSeconds(TimeOf(fiveDia.Stops[routes.FirstMarkStop(fiveDia)].Dep)!.Value);
            clock.Set(begin - TimeSpan.FromMinutes(5), true);
            central.SetOpenAt(five, station, null, InstructionSource.Dispatcher);
            central.SetStop(five, station, "停車", InstructionSource.Dispatcher);
            need(Far(five) != null, $"始発の5分前は、指示の入った {five} がダイヤグラムに出る");
            clock.Set(begin + TimeSpan.FromMinutes(3), true);
            need(Far(five) == null, $"始発の時刻を過ぎて走っていない {five} は、指示が残っていてもダイヤグラムに出さない");
            need(routes.FarTrain(five) is { } gone && JsonSerializer.SerializeToElement(gone).GetProperty("forecast").EnumerateArray().First().GetProperty("t").GetDateTime() < DateTime.UtcNow.AddMinutes(-2),
                $"◆の窓で開いた {five} の線は、今からの発車にせず、ダイヤの時刻に置く");
            central.SetStop(five, station, null, InstructionSource.Dispatcher);
            clock.Set(new TimeSpan(8, 0, 0), true);

            // CI で落ちたときと同じ条件: 681D に江ノ原信号場の臨時停車を入れ、07:54:50 に10分遅れで消した直後。
            // 駒野の見込みが、消える前の 07:57 台から 08:28 ごろへ飛んでいた
            var enohara = rail.Stations.Values.First(s => s.Name == "江ノ原信号場").Id;
            central.SetStop("681D", enohara, "停車", InstructionSource.Dispatcher);
            clock.Set(new TimeSpan(7, 54, 50), true);
            var back = Far("681D") is { } b ? b.GetProperty("markers").EnumerateArray().Where(m => m.GetProperty("name").GetString() == "駒野")
                .Select(m => clock.TextAt(m.GetProperty("arriveAt").GetDateTime())).FirstOrDefault() ?? "駒野の◆なし" : null;
            need(back == null, $"07:54:50 に消えた 681D（江ノ原信号場に臨時停車の指示）を、ダイヤグラムに出さない（駒野の見込み {back}）");
            central.SetStop("681D", enohara, null, InstructionSource.Dispatcher);
            clock.Set(new TimeSpan(8, 0, 0), true);

            // 14時間先の列車の抑止を入れて外す。自動運転列車をアリにしてから6時間を過ぎた（途中の駅から出す目安の時刻を消した）あとの状態で見る
            typeof(AiTrains).GetField("_catchUpAt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ai, null);
            var night = Pick(22, 23);
            var first = night.Stops[routes.FirstMarkStop(night)].StationId!;
            central.SetHold(night.Number, first, true, InstructionSource.Dispatcher);
            Spawn();
            need(!Listed(night.Number), $"14時間先の列車 {night.Number} を抑止しても、出現前の一覧に入らない");
            need(Far(night.Number) is { } n && n.GetProperty("forecast").EnumerateArray().First().GetProperty("t").GetDateTime() > DateTime.UtcNow.AddHours(13),
                $"14時間先の列車 {night.Number} の線は、その時刻に出る");
            central.SetHold(night.Number, first, false, InstructionSource.Dispatcher);
            Spawn(); Spawn();
            need(!Running(night.Number), $"14時間先の列車 {night.Number} の抑止を外しても、すぐには走り始めない");

            // 始めの駅で打ち切っても、◆が残って取り消せる
            central.SetStop(night.Number, first, "打ち切り", InstructionSource.Dispatcher);
            need(Far(night.Number) != null, $"始めの駅で打ち切った {night.Number} の◆が、ダイヤグラムに残る");
            central.SetStop(night.Number, first, null, InstructionSource.Dispatcher);

            // 3時〜4時: ダイヤグラムは次の1日を描いている。朝・夜の列車を操作でき、夜の列車の抑止を外してもすぐには出ない
            clock.Set(new TimeSpan(3, 30, 0), true);
            Spawn();
            typeof(AiTrains).GetField("_catchUpAt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ai, null);
            var morning = Pick(9, 10).Number;
            need(routes.FarTrain(morning) != null, $"3:30 に、朝の列車 {morning} を操作できる");
            central.SetHold(night.Number, first, true, InstructionSource.Dispatcher);
            Spawn();
            need(!Listed(night.Number), $"3:30 に夜の列車 {night.Number} を抑止しても、出現前の一覧に入らない");
            central.SetHold(night.Number, first, false, InstructionSource.Dispatcher);

            // 3時・4時をまたいで始発駅で待っている列車は、先の列車とみなさない
            static TimeSpan T(int h, int m) => new(h, m, 0);
            need(!AiTrains.IsFarAhead(T(2, 55), T(3, 1)) && !AiTrains.IsFarAhead(T(3, 55), T(4, 1)) && !AiTrains.IsFarAhead(T(23, 58), T(0, 3)),
                "時刻を過ぎたばかりの列車は、3時・4時・0時をまたいでも先の列車とみなさない");
            need(AiTrains.IsFarAhead(T(22, 0), T(8, 0)) && AiTrains.IsFarAhead(T(22, 0), T(3, 30)) && !AiTrains.IsFarAhead(T(8, 0), T(22, 0)) && !AiTrains.IsFarAhead(T(1, 0), T(20, 0)),
                "12時間より先の列車だけを、先の列車とみなす");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }
}
