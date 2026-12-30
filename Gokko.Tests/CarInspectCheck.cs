using System.Text.Json;
using System.Text.Json.Nodes;
using Gokko.Common;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 車両の検査の周期・休車・休車明けの試運転（CarAssign）。本番と同じ表を一時フォルダに写して、日を進めて確かめる（サーバーは起動しない）。--data で見る。
///  ・周期の版がない前の記録を読むと、検査の予定だけ振り直す。何日目か・手で決めた車両・修繕は残り、元の記録の控えができる。次に読むときは振り直さない
///  ・重要部検査は14日・全般検査は21日で出場し、車両部が試運転に充当して承認するまで運用に戻らない。列車検査・月検査は承認なしで戻る
///  ・所属と入場先: 重要部検査・全般検査は新長野検車区か南吉岡検車区だけ。編成番号のない形式は、江ノ原検車区の1.5倍・2倍を配属する
///  ・日を進めても、どの検査も周期を過ぎず、車両が足りない運行がほとんど出ない（試運転の充当と承認は毎日する）。走行キロの上限に近づいた編成は、日数を待たずに入場する
///  ・週予定に出した明日の運行と入場・出場が、次の日にそのとおりになる（休車・修繕をはさんでも）
///  ・休車の日数だけ月検査・重要部検査・全般検査の期限が延び、列車検査は延びない。試運転が済むまで運用に入らない（特急の編成も）
///  ・特急と一般の相互の充当は手でできて注意が出ず、次の日からの持ち回りでは自動で続かない（週予定で決めた日は別）
///  ・前の版で司令が決めた運行も、車両部が変えられる・元に戻せる。出庫の特発臨の編成は、同じ両数のものに変えられる
///  ・司令は、特発臨を走る車両（出庫は充てた編成、元の列車から立てたものは元の運行）だけを変えられる。あとから変えたほうになる
///  ・長野車は編成番号がなくても手でどの運行にも入り、注意が出ず、車庫に戻ったあとは自動で続かない
///  ・時計が動いて0時を越えたら、3時に（3時をまたいで設定し直したときも）1日だけ進む。二重に進まない
///  ・途中で切り上げると実際の日数だけ延びる。休車にした当日なら取り消せる。司令が試運転を取りやめたら待ち続ける。読み直しても続く
/// </summary>
public static class CarInspectCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        // 一部だけ走らせるとき: GOKKO_CAR_ONLY に検査の名前を「,」で並べる（頭に「-」を付けると、それ以外）
        var only = Environment.GetEnvironmentVariable("GOKKO_CAR_ONLY") ?? "";
        var names = only.TrimStart('-').Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (var (name, check) in new (string, Action<string, Action<bool, string>>)[]
            { ("前の記録", OldRecord), ("周期", Periods), ("走行キロ", Km), ("週予定と実際", Forecast), ("両数の不足", ShortFormation), ("休車", Resting), ("休車の切り上げ", RestCut), ("試運転の取りやめ", TrialOff), ("所属", Depots), ("検査明けの承認", Approve), ("修繕明けの試運転", RepairTrial), ("後運用の差し替え", TurnSwap), ("検査の回送", Ferry), ("途中で折り返す回送", FerryViaTurn), ("試運転の予約", Booking), ("送り込み・返却の予約", FerryBooking), ("通知の号", NoticeNo), ("分類の違う運行への手の充当", Cross), ("車両部の権限", Authority), ("司令の特発臨の編成", RinjiCarsByDispatcher), ("長野車", Nagano), ("0時を越えたあとの次の日", Midnight) }.Where(x => names.Length == 0 || names.Contains(x.Item1) != only.StartsWith('-')))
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

    /// <summary>「周期」で使う乱数の種。1回の抽選の当たり外れで合否が変わらないように、決まった種をいくつも走らせて合計で見る。</summary>
    private const int PeriodSeeds = 12;

    private static void Periods(string dir, Action<bool, string> need)
    {
        // 測るとき: GOKKO_CAR_SEEDS に「1-200」のように種の範囲を入れると、合否を決めずに分布だけを出す
        var range = Environment.GetEnvironmentVariable("GOKKO_CAR_SEEDS")?.Split('-').Select(int.Parse).ToArray();
        var seeds = range != null ? Enumerable.Range(range[0], range[^1] - range[0] + 1).ToArray() : Enumerable.Range(1, PeriodSeeds).ToArray();
        var runs = new PeriodRun[seeds.Length];
        Parallel.For(0, seeds.Length, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i => runs[i] = RunPeriod(dir, seeds[i]));
        if (range != null)
        {
            foreach (var r in runs) Console.WriteLine($"種{r.Seed}: 超過 のべ{r.Overs.Count}件・最大{r.MaxOver}日、車両不足 {r.Shorts.Count}件・両数不足 {r.Partial.Count}件 {string.Join("、", r.Overs)}");
            return;
        }
        // 予備が本当に足りない日は、今の決まりでも1〜2日の超過が残る（120種のうち6種）。12種の合計が、抽選の当たり外れでは出ない多さになったら不合格にする。
        // 上限は、120種の分布から12種を選び直したときの、99%の値
        var late = runs.Where(r => r.Overs.Count > 0).ToList();
        need(late.Count <= 3, $"周期を過ぎた編成が出る種が多い（{PeriodSeeds}種のうち{late.Count}種: {string.Join("、", late.Select(r => r.Overs[0]))}）");
        need(runs.Max(r => r.MaxOver) <= 3, $"周期を大きく過ぎた編成がある（{string.Join("、", runs.MaxBy(r => r.MaxOver)!.Overs)}）");
        // 上限は、両数の足りない編成を入れずに空けるようにしたあとの60種の分布から、12種を選び直したときの99%の値
        var shorts = runs.SelectMany(r => r.Shorts).ToList();
        need(shorts.Count <= 308, $"車両が足りない運行が多い（{PeriodSeeds}種の合計 {shorts.Count}件: {string.Join("・", shorts.Take(20))}）");
        var partial = runs.SelectMany(r => r.Partial).ToList();
        need(partial.Count == 0, $"両数の足りない編成が入った運行がある（{partial.Count}件: {string.Join("・", partial.Take(10))}）");
        need(runs.All(r => r.Kinds == 3), $"行われない検査がある（種 {string.Join("・", runs.Where(r => r.Kinds < 3).Select(r => r.Seed))}）");
    }

    private sealed record PeriodRun(int Seed, List<string> Overs, int MaxOver, List<string> Shorts, int Kinds, List<string> Partial);

    /// <summary>1つの種で100日送り、周期を過ぎた編成・車両が足りない運行・行われた検査を集める。</summary>
    private static PeriodRun RunPeriod(string dir, int seed)
    {
        using var w = new World(dir, seed);
        var kinds = new HashSet<string>();
        var (overs, shorts, partial, max) = (new List<string>(), new List<string>(), new List<string>(), 0);
        var full = w.Cars.Week().Unyos.Where(u => u.Need != null).ToDictionary(u => u.Unyo, u => u.Need!.Value);
        for (var i = 0; i < 100; i++)
        {
            w.Cars.NextDay();
            w.Duty();
            var (day, _, sets, _, _) = w.Cars.Days();
            foreach (var s in sets.Where(s => s.Out)) kinds.Add(s.Where.Split('中')[0]);
            foreach (var s in sets.Where(s => !s.Out && (s.DailyIn < 0 || s.MonthlyIn < 0 || s.MajorIn < 0)))
            {
                overs.Add($"種{seed}の{day}日目 {s.Set}（列 {s.DailyIn}・月 {s.MonthlyIn}・大 {s.MajorIn}）");
                max = Math.Max(max, -Math.Min(s.DailyIn, Math.Min(s.MonthlyIn, s.MajorIn)));
            }
            foreach (var a in w.Cars.All().List.Where(a => a.Parts.Count > 0 && a.Cars < full.GetValueOrDefault(a.Unyo))) partial.Add($"種{seed}の{day}日目の運行{a.Unyo}（{a.Sets}）");
            foreach (var a in w.Cars.All().List.Where(a => a.Outcome == "車両が足りません")) shorts.Add($"種{seed}の{day}日目の運行{a.Unyo}");
        }
        return new(seed, overs, max, shorts, new[] { "月検査", "重要部検査", "全般検査" }.Count(kinds.Contains), partial);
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
            var lack = week.Warnings.Any(x => x.StartsWith(week.Days[1]) && x.Contains("足りません")); // 代わりの組成で埋める日は、ほかの運行からも編成を回す
            string Moves(CarAssign.WeekView v, int d) => string.Join(" ", v.Moves.Where(m => m.Day == d).Select(m => $"{m.Set}{(m.Enter ? "入" : "出")}{m.Work}{m.Trial}").Order());
            need(Moves(week, 1) == Moves(now, 0), $"{i + 1}日後: 入場・出場が予定と違う（予定 {Moves(week, 1)} / 実際 {Moves(now, 0)}）");
            if (!lack) foreach (var (was, row) in week.Rows.Zip(now.Rows).Where(x => x.First.Cells[1].Unyo.Length > 0 || x.First.Cells[1].Out))
                need(was.Cells[1].Text == row.Cells[0].Text, $"{i + 1}日後: {row.Set} が予定（{was.Cells[1].Text}）と違う（{row.Cells[0].Text}）");
            w.Duty();
        }
    }

    /// <summary>編成が足りないとき、運行に両数の足りない編成を入れない（組成の表から組み直すか、空ける）。</summary>
    private static void ShortFormation(string dir, Action<bool, string> need)
    {
        static string Pool(World w, string id) => w.Set(id)!.Pool;
        static string First(World w, string pool) => w.Cars.Days().Sets.First(s => s.Pool == pool && !s.Out && s.Where == "江ノ原検車区" && s is { MajorIn: > 30, MonthlyIn: > 8 }).Set;
        // 週予定（明日から）と、今日の割り当てに、両数の足りない運行がない。空いた運行は注意に出る
        void Full(World w, string when, params string[] skip)
        {
            var (week, links) = (w.Cars.Week(), w.Cars.Days().Links);
            foreach (var u in week.Unyos.Where(u => u.Need != null && !skip.Contains(u.Unyo)))
                for (var d = 1; d <= 6; d++)
                {
                    var sets = week.Rows.Where(r => r.Cells[d].Unyo == u.Unyo).ToList();
                    if (sets.Count > 0) need(sets.Sum(r => r.Cars) >= u.Need, $"{when}: {d}日後の運行{u.Unyo} が {string.Join("+", sets.Select(r => r.Set))} だけ（{u.Need}両）");
                    else if (links.TryGetValue(u.Unyo, out var l) && l.Next.Length > 0) need(week.Warnings.Any(x => x.StartsWith(week.Days[d]) && x.Contains($"運行{u.Unyo} ")), $"{when}: {d}日後の運行{u.Unyo} が空いているのに注意が出ない");
                }
        }
        // 車庫にいる編成と、今夜 交換点で車庫に戻る編成を修繕にして、明日の 82（前の日の 80 が交換点）に江原4連を回せなくする
        void Drain(World w, params string[] pools)
        {
            var links = w.Cars.Days().Links;
            foreach (var s in w.Cars.Days().Sets.Where(s => pools.Contains(s.Pool) && (s.Out || w.RunOf(s.Set) is not { } u || links.TryGetValue(u, out var l) && l.Exchange)).ToList())
                w.Cars.SetRepair(s.Set, 30);
        }
        World Base()
        {
            var w = new World(dir, 1);
            // 80 を 2+4 にする（ほかの 2+4 の運行と入れ替える）
            var from = new[] { "80", "82", "84", "86", "98" }.First(u => w.Cars.Of(u)!.Parts.Select(p => Pool(w, p.Set!)).Order().SequenceEqual(new[] { "江原2連", "江原4連" }.Order()));
            w.Edit(st =>
            {
                var today = st["Today"]!;
                var (a, b) = (today["80"]!.DeepClone(), today[from]!.DeepClone());
                (today["80"], today[from], st["WeekPlan"]) = (b, a, new JsonObject());
            });
            return w;
        }

        using (var w = Base())
        {
            Drain(w, "江原4連");
            Full(w, "江原4連がない");
            var held = First(w, "江原2連"); // 予備に回した編成は、組み直しにも使わない
            need(w.Cars.SetWeek(1, held, "", false, CarAssign.ByRollingStock) is null, $"{held} を予備に回せない");
            var plan = w.Cars.Week().Rows.Where(r => r.Cells[1].Unyo == "82").Select(r => r.Set).ToList();
            need(plan.Count > 0 && plan.All(id => Pool(w, id) != "江原4連"), $"明日の運行82 を、代わりの組成で埋めない（{string.Join("+", plan)}）");
            w.Cars.NextDay();
            need(w.Cars.Of("82") is { Cars: 6 } a && a.Parts.Select(p => p.Set!).Order().SequenceEqual(plan.Order()), $"運行82 が予定（{string.Join("+", plan)}）と違う（{w.Cars.Of("82")?.Sets}）");
            need(w.RunOf(held) == null, $"予備に回した {held} が運行{w.RunOf(held)} に入る");
            Full(w, "江原4連がない日の次の日");
        }
        // どの組成でも組めなければ、2連だけを入れずに空けて注意に出す
        using (var w = Base())
        {
            Drain(w, "江原4連", "江原3連", "3020形");
            var spare = w.Cars.Days().Sets.Where(s => s.Pool == "江原2連" && !s.Out && w.RunOf(s.Set) == null).Select(s => s.Set).ToList();
            foreach (var id in spare.Skip(1)) w.Cars.SetRepair(id, 30);
            var week = w.Cars.Week();
            need(week.Rows.All(r => r.Cells[1].Unyo != "82") && week.Warnings.Any(x => x.StartsWith(week.Days[1]) && x.Contains("運行82 は、車庫に同じ表の編成が足りません")), "組めない運行82 が空かないか、注意が出ない");
            Full(w, "どの組成でも組めない");
            w.Cars.NextDay();
            need(w.Cars.Of("82") is null or { Cars: 0 or 6 }, $"運行82 に両数の足りない編成が入る（{w.Cars.Of("82")?.Sets}）");
        }
        // もう両数の足りない編成で走っている運行: 車庫の外で夜を越す間はそのまま、車庫に戻ったら組み直す（前に決めた表に残っていても）
        using (var w = new World(dir, 1))
        {
            var id = First(w, "江原2連");
            w.Edit(st =>
            {
                st["Today"]!["82"] = new JsonObject { ["Parts"] = new JsonArray(id), ["Outcome"] = "", ["From"] = "江ノ原検車区から" };
                var day = (int)st["Day"]!;
                st["WeekPlan"] = new JsonObject(new[] { "84", "86", "98", "80" }.Select((u, i) => KeyValuePair.Create($"{day + 1 + i}", (JsonNode?)new JsonObject { [id] = u })));
            });
            Full(w, "2両だけで走っている", "82", "84");
            w.Cars.NextDay();
            need(w.Cars.Of("84")?.Sets == id, $"車庫の外で夜を越した編成が変わる（{w.Cars.Of("84")?.Sets}）");
            w.Cars.NextDay();
            need(w.Cars.Of("86")?.Cars == 6, $"車庫に戻っても組み直さない（{w.Cars.Of("86")?.Sets}）");
            Full(w, "組み直したあと");
        }
        // 手で決めた編成・車両部の計画の編成は、両数が足りなくても、車庫で夜を越して続きの運行に残る
        using (var w = new World(dir, 1))
        {
            var id = First(w, "江原2連");
            need(w.Cars.SetManual("84", id, CarAssign.ByRollingStock) is null, $"運行84 に {id} を手で入れられない");
            foreach (var u in new[] { "86", "98" })
            {
                need(w.Cars.Week().Rows.First(r => r.Set == id).Cells[1].Unyo == u, $"手で決めた {id} が、週予定で運行{u} に続かない");
                w.Cars.NextDay();
                need(w.Cars.Of(u)?.Sets == id, $"手で決めた {id} が運行{u} に続かない（{w.Cars.Of(u)?.Sets}）");
            }
        }
        using (var w = new World(dir, 1))
        {
            var id = First(w, "江原2連");
            need(w.Cars.SetPlan("86", id) is null, $"運行86 に {id} を計画できない");
            foreach (var u in new[] { "86", "98" })
            {
                w.Cars.NextDay();
                need(w.Cars.Of(u)?.Sets == id, $"計画した {id} が運行{u} に続かない（{w.Cars.Of(u)?.Sets}）");
            }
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
        need(w.Cars.SetManual(other, Local, CarAssign.ByRollingStock) != null, "休車中の編成を手で運用に入れられる");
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

    private static void Depots(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        const string E = "江ノ原検車区", N = "新長野検車区", M = "南吉岡検車区";
        var sets = w.Cars.Days().Sets;
        need(sets.All(s => s.Shop is N or M), "重要部検査・全般検査を、ほかの車庫でする編成がある");
        need(sets.Where(s => s.Home != E).All(s => s.Shop == s.Home), "新長野・南吉岡所属の編成が、所属と違う所に入場する");
        need(sets.Where(s => s.Pool.StartsWith("江原") || s.Pool == "3020形").All(s => s.Home == E) && sets.Where(s => s.Pool == "長野6連").All(s => s.Home == N), "江原・長野の編成の所属が違う");
        var rest = sets.Where(s => s.Model is "4800形" or "5600形" or "4600形" or "50000形").ToList();
        need(rest.All(s => s.Home != E) && rest.Count(s => s.Home == N) > rest.Count(s => s.Home == M) && rest.Any(s => s.Home == M), "4800・5600・4600・50000形の配属が違う");
        var fleet = w.Cars.DepotFleet().ToDictionary(r => r.Model);
        need(fleet["4300形"] == new CarAssign.DepotRow("4300形", 5, 8, 10) && fleet["5320形"] == new CarAssign.DepotRow("5320形", 8, 12, 16), $"編成番号のない形式の配属が違う（{fleet["4300形"]}・{fleet["5320形"]}）");
        need(fleet["3300形"] is { ShinNagano: 0, MinamiYoshioka: 0 } && fleet["4000形"].Enohara == 0, "編成番号のある編成しかない形式に、配属を足している");
        // 所属の列がない前の表でも、編成は読める
        var file = Path.Combine(w.Dir, CarAssign.SetsFile);
        File.WriteAllLines(file, File.ReadAllLines(file).Select(l => string.Join(",", l.Split(',').Take(5))));
        w.Reload();
        need(w.Cars.Days().Sets.Count == sets.Count && w.Set(Local) is { Home: E, Shop: N }, "所属の列がない表を読めない");
    }

    private static void Approve(string dir, Action<bool, string> need)
    {
        foreach (var (kind, days, wait) in new[] { ("重要部検査", 14, "重検明け試運転待ち"), ("全般検査", 21, "全検明け試運転待ち") })
        {
            using var w = new World(dir);
            var id = w.Cars.Days().Sets.First(s => s.Pool == "江原2連" && s.NextMajor == kind && s is { Tonight: true, MajorIn: > 30 }).Set;
            need(w.Cars.SetTrial(id, "390") != null && w.Cars.ApproveTrial(id) != null, "検査をしていない編成を、試運転に充当・承認できる");
            w.Cars.SetEarly(id, kind);
            var stay = 0;
            for (var i = 0; i < 30 && w.Set(id)!.State != wait; i++)
            {
                w.Cars.NextDay();
                if (w.Set(id)!.State == kind) stay++;
                if (stay == 1) need(w.Set(id)!.Where.Contains(w.Set(id)!.Shop), $"{kind}の入場先が出ない（{w.Set(id)!.Where}）");
            }
            need(stay == days, $"{kind}が{days}日で終わらない（{stay}日）");
            var s0 = w.Set(id)!;
            need(s0.State == wait && s0.MonthlyIn == 30 && s0.MajorIn == 90, $"{kind}の周期を、出場した日から数えない（月 {s0.MonthlyIn}・大 {s0.MajorIn}）");
            need(w.Cars.Week().Moves.Any(m => m is { Day: 0, Enter: false, Trial: true } && m.Set == id && m.Place == s0.Shop), $"{kind}の出場が週予定に出ない");
            // 充当するまで待ち続ける。ほかの運行・計画には入れられない
            for (var i = 0; i < 3; i++) w.Cars.NextDay();
            w.Reload();
            need(w.Set(id)!.State == wait && w.RunOf(id) == null, "充当しないのに待ちが終わる");
            need(w.Cars.SetManual("30", id) != null && w.Cars.SetPlan("30", id) != null && w.Cars.SetRepair(id, 3) != null && w.Cars.SetRest(id, 3) != null, $"{wait}の編成を運用・修繕・休車に入れられる");
            need(w.Cars.ApproveTrial(id) != null, "試運転の前に承認できる");
            need(w.Cars.SetTrial(id, "60") != null, "試運転でない運行に充当できる");
            // 検車区の側の試運転 → 返却待ち → 取り消し → もう一度。試運転の運行には、この段階では入れられない
            var u = w.Rail.TrialUnyos().First(x => w.Cars.Of(x) is not { Parts.Count: > 0 });
            need(w.Set(id)!.TrialAt == s0.Shop && w.Cars.SetTrial(id, u) != null && w.Cars.SetManual(u, id, CarAssign.ByRollingStock) is { } no && no.Contains(s0.Shop) && w.Set(id)!.State == wait, "検車区で試運転をする編成を、試運転の運行に入れられる");
            need(w.Cars.SetTrial(id, "試運転") == null && w.Set(id)!.State == "返却待ち" && w.RunOf(id) == null && !w.Rail.TrialsOn.Contains(u), $"検車区の側の試運転で、返却待ちにならない（{w.Set(id)!.State}）");
            need(w.Cars.ApproveTrial(id) != null, "検車区の側の試運転だけで承認できる");
            need(w.Cars.SetTrial(id, "") == null && w.Set(id)!.State == wait, "検車区の側の試運転を取り消せない");
            need(w.Cars.SetTrial(id, "試運転") == null, "もう一度試運転できない");
            const string Home = "江ノ原試運転待ち", Done = "試運転実施済み承認待ち";
            var saved = File.ReadAllText(w.File);
            // 返却の回送がなければ、次の日に江ノ原に戻る。そのあとは線区内の試運転の運行で、承認は最後の1回
            w.Cars.NextDay();
            w.Reload();
            need(w.Set(id) is { State: Home, TrialAt: "" }, $"次の日に江ノ原の試運転待ちにならない（{w.Set(id)!.State}）");
            u = w.Rail.TrialUnyos().First(x => w.Cars.Of(x) is not { Parts.Count: > 0 });
            need(w.Cars.SetTrial(id, u) == null && w.Set(id)!.State == Done, "江ノ原の試運転に充当できない");
            need(w.Cars.SetTrial(id, "") == null && w.Set(id)!.State == Home, "江ノ原の試運転を差し戻すと、江ノ原の試運転待ちに戻らない");
            need(w.Cars.SetTrial(id, u) == null, "江ノ原の試運転に充当し直せない");
            // ほかの編成を手で決めても（SyncTrials）、承認待ちのまま
            var other = w.Cars.Days().Sets.First(s => s.Set != id && !s.Out && w.RunOf(s.Set) is { } r && w.Cars.Of(r)!.Sets == s.Set).Set;
            need(w.Cars.SetManual(w.RunOf(other)!, other, CarAssign.ByRollingStock) == null && w.Set(id)!.State == Done, "ほかの編成を手で決めると、試運転待ちに戻る");
            w.Cars.NextDay();
            need(w.Set(id)!.State == Done, "承認しないのに運用に戻る");
            need(w.Cars.ApproveTrial(id) == null && w.Set(id) is { Out: false, State: "" }, "承認しても運用に戻らない");
            need(w.Cars.Week().Rows.First(r => r.Set == id).Cells.Skip(1).All(c => !c.Out || c.Text == "月検査"), "承認した編成が、週予定で待ちのまま");
            // 前の版で、検車区の側の試運転のあと承認待ちになっていた編成は、そのまま承認できる
            File.WriteAllText(w.File, saved);
            w.Edit(st => (st["Sets"]![id]!["OutReason"], st["Sets"]![id]!["TrialDay"]) = (Done, st["Day"]!.GetValue<int>()));
            need(w.Cars.ApproveTrial(id) == null && w.Set(id) is { Out: false, State: "" }, "前の版の承認待ちを承認できない");
        }
        Pair(dir, need);
        // 反映の前に、試運転の運行に充当して承認待ちになった重検明け: そのまま承認できる
        using var o = new World(dir);
        var before = o.Cars.Days().Sets.First(s => s is { Pool: "江原2連", Out: false }).Set;
        o.Edit(st =>
        {
            var s = st["Sets"]![before]!;
            (s["OutUntil"], s["OutReason"], s["BackFrom"], s["TrialUnyo"], s["TrialDay"]) = ((int)st["Day"]! + 1, "試運転実施済み承認待ち", "重要部検査", "390", (int)st["Day"]!);
        });
        need(o.Set(before)!.TrialRun.StartsWith("運行390") && o.Cars.ApproveTrial(before) == null && o.Set(before) is { Out: false, State: "" }, "反映の前の承認待ちを承認できない");
        // 月検査は1日で終わり、承認なしで戻る
        using var m = new World(dir);
        var mid = m.Cars.Days().Sets.First(s => s is { Pool: "江原2連", Tonight: true, MajorIn: > 40 }).Set;
        m.Cars.SetEarly(mid, "月検査");
        for (var i = 0; i < 12 && m.Set(mid)!.State != "月検査"; i++) m.Cars.NextDay();
        need(m.Set(mid)!.State == "月検査", "月検査に入らない");
        m.Cars.NextDay();
        need(m.Set(mid)!.State == "", $"月検査が1日で終わらない（{m.Set(mid)!.State}）");
    }

    /// <summary>修繕明けの試運転待ち → 充当 → 取り消し → 承認、修繕の取り消し、検査と重なる場合、前の版の記録。</summary>
    private static void RepairTrial(string dir, Action<bool, string> need)
    {
        const string Wait = "修繕明け試運転待ち", Done = "試運転実施済み承認待ち";
        using var w = new World(dir);
        var ids = w.Cars.Days().Sets.Where(s => s is { Pool: "江原2連", Out: false, Tonight: true, MajorIn: > 30 }).Select(s => s.Set).Take(3).ToList();
        var (id, cancel, big) = (ids[0], ids[1], ids[2]);
        need(w.Cars.SetRepair(cancel, 2) == null && w.Cars.SetRepair(cancel, 0) == null && w.Set(cancel) is { Out: false, State: "" }, "修繕の取り消しで、元に戻らない");
        w.Cars.SetRepair(id, 2);
        w.Cars.SetRepair(big, 2);
        w.Edit(st => st["Sets"]![big]!["MajorDay"] = (int)st["Day"]! + 1);
        var kind = w.Set(big)!.NextMajor;
        w.Cars.NextDay();
        need(w.Cars.SetPlan("30", id) != null, "明日 修繕が終わる編成を、試運転の前に次の日の計画へ入れられる");
        w.Cars.NextDay();
        need(w.Set(id)!.State == "修繕", "修繕が早く終わる");
        var ahead = w.Cars.Week();
        w.Cars.NextDay();
        need(ahead.Moves.Any(m => m is { Day: 1, Enter: false, Trial: true, Work: "修繕" } && m.Set == id) && ahead.Rows.First(r => r.Set == id).Cells[1].Text == w.Cars.Week().Rows.First(r => r.Set == id).Cells[0].Text, "修繕明けの日の予定と実際が違う");
        need(w.Set(id) is { Out: true, State: Wait, Repair: false }, $"修繕明けが試運転待ちにならない（{w.Set(id)!.State}）");
        need(w.Set(big)!.State == kind, $"検査の日が来た修繕明けが、続けて入場しない（{w.Set(big)!.State}）");
        need(w.Cars.Week().Moves.Any(m => m is { Day: 0, Enter: false, Trial: true, Work: "修繕" } && m.Set == id), "修繕の出場が週予定に出ない");
        need(w.Cars.Week().Rows.First(r => r.Set == id).Cells.All(c => c.Out), "試運転待ちの編成が週予定で運用に入る");
        w.Cars.NextDay();
        w.Reload();
        need(w.Set(id)!.State == Wait && w.RunOf(id) == null, "充当しないのに待ちが終わる");
        need(w.Cars.SetManual("30", id) != null && w.Cars.SetPlan("30", id) != null && w.Cars.SetRepair(id, 0) != null && w.Cars.SetRepair(id, 3) != null && w.Cars.SetRest(id, 3) != null, "修繕明け試運転待ちの編成を運用・修繕・休車に入れられる");
        var u = w.Rail.TrialUnyos().First(x => w.Cars.Of(x) is not { Parts.Count: > 0 });
        need(w.Cars.SetTrial(id, u) == null && w.Set(id) is { State: Done, TrialAfter: "修繕" }, "試運転に充当できない");
        need(w.Cars.SetTrial(id, "") == null && w.Set(id)!.State == Wait, "差し戻すと修繕明け試運転待ちに戻らない");
        need(w.Cars.SetTrial(id, u) == null && w.Cars.ApproveTrial(id) == null && w.Set(id) is { Out: false, State: "" }, "承認しても運用に戻らない");
        for (var i = 0; i < 30 && w.Set(big)!.State == kind; i++) w.Cars.NextDay();
        need(w.Set(big)!.State == (kind == "重要部検査" ? "重検明け試運転待ち" : "全検明け試運転待ち"), $"続けて入場した編成が、出場のあとの試運転待ちにならない（{w.Set(big)!.State}）");

        // 前の版の記録: 修繕中は終わると試運転待ち。修繕がもう終わっている編成はそのまま
        using var o = new World(dir);
        var two = o.Cars.Days().Sets.Where(s => s is { Pool: "江原2連", Out: false, MajorIn: > 30, MonthlyIn: > 5 }).Select(s => s.Set).Take(2).ToList();
        o.Edit(st =>
        {
            var (running, ended) = (st["Sets"]![two[0]]!, st["Sets"]![two[1]]!);
            (running["OutUntil"], running["OutReason"]) = ((int)st["Day"]! + 1, "修繕");
            (ended["OutUntil"], ended["OutReason"], ended["BackDay"], ended["BackFrom"]) = (0, null, (int)st["Day"]!, "修繕");
        });
        o.Cars.NextDay();
        need(o.Set(two[0])!.State == Wait && o.Set(two[1]) is { State: "" or "月検査" }, $"前の版の記録の修繕が正しく読めない（{o.Set(two[0])!.State} / {o.Set(two[1])!.State}）");
    }

    /// <summary>後運用を差し替えたときの、当日運用の表示・翌日の割り当て・走行キロ（取消・2回・特発臨との重なり・再起動）。</summary>
    private static void TurnSwap(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        var trains = w.Rail.BaseDia.Values.Where(d => d.Unyo != null && d.Stops.Count > 1).OrderBy(d => d.Number, StringComparer.Ordinal).ToList();
        var links = w.Cars.Days().Links;
        var sets = w.Cars.Days().Sets.ToDictionary(s => s.Set);
        string Sets(string u) => w.Cars.Of(u)?.Sets ?? "";
        CarAssignment Row(string u) => w.Cars.All().List.First(a => a.Unyo == u);
        // 車庫で交換せず（夜を車庫で越すと、次の日に車庫の編成と入れ替わることがある）、次の日へそのままつながり、編成が検査にかからない運行
        var depotNight = File.ReadLines(Path.Combine(w.Dir, "CarCycle.csv")).Select(l => l.Split(',')).Where(x => x.Length > 4 && x[4].Contains("車庫")).Select(x => x[0]).ToHashSet();
        bool Plain(string u) => !depotNight.Contains(u) && links.GetValueOrDefault(u) is { Exchange: false, Next.Length: > 0 } && w.Cars.Of(u) is { Parts.Count: > 0 } a
            && a.Parts.All(p => p.Set != null && sets[p.Set] is { Out: false, MajorIn: > 30, MonthlyIn: > 5 });
        // 2つの運行の行き先が入れ替わる差し替えを探して入れる（used の運行は使わない）。次の候補へ進むときに取り消す
        IEnumerable<(DiaTrain A, DiaTrain C, string U, string V)> Swaps(params string[] used)
        {
            foreach (var a in trains.Where(t => Plain(t.Unyo!) && !used.Contains(t.Unyo)))
                foreach (var c in trains.Where(t => t.Unyo != a.Unyo && !used.Contains(t.Unyo) && Plain(t.Unyo!) && links[t.Unyo!].Next != links[a.Unyo!].Next))
                {
                    if (w.Rail.Turns.Set(a.Number, c.Number) != null) continue;
                    w.Cars.SyncTurns();
                    var (u, v) = (a.Unyo!, c.Unyo!);
                    if (Row(u).Turn.EndsWith("運行" + v) && Row(v).Turn.EndsWith("運行" + u)) yield return (a, c, u, v);
                    w.Rail.Turns.Cancel(a.Number);
                    w.Cars.SyncTurns();
                }
        }
        (DiaTrain A, DiaTrain C, string U, string V) Swap() => Swaps().First();
        Dictionary<string, double> Gain(string state, params string[] ids)
        {
            var before = ids.ToDictionary(id => id, id => w.Set(id)!.Km);
            w.Cars.NextDay();
            var gain = ids.ToDictionary(id => id, id => w.Set(id)!.Km - before[id]);
            File.WriteAllText(w.File, state);
            w.Reload();
            return gain;
        }

        // 走行キロの合計を比べるので、入れ替える2つの運行は編成の本数が同じ組にする
        var (a, c, u, v) = Swaps().First(x => w.Cars.Of(x.U)!.Parts.Count == w.Cars.Of(x.V)!.Parts.Count);
        var (su, sv) = (Sets(u), Sets(v));
        var ids = w.Cars.Of(u)!.Parts.Concat(w.Cars.Of(v)!.Parts).Select(p => p.Set!).ToArray();
        need(Row(u).Turn == $"{c.Number} から 運行{v}", $"当日運用に行き先が出ない（{Row(u).Turn}）");
        // 取り消すと、表示が消える
        w.Rail.Turns.Cancel(a.Number);
        w.Cars.SyncTurns();
        need(Row(u).Turn == "" && Row(v).Turn == "" && w.Cars.Days().Links[u].Next == links[u].Next, "取り消しても行き先が戻らない");
        var plain = Gain(File.ReadAllText(w.File), ids);
        need(w.Rail.Turns.Set(a.Number, c.Number) == null, "差し替え直せない");
        w.Cars.SyncTurns();
        var swapped = File.ReadAllText(w.File);
        var gain = Gain(swapped, ids);
        need(ids.Any(id => Math.Abs(gain[id] - plain[id]) > 0.5) && Math.Abs(gain.Values.Sum() - plain.Values.Sum()) < 20, $"走行キロに差し替えが反映されない（{string.Join(" ", ids.Select(id => $"{plain[id]:0}→{gain[id]:0}"))}）");

        // 再起動で差し替えが消えても、記録から次の日へつなぐ
        w.Rail.Turns.Reset();
        w.Reload();
        w.Cars.ClearRinji(); // ロープレ時刻が設定されていない（解除した）あいだは、差し替えを残す
        w.Cars.SyncTurns();
        need(Row(u).Turn == $"{c.Number} から 運行{v}", "再起動すると行き先が消える");
        w.Cars.NextDay();
        need(Sets(links[v].Next) == su && Sets(links[u].Next) == sv, $"翌日の割り当てに反映されない（{Sets(links[v].Next)} / {su}）");
        need(w.Cars.All().List.All(x => x.Turn == ""), "次の日にも行き先の表示が残る");
        // 次の日に、同じ差し替えを取り消して入れ直すと、また反映する
        need(w.Rail.Turns.Set(a.Number, c.Number) == null, "次の日に差し替えられない");
        w.Cars.SyncTurns();
        w.Cars.NextDay();
        w.Rail.Turns.Cancel(a.Number);
        w.Cars.SyncTurns();
        w.Rail.Turns.Set(a.Number, c.Number);
        w.Cars.SyncTurns();
        need(Row(u).Turn.EndsWith("運行" + v), $"取り消して入れ直した差し替えが反映されない（{Row(u).Turn}）");

        // 2回差し替える: 表示の行き先どおりに、次の日へつながる
        links = w.Cars.Days().Links;
        sets = w.Cars.Days().Sets.ToDictionary(s => s.Set);
        w.Cars.ClearRinji();
        w.Rail.Turns.Reset();
        // 3回目は、2組の運行のあいだ（終点と始発がつながる列車）で差し替える。それができる2組を選ぶ
        bool Third(string u, string v)
        {
            foreach (var x in trains.Where(x => x.Unyo == u))
                foreach (var t in trains.Where(t => t.Unyo == v))
                    if (w.Rail.Turns.Set(x.Number, t.Number) == null) return true;
            return false;
        }
        (string U, string V) first = default, second = default;
        var third = false;
        foreach (var f in Swaps())
        {
            foreach (var g in Swaps(f.U, f.V))
                if (Third(f.U, g.U)) { (first, second, third) = ((f.U, f.V), (g.U, g.V), true); break; }
            if (third) break;
        }
        need(third, "3回目の差し替えができない");
        w.Cars.SyncTurns();
        var now = w.Cars.Days().Links;
        var runs = new[] { first.U, first.V, second.U, second.V }.ToDictionary(x => x, x => (Sets: Sets(x), now[x].Next));
        need(runs.Values.Select(x => x.Next).Distinct().Count() == 4, "2回差し替えると、行き先が重なる");
        w.Cars.NextDay();
        foreach (var (unyo, x) in runs) need(Sets(x.Next) == x.Sets, $"2回差し替えた運行{unyo} の翌日が違う（{Sets(x.Next)} / {x.Sets}）");

        // 特発臨の車両交換と重なる: 交換した編成が、差し替えた行き先へ行く
        w.Cars.ClearRinji();
        w.Rail.Turns.Reset();
        links = w.Cars.Days().Links;
        sets = w.Cars.Days().Sets.ToDictionary(s => s.Set);
        (a, c, u, v) = Swap();
        var spare = w.Cars.Days().Sets.First(s => s is { Out: false, Pool: "江原2連", MajorIn: > 30, MonthlyIn: > 5 } && s.Where == "江ノ原検車区").Set;
        w.Cars.SyncRinji([new CarAssign.RinjiCars { Number = "回9999", Parts = [spare], Trains = ["回9999"], Unyo = v, From = c.Number }]);
        need(Row(u).Later.Contains(spare) && !Row(v).Later.Contains(spare), $"差し替えた先の車両交換が、行き先の違う運行に出る（{u}/{v} {a.Number}-{c.Number} {spare} {string.Join(",", Row(u).Later)} / {string.Join(",", Row(v).Later)} {Row(u).Turn} {Row(v).Turn}）");
        w.Cars.NextDay();
        need(Sets(links[v].Next) == spare, $"車両交換した編成が、差し替えた行き先へ行かない（{Sets(links[v].Next)}）");
    }

    /// <summary>併結した2編成の試運転、司令が決めた試運転、特急の編成の承認、起動し直し。</summary>
    private static void Pair(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        const string Wait = "修繕明け試運転待ち", Done = "試運転実施済み承認待ち";
        string[] ids = ["4506F", "4310F", Express];
        // 今日どの運行にも入っていないことにして、待ちにする
        w.Edit(st =>
        {
            foreach (var (_, r) in st["Today"]!.AsObject()) if (r!["Parts"]!.AsArray().Any(p => ids.Contains((string)p!))) r["Parts"] = new JsonArray();
            foreach (var id in ids) { var s = st["Sets"]![id]!; s["OutUntil"] = (int)st["Day"]! + 1; s["OutReason"] = Wait; s["BackFrom"] = "修繕"; }
        });
        need(w.Cars.SetManual("390", "4506F+4310F", CarAssign.ByRollingStock) == null && ids.Take(2).All(id => w.Set(id)!.State == Done), "併結した2編成が承認待ちにならない");
        need(w.Cars.SetTrial("4506F", "") == null && w.Set("4506F")!.State == Wait && w.Set("4310F")!.State == Done && w.RunOf("4310F") == "390" && w.Rail.TrialsOn.Contains("390"), "片方だけ取り消すと、相手の試運転も変わる");
        need(w.Cars.SetTrial("4506F", "390") != null, "ほかの編成が使っている試運転に充当できる");
        need(w.Cars.SetTrial(Express, "392") == null, "特急の編成を試運転に充当できない");
        w.Reload();
        need(w.Rail.TrialsOn.Contains("390") && w.Rail.TrialsOn.Contains("392") && w.Set(Express)!.State == Done, "起動し直すと、充当した試運転が消える");
        need(w.Cars.ApproveTrial(Express) == null && w.Cars.Limit(w.Cars.Of("392")!) == null, "承認した当日に運用制限の注意が出る");
        need(w.Cars.SetManual("394", "4506F", CarAssign.ByDispatcher) == null && w.Set("4506F")!.State == Done, "司令が決めた試運転（前の版の記録）が、承認待ちにならない");
        need(w.Cars.SetTrial("4506F", "") == null && w.Set("4506F")!.State == Wait, "司令が決めた試運転を、車両部が取り消せない");
    }

    private sealed class Clock : TimeProvider
    {
        // 日本時間の 12月28日 1時（協定世界時ではまだ 27日）
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 27, 16, 0, 0, TimeSpan.Zero);
    }

    // 検査の回送: 送り込み → 入場 → 承認 → 返却、空きがないときの繰り越し、取り消し・運休、試運転との重なり、再起動
    private static void Ferry(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        var temp = new TempTrains(w.Dir, w.Rail);
        var shop = temp.StationIdByName("新大路")!;
        var depot = temp.StationIdByName("江ノ原信号場")!;
        string Approve(string number, string unyo, bool outbound, string dep, int track, string purpose = TempTrains.FerryPurpose)
        {
            var spec = new TempTrains.TrainSpec
            {
                Number = number, Unyo = unyo, Type = "回送", Cars = 6,
                Stops =
                [
                    new() { St = outbound ? depot : shop, Stop = "停", Dep = dep, Track = outbound ? track : 4 },
                    new() { St = outbound ? shop : depot, Stop = "停", Arr = TimeSpan.Parse(dep).Add(TimeSpan.FromHours(1)).ToString(@"hh\:mm\:ss"), Track = outbound ? 4 : track },
                ],
            };
            var (id, error, _) = temp.Save(null, number, [spec], "u", "", purpose: purpose);
            need(error == null, $"回送 {number} を保存できる（{error}）");
            if (id == null) return "";
            temp.Act(id, "submit", "u", false, null);
            var approved = temp.Act(id, "approve", "k", true, null);
            need(approved == null, $"回送 {number} を承認できる（{approved}）");
            return id;
        }
        var ids = w.Cars.Days().Sets.Where(s => s.State.Length == 0).Select(s => s.Set).Take(2).ToList();
        var day = w.Cars.Days().Day;
        w.Cars.NextDay(); // 記録を作る
        var outboundGroup = Approve("回9002", "901", true, "10:55:00", 13);
        Approve("回9001", "902", false, "16:00:00", 10);
        need(w.Rail.Ferries.Count == 2, "送り込みと返却の回送がダイヤに重なる");
        need(w.Rail.Ferries.All(f => w.Rail.IsIdleTrial(w.Rail.Dia[w.Rail.Dia.Keys.First(k => k == f.Numbers[0])])), "編成を充てていない回送は走らせない");
        need(w.Rail.DepotClash("390", "390") && !w.Rail.DepotClash("901", "390"), "車庫との重なりは、同じ番線の近い時刻だけ");
        // 列番が同じ臨時列車（保存も承認もできる）を適用している間は、その回送を選べない
        var same = Approve("回9002", "911", true, "10:55:00", 13, "");
        need(temp.Apply(same, true) == null && w.Rail.Ferries.Single(f => f.Unyo == "901").Blocked.Contains("列番") && w.Rail.Ferries.Single(f => f.Unyo == "902").Blocked == "", "列番が重なる臨時列車を適用しても、回送を選べる");
        need(temp.Apply(same, false) == null && w.Rail.Ferries.All(f => f.Blocked == ""), "臨時列車を取り消しても、回送を選べない");
        // 運行番号が同じ臨時列車を適用している間は、その臨時列車の車両を手で決められる
        var shared = Approve("回9012", "901", true, "12:00:00", 13, "");
        need(temp.Apply(shared, true) == null, "回送と運行番号が同じ臨時列車を適用できない");
        // 断る理由が「検査の回送」でないことを見る（編成そのものの断り方は、ここでは問わない）
        bool Refused() => w.Cars.SetManual("901", "5602F", CarAssign.ByRollingStock)?.Contains("検査の回送") == true;
        need(!Refused() && w.Cars.SetManual("901", "") == null, "走れない回送と運行番号が同じ臨時列車の車両を決められない");
        need(temp.Apply(shared, false) == null && Refused(), "回送の運行の車両を手で決められる");
        // 4600形・4800形・5600形: 所定の運行では注意が出て、同じ運行番号で臨時列車を走らせている間は出ない
        string? LimitOf(string unyo, string set) => w.Cars.Limit(new CarAssignment(unyo, "", "", [new CarPart(set, $"{set[..2]}00形", set[1] == '6' && set[0] == '4' ? 4 : 2)]));
        string[] express = ["4601F", "4801F", "5601F"];
        need(express.All(s => LimitOf("68", s) != null) && LimitOf("40", "4801F") != null, "所定の運行に急行系を入れても注意が出ない");
        var onBase = new[] { ("回9968", "68"), ("回9940", "40") }.Select(x => Approve(x.Item1, x.Item2, true, "13:00:00", 13, "")).ToList();
        foreach (var g in onBase) need(temp.Apply(g, true) is null, "所定と同じ運行番号の臨時列車を適用できない");
        bool Quiet(string? t) => t == null || !t.Contains("運行にしか") && !t.Contains("使える形式"); // 編成がたまたま検査中や試運転待ちなら、その注意は出る
        need(express.All(s => Quiet(LimitOf("68", s))) && Quiet(LimitOf("40", "4801F")), "臨時列車の運行に急行系を入れると注意が出る");
        foreach (var g in onBase) temp.Apply(g, false);
        need(express.All(s => LimitOf("68", s) != null), "臨時列車を取り消しても注意が戻らない");
        day = w.Cars.Days().Day;
        w.Edit(st => { foreach (var id in ids) st["Sets"]![id]!["MajorDay"] = day + 1; });
        temp = new TempTrains(w.Dir, w.Rail);
        w.Cars.NextDay();
        var sent = ids.Where(id => w.Set(id)!.State == "送り込み").ToList();
        need(sent.Count == 1, $"期限の来た編成は、空いている回送に自動で充てる（1本に1編成。{string.Join("・", ids.Select(id => w.Set(id)!.State))}）");
        need(w.Rail.FerriesOn.Contains("901"), "編成を充てた回送は走る");
        need(temp.Act(outboundGroup, "withdraw", "u", false, null) != null, "編成を充てた回送のグループを取り下げられる");
        need(temp.Apply(same, true) != null, "編成を充てた回送と重なる臨時列車を適用できる");
        var reset = File.ReadAllText(w.File);
        w.Cars.ResetDays();
        need(w.Rail.FerriesOn.Count == 0, "1日目からやり直しても、充てた回送が残る");
        File.WriteAllText(w.File, reset);
        w.Reload();
        if (sent.Count != 1) return;
        var a = sent[0];
        var b = ids.First(x => x != a);
        need(w.Cars.CancelFerry("901") == null && w.Set(a)!.State == "送り込み待ち" && !w.Rail.FerriesOn.Contains("901"), "運休にすると送り込み待ちに戻る");
        w.Reload();
        need(w.Set(a)!.State == "送り込み待ち", "再起動しても送り込み待ち");
        need(w.Cars.SetFerry(a, "902") != null, "返却の回送には送り込めない");
        need(w.Cars.SetFerry(a, "901") == null && w.Set(a)!.State == "送り込み", "手で回送に充てる");
        w.Reload();
        need(w.Rail.FerriesOn.Contains("901"), "再起動しても回送は走る");
        w.Cars.NextDay();
        need(w.Set(a)!.State is "重要部検査" or "全般検査", $"翌日に入場する（{w.Set(a)!.State}）");
        need(w.Set(b)!.State is "送り込み" or "重要部検査" or "全般検査", $"空きがなかった編成は次の日に送り込む（{w.Set(b)!.State}）");
        for (var i = 0; i < 30 && w.Set(a)!.State != "返却待ち"; i++) { w.Cars.NextDay(); w.Duty(); }
        need(w.Set(a)!.State == "返却待ち", $"検車区の試運転で返却待ち（{w.Set(a)!.State}）");
        for (var i = 0; i < 5 && w.Set(a)!.State != "返却"; i++) w.Cars.NextDay();
        need(w.Set(a)!.State == "返却", $"返却の回送に充てる（{w.Set(a)!.State}）");
        w.Cars.NextDay();
        need(w.Set(a)!.State == "江ノ原試運転待ち", $"返却の翌日は江ノ原試運転待ち（{w.Set(a)!.State}）");
        w.Duty();
        w.Duty();
        need(w.Set(a)!.State.Length == 0, $"江ノ原の試運転と承認で運用に戻る（{w.Set(a)!.State}）");
    }

    // 検車区の側が大路で、途中の駅で番線を移って折り返し、列番が変わる回送
    private static void FerryViaTurn(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        var temp = new TempTrains(w.Dir, w.Rail);
        TempTrains.TrainSpec Run(string unyo, string number, string from, int fromTrack, string dep, string to, int toTrack, string arr) => new()
        {
            Number = number, Unyo = unyo, Type = "回送", Cars = 6,
            Stops =
            [
                new() { St = temp.StationIdByName(from)!, Stop = "停", Dep = dep, Track = fromTrack },
                new() { St = temp.StationIdByName(to)!, Stop = "停", Arr = arr, Track = toTrack }
            ]
        };
        foreach (var (name, trains) in new[]
        {
            ("送り込み", new List<TempTrains.TrainSpec>
            {
                Run("396", "回9597", "江ノ原信号場", 11, "15:47:45", "浜園", 2, "15:55:00"),
                Run("396", "回9696", "浜園", 1, "16:00:00", "大路", 2, "16:58:20")
            }),
            ("返却", new List<TempTrains.TrainSpec>
            {
                Run("398", "回9099", "大路", 2, "10:41:00", "新野崎", 4, "11:37:20"),
                Run("398", "回9198", "新野崎", 2, "11:43:00", "江ノ原信号場", 11, "11:45:30")
            })
        })
        {
            var (id, error, warnings) = temp.Save(null, name, trains, "u", "", purpose: TempTrains.FerryPurpose);
            need(error == null && !warnings.Any(x => x.Contains("検査の回送")), $"{name}を保存できない（{error} {string.Join(" ", warnings)}）");
            need(temp.Act(id, "submit", "u", false, null) == null && temp.Act(id, "approve", "k", true, null) == null, $"{name}を承認できない");
        }
        var runs = string.Join(" / ", w.Rail.Ferries.OrderBy(f => f.Unyo).Select(f => $"{f.Unyo} {(f.Outbound ? "送り込み" : "返却")} {f.Dep:hh\\:mm} {string.Join(",", f.Numbers)} {f.Blocked}".TrimEnd()));
        need(runs == "396 送り込み 15:47 回9597,回9696 / 398 返却 10:41 回9099,回9198", $"折り返す運行が、1つの回送にならない（{runs}）");
    }

    // 江ノ原の試運転の予約。返却の回送は 11:45:30 着なので、当日に選べるのは 12:52 発の394だけ
    private static void Booking(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        var temp = new TempTrains(w.Dir, w.Rail);
        var depot = temp.StationIdByName("江ノ原信号場")!;
        var shop = temp.StationIdByName("大路")!;
        var spec = new TempTrains.TrainSpec
        {
            Number = "回9199", Unyo = "398", Type = "回送", Cars = 6,
            Stops = [new() { St = shop, Stop = "停", Dep = "10:41:00", Track = 2 }, new() { St = depot, Stop = "停", Arr = "11:45:30", Track = 10 }]
        };
        var (group, error, _) = temp.Save(null, "返却", [spec], "u", "", purpose: TempTrains.FerryPurpose);
        need(error == null && temp.Act(group, "submit", "u", false, null) == null && temp.Act(group, "approve", "k", true, null) == null, $"返却の回送を承認できない（{error}）");
        w.Cars.NextDay();
        var two = w.Cars.Days().Sets.Where(x => x is { Out: false, Pool: "江原2連", MajorIn: > 30, MonthlyIn: > 5 }).Select(x => x.Set).Take(2).ToList();
        var (a, b) = (two[0], two[1]);
        void Wait(params string[] ids) => w.Edit(st =>
        {
            foreach (var id in ids)
            {
                var s = st["Sets"]![id]!;
                (s["OutUntil"], s["OutReason"], s["BackFrom"]) = ((int)st["Day"]! + 1, "返却待ち", "重要部検査");
            }
            foreach (var day in st["WeekPlan"]!.AsObject()) foreach (var id in ids) day.Value!.AsObject().Remove(id);
            st["Ferries"] = new JsonObject();
        });
        Wait(a, b);
        var today = w.Cars.Days().Day;
        CarAssign.BookSet? Row(string id) => w.Cars.BookingView().Sets.FirstOrDefault(x => x.Set == id);
        need(Row(a) is { Day: 0 } r && r.From == today + 1 && string.Join(",", r.FirstRuns) == "394", $"返却の日に選べる運行が違う（{string.Join(",", Row(a)?.FirstRuns ?? [])}）");
        need(w.Cars.BookTrial(a, today, "394") != null && w.Cars.BookTrial(a, today + 1, "390") != null, "返却に間に合わない試運転を予約できる");
        need(w.Cars.BookTrial(a, today + 1, "394") == null && Row(a) is { Unyo: "394" }, "次の日の試運転を予約できない");
        need(w.Cars.BookTrial(b, today + 1, "394") != null, "同じ日の同じ運行を、2本が予約できる");
        // 検車区の試運転を取り消すと予約も消え、同じ運行をほかの編成が予約できる
        need(w.Cars.SetTrial(a, "") == null && Row(a) == null && w.Cars.BookTrial(b, today + 1, "394") == null && w.Cars.BookTrial(b, today + 1, "") == null, "取り消した試運転の予約が残る");
        need(w.Cars.SetTrial(a, "試運転") == null && Row(a) is { Day: 0 } && w.Cars.BookTrial(a, today + 1, "394") == null, "予約し直せない");
        need(w.Cars.Week().Rows.First(x => x.Set == a).Cells[1].Text.Contains("試運転394"), $"予約が週予定に出ない（{w.Cars.Week().Rows.First(x => x.Set == a).Cells[1].Text}）");
        // 一覧は予約の日付順（編成番号の順ではない）
        need(w.Cars.BookTrial(b, today + 2, "394") == null && w.Cars.BookTrial(a, today + 3, "394") == null
            && w.Cars.BookingView().Sets.Take(2).Select(x => x.Set).SequenceEqual([b, a]), "試運転の予約が日付順でない");
        need(w.Cars.BookTrial(b, today + 2, "") == null && w.Cars.BookTrial(a, today + 1, "394") == null, "予約を戻せない");
        w.Reload();
        need(Row(a) is { Unyo: "394" }, "起動し直すと予約がなくなる");
        w.Cars.NextDay();
        need(w.Set(a) is { State: "試運転実施済み承認待ち", TrialRun: { } run } && run.Contains("394") && w.RunOf(a) == "394" && w.Rail.TrialsOn.Contains("394"), $"予約した日に充当されない（{w.Set(a)!.State} {Row(a)?.Dropped}）");
        need(w.Cars.FerryView().Runs.Single().Set == a, "返却の日に、回送の充当が外れる");
        // 運休: 司令が運行の車両を保存したあとでも、試運転も外して、予約を外した理由を残す
        need(w.Cars.SetManual("394", a) == null, "司令が試運転の運行を保存できない");
        need(w.Cars.CancelFerry("398") == null && w.Set(a)!.State == "返却待ち" && !w.Rail.TrialsOn.Contains("394") && Row(a) is { Day: 0, Dropped.Length: > 0 }, $"運休で予約が外れない（{w.Set(a)!.State} {Row(a)?.Dropped}）");
        // 当日の予約: 回送に充てたあとなら、間に合う運行はすぐ充当する
        need(w.Cars.SetFerry(a, "398") == null, "回送に充て直せない");
        today = w.Cars.Days().Day;
        need(w.Cars.BookTrial(a, today, "392") != null && w.Cars.BookTrial(a, today, "394") == null && w.Set(a)!.State == "試運転実施済み承認待ち", "当日の予約で充当されない");
        need(w.Cars.SetTrial(a, "") == null && w.Set(a)!.State == "返却" && !w.Rail.TrialsOn.Contains("394"), $"当日の試運転を取り消しても、回送中に戻らない（{w.Set(a)!.State}）");
        need(w.Cars.BookTrial(a, today, "394") == null, "取り消したあと予約し直せない");
        w.Cars.NextDay();
        need(w.Set(a)!.State == "試運転実施済み承認待ち" && w.Cars.ApproveTrial(a) == null && w.Set(a) is { Out: false, State: "" }, $"返却の日の試運転が、次の日に承認待ちでない（{w.Set(a)!.State}）");
        // 前の日に試運転があっても、予約を充当するときに、走らない試運転の運行へ編成を入れない
        Wait(b);
        today = w.Cars.Days().Day;
        need(w.Cars.BookTrial(b, today + 1, "394") == null, "予約できない");
        w.Edit(st =>
        {
            var x = st["Sets"]![a]!;
            (x["OutUntil"], x["OutReason"], x["Returned"]) = ((int)st["Day"]! + 1, "江ノ原試運転待ち", true);
        });
        need(w.Cars.SetTrial(a, "390") == null && w.Rail.TrialsOn.Contains("390"), "前の日の試運転を作れない");
        w.Cars.NextDay();
        need(w.Rail.TrialsOn.SequenceEqual(["394"]) && w.RunOf(b) == "394" && w.Cars.All().List.Where(x => x.Unyo is "390" or "392").All(x => x.Parts.Count == 0), $"走らない試運転の運行に編成が入る（{string.Join(",", w.Cars.All().List.Where(x => x.Unyo is "390" or "392" && x.Parts.Count > 0).Select(x => x.Unyo))}）");
        need(w.Cars.ApproveTrial(b) == null, "承認できない");
        // 回送が臨時列車と重なって次の日に回ると、予約は外れる
        Wait(b);
        today = w.Cars.Days().Day;
        need(w.Cars.BookTrial(b, today + 1, "394") == null, "予約できない");
        var (same, e2, _) = temp.Save(null, "重なる臨時", [spec], "u", "");
        need(e2 == null && temp.Act(same, "submit", "u", false, null) == null && temp.Act(same, "approve", "k", true, null) == null && temp.Apply(same, true) == null, $"重なる臨時列車を適用できない（{e2}）");
        w.Cars.NextDay();
        need(w.Set(b)!.State == "返却待ち" && Row(b) is { Day: 0, Dropped.Length: > 0 }, $"回送が決まらない日の予約が外れない（{w.Set(b)!.State} {Row(b)?.Dropped}）");
        need(temp.Apply(same, false) == null, "臨時列車を取り消せない");
        // 回送が1本もなければ次の日に江ノ原へ戻るので、予約どおり走る
        Wait(b);
        today = w.Cars.Days().Day;
        need(w.Cars.BookTrial(b, today + 1, "394") == null, "予約できない");
        need(temp.Act(group, "withdraw", "u", false, null) == null, "回送を取り下げられない");
        w.Cars.NextDay();
        // 回送が1本もなければ次の日に江ノ原へ戻るので、予約どおり走る
        need(w.Set(b)!.State == "試運転実施済み承認待ち", $"回送がないときに予約が走らない（{w.Set(b)!.State} {Row(b)?.Dropped}）");
    }

    // 送り込み・返却の予約。送り込みは江ノ原 10:55 発（901）、返却は 16:00 発で 17:00 着（902）
    private static void FerryBooking(string dir, Action<bool, string> need)
    {
        using var w = new World(dir, 1); // 選ぶ編成が泊まりの運用に就いていると予約は断られるので、種を決める
        var temp = new TempTrains(w.Dir, w.Rail);
        var shop = temp.StationIdByName("新大路")!;
        var depot = temp.StationIdByName("江ノ原信号場")!;
        string Approve(string number, string unyo, bool outbound, string dep, string arr, int track)
        {
            var spec = new TempTrains.TrainSpec
            {
                Number = number, Unyo = unyo, Type = "回送", Cars = 6,
                Stops =
                [
                    new() { St = outbound ? depot : shop, Stop = "停", Dep = dep, Track = outbound ? track : 4 },
                    new() { St = outbound ? shop : depot, Stop = "停", Arr = arr, Track = outbound ? 4 : track },
                ],
            };
            var (id, error, _) = temp.Save(null, number, [spec], "u", "", purpose: TempTrains.FerryPurpose);
            need(error == null && temp.Act(id!, "submit", "u", false, null) == null && temp.Act(id!, "approve", "k", true, null) == null, $"回送 {number} を承認できない（{error}）");
            return id ?? "";
        }
        w.Cars.NextDay();
        var outGroup = Approve("回9002", "901", true, "10:55:00", "11:55:00", 13);
        Approve("回9001", "902", false, "16:00:00", "17:00:00", 10);
        var two = w.Cars.Days().Sets.Where(x => x is { Out: false, Pool: "江原2連", MajorIn: > 30, MonthlyIn: > 10 }).Select(x => x.Set).Take(2).ToList();
        var (a, b) = (two[0], two[1]);
        int Today() => w.Cars.Days().Day;
        void Near(string id, int inDays) => w.Edit(st =>
        {
            st["Sets"]![id]!["MajorDay"] = (int)st["Day"]! + inDays;
            foreach (var day in st["WeekPlan"]!.AsObject()) day.Value!.AsObject().Remove(id);
        });
        CarAssign.FerryBookSet? Row(string id) => w.Cars.FerryBookingView().Sets.FirstOrDefault(x => x.Set == id);
        Near(a, 6); Near(b, 6);
        var day = Today();
        need(Row(a) is { Outbound: true, Day: 0 } r && r.From <= day + 1 && r.Last == day + 5, $"予約できる日の幅が違う（{Row(a)}）");
        need(w.Cars.BookFerry(a, day + 6, "901") != null, "検査の期限の日に送り込みを予約できる");
        need(w.Cars.BookFerry(a, day + 3, "902") != null, "返却の回送に送り込みを予約できる");
        need(w.Cars.BookFerry(a, day + 3, "901") == null && Row(a) is { Unyo: "901" }, "送り込みを予約できない");
        need(w.Cars.BookFerry(b, day + 3, "901") != null, "同じ日の同じ回送を、2本が予約できる");
        need(w.Cars.Week().Rows.First(x => x.Set == a).Cells[3].Text.Contains("送り込み"), $"予約が週予定に出ない（{string.Join(",", w.Cars.Week().Rows.First(x => x.Set == a).Cells.Select(c => c.Text))}）");
        w.Reload();
        need(Row(a) is { Unyo: "901" }, "起動し直すと予約がなくなる");
        w.Cars.BookFerry(b, day + 4, "901");
        // 一覧は予約の日付順（編成番号の順ではない）
        need(w.Cars.BookFerry(a, day + 5, "901") == null && w.Cars.FerryBookingView().Sets.Take(2).Select(x => x.Set).SequenceEqual([b, a]), "送り込みの予約が日付順でない");
        need(w.Cars.BookFerry(a, day + 3, "901") == null && w.Cars.FerryBookingView().Sets.Take(2).Select(x => x.Set).SequenceEqual([a, b]), "予約の日を戻しても並びが変わらない");
        for (var i = 1; i <= 2; i++)
        {
            w.Cars.NextDay();
            need(w.Set(a)!.State.Length == 0 || w.Set(a)!.State == "月検査", $"予約の日より前に送り込む（{i}日後 {w.Set(a)!.State}）");
        }
        w.Cars.NextDay();
        need(w.Set(a)!.State == "送り込み" && w.Cars.FerryView().Runs.First(x => x.Unyo == "901").Set == a && Row(a) is null or { Day: 0 }, $"予約の日に送り込まない（{w.Set(a)!.State} {Row(a)?.Dropped}）");
        // 回送のグループを取り下げると、予約は外れて理由が残る
        need(Row(b) is { Unyo: "901" }, $"次の予約がなくなった（{Row(b)?.Dropped}）");
        need(temp.Act(outGroup, "withdraw", "u", false, null) != null, "編成を充てた回送は取り下げられる");
        need(w.Cars.CancelFerry("901") == null && temp.Act(outGroup, "withdraw", "u", false, null) == null, "回送を取り下げられない");
        need(w.Cars.FerryBookingView().Sets.FirstOrDefault(x => x.Set == b) is null or { Day: 0, Dropped.Length: > 0 }, $"回送がなくなっても予約が残る（{Row(b)}）");
        need(Row(a) is null or { Dropped.Length: > 0 }, "運休の理由が残らない");
        // 返却: 検査中の編成は、出場と検車区の試運転が済む見込みの次の日から
        day = Today();
        w.Edit(st =>
        {
            var s = st["Sets"]![b]!;
            (s["OutUntil"], s["OutReason"], s["MajorKind"]) = ((int)st["Day"]! + 2, "重要部検査", "全般検査");
            st["FerryBookings"] = new JsonObject();
        });
        need(Row(b) is { Outbound: false, Day: 0 } x && x.From == day + 3, $"返却を予約できる最初の日が違う（{Row(b)}）");
        // 14日より先に出場する編成も、返却と、そのあとの試運転を予約できる
        w.Edit(st => st["Sets"]![b]!["OutUntil"] = (int)st["Day"]! + 20);
        need(Row(b) is { From: var f, Last: var l } && f == day + 21 && l == f + 13 && w.Cars.BookFerry(b, f, "902") == null && w.Cars.BookTrial(b, f + 1, "394") == null && w.Cars.BookFerry(b, f, "") == null, $"入場中の返却を予約できない（{Row(b)}）");
        w.Edit(st => st["Sets"]![b]!["OutUntil"] = (int)st["Day"]! + 2);
        need(w.Cars.BookFerry(b, day + 2, "902") != null && w.Cars.BookFerry(b, day + 3, "902") == null, "返却の予約の日の確かめが違う");
        need(w.Cars.BookTrial(b, day + 2, "394") != null, "返却より前の日の試運転を予約できる");
        need(w.Cars.BookTrial(b, day + 3, "394") != null, "回送が着く前の試運転を予約できる");
        need(w.Cars.BookTrial(b, day + 4, "394") == null, "返却の次の日の試運転を予約できない");
        w.Cars.NextDay(); w.Cars.NextDay(); w.Cars.NextDay(); // 検車区の試運転をしないまま、予約の日になる
        need(w.Set(b)!.State == "重検明け試運転待ち" && Row(b) is { Day: 0, Dropped.Length: > 0 }, $"準備ができていない返却の予約が外れない（{w.Set(b)!.State} {Row(b)?.Dropped}）");
        need(w.Cars.BookingView().Sets.FirstOrDefault(x => x.Set == b) is { Day: 0, Dropped.Length: > 0 }, "返却の予約を外したとき、試運転の予約の理由が出ない");
        // 返却待ちの編成は、予約の日まで回送に充てず、日が来たら充てる
        need(w.Cars.SetTrial(b, "試運転") == null, "検車区の試運転ができない");
        day = Today();
        need(w.Cars.BookFerry(b, day + 2, "902") == null, "返却を予約できない");
        w.Cars.NextDay();
        need(w.Set(b)!.State == "返却待ち", $"予約の日より前に返却する（{w.Set(b)!.State}）");
        w.Cars.NextDay();
        need(w.Set(b)!.State == "返却", $"予約の日に返却しない（{w.Set(b)!.State} {Row(b)?.Dropped}）");
        // 当日の予約は、すぐに充てる。検査を早めると送り込みの予約は外れる
        need(w.Cars.CancelFerry("902") == null && w.Cars.BookFerry(b, Today(), "902") == null && w.Set(b)!.State == "返却", "当日の予約で充当されない");
        Approve("回9004", "903", true, "09:55:00", "10:55:00", 13);
        var c = w.Cars.Days().Sets.First(x => x is { Out: false, Pool: "江原2連", MajorIn: > 30 } && x.Set != a && x.Set != b).Set;
        Near(c, 8);
        need(w.Cars.BookFerry(c, Today() + 3, "903") == null && w.Cars.SetEarly(c, w.Set(c)!.NextMajor) == null && Row(c) is { Day: 0, Dropped.Length: > 0 }, $"検査を早めても予約が残る（{Row(c)}）");
        // 休車・修繕中の編成は送り込みを予約できない
        var rest = w.Cars.Days().Sets.First(x => x is { Out: false, Pool: "江原2連", MajorIn: > 30 } && x.Set != a && x.Set != b && x.Set != c).Set;
        Near(rest, 12);
        w.Cars.SetRest(rest, 2);
        need(w.Cars.BookFerry(rest, Today() + 8, "903") != null, "休車中の編成の送り込みを予約できる");
        // 編成の表から消えた編成の予約があっても、動く
        w.Edit(st => st["FerryBookings"]!["9999F"] = new JsonObject { ["Day"] = (int)st["Day"]! + 3, ["Unyo"] = "903", ["Outbound"] = true, ["Dropped"] = "" });
        need(w.Cars.FerryBookingView().Sets.All(x => x.Set != "9999F"), "表にない編成の予約が残る");
        // 予約の項目がない今の版の記録も、そのまま読める
        var now = Today();
        w.Edit(st => st.AsObject().Remove("FerryBookings"));
        need(Today() == now && w.Cars.FerryBookingView().Sets.All(x => x.Day == 0), "予約の項目がない記録を読めない");
        // 前の版に戻しても読める（知らない項目は読み飛ばす）
        var before = Today();
        w.Edit(st => st["知らない項目"] = new JsonObject { ["x"] = 1 });
        need(Today() == before, "知らない項目があると読めない");
    }

    // 通知の号は発行日ごとの通し番号で、起動し直しても続く
    private static void NoticeNo(string dir, Action<bool, string> need)
    {
        var temp = Directory.CreateTempSubdirectory("gokko-notice-");
        try
        {
            var n = new NoticeNumbers(temp.FullName);
            need(n.Next("2026-12-25", false) == 1 && n.Next("2026-12-25", true) == 1 && n.Next("2026-12-25", true) == 2, "号が順に増えない");
            need(n.Next("2026-12-26", true) == 1 && new NoticeNumbers(temp.FullName).Next("2026-12-25", false) == 3, "発行日ごとに数えない・記録が残らない");
            need(n.Next("12/25", true) == null && n.Next(null, true) == null, "日付でない字を受け付ける");
        }
        finally { temp.Delete(true); }
    }

    private static void Cross(string dir, Action<bool, string> need)
    {
        // 編成の表 → その分類の運行の表（江原4連は特急でなければよい）
        static bool Fits(string pool, string table) => pool switch { "4600形4連" => table == "46-4", "50000形" => table == "特急", _ => table != "特急" };
        string Idle(World w, string pool) => w.Cars.Days().Sets.First(s => s.Pool == pool && !s.Out && s.Where == "江ノ原検車区").Set;
        using (var w = new World(dir, 1))
        {
            var moves = new[] { (Pool: "4600形4連", Unyo: "68"), (Pool: "50000形", Unyo: "70"), (Pool: "江原4連", Unyo: "2") }.Select(x => (x.Pool, x.Unyo, Set: Idle(w, x.Pool))).ToList();
            foreach (var (_, u, id) in moves)
            {
                need(w.Cars.SetManual(u, id, CarAssign.ByRollingStock) is null, $"{id} を運行{u} に手で入れられない");
                need(w.Cars.Of(u) is { } a && w.Cars.Limit(a) is null, $"運行{u} の {id} に注意が出る（{w.Cars.Limit(w.Cars.Of(u)!)}）");
            }
            // 路線の外や駅で夜を越すうちは、続きの運行に残る
            var away = moves.ToDictionary(x => x.Set, x => Away(w, x.Unyo));
            for (var i = 1; i <= 6; i++)
            {
                w.Cars.NextDay();
                w.Duty();
                var (list, week) = (w.Cars.All().List, w.Cars.Week());
                foreach (var (pool, _, id) in moves)
                {
                    foreach (var a in list.Where(a => a.Parts.Any(p => p.Set == id)))
                        need(Fits(pool, a.Table) || away[id].Contains(a.Unyo), $"{i}日後に {id} が自動で運行{a.Unyo} に入る");
                    foreach (var c in week.Rows.First(r => r.Set == id).Cells.Where(c => c.Unyo.Length > 0))
                        need(Fits(pool, week.Unyos.First(x => x.Unyo == c.Unyo).Table) || away[id].Contains(c.Unyo), $"{i}日後の週予定で {id} が自動で運行{c.Unyo} に入る");
                }
                if (i == 1 && away.Values.All(x => x.Count == 0)) need(new[] { "70", "72", "4" }.All(u => list.FirstOrDefault(a => a.Unyo == u) is { Parts.Count: > 0 } a && a.Cars == (u == "4" ? 6 : 4)), "抜けたあとの運行が、ふだんの組成で埋まらない");
            }
        }
        // 車庫の外で夜を越す運行に入れた分類の違う編成は、車庫に戻るまで続きの運行に残る（編成が駅から車庫へ移らない）
        var stayed = 0;
        foreach (var pool in new[] { "4600形4連", "50000形", "江原4連" })
        {
            using var w = new World(dir, 1);
            var id = Idle(w, pool);
            var table = w.Cars.Week().Unyos.ToDictionary(x => x.Unyo, x => x.Table);
            var start = w.Cars.Days().Links.Keys.Order().FirstOrDefault(x => table.TryGetValue(x, out var t) && !Fits(pool, t)
                && Away(w, x) is { Count: > 0 } r && r.All(table.ContainsKey) && w.Cars.SetManual(x, id, CarAssign.ByRollingStock) is null);
            if (start == null) continue;
            var path = Away(w, start);
            stayed++;
            foreach (var next in path)
            {
                w.Cars.NextDay();
                w.Duty();
                need(w.RunOf(id) == next && w.Cars.Of(next) is { } a && w.Cars.Limit(a) is null, $"車庫の外で夜を越した {id} が運行{next} に続かないか、注意が出る（{w.RunOf(id)}）");
            }
            w.Cars.NextDay();
            need(w.Cars.All().List.Where(a => a.Parts.Any(p => p.Set == id)).All(a => Fits(pool, a.Table)), $"車庫に戻ったあとも、{id} が自動で続く");
        }
        need(stayed > 0, "車庫の外で夜を越す、分類の違う運行がない");

        // 週予定で決めた日は、そのとおりに入って注意が出ない
        foreach (var pool in new[] { "4600形4連", "50000形", "江原4連" })
        {
            using var w = new World(dir, 1);
            var id = Idle(w, pool);
            var week = w.Cars.Week();
            var row = week.Rows.First(r => r.Set == id);
            // 両数の合う運行があればそれ
            var u = row.Cross.FirstOrDefault(x => week.Unyos.First(y => y.Unyo == x).Need == row.Cars) ?? row.Cross.FirstOrDefault(x => row.Choices.Contains(x));
            need(u != null && w.Cars.SetWeek(1, id, u, false, CarAssign.ByRollingStock) is null, $"{id} を週予定で分類の違う運行に充てられない");
            if (u == null) continue;
            // 4両の一般車は特急の6両に足りないので、2両を足す
            if (pool == "江原4連") need(w.Cars.SetWeek(1, Idle(w, "江原2連"), u, false, CarAssign.ByRollingStock) is null, "週予定で一般車を特急の6両に足せない");
            w.Cars.NextDay();
            need(w.RunOf(id) == u && w.Cars.Of(u) is { } a && w.Cars.Limit(a) is null, $"週予定で充てた {id} が運行{u} に入らないか、注意が出る");
            var stays = Away(w, u);
            w.Cars.NextDay();
            need(w.Cars.All().List.Where(a => a.Parts.Any(p => p.Set == id)).All(a => Fits(pool, a.Table) || stays.Contains(a.Unyo)), $"週予定の日のあとも、{id} が自動で続く");
        }
    }

    /// <summary>その運行から、車庫で夜を越すまでに続く運行（車庫の外で夜を越さなければ空）。</summary>
    private static List<string> Away(World w, string unyo)
    {
        var depot = File.ReadLines(Path.Combine(w.Dir, "CarCycle.csv")).Select(l => l.Split(',')).Where(x => x.Length > 4 && x[4].Contains("車庫")).Select(x => x[0]).ToHashSet();
        var links = w.Cars.Days().Links;
        var path = new List<string>();
        for (var u = unyo; path.Count < 20 && links.TryGetValue(u, out var l) && !l.Exchange && !depot.Contains(u) && l.Next.Length > 0; u = l.Next) path.Add(l.Next);
        return path;
    }

    private static void Authority(string dir, Action<bool, string> need)
    {
        using var w = new World(dir, 1);
        // 前の版で、司令が運行68 を 4601F に決めた記録
        var auto = w.Cars.Of("68")!.Text;
        w.Edit(st => { st["Manual"] = new JsonObject { ["68"] = new JsonArray("4601F") }; st["ManualBy"] = new JsonObject { ["68"] = "司令" }; });
        need(w.Cars.Of("68")!.Sets == "4601F", "前提: 司令が決めた記録を読めない");
        var idle = w.Cars.Days().Sets.First(s => s.Pool == "江原4連" && !s.Out && s.Where == "江ノ原検車区").Set;
        need(w.Cars.SetManual("68", idle) == null && w.Cars.Of("68")!.Sets == idle, "司令が決めた運行を、車両部が変えられない");
        w.Edit(st => { st["Manual"] = new JsonObject { ["68"] = new JsonArray("4601F") }; st["ManualBy"] = new JsonObject { ["68"] = "司令" }; });
        need(w.Cars.SetManual("68", "") == null && w.Cars.Of("68")!.Text == auto, "司令が決めた運行を、車両部が元に戻せない");

        // 出庫の特発臨の編成
        var two = w.Cars.Days().Sets.Where(s => s.Pool == "江原2連" && !s.Out && s.Where == "江ノ原検車区").Select(s => s.Set).ToList();
        if (two.Count < 2) { need(false, "前提: 車庫に江原2連が2本ない"); return; }
        w.Cars.SyncRinji([new CarAssign.RinjiCars { Number = "回9999", Depot = "江原検", Parts = [two[0]], Trains = ["回9999"] }]);
        var applied = "";
        string? Rinji(string number, string text) => w.Cars.SetRinji(number, text, (n, p) => applied = $"{n}:{string.Join("+", p)}");
        need(Rinji("回9999", idle)?.Contains("2両です") == true, "特発臨の両数を変えられる");
        need(Rinji("回9999", w.Cars.Of("30")!.Sets) != null && Rinji("回9999", "") != null && Rinji("回9998", two[1]) != null && applied == "", "走行中の編成・空・ほかの列番で、特発臨の編成を変えられる");
        need(Rinji("回9999", two[1]) == null && applied == $"回9999:{two[1]}" && w.Cars.RinjiView().Single().Parts.Single() == two[1], "特発臨の編成を変えられない");
        need(w.Set(two[0])!.Where == "江ノ原検車区" && w.Cars.OfTrain("回9999", null)!.Sets == two[1], "変える前の編成が、特発臨に残る");
        need(w.Cars.SetManual("30", two[1]) != null, "特発臨に充てた編成を、ほかの運行に入れられる");
        w.Reload();
        need(w.Cars.RinjiView().Single().Parts.Single() == two[1], "変えた編成が、起動し直すと元に戻る");

        // 日が進むと前の日の特発臨は終わる。取り消して同じ列番で立て直したものは、新しい特発臨として受け取る
        List<CarAssign.RinjiCars> live = [new() { Number = "回9999", Depot = "江原検", Parts = [two[1]], Trains = ["回9999"] }];
        w.Cars.SyncRinji(live);
        w.Cars.NextDay();
        w.Cars.SyncRinji(live);
        need(w.Cars.RinjiView().Count == 0, "前の日の特発臨が、次の日にも残る");
        w.Cars.SyncRinji([]);
        w.Cars.SyncRinji(live);
        need(w.Cars.RinjiView().Count == 1, "次の日に同じ列番で立て直した特発臨を、受け取らない");
        w.Cars.SyncRinji([]);
        w.Cars.NextDay();
        w.Cars.SyncRinji(live);
        need(w.Cars.RinjiView().Count == 1, "前の日に取り消した列番の特発臨を、次の日に受け取らない");
    }

    private static void Nagano(string dir, Action<bool, string> need)
    {
        static bool Loose(CarAssignment? a) => a?.Parts.Any(p => p.Set == null) == true;
        // 編成番号のある長野車を1本空ける（長般-6 の運行で走っていれば、編成番号のない車両に差し替える）
        static string Idle(World w)
        {
            var one = w.Cars.Catalog().Sets.Where(s => s.Pool == "長野6連").OrderBy(s => s.UsedBy != null).First();
            if (one.UsedBy is { } run) w.Cars.SetManual(run, "4500形+4300形");
            return one.Part.Set!;
        }
        using (var w = new World(dir, 1))
        {
            var idle = Idle(w);
            foreach (var (u, text) in new[] { ("68", "4300形"), ("46", "4500形"), ("48", "5320形"), ("82", "5500形+5300形"), ("2", "4000R形"), ("88", idle) })
                need(w.Cars.SetManual(u, text) is null && w.Cars.Of(u) is { Manual: true } a && a.Parts.Count == text.Split('+').Length && w.Cars.Limit(a) is null, $"運行{u} に {text} を手で入れられないか、注意が出る（{w.Cars.Limit(w.Cars.Of(u)!)}）");
            need(w.Cars.SetManual("70", "地下鉄車両") != null && w.Cars.SetManual("70", "9999形 4両") != null, "地下鉄の車両や、表にない形式を入れられる");
            need(w.Cars.SetManual("70", idle)?.Contains("走行中") == true, "ほかの運行で走行中の長野車を入れられる");
            w.Cars.SetManual("88", "");
            need(w.Cars.SetManual("44", idle) is null && w.Cars.Limit(w.Cars.Of("44")!) is null, "形式の決まっている運行44 に、長野車を注意なしで入れられない");
            w.Cars.SetManual("44", "");
            w.Cars.SetRepair(idle, 3);
            need(w.Cars.SetManual("70", idle) != null || w.Cars.Limit(w.Cars.Of("70")!) != null, "修繕中の長野車に注意が出ない");
        }
        // 車庫で夜を越すまでは続きの運行に残り、車庫に戻ったあとは続かない。週予定もそのとおりに出る
        foreach (var (text, table) in new[] { ("4300形", "江般-4"), ("長野", "江般-6"), ("長野", "江般-4"), ("車庫+4300形", "江般-6") })
        {
            using var w = new World(dir, 1);
            var tables = w.Cars.Week().Unyos.ToDictionary(x => x.Unyo, x => x.Table);
            var start = tables.Where(kv => kv.Value == table).Select(kv => kv.Key).OrderByDescending(u => Away(w, u).Count).First();
            var path = Away(w, start);
            need(path.Count > 0, $"前提: {table} に、車庫の外で夜を越す運行がない");
            var cars = text.Replace("車庫", w.Cars.Days().Sets.First(s => s is { Out: false, Pool: "江原2連", MonthlyIn: > 8, MajorIn: > 20 } && s.Where == "江ノ原検車区").Set).Replace("長野", text == "長野" ? Idle(w) : "");
            need(w.Cars.SetManual(start, cars) is null, $"運行{start} に {cars} を入れられない");
            var want = w.Cars.Of(start)!.Text;
            foreach (var next in path)
            {
                var plan = w.Cars.Week();
                need(!plan.Warnings.Any(x => x.StartsWith(plan.Days[1]) && x.Contains($"運行{next} ")), $"{cars} が続く運行{next} に、週予定で注意が出る（{string.Join("、", plan.Warnings.Where(x => x.Contains($"運行{next} ")))}）");
                if (text.EndsWith('形')) need(plan.Unyos.First(x => x.Unyo == next).Loose[1].Text == "4300形", $"週予定の運行{next} に、編成番号のない車両が出ない");
                w.Cars.NextDay();
                w.Duty();
                need(w.Cars.Of(next)?.Text == want && w.Cars.Limit(w.Cars.Of(next)!) is null, $"{cars} が運行{next} に続かないか、注意が出る（{w.Cars.Of(next)?.Text}）");
            }
            for (var i = 0; i < 3; i++)
            {
                var plan = w.Cars.Week().Unyos.Where(x => x.Loose[1].Text.Length > 0).ToList();
                need(plan.Count == 0, $"車庫に戻ったあとの週予定に、{cars} が続く（運行{string.Join("・", plan.Select(x => x.Unyo))}）");
                w.Cars.NextDay();
                w.Duty();
                foreach (var a in w.Cars.All().List.Where(a => tables.TryGetValue(a.Unyo, out var t) && t != "長般-6"))
                {
                    need(!Loose(a), $"車庫に戻ったあとも、編成番号のない車両が自動で運行{a.Unyo} に続く（{a.Text}）");
                    need(!a.Parts.Any(p => p.Set == cars), $"車庫に戻ったあとも、{cars} が自動で運行{a.Unyo} に続く");
                    if (tables[a.Unyo] == table) need(a.Cars == (table == "江般-4" ? 4 : 6), $"抜けたあとの運行{a.Unyo} が、ふだんの両数で埋まらない（{a.Text}）");
                }
            }
        }
        // 翌日計画でも入れられる
        using (var w = new World(dir, 1))
        {
            var u = w.Cars.Tomorrow().First(t => t.CanPlan && w.Cars.Week().Unyos.Any(x => x.Unyo == t.Unyo && x.Table == "江般-4")).Unyo;
            need(w.Cars.SetPlan(u, "地下鉄車両") != null && w.Cars.SetPlan(u, "4300形") == null && w.Cars.Tomorrow().First(t => t.Unyo == u).Plan == "4300形", $"翌日計画で運行{u} に 4300形を入れられない");
            w.Reload();
            need(w.Cars.Week().Unyos.First(x => x.Unyo == u).Loose[1] is { Text: "4300形", Cars: 4 }, "翌日計画の 4300形が、週予定に出ない");
            w.Cars.NextDay();
            need(w.Cars.Of(u) is { } a && a.Text == "4300形" && w.Cars.Limit(a) is null, $"翌日計画の 4300形が、次の日に運行{u} に入らない（{w.Cars.Of(u)?.Text}）");
        }
        // 特急や 4両の運行にも、週予定で両数の合う所なら 4001F を充てられる
        using (var w = new World(dir, 1))
        {
            var row = w.Cars.Week().Rows.First(r => r.Set == "4001F");
            need(row.Cells[1].Editable && row.Choices.Contains("82") && !row.Choices.Contains("68"), $"4001F を週予定で充てられる運行が違う（{string.Join("・", row.Choices)}）");
        }
    }

    /// <summary>司令は、特発臨を走る車両だけを変えられる（出庫は充てた編成、元の列車から立てたものは元の運行）。車両部も同じものを変えられ、あとから変えたほうになる。</summary>
    private static void RinjiCarsByDispatcher(string dir, Action<bool, string> need)
    {
        using var w = new World(dir, 1);
        var central = new CentralControl(w.Game);
        var players = new PlayerRegistry(GameData.Load(dir), central);
        var rinji = new TokuhatsuRinji(w.Rail, central, players, w.Game) { CheckSets = (depot, items) => w.Cars.CheckRinji(depot, items), CarDay = () => w.Cars.DayChanges };
        rinji.Changed += _ => w.Cars.SyncRinji(rinji.DepotCars());
        w.Rail.Turns.Changed += _ => { w.Cars.SyncTurns(); w.Cars.SyncRinji(rinji.DepotCars()); };
        (string? Changed, string? Error) Set(string number, string text) => w.Cars.SetRinjiCars(number, text, rinji);
        string By(string unyo) => JsonNode.Parse(File.ReadAllText(w.File))!["ManualBy"]![unyo]?.ToString() ?? "";
        List<string> Free(string pool) => w.Cars.Catalog().Sets.Where(s => s.Pool == pool && s.UsedBy == null && w.Set(s.Part.Set!) is { Out: false, Where: "江ノ原検車区" }).Select(s => s.Part.Set!).ToList();
        w.Game.Set(new TimeSpan(16, 30, 0), false);
        central.SetDiaMode(true);

        // 元の列車から立てた特発臨: 1684C を新野崎で 9684C にする
        var source = w.Rail.DiaOf("1684C")!;
        players.Add("user", ShareMode.Shared);
        players.ApplyReport("user", new ClientReport { TrainNumber = "1684C", TrainCrewConnected = true, InGame = true, TrackCircuits = [w.Rail.Stations["TH67"].TrackCircuit[source.Stations["TH67"].Track!.Value]] });
        TokuhatsuRinji.Request New(string number, string? train, string? depot, List<string>? sets)
        {
            var r = JsonSerializer.Deserialize<TokuhatsuRinji.Request>(JsonSerializer.Serialize(new { train, station = train == null ? null : "TH67", number, type = depot == null ? "準急" : "普通", dest = "TH65", dep = "16:50", depot, sets, linkTurn = false }), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var (plan, error) = rinji.Draft(r);
            need(error == null, $"前提: 特発臨 {number} の案を引けない（{error}）");
            if (error != null) return r;
            var stops = JsonSerializer.SerializeToNode(plan, new JsonSerializerOptions(JsonSerializerDefaults.Web))!["stops"]!.AsArray();
            return r with { Stops = stops.Select(s => new TokuhatsuRinji.StopSpec(s!["st"]!.ToString(), s["stop"]?.ToString(), s["arr"]?.ToString(), s["dep"]?.ToString(), (int?)s["track"])).ToList() };
        }
        need(rinji.Create(New("9684C", "1684C", null, null)) is var e1 && e1 == null, $"前提: 特発臨 9684C を立てられない（{e1}）");
        var unyo = source.Unyo!;
        need(rinji.SourceUnyo("9684C") == unyo, $"9684C の元の運行が {unyo} でない（{rinji.SourceUnyo("9684C")}）");
        var four = Free("江原4連");
        if (four.Count < 1) { need(false, "前提: 車庫に江原4連がない"); return; }
        var others = w.Cars.All().List.Where(a => a.Unyo != unyo).ToDictionary(a => a.Unyo, a => a.Text);
        need(Set("9684C", four[0]) is { Error: null } c1 && c1.Changed == "運行" + unyo && w.Cars.Of(unyo)!.Sets == four[0] && By(unyo) == "司令", "司令が、特発臨の元の運行の編成を変えられない");
        need(w.Cars.All().List.Where(a => a.Unyo != unyo).All(a => others.GetValueOrDefault(a.Unyo) == a.Text), "特発臨の元の運行のほかの運行まで変わる");
        need(w.Cars.SetManual(unyo, "4300形") == null && w.Cars.Of(unyo)!.Text == "4300形" && By(unyo) == "車両部", "司令が変えた元の運行を、車両部が変えられない");
        need(Set("9684C", four[0]).Error == null && By(unyo) == "司令", "車両部が変えた元の運行を、司令が変えられない");
        need(Set("1684C", "4300形").Error != null && Set("1561", "4300形").Error != null && Set("9999", "4300形").Error != null && Set("9684C", "").Error != null && w.Cars.Of(unyo)!.Sets == four[0], "特発臨でない列車や、空の編成で変えられる");

        // 終点で折り返す特発臨も、元の運行
        var back = New("9684C", "1684C", null, null) with { Train = null, After = "9684C", Station = null, Number = "9687C", Dest = "TH67", Dep = "17:10", Stops = null };
        var (backPlan, backError) = rinji.Draft(back);
        need(backError == null, $"前提: 折返の案を引けない（{backError}）");
        if (backError == null)
        {
            var stops = JsonSerializer.SerializeToNode(backPlan, new JsonSerializerOptions(JsonSerializerDefaults.Web))!["stops"]!.AsArray();
            var e3 = rinji.Create(back with { Stops = stops.Select(s => new TokuhatsuRinji.StopSpec(s!["st"]!.ToString(), s["stop"]?.ToString(), s["arr"]?.ToString(), s["dep"]?.ToString(), (int?)s["track"])).ToList() });
            need(e3 == null && rinji.SourceUnyo("9687C") == unyo, $"折返の特発臨の元の運行が {unyo} でない（{e3}・{rinji.SourceUnyo("9687C")}）");
        }

        // 別の運行の列車の後運用を特発臨にしても、その運行は変えられない。元の列車の前運用を差し替えたら、差し替えたあとの運行
        var other = w.Rail.BaseDia.Values.FirstOrDefault(d => d.Unyo != null && d.Unyo != unyo && d.Number != "1684C" && w.Rail.Turns.Set(d.Number, "9684C") == null);
        need(other != null, "前提: 後運用を 9684C にできる別の運行の列車がない");
        if (other != null)
        {
            need(rinji.SourceUnyo("9684C") == unyo, $"別の運行{other.Unyo} の後運用にした特発臨から、その運行を変えられる");
            w.Rail.Turns.Cancel(other.Number);
        }
        other = w.Rail.BaseDia.Values.FirstOrDefault(d => d.Unyo != null && d.Unyo != unyo && w.Rail.Turns.Set(d.Number, "1684C") == null);
        need(other != null, "前提: 後運用を 1684C にできる別の運行の列車がない");
        if (other != null)
        {
            need(rinji.SourceUnyo("9684C") == other.Unyo, $"1684C の前運用を運行{other.Unyo} に差し替えても、元の運行が {rinji.SourceUnyo("9684C")} のまま");
            w.Rail.Turns.Cancel(other.Number);
        }

        // 出庫の特発臨
        var two = Free("江原2連");
        if (two.Count < 2) { need(false, "前提: 車庫に江原2連が2本ない"); return; }
        need(rinji.Create(New("9688", null, "江原検", [two[0]])) is var e2 && e2 == null, $"前提: 特発臨 9688 を立てられない（{e2}）");
        need(rinji.SourceUnyo("9688") == null, "出庫の特発臨に、元の運行がある");
        need(Set("9688", two[1]) is { Error: null, Changed: "特発臨 9688" } && rinji.DepotCars().Single().Parts.Single() == two[1] && w.Cars.RinjiView().Single().Parts.Single() == two[1], "司令が、出庫の特発臨の編成を変えられない");
        need(w.Cars.SetRinji("9688", two[0], rinji, CarAssign.ByRollingStock) == null && w.Cars.RinjiView().Single().Parts.Single() == two[0], "司令が変えた特発臨を、車両部が変えられない");
        need(Set("9688", "4300形").Error?.Contains("2両です") == true && Set("9688", w.Cars.Of("30")!.Sets).Error != null && Set("9688", "9999F").Error != null, "司令は、両数違い・走行中・表にない編成を特発臨に充てられる");
        need(Set("9684C", two[0]).Error?.Contains("特発臨 9688") == true, "特発臨に充てた編成を、元の運行に入れられる");

        // 出庫の特発臨からつながった所定の列車は、特発臨ではないので変えられない
        var linked = w.Rail.BaseDia.Values.FirstOrDefault(d => d.Unyo != null && w.Rail.Turns.Set("9688", d.Number) == null);
        need(linked != null && rinji.DepotCars().Single().Trains.Contains(linked.Number), "前提: 9688 を所定の列車につなげない");
        if (linked != null) need(Set(linked.Number, two[1]).Error != null && w.Cars.RinjiView().Single().Parts.Single() == two[0], "出庫の特発臨からつながった所定の列番で、編成を変えられる");

        // 日が変わったら、前の日に立てた特発臨からは変えられない（今日の運行は別の車両）
        w.Cars.NextDay();
        need(rinji.SourceUnyo("9684C") == null && Set("9684C", "4300形").Error != null && Set("9688", two[1]).Error != null, "前の日の特発臨から、今日の運行の編成を変えられる");
        rinji.Cancel("9684C");
        need(Set("9684C", "4300形").Error != null, "取り消した特発臨から、元の運行の編成を変えられる");
    }

    private static void Midnight(string dir, Action<bool, string> need)
    {
        // 時刻の並び: 「22:00」は設定し直す、「>03:10」は時計を動かして進める、「次」は［次の日へ］、「再」は再起動（前の時刻から続ける）、「止」「動」は時計
        void Case(string steps, int days, double speed = 1)
        {
            using var w = new World(dir, 1);
            var first = w.Cars.Days().Day;
            void Run(int minutes) { for (var i = 0; i < minutes; i++) { w.Time.Now += TimeSpan.FromMinutes(1 / speed); w.Cars.Tick(); } }
            w.Game.SetSpeed(speed);
            foreach (var x in steps.Split(' '))
            {
                if (x == "次") w.Cars.NextDay();
                else if (x == "止") w.Game.SetRunning(false);
                else if (x == "動") w.Game.SetRunning(true);
                else if (x == "解除") w.Game.Clear();
                else if (x == "再")
                {
                    var (now, running) = (w.Game.Now!.Value, w.Game.IsRunning);
                    w.Time.Now += TimeSpan.FromMinutes(2 / speed);
                    w.Reload();
                    w.Game.Resume(running ? new TimeSpan((now + TimeSpan.FromMinutes(2)).Ticks % TimeSpan.TicksPerDay) : now, running, speed);
                }
                else if (x == "待") Run(600);
                else if (x == "未") w.Time.Now += TimeSpan.FromMinutes(1 / speed); // 次の Tick の前
                else if (x[0] == '>')
                {
                    var left = (TimeSpan.Parse(x[1..]) - w.Game.Now!.Value).TotalMinutes;
                    Run((int)Math.Round(left <= 0 ? left + 1440 : left));
                }
                else w.Game.Set(TimeSpan.Parse(x), true);
            }
            var got = w.Cars.Days().Day - first;
            need(got == days, $"「{steps}」（{speed}倍）で {days}日進むはずが {got}日");
        }
        Case("23:00 05:00", 1);
        Case("23:00 22:30 21:00", 0);
        Case("23:00 >00:30", 0);
        Case("23:00 >00:30 05:30", 1);
        Case("23:00 >00:30 05:30 >10:00", 1);
        Case("23:00 >00:30 17:00", 1);
        Case("23:00 >02:59", 0);
        Case("23:00 >03:01", 1);
        Case("23:00 >05:00 06:00", 1);
        Case("23:00 >02:50 00:10", 0); // 0〜3時のあいだは進めない
        Case("23:00 >02:50 00:10 >03:10", 1);
        Case("22:00 02:00 >03:30", 1);
        Case("23:00 >00:30 22:00", 0);
        Case("23:00 >00:30 22:00 06:00", 1);
        Case("23:00 >00:30 22:00 >03:30", 1);
        Case("23:00 >00:30 次 >03:30", 1);
        Case("23:00 >00:30 次 05:30", 1);
        Case("23:30 次 >03:30", 1);
        Case("23:50 >23:59 未 次 >03:30", 1); // 0時を越えた直後、次の Tick の前に押す
        Case("23:50 >23:59 未 次 05:30", 1);
        Case("23:30 次 >03:30 >03:20", 2);
        Case("10:00 次 >03:30", 2);
        Case("23:59 再 >02:00", 0);
        Case("23:59 再 >03:30", 1);
        Case("23:50 >00:30 再 05:30", 1);
        Case("23:50 >02:59 再", 1);
        Case("23:50 >00:30 再 22:00 再 06:00", 1);
        Case("23:50 >00:30 解除 05:30", 1);
        Case("12:00 >03:10 >03:10 >03:10", 3);
        Case("12:00 >03:10 >03:10", 2, 20);
        Case("23:50 止 待 動 >00:10 止 待", 0);
        Case("23:50 止 待 動 >00:10 止 待 動 >03:10", 1);
        Case("03:10 止 待", 0);

        // 前の版の記録（0時を越えた印がない）を読んでも、日が進まない
        using var old = new World(dir, 1);
        old.Edit(st => { st.AsObject().Remove("PastMidnight"); st.AsObject().Remove("NightDone"); st["LastGameTime"] = "05:20:00"; });
        var day = old.Cars.Days().Day;
        old.Game.Resume(TimeSpan.Parse("05:21"), true, 1);
        old.Cars.Tick();
        old.Time.Now += TimeSpan.FromMinutes(1);
        old.Cars.Tick();
        need(old.Cars.Days().Day == day, "前の版の記録を読むと、日が進む");
    }

    private sealed class MovingTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 27, 16, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class World : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("gokko-car-inspect-");
        public readonly RailData Rail;
        public CarAssign Cars;
        public readonly MovingTime Time = new();
        public GameClock Game = null!;
        private readonly Random _random = Random.Shared;
        public string Dir => _temp.FullName;
        public string File => Path.Combine(Dir, CarAssign.DaysFile);

        public World(string dir, int? seed = null)
        {
            foreach (var f in Directory.GetFiles(dir, "Car*.csv")) System.IO.File.Copy(f, Path.Combine(Dir, Path.GetFileName(f)));
            Rail = RailData.Load(dir, GameData.Load(dir).Line);
            if (seed is { } n) _random = new Random(n);
            Cars = Open();
        }

        private CarAssign Open()
        {
            Game = new GameClock(Time);
            var cars = new CarAssign(Game, Rail, Dir, null, new Clock()) { Rng = _random };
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
        /// <summary>車両部の1日の仕事: 承認待ちを承認し、試運転待ちを空いている試運転の運行に充当する。</summary>
        public void Duty()
        {
            foreach (var s in Cars.Days().Sets.Where(s => s.State == "試運転実施済み承認待ち").ToList()) Cars.ApproveTrial(s.Set);
            foreach (var s in Cars.Days().Sets.Where(s => s.State.EndsWith("試運転待ち") && s.State != "試運転待ち").ToList())
                if (Cars.SetTrial(s.Set, "試運転") != null) Rail.TrialUnyos().Any(u => Cars.SetTrial(s.Set, u) == null);
        }
        public CarAssign.SetView? Set(string id) => Cars.Days().Sets.FirstOrDefault(s => s.Set == id);
        /// <summary>その編成が走っている運行。</summary>
        public string? RunOf(string id) => Cars.All().List.FirstOrDefault(a => a.Parts.Any(p => p.Set == id))?.Unyo;
        public void Dispose() { try { _temp.Delete(true); } catch (IOException) { } }
    }
}
