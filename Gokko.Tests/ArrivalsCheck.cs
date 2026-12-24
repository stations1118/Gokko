using System.Text.Json;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 駅の接近案内（乗務タブレットの tablet-arrivals.html）の並び。サーバーは起動せず、進路の判断だけを作って、ダイヤ運転中の表を読む（数秒）。--data で見る。
///
/// 本番 2026-12-20 の津崎 15:40 ごろ: 下りが第五まで出て、待避する 1561 が「着」の行と「発」の行に分かれ、時刻の順にも並んでいなかった。
/// また山線の駅では、下りの列車がまだ現れていないと出なかった。
///  ・上り・下りとも第三接近まで
///  ・1 列車 1 行（着・発の 2 段）。待避する列車は、先に出す列車の列番を wait に持つ。行は駅に来る順
///  ・まだ現れていない列車も、ダイヤの計画どおり「予定」で出す。消すのは運休（打ち切り）でその駅に来なくなったときだけ
/// </summary>
public static class ArrivalsCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"接近案内の並び: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private sealed record Row(string Train, string Arr, string Dep, string Stage, string Status, List<string> Wait);

    private static void Check(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-arrivals-");   // 乗務員の記録はリポジトリのものを使わない
        try
        {
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            var central = new CentralControl(clock);
            var players = new PlayerRegistry(data, central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), new CrewRoster(temp.FullName), new EventStops());
            central.SetDiaMode(true);

            ArrivalBoards.StationWatch Watch(string id) => new(id, rail.Line.StationName(id), new HashSet<string>(), new Dictionary<string, int>(), "試験");
            List<Row> Board(string id, string direction)
            {
                var json = JsonSerializer.Serialize(routes.ArrivalBoard(Watch(id), 3), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                using var doc = JsonDocument.Parse(json);
                var b = doc.RootElement.GetProperty("boards").EnumerateArray().First(x => x.GetProperty("direction").GetString() == direction);
                return b.GetProperty("stages").EnumerateArray().Select(s => new Row(
                    s.GetProperty("train").GetString()!, s.GetProperty("arr").GetString()!, s.GetProperty("dep").GetString()!,
                    s.GetProperty("stage").GetString()!, s.GetProperty("status").GetString()!,
                    s.GetProperty("wait").EnumerateArray().Select(w => w.GetString()!).ToList())).ToList();
            }
            string Text(List<Row> rows) => string.Join(" / ", rows.Select(r => $"{r.Train} {r.Stage} {r.Arr}-{r.Dep} {r.Status}{(r.Wait.Count > 0 ? " " + string.Join("・", r.Wait) + "待ち" : "")}"));
            double Sec(Row r) => TimeSpan.Parse(r.Arr != "none" ? r.Arr : r.Dep).TotalSeconds;

            // 津崎 15:35: 1561 は 4番に 15:41:40 に着き、15:43:15 に通る 1407A を先に通して 15:44:30 に出る
            clock.Set(new TimeSpan(15, 35, 0), false);
            foreach (var d in new[] { "上り", "下り" })
            {
                var rows = Board("TH71", d);
                need(rows.Count is > 0 and <= 3, $"津崎の{d}は第三接近まで（いま {rows.Count}行: {Text(rows)}）");
                need(rows.Select(r => r.Train).Distinct().Count() == rows.Count, $"津崎の{d}は 1 列車 1 行（いま {Text(rows)}）");
                need(rows.Zip(rows.Skip(1)).All(p => Sec(p.First) <= Sec(p.Second)), $"津崎の{d}は時刻の順（いま {Text(rows)}）");
                need(rows.All(r => r.Status == "予定"), $"津崎の{d}: まだ現れていない列車は「予定」（いま {Text(rows)}）");
            }
            var down = Board("TH71", "下り");
            var i1561 = down.FindIndex(r => r.Train == "1561");
            need(i1561 >= 0 && i1561 + 1 < down.Count && down[i1561 + 1].Train == "1407A", $"津崎の下りは 1561、1407A の順（いま {Text(down)}）");
            if (down.FirstOrDefault(r => r.Train == "1561") is { } r1561)
            {
                need(r1561.Stage == "着発" && r1561.Arr == "15:41:40" && r1561.Dep == "15:44:30", $"1561 は着・発を 1 行に（いま {Text([r1561])}）");
                need(r1561.Wait.SequenceEqual(["1407A"]), $"1561 は 1407A 待ち（いま {Text([r1561])}）");
            }
            if (down.FirstOrDefault(r => r.Train == "1407A") is { } r1407)
                need(r1407.Stage == "通過" && r1407.Dep == "15:43:15", $"1407A は通過 15:43:15（いま {Text([r1407])}）");

            // 山線（日野森）: 下りの列車がまだ現れていなくても、ダイヤの計画どおり出す
            clock.Set(new TimeSpan(15, 10, 0), false);
            var hino = Board("TH61", "下り");
            need(hino.Count == 3 && hino.All(r => r.Status == "予定"), $"日野森の下りは、まだ現れていない列車も予定で第三まで出す（いま {Text(hino)}）");

            // 運休: 1561 を浜園から先運休（津崎に来ない）にすると、津崎の表から消える。全区間の運休も同じ
            clock.Set(new TimeSpan(15, 35, 0), false);
            foreach (var c in new[] { new CancelInfo(CancelInfo.After, "TH70", null, "試験"), new CancelInfo(CancelInfo.All, null, null, "試験") })
            {
                rail.SetExtraTrains("試験", [], null, new Dictionary<string, CancelInfo> { ["1561"] = c });
                var rows = Board("TH71", "下り");
                need(rows.All(r => r.Train != "1561") && rows.Count == 3, $"運休（{c.Kind}）の 1561 は津崎に出さない（いま {Text(rows)}）");
                rail.SetExtraTrains("試験", []);
            }
            need(Board("TH71", "下り").Any(r => r.Train == "1561"), "運休を戻せば 1561 がまた出る");
        }
        finally
        {
            try { temp.Delete(true); } catch { }
        }
    }
}
