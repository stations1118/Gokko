using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 行路の箱ダイヤ（RouteEngine.BoxDiagram）。リポジトリの行路表の全行路で作れること、区間・時刻・駅の並びがそろうことを見る。
/// サーバーは起動しない（数秒）。--data で見る。
/// </summary>
public static class BoxDiagramCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"箱ダイヤ: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad.Take(30)) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Check(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-box-");
        try
        {
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            var central = new CentralControl(clock);
            var players = new PlayerRegistry(data, central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), new CrewRoster(temp.FullName), new EventStops());

            var files = Directory.GetFiles(dir, "Duties*.csv").Select(p => Path.GetFileName(p)).Where(n => n != "Duties.sample.csv").ToList();
            need(files.Contains(DutyRoster.FileName), "行路表がない");
            int shunts = 0, takes = 0, hands = 0;
            foreach (var file in files)
            {
                var roster = DutyRoster.Load(dir, rail, file);
                foreach (var duty in roster.Duties)
                {
                    var at = $"{file} {duty.Id}";
                    var box = routes.BoxDiagram(duty.Id, roster);
                    if (box == null) { need(false, $"{at}: 作れない"); continue; }
                    var items = duty.Items.Where(x => x.Kind != "休憩").ToList();
                    need(box.Rows.Select(r => r.Train).SequenceEqual(items.Select(x => x.Train)), $"{at}: 列車の並びが行路表と違う");
                    need(box.Stations.Count == box.Stations.Distinct().Count(), $"{at}: 駅が重なる");
                    foreach (var r in box.Rows)
                    {
                        need(box.Stations.Contains(r.From) && box.Stations.Contains(r.To), $"{at} {r.Train}: 駅 {r.From}→{r.To} が並びにない");
                        need(rail.DiaOf(r.Train) == null || (r.Dep != null && r.Arr != null), $"{at} {r.Train}: 時刻がない");
                    }

                    // 並びは左が館浜の側。便乗の列車との間に入換は出さない
                    int At(string name) => box.Stations.IndexOf(name);
                    need(At("館浜") <= 0, $"{at}: 館浜がいちばん左にない");
                    need(At("大道寺") < 0 || At("赤山町") < 0 || At("大道寺") < At("赤山町"), $"{at}: 大道寺と赤山町の左右が逆");
                    need(At("江原検") < 0 || At("大道寺") < 0 || At("江原検") < At("大道寺"), $"{at}: 江原検が大道寺の右にある");
                    for (var i = 1; i < box.Rows.Count; i++)
                        need(box.Rows[i].Shunt == null || (box.Rows[i].Kind != "便乗" && box.Rows[i - 1].Kind != "便乗"), $"{at} {box.Rows[i].Train}: 便乗との間に入換が出る");

                    shunts += box.Rows.Count(r => r.Shunt != null);
                    takes += box.Rows.Count(r => r.Take);
                    hands += box.Rows.Count(r => r.Hand);
                }
            }

            need(takes > 0 && hands > 0 && shunts > 0, $"取 {takes}・渡 {hands}・入換 {shunts} のどれかが1つも出ない");

            // 頭に字のある行路名、X・回・換の付く列番、0時をまたぐ行路
            var main = DutyRoster.Load(dir, rail);
            var odd = main.Duties.SelectMany(d => d.Items).Where(x => x.Kind == "乗務" && rail.DiaOf(x.Train) != null)
                .Where(x => x.Train.Contains('X') || x.Train.Contains('回') || x.Train.Contains('換')).Select(x => x.Train).Distinct().Take(3).ToList();
            var late = rail.Dia.Values.Where(d => DiaTimeText(d.Stops.FirstOrDefault()?.Dep) is >= 23 * 60).Select(d => d.Number).Take(1);
            var early = rail.Dia.Values.Where(d => DiaTimeText(d.Stops.FirstOrDefault()?.Dep) is >= 5 * 60 and < 7 * 60).Select(d => d.Number).Take(1);
            var lines = new List<string> { "行路番号,順,種別,列車番号,開始駅,終了駅,備考" };
            lines.AddRange(odd.Concat(late).Select((t, i) => $"平2,{i + 1},乗務,{t},,,"));
            lines.Add($"平2,90,休憩,,,,仮眠300分");
            lines.AddRange(early.Select(t => $"平2,91,乗務,{t},,,"));
            File.WriteAllLines(Path.Combine(temp.FullName, DutyRoster.FileName), lines);
            var night = DutyRoster.Load(temp.FullName, rail);
            var nb = routes.BoxDiagram("平2", night);
            need(nb != null && nb.Rows.Count == odd.Count + 2, "平2 の箱ダイヤが作れない");
            need(nb?.Rows[^1] is { Nap: true, Mark: "休憩", Wait: > 0 and < 12 * 60 }, $"0時をまたぐ仮眠の分数が {nb?.Rows[^1].Wait}");
            need(routes.BoxDiagram("ない行路", main) == null, "ない行路で作れてしまう");
        }
        finally
        {
            try { temp.Delete(true); } catch { } // Crew.db をつかんだままのことがある
        }
    }

    /// <summary>"HH:mm:ss" を分に（なければ null）。</summary>
    private static int? DiaTimeText(string? text) => DutyDiagram.Sec(text) is { } s ? s / 60 : null;
}
