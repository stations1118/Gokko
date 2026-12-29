using System.Reflection;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 受け持つ車両がない続きの列車を、自動運転で出さないこと（12/29 の不具合）。
/// ・遅れた 1709A の後運用を 1908A に差し替えて、駒野への1往復（回1908A・回1909A）を飛ばすと、その2本が別の編成として館浜・駒野に出ていた
/// ・館浜行の列車を途中の駅で打ち切ると、続きの列車が館浜から出ていた
/// サーバーは起動しない。出すところ（AutoSpawn）だけを時刻を進めて動かすものと、自動運転の周期を回して実際に走らせるものがある。
/// </summary>
public static class SkippedTrainCheck
{
    private const string Tatehama = "TH76";

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var check in new Action<string, Action<bool, string>>[] { Loop, LoopOther, LoopRunning, LoopUndo, OtherUnit, Overnight, LoopArrive, LoopEnd, Cut, CutSplit, CutToggle, CutLate, CutAgain, CutMidway, CutUndo, CutArrive })
            try { check(root, Need); }
            catch (Exception e) { bad.Add($"{check.Method.Name}: {e}"); }
        Console.WriteLine($"受け持つ車両がない続きの列車: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    /// <summary>自動運転列車アリの世界。列車は出るだけで、走らない（周期を回さない）。</summary>
    private sealed class Yard : IDisposable
    {
        public readonly RunOnCheck.World W;
        public readonly HashSet<string> Seen = new();   // 出た列番
        public readonly HashSet<string> Listed = new(); // 出現前の一覧（走行順に入る後運用も）に入った列番
        private TimeSpan _now;

        /// <summary>train を、次に発車する駅に出しておく（ほかの列車は消す）。</summary>
        public Yard(string root, string at, string? train = null)
        {
            W = new RunOnCheck.World(root);
            _now = TimeSpan.Parse(at);
            W.Clock.Set(_now, true);
            W.Ai.SetEnabled(true);
            Spawn();
            if (train == null) return;
            W.Ai.RemoveAll();
            var (ok, message) = W.Ai.Add(train, 0, null);
            if (!ok) throw new InvalidOperationException($"前提: {train} を出す（{message}）");
        }

        public void Spawn()
        {
            typeof(AiTrains).GetMethod("AutoSpawn", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(W.Ai, [new HashSet<string>(), W.Players.Snapshot().ToList(), new Dictionary<string, string>()]);
            Seen.UnionWith(W.Ai.List().Select(t => t.Train));
            Listed.UnionWith(W.Ai.Pending.Concat(W.Ai.FollowPending).Select(p => p.Number));
        }

        /// <summary>1分ずつ進める（2分より飛ばすと、出し直しになる）。番線をふさがないよう、keep のほかの列車は出たら消す。</summary>
        public void Until(string to, params string[] keep)
        {
            for (var end = TimeSpan.Parse(to); _now < end;)
            {
                _now += TimeSpan.FromMinutes(1);
                W.Clock.Set(_now, true);
                foreach (var t in W.Ai.List().Where(t => !keep.Contains(t.Train))) W.Ai.Remove(t.Id);
                Spawn();
            }
        }

        /// <summary>周期を回して進んだ時刻に合わせる。</summary>
        public void Sync()
        {
            _now = W.Clock.Now!.Value;
            typeof(AiTrains).GetField("_lastGame", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(W.Ai, _now);
        }

        public void Forget() { Seen.Clear(); Listed.Clear(); }
        public void Remove(string train) { foreach (var t in W.Ai.List().Where(t => t.Train == train)) W.Ai.Remove(t.Id); }
        public int Notes(string text) => W.Notes().Count(n => n.Contains(text));
        public void Dispose() => W.Dispose();
    }

    /// <summary>1709A → 1908A に差し替えると、回1908A・回1909A は出ない。1709A が走っている間は 1908A も別に出ない。</summary>
    private static void Loop(string root, Action<bool, string> need) => Skip(root, need, "18:50", "19:32", "1709A", "1908A", "回1908A", "回1909A");

    /// <summary>4677D → 回4976 → 回4977 → 4976B も同じ。</summary>
    private static void LoopOther(string root, Action<bool, string> need) => Skip(root, need, "19:00", "19:45", "4677D", "4976B", "回4976", "回4977");

    private static void Skip(string root, Action<bool, string> need, string from, string to, string late, string next, string first, string last)
    {
        using var y = new Yard(root, from, late);
        var error = y.W.Rail.Turns.Set(late, next);
        need(error == null, $"前提: {late} の後運用を {next} に差し替える（{error}）");
        need(y.W.Rail.Turns.TurnOf(y.W.Rail.DiaOf(last)!) == null, $"{last} の後運用が「なし」にならない");
        y.Forget();
        y.Until(to, late);
        foreach (var n in new[] { first, last })
        {
            need(!y.Seen.Contains(n), $"差し替えで飛ばした {n} が出た");
            need(!y.Listed.Contains(n), $"差し替えで飛ばした {n} が、出現前の一覧に入った");
        }
        need(!y.Seen.Contains(next), $"{late} が走っているのに、続きの {next} が別に出た");
        need(y.Notes($"{first}・{last} は、後運用の差し替えで") == 1, $"出さないことの記録が1回でない（{y.Notes($"{first}・{last} は、後運用の差し替えで")}回）");
    }

    /// <summary>飛ばす列車がもう走っていれば消さず、輪の最後の列車の終点で終わる（回1909A から 回1908A には戻らない）。</summary>
    private static void LoopRunning(string root, Action<bool, string> need)
    {
        using var y = new Yard(root, "19:03", "回1908A");
        need(y.W.Rail.Turns.Set("1709A", "1908A") == null, "前提: 差し替える");
        y.Spawn();
        need(y.W.Ai.List().Any(t => t.Train == "回1908A"), "走っている 回1908A が消えた");
        need(y.Notes("走っている 回1908A は、回1909A の終点まで走って終わります") == 1, "走っている列車のことが記録にない");
        need(y.W.Rail.Turns.TurnOf(y.W.Rail.DiaOf("回1908A")!)?.Number == "回1909A", "回1908A が 回1909A に折り返さなくなった");
    }

    /// <summary>差し替えを取り消すと、つながりも元に戻り、前の列車がいなければ今までどおり出る。</summary>
    private static void LoopUndo(string root, Action<bool, string> need)
    {
        using var y = new Yard(root, "18:50", "1709A");
        var turns = y.W.Rail.Turns;
        need(turns.Set("1709A", "1908A") == null && turns.SkippedLoops().Count == 1, "前提: 差し替えで輪が残る");
        need(turns.Cancel("1709A") == null && turns.SkippedLoops().Count == 0, "取り消しても輪が残る");
        need(turns.TurnOf(y.W.Rail.DiaOf("1709A")!)?.Number == "回1908A" && turns.TurnOf(y.W.Rail.DiaOf("回1909A")!)?.Number == "1908A", "取り消しても、後運用が元に戻らない");
        y.Remove("1709A");
        y.Forget();
        y.Until("19:08");
        need(y.Seen.Contains("回1908A"), "取り消したあと、前の列車のいない 回1908A が出ない");

        turns.Set("1709A", "1908A");
        turns.Reset();
        need(turns.SkippedLoops().Count == 0, "ダイヤのリセットで輪が消えない");
    }

    /// <summary>別の運用どうしの差し替えは、どの列車も飛ばさない。</summary>
    private static void OtherUnit(string root, Action<bool, string> need)
    {
        using var w = new RunOnCheck.World(root);
        need(w.Rail.Turns.Set("1382C", "1485C") == null, "前提: 1382C の後運用を 1485C に差し替える");
        need(w.Rail.Turns.SkippedLoops().Count == 0, "別の運用どうしの差し替えで、列車を飛ばしたことになった");
        need(w.Rail.Turns.TurnOf(w.Rail.DiaOf("1382C")!)?.Number == "1485C", "差し替えた後運用にならない");
        var x = w.Rail.Dia.Values.FirstOrDefault(d => d.Number != "1382C" && w.Rail.Turns.TurnOf(d)?.Number == "1483C");
        need(x != null, "1382C のもとの後運用 1483C を受け持つ列車がなくなった");
    }

    /// <summary>1日1周する輪（終夜運転）は、差し替えが入っていても出す。輪の一部を飛ばしたら、飛ばした分だけ出さない。</summary>
    private static void Overnight(string root, Action<bool, string> need)
    {
        using var w = new RunOnCheck.World(root);
        var turns = w.Rail.Turns;
        // 大道寺〜館浜を1日往復して、翌朝、最初の列車に戻る運用を作る
        const string daidoji = "TH65";
        static double At(string? hms) => TimeSpan.Parse(hms!).TotalSeconds is var s && s < 3 * 3600 ? s + 24 * 3600 : s;
        static double Dep(DiaTrain d) => At(d.Stops[0].Dep ?? d.Stops[0].Arr);
        static double Arr(DiaTrain d) => At(d.Stops[^1].Arr ?? d.Stops[^1].Dep);
        var shuttles = w.Rail.Dia.Values.Where(d => d.Next == null && d.Stops.Count > 2 && (d.Stops[0].StationId, d.Stops[^1].StationId) is (daidoji, Tatehama) or (Tatehama, daidoji) && Arr(d) > Dep(d))
            .OrderBy(Dep).ToList();
        var ring = new List<DiaTrain>();
        foreach (var d in shuttles)
            if (ring.Count == 0 || d.Stops[0].StationId == ring[^1].Stops[^1].StationId && Dep(d) > Arr(ring[^1])) ring.Add(d);
        if (ring[^1].Stops[^1].StationId != ring[0].Stops[0].StationId) ring.RemoveAt(ring.Count - 1);
        need(ring.Count >= 6 && Arr(ring[^1]) - Dep(ring[0]) > 12 * 3600, $"前提: 1日の運用を作れる（{string.Join(" ", ring.Select(d => d.Number))}）");
        var put = typeof(TurnChanges).GetMethod("Put", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var d in w.Rail.Dia.Values.Where(d => d.Turn?.Number is { } n && ring.Any(r => r.Number == n))) put.Invoke(turns, [d, null]);
        for (var i = 0; i < ring.Count; i++)
        {
            var nd = ring[(i + 1) % ring.Count];
            put.Invoke(turns, [ring[i], new DiaTurn("折返", nd.Number, nd.Stops[0].Dep, "発")]);
        }
        need(turns.SkippedLoops().Count == 0, $"1日1周する運用を、飛ばした列車と数えた（{string.Join(" ", turns.SkippedLoops().SelectMany(l => l))}）");
        var error = turns.Set(ring[1].Number, ring[4].Number);
        need(error == null, $"前提: 差し替える（{error}）");
        need(turns.SkippedLoops() is [var one] && one.SequenceEqual([ring[2].Number, ring[3].Number]), $"飛ばした分だけにならない（{string.Join(" ", turns.SkippedLoops().SelectMany(l => l))}）");
    }
    /// <summary>館浜行の準急（終点で折り返すもの）と、その続き。</summary>
    private static (string Train, string Next, DiaTrain Dia, DiaTrain NextDia) Semi(RailData rail, string station)
    {
        var d = rail.Dia.Values.Where(d => d.Type == "準急" && d.Unyo != null && d.Stops[^1].StationId == Tatehama && d.Turn is { Kind: "折返", Number: { } n } && rail.DiaOf(n) is { } nd
                && nd.Stops[0].StationId == Tatehama && nd.Stops[0].Dep != null && nd.Type != "回送" && d.Stops.Any(s => s.StationId == station && s.Dep != null))
            .OrderBy(d => d.Stops[^1].Arr, StringComparer.Ordinal).First(d => string.CompareOrdinal(d.Stops[^1].Arr, "12:00") > 0);
        return (d.Number, d.Turn!.Number!, d, rail.DiaOf(d.Turn.Number!)!);
    }

    private static string Plus(string? hms, int minutes) => (TimeSpan.Parse(hms!) + TimeSpan.FromMinutes(minutes)).ToString();

    private static void WithCut(string root, Action<bool, string> need, Action<Yard, string, string, string> then)
    {
        string station, train, next, from, to;
        using (var w = new RunOnCheck.World(root))
        {
            station = w.Rail.Line.StationIdByName("浜園")!;
            var s = Semi(w.Rail, station);
            (train, next) = (s.Train, s.Next);
            from = Plus(s.Dia.Stops.First(x => x.StationId == station).Dep, -6);
            to = Plus(s.NextDia.Stops[0].Dep, 5);
        }
        using var y = new Yard(root, from, train);
        y.W.Central.SetStop(train, station, "打ち切り", InstructionSource.Dispatcher);
        y.Forget();
        then(y, train, next, to);
    }

    /// <summary>館浜行の準急を浜園で打ち切ると、消えたあとも館浜から続きが出ない。</summary>
    private static void Cut(string root, Action<bool, string> need) => WithCut(root, need, (y, train, next, to) =>
    {
        y.Remove(train);
        y.Until(to);
        need(!y.Seen.Contains(next), $"浜園で打ち切った {train} の続きの {next} が、館浜から出た");
        need(!y.Listed.Contains(next), $"浜園で打ち切った {train} の続きの {next} が、出現前の一覧に入った");
        need(y.Notes($"{train} を 浜園 で打ち切ったので、続きの {next}") == 1, $"出さないことの記録が1回でない（{string.Join(" / ", y.W.Notes().Take(5))}）");
        // 浜園より手前から出る列車に戻ったら、そこからは出す
        var skipped = (HashSet<string>)typeof(AiTrains).GetMethod("SkippedTrains", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(y.W.Ai, [new HashSet<string>(), new HashSet<string>()])!;
        var cut = y.W.Rail.Line.ZoneOfStation(y.W.Rail.Line.StationIdByName("浜園")!);
        need(skipped.Count > 0 && skipped.All(n => y.W.Rail.Line.ZoneOfStation(y.W.Rail.DiaOf(n)!.Stops.First(s => s.StationId is { } id && y.W.Rail.Line.ZoneOfStation(id) >= 0).StationId!) > cut),
            $"浜園より手前から出る列車まで出さない（{string.Join(" ", skipped)}）");
    });

    /// <summary>切り離す列車を手前で打ち切ったら、切り離す車両の先の列車（874 → 解874 → 回933）も出ない。</summary>
    private static void CutSplit(string root, Action<bool, string> need)
    {
        string from, to, after, station;
        using (var w = new RunOnCheck.World(root))
        {
            var d = w.Rail.DiaOf("874")!;
            var split = w.Rail.DiaOf("解874")!;
            after = split.Turn!.Number!;
            var i = d.Stops.FindIndex(s => s.StationId == split.Stops[0].StationId);
            var at = d.Stops.Take(i).Last(s => s.Track != null && s.StationId is { } id && w.Rail.Stations[id].RouteControl);
            station = at.StationId!;
            from = Plus(at.Dep ?? at.Arr, -6);
            to = Plus(w.Rail.DiaOf(after)!.Stops[0].Dep, 5);
        }
        foreach (var cut in new[] { true, false })
        {
            using var y = new Yard(root, from, "874");
            if (cut) y.W.Central.SetStop("874", station, "打ち切り", InstructionSource.Dispatcher);
            y.Remove("874");
            y.Forget();
            y.Until(to);
            need(y.Seen.Contains(after) != cut, cut ? $"874 を手前で打ち切ったのに、切り離した車両の {after} が出た" : $"前提: 打ち切らなければ {after} が出る");
        }
    }

    /// <summary>打ち切った列車が走り終えたあと、自動運転列車をナシ → アリにしても、続きは出ない。</summary>
    private static void CutToggle(string root, Action<bool, string> need) => WithCut(root, need, (y, train, next, to) =>
    {
        y.Remove(train);
        y.Spawn();
        y.Until(Plus(to, -10));
        y.W.Ai.SetEnabled(false);
        y.W.Ai.SetEnabled(true);
        y.Forget();
        y.Until(to);
        need(!y.Seen.Contains(train), $"ナシ → アリにしたら、打ち切って走り終えた {train} がまた出た");
        need(!y.Seen.Contains(next), $"ナシ → アリにしたら、打ち切った {train} の続きの {next} が出た");
    });

    /// <summary>遅れで消したあと、手で出し直して打ち切ったら、続きは出ない。</summary>
    private static void CutAgain(string root, Action<bool, string> need) => WithCut(root, need, (y, train, next, to) =>
    {
        ((Dictionary<string, TimeSpan>)typeof(AiTrains).GetField("_lateRemoved", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(y.W.Ai)!)[train] = y.W.Clock.Now!.Value;
        y.Remove(train);
        var (ok, message) = y.W.Ai.Add(train, 0, null);
        need(ok, $"前提: {train} を出し直す（{message}）");
        y.Remove(train);
        y.Until(to);
        need(!y.Seen.Contains(next), $"出し直して打ち切った {train} の続きの {next} が出た");
    });

    /// <summary>遅れで消した列車の続きは、打ち切りの指定があっても、時刻どおり出す。</summary>
    private static void CutLate(string root, Action<bool, string> need) => WithCut(root, need, (y, train, next, to) =>
    {
        ((Dictionary<string, TimeSpan>)typeof(AiTrains).GetField("_lateRemoved", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(y.W.Ai)!)[train] = y.W.Clock.Now!.Value;
        y.Remove(train);
        y.Until(to);
        need(y.Seen.Contains(next), $"遅れで消した {train} の続きの {next} が出ない");
    });

    /// <summary>途中折返しは、折り返す列車のつながりに従う（出さない列車はない）。</summary>
    private static void CutMidway(string root, Action<bool, string> need) => WithCut(root, need, (y, train, next, to) =>
    {
        var station = y.W.Rail.Line.StationIdByName("浜園")!;
        var turned = y.W.Rail.Turns.SetMid(train, next, station, 2, out var error);
        need(turned != null, $"前提: {train} を浜園2番線で {next} に折り返す（{error}）");
        y.Remove(train);
        y.Until(to);
        need(y.Notes("で打ち切ったので") == 0, "途中折返しの続きを出さないことにした");
    });

    /// <summary>打ち切りを取り消すと、続きは今までどおり出る。</summary>
    private static void CutUndo(string root, Action<bool, string> need) => WithCut(root, need, (y, train, next, to) =>
    {
        y.Remove(train);
        y.Spawn();
        need(!y.Listed.Contains(next), $"前提: {next} は出現前の一覧にない");
        y.W.Central.SetStop(train, y.W.Rail.Line.StationIdByName("浜園")!, null, InstructionSource.Dispatcher);
        y.Until(to);
        need(y.Seen.Contains(next), $"打ち切りを取り消しても、{next} が出ない");
    });

    /// <summary>自動運転の周期を回して、列車を実際に走らせる。</summary>
    private static void Live(RunOnCheck.World w, double seconds, Func<bool> done)
    {
        w.Clock.SetSpeed(10); w.Clock.SetRunning(true);
        using var stop = new CancellationTokenSource();
        w.Ai.StartAsync(stop.Token).Wait();
        for (var until = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < until && !done(); Thread.Sleep(50)) w.Turn();
        w.Ai.StopAsync(CancellationToken.None).Wait();
    }

    /// <summary>差し替えた 1709A は、館浜に着いて、そのまま 1908A になる。</summary>
    private static void LoopArrive(string root, Action<bool, string> need)
    {
        using var w = new RunOnCheck.World(root);
        var from = w.Rail.DiaOf("1709A")!.Stops.Last(s => s.Track != null && s.StationId is { } id && id != Tatehama && w.Rail.Stations[id].RouteControl);
        w.Clock.Set(TimeSpan.Parse(from.Dep!) + TimeSpan.FromMinutes(5), false); // 遅れている
        var (ok, message) = w.Ai.Add("1709A", 0, from.Name);
        need(ok, $"前提: 1709A を {from.Name} に出す（{message}）");
        need(w.Rail.Turns.Set("1709A", "1908A") == null, "前提: 差し替える");
        Live(w, 150, () => w.Ai.List().Any(t => t.Train != "1709A"));
        need(w.Ai.List() is [{ Train: "1908A" }], $"1709A が館浜で 1908A にならない（{string.Join("・", w.Ai.List().Select(t => t.Train + " " + t.Where + " " + t.Status))}）");
    }

    private static bool Ended(RunOnCheck.World w) => w.Ai.List().Any(t => t.Status.Contains("に到着（終着）"));

    /// <summary>もう走っている輪の最後の列車（回1909A）は、館浜に着いたら終わる。回1908A に戻って往復し続けない。</summary>
    private static void LoopEnd(string root, Action<bool, string> need)
    {
        using var w = new RunOnCheck.World(root);
        w.Clock.Set(TimeSpan.Parse(w.Rail.DiaOf("回1909A")!.Stops[0].Dep!) - TimeSpan.FromMinutes(1), false);
        var (ok, message) = w.Ai.Add("回1909A", 0, null);
        need(ok, $"前提: 回1909A を出す（{message}）");
        need(w.Rail.Turns.Set("1709A", "1908A") == null, "前提: 差し替える");
        Live(w, 90, () => Ended(w) || w.Ai.List().Any(t => t.Train != "回1909A"));
        need(Ended(w) && w.Ai.List() is [{ Train: "回1909A" }], $"回1909A が館浜で終わらない（{string.Join("・", w.Ai.List().Select(t => t.Train + " " + t.Status))}）");
    }

    /// <summary>浜園で打ち切った準急は、浜園に着いて消える。続きは館浜から出ない。</summary>
    private static void CutArrive(string root, Action<bool, string> need)
    {
        string from, train, next, station;
        DiaTrain dia, nextDia;
        using (var w = new RunOnCheck.World(root))
        {
            station = w.Rail.Line.StationIdByName("浜園")!;
            (train, next, dia, nextDia) = Semi(w.Rail, station);
            from = dia.Stops[dia.Stops.FindIndex(s => s.StationId == station) - 1].Dep!;
        }
        using var y = new Yard(root, Plus(from, -1), train);
        y.W.Ai.SetEnabled(false); // 走らせる間は、ほかの列車を出さない
        var (ok, message) = y.W.Ai.Add(train, 0, null);
        need(ok, $"前提: {train} を出す（{message}）");
        y.W.Central.SetStop(train, station, "打ち切り", InstructionSource.Dispatcher);
        Live(y.W, 60, () => Ended(y.W));
        need(Ended(y.W) && y.W.Ai.List() is [{ } last] && last.Train == train && last.Status.Contains("浜園"), $"前提: 打ち切った {train} が浜園で終わる（{y.W.Ai.List().FirstOrDefault()?.Status}）");
        y.Remove(train); // 終着で消えるまでの実時間（TerminalLinger）は待たない
        // 出た列車の記録（_spawned）を残したまま、出すところだけを動かす
        typeof(AiTrains).GetField("_enabled", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(y.W.Ai, true);
        y.Forget();
        y.Sync();
        y.Until(Plus(nextDia.Stops[0].Dep, 5));
        need(!y.Seen.Contains(next) && !y.Listed.Contains(next), $"浜園で打ち切った {train} の続きの {next} が、館浜から出た");
    }
}