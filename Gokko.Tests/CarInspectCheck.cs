using System.Text.Json.Nodes;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 車両の検査の周期・休車・休車明けの試運転（CarAssign）。本番と同じ表を一時フォルダに写して、日を進めて確かめる（サーバーは起動しない）。--data で見る。
///  ・周期の版がない前の記録を読むと、検査の予定だけ振り直す。何日目か・手で決めた車両・修繕は残り、元の記録の控えができる。次に読むときは振り直さない
///  ・日を進めても、どの検査も周期を過ぎず、車両が足りない運行が出ない。走行キロの上限に近づいた編成は、日数を待たずに入場する
///  ・週予定に出した明日の運行と入場・出場が、次の日にそのとおりになる（休車・修繕をはさんでも）
///  ・休車の日数だけ月検査・重要部検査・全般検査の期限が延び、列車検査は延びない。試運転が済むまで運用に入らない（特急の編成も）
///  ・途中で切り上げると実際の日数だけ延びる。休車にした当日なら取り消せる。司令が試運転を取りやめたら待ち続ける。読み直しても続く
/// </summary>
public static class CarInspectCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var (name, check) in new (string, Action<string, Action<bool, string>>)[]
            { ("前の記録", OldRecord), ("周期", Periods), ("走行キロ", Km), ("週予定と実際", Forecast), ("休車", Resting), ("休車の切り上げ", RestCut), ("試運転の取りやめ", TrialOff) })
        {
            try { check(Path.Combine(root, "Gokko.Server", "Data"), (ok, what) => Need(ok, $"{name}: {what}")); }
            catch (Exception e) { bad.Add($"{name}: {e}"); }
        }
        Console.WriteLine($"車両の検査と休車: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad.Take(20)) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private const string Express = "50001F", Local = "4506F";

    private static void OldRecord(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        // 前の版の記録: 周期の版・列車検査などの項目がなく、大きな検査は200日先まである
        var old = JsonNode.Parse(File.ReadAllText(w.File))!.AsObject();
        old.Remove("InspectVersion");
        old["Day"] = 7;
        foreach (var (_, s) in old["Sets"]!.AsObject())
        {
            foreach (var k in new[] { "DailyDay", "MajorKm", "OutFrom", "BackDay", "BackFrom" }) s!.AsObject().Remove(k);
            s!["MajorDay"] = 207;
            s["MonthlyDay"] = -20;
        }
        var unyo = old["Today"]!.AsObject().First(kv => kv.Value!["Parts"]!.AsArray().Count == 1 && (string?)kv.Value["Parts"]![0] is { } p && w.Set(p) != null).Key;
        var set = (string)old["Today"]![unyo]!["Parts"]![0]!;
        old["Manual"] = new JsonObject { [unyo] = new JsonArray(set) };
        old["ManualBy"] = new JsonObject { [unyo] = "司令" };
        var repair = w.Cars.Days().Sets.First(s => s.Where == "江ノ原検車区").Set;
        old["Sets"]![repair]!["OutUntil"] = 10;
        old["Sets"]![repair]!["OutReason"] = "修繕";
        var text = old.ToJsonString();
        File.WriteAllText(w.File, text);
        w.Reload();
        var (day, _, sets, _, _) = w.Cars.Days();
        need(day == 7, $"何日目かが変わる（{day}）");
        need(w.Cars.Of(unyo) is { Manual: true } m && m.Sets == set, "手で決めた車両が消える");
        need(w.Set(repair) is { Repair: true }, "修繕が消える");
        need(sets.All(s => s.DailyIn is >= 7 and <= 10 && s.MonthlyIn is >= 7 and <= 30 && s.MajorIn is >= 7 and <= 90), "振り直した予定が周期に収まらない");
        need(sets.Where(s => s.Pool == "50000形").Select(s => s.MajorIn).Distinct().Count() > 8, "大きな検査の日が固まっている");
        need(File.ReadAllText(Path.Combine(w.Dir, CarAssign.DaysBackupFile)) == text, "元の記録の控えがない");
        w.Reload();
        need(w.Cars.Days().Sets.Zip(sets).All(x => x.First == x.Second), "もう一度読むと、また振り直す");
    }

    private static void Periods(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        var kinds = new HashSet<string>();
        for (var i = 0; i < 100; i++)
        {
            w.Cars.NextDay();
            var (day, _, sets, _, _) = w.Cars.Days();
            foreach (var s in sets.Where(s => s.Out)) kinds.Add(s.Where.Split('中')[0]);
            foreach (var s in sets.Where(s => !s.Out && (s.DailyIn < 0 || s.MonthlyIn < 0 || s.MajorIn < 0)))
                need(false, $"{day}日目: {s.Set} が周期を過ぎた（列 {s.DailyIn}・月 {s.MonthlyIn}・大 {s.MajorIn}）");
            foreach (var a in w.Cars.All().List.Where(a => a.Outcome == "車両が足りません")) need(false, $"{day}日目: 運行{a.Unyo} の車両が足りない");
        }
        need(kinds.IsSupersetOf(["月検査", "重要部検査", "全般検査"]), $"行われない検査がある（{string.Join("・", kinds)}）");
    }

    /// <summary>週予定・車両運用報に出した明日の運行と入場・出場が、次の日にそのとおりになる（休車・修繕をはさんでも）。</summary>
    private static void Forecast(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        var late = w.Cars.Days().Sets.Where(s => s is { Out: false, Pool: "江原4連", MajorIn: < 40 }).MaxBy(s => s.MajorIn)!;
        w.Cars.SetRepair(late.Set, late.MajorIn + 2); // 修繕のあいだに重要部・全般検査の日を過ぎる
        // 週予定で月検査に決まっている編成でも、早めた重要部・全般検査を先にする
        var early = "";
        for (var i = 0; i < 45; i++)
        {
            if (early == "" && i > 7 && w.Cars.Week().Rows.FirstOrDefault(r => r.Cells[1].Text == "月検査" && r.Cells[0].Unyo.Length == 0 && !r.Cells[0].Out) is { } m)
            {
                early = m.Set;
                var kind = w.Set(early)!.NextMajor;
                need(w.Cars.SetEarly(early, kind) == null && w.Cars.Week().Moves.Any(x => x.Day == 1 && x.Enter && x.Set == early && x.Work == kind), $"{early} の{kind}を早めても、月検査に入る");
            }
            if (i % 9 == 2) w.Cars.SetRest(w.Cars.Days().Sets.First(s => !s.Out && s.Pool == "江原2連").Set, 3);
            var week = w.Cars.Week();
            w.Cars.NextDay();
            var now = w.Cars.Week();
            string Moves(CarAssign.WeekView v, int d) => string.Join(" ", v.Moves.Where(m => m.Day == d).Select(m => $"{m.Set}{(m.Enter ? "入" : "出")}{m.Work}{m.Trial}").Order());
            need(Moves(week, 1) == Moves(now, 0), $"{i + 1}日後: 入場・出場が予定と違う（予定 {Moves(week, 1)} / 実際 {Moves(now, 0)}）");
            foreach (var (was, row) in week.Rows.Zip(now.Rows).Where(x => x.First.Cells[1].Unyo.Length > 0 || x.First.Cells[1].Out))
                need(was.Cells[1].Text == row.Cells[0].Text, $"{i + 1}日後: {row.Set} が予定（{was.Cells[1].Text}）と違う（{row.Cells[0].Text}）");
        }
    }

    private static void Km(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        var id = w.Cars.Days().Sets.First(s => s.MajorIn > 40 && s.Pool == "江原2連").Set;
        w.Edit(st => { st["Sets"]![id]!["Km"] = 400_000; st["Sets"]![id]!["MajorKm"] = 105_000; });
        need(w.Set(id)!.MajorKmLeft == 5_000, $"残りの走行キロが違う（{w.Set(id)!.MajorKmLeft}）");
        var entered = false;
        for (var i = 0; i < 15 && !entered; i++) { w.Cars.NextDay(); entered = w.Set(id)!.Where.StartsWith("重要部検査中") || w.Set(id)!.Where.StartsWith("全般検査中"); }
        need(entered, "30万kmに近づいても入場しない");
        need(w.Set(id)!.MajorKmLeft == 300_000, "検査のあと、走行キロを数え直さない");
    }

    private static void Resting(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        var before = new[] { Express, Local }.ToDictionary(id => id, id => w.Set(id)!);
        foreach (var id in before.Keys) need(w.Cars.SetRest(id, 7) == null, $"{id} を休車にできない");
        need(w.Cars.SetRest(Local, 366) != null, "366日の休車を受け付ける");
        need(w.Cars.SetRepair(Local, 3) != null, "休車中の編成を修繕にできる");
        // 週予定: 今日の実際の日付から1週間。入場と日付が出る
        var week = w.Cars.Week();
        need(week.Days.SequenceEqual(["12月28日", "12月29日", "12月30日", "12月31日", "1月1日", "1月2日", "1月3日"]), $"週予定の日付が違う（{string.Join("・", week.Days)}）");
        need(before.Keys.All(id => week.Rows.First(r => r.Set == id).Cells.All(c => c.Text == "休車") && week.Moves.Any(m => m is { Enter: true, Day: 0, Work: "休車" } && m.Set == id)), "週予定に休車が出ない");
        var other = w.Cars.All().List.First(a => a.Parts.Count == 1 && a.Table == "江般-2" && a.Sets != Local).Unyo;
        need(w.Cars.SetManual(other, Local, CarAssign.ByRollingStock) != null && w.Cars.SetManual(other, Local) != null, "休車中の編成を手で運用に入れられる");
        // 併結で走っている片方を休車にしても、相手だけ替えられる。次の日の計画には入れられない
        var pair = w.Cars.All().List.First(a => a.Parts.Count == 2 && a.Parts.All(p => p.Set != null) && !a.Parts.Any(p => before.ContainsKey(p.Set!)));
        w.Cars.SetRest(pair.Parts[0].Set, 5);
        need(w.Cars.SetManual(pair.Unyo, pair.Sets, CarAssign.ByRollingStock) == null, "走行中の編成を休車にすると、その運行の車両を決め直せない");
        for (var i = 1; i <= 7; i++)
        {
            if (i == 7) need(w.Cars.SetPlan("30", Local) != null, "明日 休車が明ける編成を、試運転の前に次の日の計画へ入れられる");
            if (i == 4) w.Reload(); // 途中でサーバーを起動し直しても続く
            w.Cars.NextDay();
            foreach (var (id, was) in before)
            {
                var s = w.Set(id)!;
                need(s.Rest && w.RunOf(id) == null, $"{i}日目に {id} が休車でない（{s.Where}）");
                need(s.MonthlyIn == was.MonthlyIn && s.MajorIn == was.MajorIn, $"{id} の月検査・大きな検査の期限が延びない（{i}日目）");
                need(s.DailyIn == was.DailyIn - i, $"{id} の列車検査の期限が延びる（{i}日目）");
            }
        }
        var plan = w.Cars.Week().Moves.Where(m => m.Day == 1 && before.ContainsKey(m.Set)).ToList();
        need(plan.Count == 2 && plan.All(m => m is { Enter: false, Work: "休車", Trial: true }), "週予定に休車明けの試運転が出ない");
        w.Cars.NextDay();
        foreach (var id in before.Keys)
        {
            var s = w.Set(id)!;
            need(s is { Trial: true, Out: true, Rest: false } && w.RunOf(id) is { } u && w.Rail.TrialsOn.Contains(u), $"{id} が休車明けに試運転をしない（{s.Where}）");
            need(s.DailyIn >= 0, $"{id} が列車検査をせずに試運転をする");
            need(w.Cars.Of(w.RunOf(id)) is { } a && w.Cars.Limit(a) == null, $"{id} の試運転に運用制限の注意が出る");
            need(w.Cars.SetRest(id, 0) != null, $"{id} の試運転を飛ばせる");
        }
        need(w.Cars.SetManual(other, Local) != null, "試運転の前に運用へ入れられる");
        need(w.Cars.Week().Moves.Count(m => m is { Enter: false, Day: 0, Trial: true } && before.ContainsKey(m.Set)) == 2, "当日の出場と試運転が週予定に出ない");
        w.Cars.NextDay();
        foreach (var (id, was) in before)
        {
            var s = w.Set(id)!;
            need(!s.Trial && !s.Rest, $"{id} が試運転のあとも戻らない（{s.Where}）");
            // 休車の7日だけ延びる（試運転の1日と、戻った1日は進む）。もう検査に入ったものは見ない
            need(s.Out || s.MonthlyIn == was.MonthlyIn - 2, $"{id} の月検査の期限が違う（{was.MonthlyIn} → {s.MonthlyIn}）");
        }
    }

    private static void RestCut(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        w.Cars.SetRest(Local, 30);
        need(w.Cars.SetRest(Local, 0) == null && w.Set(Local) is { Out: false }, "休車にした当日に取り消せない");
        need(w.Cars.SetRest(Local, 0) != null, "休車でない編成の休車を終えられる");
        var was = w.Set(Local)!;
        w.Cars.SetRest(Local, 30);
        for (var i = 0; i < 3; i++) w.Cars.NextDay();
        need(w.Cars.SetRest(Local, 0) == null && w.Set(Local) is { Rest: true }, "休車を切り上げられない");
        w.Cars.NextDay();
        var s = w.Set(Local)!;
        need(s.Trial && w.RunOf(Local) != null, $"切り上げた次の日に試運転をしない（{s.Where}）");
        need(s.MonthlyIn == was.MonthlyIn - 1 && s.MajorIn == was.MajorIn - 1, $"実際に休車だった3日だけ延びない（{was.MonthlyIn} → {s.MonthlyIn}）");
    }

    private static void TrialOff(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        w.Cars.SetRest(Express, 1);
        w.Cars.NextDay();
        w.Cars.NextDay();
        need(w.Set(Express)!.Trial, "休車明けに試運転にならない");
        w.Rail.SetTrialsOn([]); // 司令が試運転を取りやめる
        w.Cars.NextDay();
        need(w.Set(Express) is { Trial: true } && w.RunOf(Express) != null, "試運転を取りやめたのに運用に戻る");
        w.Cars.NextDay();
        need(w.Set(Express) is { Trial: false }, "試運転が済んでも戻らない");
    }

    private sealed class Clock : TimeProvider
    {
        // 日本時間の 12月28日 1時（協定世界時ではまだ 27日）
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 27, 16, 0, 0, TimeSpan.Zero);
    }

    private sealed class World : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("gokko-car-inspect-");
        public readonly RailData Rail;
        public CarAssign Cars;
        public string Dir => _temp.FullName;
        public string File => Path.Combine(Dir, CarAssign.DaysFile);

        public World(string dir)
        {
            foreach (var f in Directory.GetFiles(dir, "Car*.csv")) System.IO.File.Copy(f, Path.Combine(Dir, Path.GetFileName(f)));
            Rail = RailData.Load(dir, GameData.Load(dir).Line);
            Cars = Open();
        }

        private CarAssign Open()
        {
            var cars = new CarAssign(new GameClock(), Rail, Dir, null, new Clock());
            cars.TrialsDecided += u => Rail.SetTrialsOn(u);
            Rail.SetTrialsOn(cars.Start());
            return cars;
        }

        public void Reload() => Cars = Open();
        public void Edit(Action<JsonNode> edit)
        {
            var st = JsonNode.Parse(System.IO.File.ReadAllText(File))!;
            edit(st);
            System.IO.File.WriteAllText(File, st.ToJsonString());
            Reload();
        }
        public CarAssign.SetView? Set(string id) => Cars.Days().Sets.FirstOrDefault(s => s.Set == id);
        /// <summary>その編成が走っている運行。</summary>
        public string? RunOf(string id) => Cars.All().List.FirstOrDefault(a => a.Parts.Any(p => p.Set == id))?.Unyo;
        public void Dispose() { try { _temp.Delete(true); } catch (IOException) { } }
    }
}
