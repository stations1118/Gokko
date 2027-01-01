using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using World = Gokko.Tests.PanelOpposingCheck.World;

namespace Gokko.Tests;

/// <summary>
/// 単線区間の方向（SectionDirections）: どの扱い方で取っても、向かい合う出発が同時に開通しないこと。列車が抜けたら反対向きが取れること。
/// 組み合わせは進路の判断と盤を本物のまま動かす（実時間で1分ほど）。
/// </summary>
public static class SectionDirectionCheck
{
    private enum By { 自動, 司令員, 手動進路, 盤の集中, 盤の駅扱い, 人間卒業モード }

    public static int Run(string root)
    {
        var bad = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Case(string name, Action<Action<bool, string>> play)
        {
            try { play((ok, what) => { if (!ok) bad.Enqueue($"{name}: {what}"); }); }
            catch (Exception e) { bad.Enqueue($"{name}: {e}"); }
        }
        Case("転換の条件", Rules);
        var modes = Enum.GetValues<By>();
        var jobs = modes.SelectMany(a => modes.Select(b => (Name: $"藤江 15R（{a}）→ 水越 13L（{b}）", Play: (Action<World, Action<bool, string>>)((w, need) => Pair(w, a, b, need)))))
            .Append(("再起動直後", Restart)).Append(("入換の進路", Shunts)).ToList();
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = 20 }, j => Case(j.Name, need =>
        {
            var temp = Directory.CreateTempSubdirectory("gokko-section-");
            using var w = new World(root, temp.FullName);
            j.Play(w, (ok, what) => need(ok, ok ? "" : $"{what}（{w.Text()}、藤江〜水越 {w.Central.SectionDir(("TH64", "TH63"))}）"));
        }));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Console.WriteLine($"単線区間の方向: {(bad.IsEmpty ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.IsEmpty ? 0 : 1;
    }

    private const string Fujie = "藤江連動装置", Mizukoshi = "水越連動装置";

    /// <summary>上り 1604A の藤江 15R を first で取り、水越駅間へ進む間、下り 1541 の水越 13L を second で取ろうとする。上りが着いたら取れる。</summary>
    private static void Pair(World w, By first, By second, Action<bool, string> need)
    {
        w.Central.SetTrack("1541", "TH64", 1, InstructionSource.Dispatcher);
        w.Central.SetTrack("1604A", "TH63", 1, InstructionSource.Dispatcher);
        w.Central.SetSectionOrder("TH64", "TH63", ["1541", "1604A"], InstructionSource.Dispatcher);
        foreach (var (train, station, by) in new[] { ("1604A", "TH64", first), ("1541", "TH63", second) })
            if (by is By.司令員 or By.手動進路) w.Central.SetHold(train, station, true, InstructionSource.Dispatcher, HoldKind.Depart);
        // 列車が来る前に駅の扱い方を切り替える（自動で先に取らせない）
        Setup(w, first, "TH64", "98"); Setup(w, second, "TH63", "99");
        w.Run(1);
        w.At("1604A", "TH64_15LT"); w.Run(1);
        Throw(w, first, "TH64", "16", "15", "R");
        need(Until(w, 9, () => Take(w, first, "1604A", "TH64", Fujie, "15R")), "前提: 藤江 15R が開通する");
        w.At("1541", "TH63_15LT"); w.Run(1);
        Throw(w, second, "TH63", "11", "13", "L");
        need(!Until(w, 6, () => Take(w, second, "1541", "TH63", Mizukoshi, "13L")), "藤江 15R が出ているのに、水越 13L が開通した");
        var stops = w.Routes.LeverStopSignals();
        need(stops.Contains("水越下り出発13L") && stops.Contains("水越下り出発13L中継") && !stops.Contains("藤江上り出発15R中継") && !stops.Contains("藤江上り出発15R"), "出発信号機の停止の固定が、区間の方向と合っていない");
        foreach (var on in new[] { new[] { "TH64_15LT", "TH64_15RT" }, ["TH64_15RT"], ["TH64_15RT", "TH64_22T"], ["FMT"] })
        {
            w.At("1604A", on);
            need(!Until(w, 0.8, () => Take(w, second, "1541", "TH63", Mizukoshi, "13L")), $"上りが {string.Join("・", on)} にいるのに、水越 13L が開通した");
            need(w.Central.SectionDir(("TH64", "TH63")) == Dir.Up, $"上りが {string.Join("・", on)} にいるのに、区間の方向が変わった");
        }
        // 出したほうの盤を戻す（駅扱いは方向てこも。両端がそろうまで転換しない）
        if (first is By.盤の集中 or By.盤の駅扱い) w.Op("TH64", "signal", "15", "L");
        w.At("1604A", "TH63_12RT");
        if (first == By.盤の駅扱い)
        {
            need(!Until(w, 3, () => Take(w, second, "1541", "TH63", Mizukoshi, "13L")), "藤江の方向てこが上り向きのままなのに、水越 13L が開通した");
            w.Op("TH64", "direction", "16", "L");
        }
        need(Until(w, 12, () => Take(w, second, "1541", "TH63", Mizukoshi, "13L")), "上りが水越1番線に着いたのに、水越 13L が開通しない");
        need(w.Central.SectionDir(("TH64", "TH63")) == Dir.Down && !w.Routes.LeverStopSignals().Contains("水越下り出発13L"), "水越 13L が開通したのに、区間の方向が下り向きでない");
        need(!w.Dispatch(Fujie, "14R"), "水越 13L が出ているのに、藤江 14R を取れた");
    }

    private static bool Until(World w, double seconds, Func<bool> done)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end;) { w.Run(0.3); if (done()) return true; }
        return false;
    }

    /// <summary>盤の集中は、区間の側でないほうの駅扱いてこ（otherArea）だけを駅扱いにする。</summary>
    private static void Setup(World w, By by, string station, string otherArea)
    {
        if (by == By.盤の集中) w.Local(station, otherArea);
        else if (by == By.盤の駅扱い) w.Local(station);
        else if (by == By.人間卒業モード)
        {
            foreach (var s in GraduateSections.All.Where(s => s.Stations.Contains(station))) w.Central.SetGraduateAllowed(s.Id, true);
            w.Operate(station, "graduate", "on");
        }
    }

    private static void Throw(World w, By by, string station, string direction, string lever, string side)
    {
        if (by == By.盤の駅扱い) w.Op(station, "direction", direction, side);
        if (by is By.盤の駅扱い or By.盤の集中) w.Op(station, "signal", lever, side);
        if (by == By.人間卒業モード) w.Operate(station, "take", lever + side);
    }

    private static bool Take(World w, By by, string train, string station, string interlock, string route) => by switch
    {
        By.自動 => w.Auto(interlock, route),
        By.司令員 => w.Dispatch(interlock, route),
        By.手動進路 => w.Auto(interlock, route) || w.Routes.ManualRoute(train, interlock, route, true).EndsWith("開通させます"),
        _ => w.Holds(station, route)
    };

    /// <summary>進路の記録がない状態から始まっても、区間にいる列車の向きに合わせ、反対向きの出発は取れない。</summary>
    private static void Restart(World w, Action<bool, string> need)
    {
        need(w.Routes.LeverStopSignals().Contains("藤江上り出発15R") && w.Routes.LeverStopSignals().Contains("水越下り出発13L"), "向きが決まる前に、出発信号機が停止になっていない");
        w.Central.SetTrack("1604A", "TH63", 1, InstructionSource.Dispatcher);
        w.At("1604A", "FMT"); w.Run(0.5);
        need(w.Central.SectionDir(("TH64", "TH63")) == Dir.Up, "駅間にいる上り列車の向きにならない");
        need(!w.Dispatch(Mizukoshi, "13L"), "駅間に上り列車がいるのに、水越 13L を取れた");
        w.At("1604A", "TH63_12RT"); w.Run(0.5);
        need(w.Dispatch(Mizukoshi, "13L"), "駅間が空いたのに、水越 13L を取れない");
        w.Dispatch(Mizukoshi, "13L", false);
        // 列車が消えたら、鎖錠も残らない
        need(w.Dispatch(Fujie, "15R"), "水越 13L を取り消したのに、藤江 15R を取れない");
        w.Dispatch(Fujie, "15R", false);
        w.At("1604A", "TH64_15RT"); w.Run(0.5);
        need(!w.Dispatch(Mizukoshi, "13L"), "上りが藤江 15R の内方にいるのに、水越 13L を取れた");
        w.Leave("1604A"); w.Run(0.5);
        need(w.Dispatch(Mizukoshi, "13L"), "列車が消えたのに、水越 13L を取れない");
    }

    /// <summary>入換・場内の進路は単線区間の鎖錠を通らないので、単線区間へ出る出発信号機の進路が混じっていないこと。出発信号機は信号のデータにあること。</summary>
    private static void Shunts(World w, Action<bool, string> need)
    {
        var rail = w.Rail;
        var depart = rail.Stations.Values.Where(s => rail.TouchesSingleTrack(s.Id)).SelectMany(s => s.Routes.Values)
            .SelectMany(r => r.Depart.Values.SelectMany(x => x)).Where(r => r.IsDepartureSignal).ToHashSet();
        need(depart.Count > 20, "前提: 出発の進路を読めている");
        foreach (var s in rail.Stations.Values)
        foreach (var r in s.Routes.Values)
        {
            foreach (var x in r.Shunts.SelectMany(x => x.Routes.Concat(x.ThenRoutes)).Concat(r.ShuntOuts.SelectMany(x => x.Routes.Concat(x.ThenRoutes))).Concat(r.Arrive.Values.SelectMany(x => x)).Where(depart.Contains))
                need(false, $"{s.Name} の入換・場内に出発信号機の進路 {x.Name} がある");
        }
        foreach (var n in w.Routes.LeverStopSignals()) need(rail.Signals.ContainsKey(n), $"信号機 {n} が信号のデータにない");
    }

    /// <summary>区間 A〜B だけを作って、転換の条件を1つずつ確かめる。A は下りを、B は上りを出す駅。</summary>
    private static void Rules(Action<bool, string> need)
    {
        var key = ("A", "B");
        (SectionDirections S, Action<(string Conn, Dir? Dir, float Speed, string[] On)[]> Put) New()
        {
            var s = new SectionDirections();
            s.Define(key, ["M1", "M2"], d => d == Dir.Down ? ["Ai"] : ["Bi"], d => d == Dir.Down ? ["At"] : ["Bt"]);
            var at = 0L;
            return (s, trains =>
            {
                s.Observe(trains.Select(t => new PlayerInfo { ConnectionId = t.Conn, TrainNumber = t.Conn, Mode = ShareMode.Shared, InGame = true, TrainCrewConnected = true, Speed = t.Speed, TrackCircuits = [.. t.On] }), ++at);
                s.Describe(trains.Where(t => t.Dir != null).ToDictionary(t => t.Conn, t => t.Dir!.Value), new Dictionary<string, HashSet<string>>());
                s.Settle(_ => null);
            });
        }
        bool Take(SectionDirections s, Dir d, string owner = "x") => s.Take([(key, d)], owner) == null;

        var (a, put) = New();
        need(Take(a, Dir.Up), "空いている区間で出発を取れない");
        need(a.DirOf(("B", "A")) == Dir.Up, "取ったときに方向が変わらない");
        need(!Take(a, Dir.Down, "y") && Take(a, Dir.Up, "y"), "鎖錠中の区間で、反対向きが取れた・同じ向きが取れない");
        a.SetHolds("x", []);
        need(!Take(a, Dir.Down), "1つ外しただけで、ほかの鎖錠が残っているのに転換した");
        a.SetHolds("y", []);
        need(a.DirOf(key) == Dir.Up, "鎖錠が解けただけで方向が変わった");
        foreach (var on in new[] { "Bi", "M1", "M2" })
        {
            put([("u", Dir.Up, 30, [on])]);
            need(!Take(a, Dir.Down), $"上りが {on} にいるのに転換した");
            put([("?", null, 30, [on])]);
            need(!Take(a, Dir.Down), $"向きの分からない列車が {on} にいるのに転換した");
        }
        put([("u", Dir.Up, 0, ["At", "Ai"])]);
        need(Take(a, Dir.Down), "着いた上りの最後尾が残っているだけなのに、下りを取れない");

        (a, put) = New();
        put([("?", null, 30, ["M1"])]);
        need(a.DirOf(key) == null && !Take(a, Dir.Up) && !Take(a, Dir.Down), "向きの分からない列車だけがいる区間で取れた");
        put([("u", Dir.Up, 30, ["M1"]), ("d", Dir.Down, 30, ["M2"])]);
        need(a.DirOf(key) == null && !Take(a, Dir.Up) && !Take(a, Dir.Down), "向かい合う列車がいる区間で取れた");

        // 着いた列車の最後尾が残っていても、駅間にいる列車の向きで始まる
        (a, put) = New();
        put([("u", Dir.Up, 0, ["At", "Ai"]), ("d", Dir.Down, 30, ["M1"])]);
        need(a.DirOf(key) == Dir.Down, "着いた上りの最後尾があると、駅間の下り列車の向きにならない");
        (a, put) = New();
        put([("u", Dir.Up, 0, ["At", "Ai"])]);
        need(a.DirOf(key) == Dir.Up, "着いた列車だけがいるとき、その列車の向きにならない");

        // 続行の最後尾: B に着いた長い下りが番線に止まっている間も、次の下りは取れる。動き出したら（上り方への出発かもしれない）取れない
        (a, put) = New();
        need(Take(a, Dir.Up), "前提"); a.SetHolds("x", []);
        put([("d", Dir.Down, 0, ["Bt", "Bi"])]);
        need(Take(a, Dir.Down), "着いた下りの最後尾が残っているだけなのに、次の下りを取れない");
        a.SetHolds("x", []); need(Take(a, Dir.Up), "前提: 上りに戻す"); a.SetHolds("x", []);
        put([("d", Dir.Down, 20, ["Bt", "Bi"])]);
        need(!Take(a, Dir.Down), "B の出発信号機の内方で動いている列車がいるのに転換した");

        // 番線で列番を変えた列車: 先に取られた反対向きの出発をふさがない。駅を離れている列車には合わせ、空いたら戻す
        (a, put) = New();
        need(Take(a, Dir.Down), "前提");
        put([("u", Dir.Up, 0, ["Bt", "M2"])]);
        need(a.DirOf(key) == Dir.Down, "番線にかかっている列車で、鎖錠中の方向が変わった");
        put([("u", Dir.Up, 30, ["M2"])]);
        need(a.DirOf(key) == Dir.Up, "駅間に現れた列車の向きにならない");
        put([]);
        need(a.DirOf(key) == Dir.Down, "列車がいなくなっても、鎖錠されている出発の向きに戻らない");

        // 方向てこ: 進路では変わらない。区間が空き、鎖錠がないときだけ、てこの向きへ転換する
        (a, put) = New();
        need(Take(a, Dir.Up), "前提");
        a.Settle(_ => Dir.Down);
        need(a.DirOf(key) == Dir.Up, "反対向きの出発が鎖錠されているのに、方向てこで転換した");
        a.SetHolds("x", []); a.Settle(_ => Dir.Down);
        need(a.DirOf(key) == Dir.Down && !Take(a, Dir.Up) && Take(a, Dir.Down), "方向てこの向きの出発だけが取れる状態にならない");
    }
}
