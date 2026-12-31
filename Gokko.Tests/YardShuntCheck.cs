using System.Collections.Concurrent;
using System.Text.Json;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 引上げ線に自動運転の列車を出す・特発臨の構内入換（番線 → 引上げ線 → 番線）。
/// サーバーは起動せず、参加者の一覧・進路の判断・自動運転の列車の周期だけを動かす（<see cref="RunOnCheck.World"/>）。
/// </summary>
public static class YardShuntCheck
{
    private const string Daidoji = "TH65", Shinnozaki = "TH67", Yard = "TH65_YT";

    public static int Run(string root)
    {
        var bad = new ConcurrentQueue<string>();
        void Need(bool ok, string what) { if (!ok) bad.Enqueue(what); }
        Parallel.ForEach(new Action<string, Action<bool, string>>[] { Moves, AddToYard, AddRefused, AddToEnohara, OutAndBack, OutAndBackFree, OutAndAway, Refused, Fax, LongOnEline, ShortOnEline,
                StablingX5, StablingY5, StablingE5, StablingX6, StablingY6, StablingE6, StablingRefused, StablingBase },
            new ParallelOptions { MaxDegreeOfParallelism = 11 }, check =>
            {
                try { check(root, Need); }
                catch (Exception e) { bad.Enqueue($"{check.Method.Name}: {e}"); }
            });
        Console.WriteLine($"引上げ線への出現・特発臨の構内入換: {(bad.IsEmpty ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.IsEmpty ? 0 : 1;
    }

    private static (RunOnCheck.World W, TokuhatsuRinji Rinji) Start(string root, string at, bool dia = true)
    {
        var w = new RunOnCheck.World(root, dia);
        w.Clock.Set(TimeSpan.Parse(at), false);
        var rinji = new TokuhatsuRinji(w.Rail, w.Central, w.Players, w.Clock);
        // Program.cs と同じつなぎ方
        w.Ai.Rinji = rinji;
        w.Routes.RinjiPendingAt = (train, station) => rinji.PendingFor(train) is { } p && p.StationId == station;
        w.Routes.RinjiShuntStart = train => rinji.PendingFor(train) is { } p ? rinji.ShuntStartOf(p.Number) : null;
        rinji.AiCars = w.Ai.CarsNow;
        rinji.Removed += numbers => w.Ai.RemoveNumbers(numbers);
        return (w, rinji);
    }

    private static bool Live(RunOnCheck.World w, double seconds, Func<bool> done)
    {
        w.Ai.StartAsync(default).Wait();
        var ok = false;
        for (var until = DateTime.UtcNow.AddSeconds(seconds); !ok && DateTime.UtcNow < until; Thread.Sleep(50))
        {
            w.Turn();
            ok = done();
        }
        w.Ai.StopAsync(default).Wait();
        return ok;
    }

    private static void Go(RunOnCheck.World w, string at) { w.Clock.Set(TimeSpan.Parse(at), true); w.Clock.SetSpeed(10); }
    private static bool At(RunOnCheck.World w, string train, string circuit) => w.Trains(PlayerRegistry.AiPrefix).Any(p => p.TrainNumber == train && p.Speed == 0 && p.TrackCircuits is [var only] && only == circuit);
    private static string State(RunOnCheck.World w) => $"{w.Clock.Now}・" + string.Join("・", w.Ai.List().Select(t => $"{t.Train} {t.Status}")) + "・" + string.Join(" ", w.Trains(PlayerRegistry.AiPrefix).Select(p => string.Join("+", p.TrackCircuits)));

    private static TokuhatsuRinji.Request Shunt(string? train, string station, string number, string key, string time, string? after = null) =>
        new(train, station, number, "回送", null, null, null, [new(station, "停", null, time, null)], false, After: after, Shunt: key);

    /// <summary>684CX を大道寺に出し、信号制御盤で扱うように、番線から出る引上げの進路（extra があれば、その先の進路も）だけを返して動かす。</summary>
    private static bool Pull(RunOnCheck.World w, string label, Func<bool> done, double seconds = 60)
    {
        var from = w.Rail.BaseDia["684CX"].Stops[^1].Track;
        var st = w.Rail.Stations[Daidoji];
        var o = st.Routes.Values.SelectMany(r => r.ShuntOuts).First(x => x.From == from && x.Label == label);
        var routes = o.Routes.Select(r => new RouteCommand { Interlocking = r.Interlock, RouteName = r.Name }).ToList();
        w.Ai.StartAsync(default).Wait();
        var ok = false;
        for (var until = DateTime.UtcNow.AddSeconds(seconds); !ok && DateTime.UtcNow < until; Thread.Sleep(50))
        {
            foreach (var p in w.Trains(PlayerRegistry.AiPrefix)) w.Ai.Receive(p.ConnectionId, new ClientState { Routes = routes }, null);
            ok = done();
        }
        w.Ai.StopAsync(default).Wait();
        return ok;
    }

    private static bool Stopped(RunOnCheck.World w, string circuit) => w.Trains(PlayerRegistry.AiPrefix).Any(p => p.Speed == 0 && p.TrackCircuits.Contains(circuit));
    private static string On(RunOnCheck.World w) => string.Join("+", w.Trains(PlayerRegistry.AiPrefix).Single().TrackCircuits.Order());

    // ---- 運転課の構内入換: 大道寺の番線 → 線 → 5・6番線 → 線 → 番線 ----

    private static void StablingX5(string root, Action<bool, string> need) => Stabling(root, need, "X線", 5, Dir.Up, 1, 6);
    private static void StablingY5(string root, Action<bool, string> need) => Stabling(root, need, "Y線", 5, Dir.Down, 3, 6);
    private static void StablingE5(string root, Action<bool, string> need) => Stabling(root, need, "E線", 5, Dir.Up, 2, 2);
    private static void StablingX6(string root, Action<bool, string> need) => Stabling(root, need, "X線", 6, Dir.Down, 4, 6);
    private static void StablingY6(string root, Action<bool, string> need) => Stabling(root, need, "Y線", 6, Dir.Up, 1, 6);
    private static void StablingE6(string root, Action<bool, string> need) => Stabling(root, need, "E線", 6, Dir.Down, 3, 2);

    /// <summary>運転課の臨時列車。<see cref="TempTrains"/> の保存先は一時フォルダ、ほかは Program.cs と同じつなぎ方。</summary>
    private static TempTrains Temp(RunOnCheck.World w, DirectoryInfo dir)
    {
        var temp = new TempTrains(dir.FullName, w.Rail) { CarsFor = w.Ai.CarsFor, MaxCarsOn = w.Ai.MaxCarsOn };
        temp.Removed += numbers => w.Ai.RemoveNumbers(numbers);
        return temp;
    }

    /// <summary>
    /// 藤江から大道寺3番線に着く列車 → inVia の線 → 構内入換の列車が yardTrack 番線へ → outVia の線 → 後運用が大道寺 to 番線から出る。
    /// </summary>
    private static List<TempTrains.TrainSpec> Chain(RunOnCheck.World w, string line, int yardTrack, Dir outDir, int to, int cars)
    {
        TempTrains.StopSpec Stop(string st, string? arr, string? dep, int track) => new() { St = st, Stop = "停", Arr = arr, Dep = dep, Track = track };
        TempTrains.TrainSpec Train(string number, params TempTrains.StopSpec[] stops) =>
            new() { Number = number, Unyo = "90", Type = "回送", Cars = cars, Stops = [.. stops] };
        var (far, outNumber) = outDir == Dir.Down ? ("TH66S", "回9005") : ("TH64", "回9004");
        var first = Train("回9001", Stop("TH64", null, "11:58", w.Rail.Stations["TH64"].Routes[Dir.Down].Depart.Keys.Min()), Stop(Daidoji, "12:02", null, 3));
        var yard = Train("回9003", Stop(Daidoji, "12:06", null, yardTrack));
        var next = Train(outNumber, Stop(Daidoji, null, "12:14", to), Stop(far, "12:22", null, w.Rail.Stations[far].Routes[outDir].Arrive.Keys.Min()));
        (first.TurnHow, first.TurnNext, first.TurnTime, first.TurnVia) = ("入換", yard.Number, "12:04", line == "Y線" ? "入換Y線" : line);
        (yard.TurnHow, yard.TurnNext, yard.TurnTime, yard.TurnVia) = ("入換", next.Number, "12:10", line);
        return [first, yard, next];
    }

    private static void Stabling(string root, Action<bool, string> need, string line, int yardTrack, Dir outDir, int to, int cars)
    {
        var (w, _) = Start(root, "12:02:00");
        using var _w = w;
        var dir = Directory.CreateTempSubdirectory("gokko-yard-");
        try
        {
            var name = $"{line}で{yardTrack}番線へ・{to}番線へ";
            var temp = Temp(w, dir);
            var chain = Chain(w, line, yardTrack, outDir, to, cars);
            var (id, error, warnings) = temp.Save(null, name, chain, "u", "");
            need(error == null, $"{name}: 保存できる（{error}）");
            if (error != null) return;
            need(!warnings.Any(x => x.Contains("入換の進路がありません")), $"{name}: 入換の注意が出ない（{string.Join(" ", warnings)}）");
            need(temp.Act(id, "submit", "u", false, null) == null && temp.Act(id, "approve", "k", true, null) == null && temp.Apply(id, true) == null, $"{name}: 適用できる");
            var (first, yard, next) = (chain[0].Number, chain[1].Number, chain[2].Number);
            need(w.Routes.TurnsInPlace(w.Rail.DiaOf(yard)!), $"{name}: {yardTrack}番線に着いたまま {next} になる");

            var st = w.Rail.Stations[Daidoji];
            var (berth, dest) = (st.TrackCircuit[yardTrack], st.TrackCircuit[to]);
            var mid = line switch { "X線" => "TH65_XT", "Y線" => Yard, _ => "TH65_ET" };
            var (ok, message) = w.Ai.Add(first, cars, "大道寺");
            need(ok, $"{name}: {first} を大道寺に出す（{message}）");
            Go(w, "12:02:00");
            var (went, back) = (new HashSet<string>(), new HashSet<string>());
            var (stabled, atDest) = (false, false);
            TimeSpan? left = null;
            var done = Live(w, 200, () =>
            {
                if (w.Trains(PlayerRegistry.AiPrefix) is not [var p]) return false;
                if (!stabled) went.UnionWith(p.TrackCircuits);
                else if (left != null) back.UnionWith(p.TrackCircuits);
                var inBerth = p.TrackCircuits is [var c] && c == berth;
                if (inBerth && p.Speed == 0 && left == null) stabled = true;
                else if (stabled && !inBerth) left ??= w.Clock.Now;
                if (left != null && p.TrainNumber == next && p.Speed == 0 && p.TrackCircuits.Contains(dest)) atDest = true;
                return atDest && !p.TrackCircuits.Contains(dest);
            });
            need(stabled && went.Contains(mid), $"{name}: {line}を通って{yardTrack}番線に入る（{string.Join(" ", went.Order())}・{State(w)}）");
            need(left is { } t && t >= new TimeSpan(12, 9, 25), $"{name}: 入換の時刻まで{yardTrack}番線に止まっている（出た時刻 {left}）");
            need(back.Contains(mid), $"{name}: {line}を通って戻る（{string.Join(" ", back.Order())}）");
            need(atDest && done, $"{name}: {to}番線に入り、{next} で発車する（{State(w)}）");
            need(w.Errors.Lines.IsEmpty, $"{name}: 周期で例外が出た（{string.Join(" ", w.Errors.Lines.Take(1))}）");
        }
        finally { dir.Delete(true); }
    }

    private static void StablingRefused(string root, Action<bool, string> need)
    {
        var (w, _) = Start(root, "12:02:00");
        using var _w = w;
        var dir = Directory.CreateTempSubdirectory("gokko-yard-");
        try
        {
            var temp = Temp(w, dir);
            string? Try(List<TempTrains.TrainSpec> chain) => temp.Save(null, "試し", chain, "u", "").Error;
            foreach (var cars in new[] { 6, 3 })
            {
                var long_ = Try(Chain(w, "E線", 5, Dir.Up, 2, cars));
                need(long_?.Split('\n').Count(x => x.Contains("2両まで")) == 2, $"{cars}両は、入る側も出る側も E線にできない（{long_}）");
            }
            need(Try(Chain(w, "E線", 5, Dir.Up, 2, 2)) == null, "2両は E線にできる");
            var mixed = Chain(w, "E線", 5, Dir.Up, 2, 2);
            (mixed[0].Cars, mixed[0].TurnVia) = (6, "X線"); // 着いた列車だけ6両。5番線から出るときも6両のまま
            var kept = Try(mixed);
            need(kept?.Contains("回9001 は6両") == true, $"両数は、入換する前の列車も見る（{kept}）");
            var one = Try(Chain(w, "E線", 5, Dir.Up, 1, 2));
            need(one?.Contains("大道寺 5番線から1番線へは E線を通って入換できません") == true, $"E線から1番線へは出られない（{one}）");
            var unreachable = Chain(w, "E線", 5, Dir.Up, 2, 2);
            unreachable[1].Number = unreachable[0].TurnNext = "回9002"; // 上りの構内入換は E線から5番線へ入れない
            var even = Try(unreachable);
            need(even?.Contains("奇数") == true, $"E線から入る構内入換は下りの列番（{even}）");
            var far = Chain(w, "X線", 5, Dir.Down, 3, 6);
            far[2].Stops[0].Track = 1;
            var down = Try(far);
            need(down?.Contains("3番線・4番線へ入換できます") == true, $"下りで出るときは3・4番線へ（{down}）");
        }
        finally { dir.Delete(true); }
    }

    /// <summary>所定のダイヤと、もとからある入換の候補は変わらない。</summary>
    private static void StablingBase(string root, Action<bool, string> need)
    {
        var (w, _) = Start(root, "12:00:00");
        using var _w = w;
        var added = w.Rail.BaseDia.Values.Where(w.Routes.TurnsInPlace).Where(d =>
        {
            var end = d.Stops[^1];
            var next = w.Rail.DiaOf(w.Rail.Turns.TurnOf(d)!.Number!)!;
            return !w.Rail.Stations[end.StationId!].Routes[w.Routes.DirOfTrain(next.Number)!.Value].Shunts
                .Any(s => s.From == end.Track && (next.Stops[0].Track is not { } to || s.To == to));
        }).Select(d => d.Number).ToList();
        need(added.Count == 0, $"所定の列車で、番線のまま列番を変えるものが増えない（{string.Join(" ", added)}）");
        var st = w.Rail.Stations[Daidoji];
        foreach (var (d, r) in st.Routes)
        {
            need(!r.Depart.ContainsKey(5) && !r.Depart.ContainsKey(6), $"{d}: 5・6番線からは出発できないので、始発の番線に選べない");
            string First(string from, int to) => string.Join(" ", r.Shunts.First(s => s.FromLabel == from && s.To == to).Routes.Concat(r.Shunts.First(s => s.FromLabel == from && s.To == to).ThenRoutes).Select(x => x.Name));
            need(First("入換Y線", 3).StartsWith("32LE 29LC"), $"{d}: Y線から3番線は E線経由が先（{First("入換Y線", 3)}）");
            if (d != Dir.Up) continue;
            need(First("5番線", 1) == "25RY 32LA" && First("5番線", 2) == "25RY 32LB", $"5番線から1・2番線は Y線が先（{First("5番線", 1)}・{First("5番線", 2)}）");
        }
    }

    /// <summary>E線に収まらない6両は、E線までの進路だけでは折り返さずに待ち、Y線への進路が開いたらY線で折り返す。</summary>
    private static void LongOnEline(string root, Action<bool, string> need)
    {
        var (w, _) = Start(root, "07:06:00");
        using var _w = w;
        var (ok, message) = w.Ai.Add("684CX", 6, "大道寺");
        need(ok, $"前提: 684CX を大道寺に出す（{message}）");
        Go(w, "07:06:00");
        need(Pull(w, "E線", () => Stopped(w, "TH65_ET")), $"E線まで引き上げる（{State(w)}）");
        var before = On(w);
        need(before.Contains("TH65_ET") && before.Contains("TH65_48T"), $"前提: 手前の回路にはみ出す（{before}）");
        Pull(w, "E線", () => false, 5);
        need(w.Ai.List() is [{ Train: "684CX" } t] && t.Status.Contains("進路待ち") && On(w) == before, $"折り返さず、列番も在線も変えずに待つ（{State(w)}）");
        need(Pull(w, "入換Y線", () => At(w, "785C", Yard)), $"Y線まで進んで 785C になる（{State(w)}）");
        need(w.Errors.Lines.IsEmpty, $"周期で例外が出た（{string.Join(" ", w.Errors.Lines.Take(1))}）");
    }

    /// <summary>2両はE線で折り返す。</summary>
    private static void ShortOnEline(string root, Action<bool, string> need)
    {
        var (w, _) = Start(root, "07:06:00");
        using var _w = w;
        var (ok, message) = w.Ai.Add("684CX", 2, "大道寺");
        need(ok, $"前提: 684CX を大道寺に出す（{message}）");
        Go(w, "07:06:00");
        need(Pull(w, "E線", () => At(w, "785C", "TH65_ET")), $"2両はE線で 785C になる（{State(w)}）");
        need(w.Errors.Lines.IsEmpty, $"周期で例外が出た（{string.Join(" ", w.Errors.Lines.Take(1))}）");
    }

    private static void Moves(string root, Action<bool, string> need)
    {
        var (w, _) = Start(root, "12:00:00");
        using var _w = w;
        foreach (var s in w.Rail.ControlStations)
        {
            need(s.ShuntMoves.All(m => m.FromCircuit.Length > 0 && m.ToCircuit.Length > 0 && m.FromCircuit != m.ToCircuit), $"{s.Name}: 入換の両端の回路が決まる");
            need(s.ShuntMoves.Select(m => (m.Dir, m.Key)).Distinct().Count() == s.ShuntMoves.Count, $"{s.Name}: 入換が重ならない");
        }
        need(w.Rail.Stations[Daidoji].Sidings.Any(x => x.Circuit == Yard), "大道寺のY線が引上げ線として選べる");
        need(w.Rail.Stations[Shinnozaki].Sidings.Any(x => x.Circuit == "TH67_23RT"), "新野崎の5番線（引上線）が選べる");
        need(w.Rail.Stations["TH58"].Sidings.Count == 0, "引上げ線のない駅には出ない");
    }

    /// <summary>引上げ線に出した列車が、そこに在線し、入換で番線へ出る。</summary>
    private static void AddToYard(string root, Action<bool, string> need)
    {
        foreach (var (train, at, go, circuit, station, track, dia) in new[]
                 {
                     ("1981C", "19:02:20", "19:02:20", Yard, Daidoji, 3, true),
                     ("1461", "14:06:00", "14:10:00", "TH67_23RT", Shinnozaki, 4, true),
                     ("1461", "14:06:00", "14:10:00", "TH67_23RT", Shinnozaki, 4, false),
                 })
        {
            var (w, _) = Start(root, at, dia);
            using var _w = w;
            var name = $"{train}（{(dia ? "ダイヤ運転" : "フリー運転")}）";
            var (ok, message) = w.Ai.Add(train, 0, null, circuit);
            need(ok && At(w, train, circuit) && w.On(circuit) == 1, $"{name}: 引上げ線に出る（{message}・{State(w)}）");
            var (again, why) = w.Ai.Add(train == "1461" ? "1463" : "1983C", 0, null, circuit);
            need(!again, $"{name}: ふさがった引上げ線には出せない（{why}）");
            Go(w, go);
            need(Live(w, 60, () => At(w, train, w.Rail.Stations[station].TrackCircuit[track]) && w.On(circuit) == 0), $"{name}: 入換で{track}番線へ出る（{State(w)}）");
            need(w.Errors.Lines.IsEmpty, $"周期で例外が出た（{string.Join(" ", w.Errors.Lines.Take(1))}）");
        }
    }

    /// <summary>江ノ原信号場13番線（上りの出発の番線）にも、入換で 11・12番線へ入って下りに出る列車を出せる。</summary>
    private static void AddToEnohara(string root, Action<bool, string> need)
    {
        var (w, _) = Start(root, "12:00:00");
        using var _w = w;
        var st = w.Rail.Stations["TH66S"];
        var dia = w.Rail.BaseDia.Values.Where(d => d.Stops.FirstOrDefault() is { StationId: "TH66S", Track: 11 or 12, Dep: not null }).OrderBy(d => d.Number, StringComparer.Ordinal).FirstOrDefault();
        if (dia == null) { need(false, "前提: 江ノ原信号場の 11・12番線から出る列車がある"); return; }
        var dep = TimeSpan.Parse(dia.Stops[0].Dep!);
        w.Clock.Set(dep - TimeSpan.FromMinutes(6), false);
        var (ok, message) = w.Ai.Add(dia.Number, 6, null, "TH66S_13T");
        need(ok && At(w, dia.Number, "TH66S_13T"), $"{dia.Number}: 13番線に出る（{message}・{State(w)}）");
        Go(w, (dep - TimeSpan.FromMinutes(6)).ToString());
        need(Live(w, 60, () => At(w, dia.Number, st.TrackCircuit[dia.Stops[0].Track!.Value])), $"{dia.Number}: 入換で {dia.Stops[0].Track}番線へ出る（{State(w)}）");
        need(w.Errors.Lines.IsEmpty, $"周期で例外が出た（{string.Join(" ", w.Errors.Lines.Take(1))}）");
    }

    private static void AddRefused(string root, Action<bool, string> need)
    {
        var (w, _) = Start(root, "19:02:20");
        using var _w = w;
        foreach (var (train, circuit, what) in new[] { ("1981C", "TH65_ZZ", "ない線"), ("1880C", "TH67_23RT", "引上げ線から出る向きでない列車"), ("1880C", Yard, "大道寺が終着の列車") })
        {
            var (ok, message) = w.Ai.Add(train, 0, null, circuit);
            need(!ok && message.Length > 0 && w.Ai.List().Count == 0, $"{what}は断る（{message}）");
        }
    }

    /// <summary>番線 → 引上げ線 → 番線を、特発臨2本でつなぐ。引上げ線では、次の時刻まで残る。</summary>
    private static void OutAndBack(string root, Action<bool, string> need) => OutAndBack(root, need, true);

    /// <summary>フリー運転でも、列番を変えたあとの入換を要求して進む。</summary>
    private static void OutAndBackFree(string root, Action<bool, string> need) => OutAndBack(root, (ok, what) => need(ok, $"フリー運転: {what}"), false);

    private static void OutAndBack(string root, Action<bool, string> need, bool dia)
    {
        var (w, rinji) = Start(root, "18:41:30", dia);
        using var _w = w;
        var st = w.Rail.Stations[Daidoji];
        var outs = st.ShuntMoves.First(m => m.Out && m.ToCircuit == Yard && m.FromCircuit == st.TrackCircuit[2]);
        var back = st.ShuntMoves.First(m => !m.Out && m.FromCircuit == Yard);
        string No(ShuntMove m, int n) => $"臨回{(m.Dir == Dir.Down ? n | 1 : n & ~1)}";
        var (first, second) = (No(outs, 9002), No(back, 9012));
        var (ok, message) = w.Ai.Add("1880C", 0, "大道寺");
        if (!ok) (ok, message) = w.Ai.Add("1880C", 0, null);
        need(ok, $"前提: 1880C を出す（{message}）");
        var at = w.Trains(PlayerRegistry.AiPrefix).First();
        var error = rinji.Create(Shunt("1880C", Daidoji, first, outs.Key, "18:47:30"));
        need(error == null, $"着く前の列車から、番線 → Y線の特発臨を立てる（{error}）");
        error = rinji.Create(Shunt(null, Daidoji, second, back.Key, "18:52:30", first));
        need(error == null, $"続けて、Y線 → 番線の特発臨をつなぐ（{error}）");
        need(rinji.View().Count == 2, "一覧に出る");
        Go(w, "18:41:30");
        need(Live(w, 130, () => At(w, second, Yard) || At(w, first, Yard)), $"Y線へ入る（{State(w)}）");
        need(Live(w, 100, () => At(w, second, back.ToCircuit)), $"{back.To}へ出る（{State(w)}）");
        need(w.Errors.Lines.IsEmpty, $"周期で例外が出た（{string.Join(" ", w.Errors.Lines.Take(1))}）");
        // 番線に入ったあとは、次の指示まで引上げの進路を開けない
        var opened = Live(w, 4, () => w.Trains(PlayerRegistry.AiPrefix).Where(p => p.TrainNumber == second).SelectMany(p => p.GameRoutes)
            .Any(k => w.Rail.Routes.TryGetValue(k, out var d) && !d.Circuits.Contains(back.ToCircuit)));
        need(!opened, $"番線に入ったあとに進路が開いた（{State(w)}）");
        // 前のものを取り消すと、つないだものも消え、走っている列車も消える
        need(rinji.Cancel(first) == null && rinji.View().Count == 0 && w.Ai.List().Count == 0, $"取り消すと残らない（{State(w)}）");
    }

    /// <summary>引上げ線に入ったまま指示を待つ列車を、あとから元の列車に選び、ほかの駅への特発臨にする。</summary>
    private static void OutAndAway(string root, Action<bool, string> need)
    {
        var (w, rinji) = Start(root, "13:45:00");
        using var _w = w;
        var st = w.Rail.Stations[Shinnozaki];
        var outs = st.ShuntMoves.First(m => m.Out && m.FromCircuit == st.TrackCircuit[1]);
        var number = $"臨回{(outs.Dir == Dir.Down ? 9001 : 9002)}";
        var (ok, message) = w.Ai.Add("1360", 0, null);
        need(ok, $"前提: 1360 を出す（{message}）");
        if (!ok) return;
        var error = rinji.Create(Shunt("1360", Shinnozaki, number, outs.Key, "13:53:00"));
        need(error == null, $"番線 → 引上線の特発臨を立てる（{error}）");
        Go(w, "13:45:00");
        need(Live(w, 170, () => At(w, number, outs.ToCircuit)), $"引上線へ入る（{State(w)}）");
        Live(w, 8, () => false);
        need(At(w, number, outs.ToCircuit), $"次の指示まで引上線に残る（{State(w)}）");
        var candidates = JsonSerializer.Serialize(rinji.Candidates());
        need(candidates.Contains(outs.ToCircuit), $"引上線にいる列車を元の列車に選べる（{candidates}）");
        var next = new TokuhatsuRinji.Request(number, Shinnozaki, "臨回9003", "回送", "TH70", null, null, null, false);
        var (plan, de) = rinji.Draft(next);
        need(plan != null, $"引上線から下りの案を引ける（{de}）");
        if (plan == null) return;
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan));
        var stops = json.RootElement.GetProperty("stops").EnumerateArray().Select(s => new TokuhatsuRinji.StopSpec(s.GetProperty("st").GetString()!, s.GetProperty("stop").GetString(),
            s.GetProperty("arr").GetString(), s.GetProperty("dep").GetString(), s.GetProperty("track").ValueKind == JsonValueKind.Number ? s.GetProperty("track").GetInt32() : null)).ToList();
        error = rinji.Create(next with { Stops = stops });
        need(error == null, $"引上線から下りの特発臨を立てる（{error}）");
        need(Live(w, 120, () => w.Trains(PlayerRegistry.AiPrefix).Any(p => p.TrainNumber == "臨回9003" && p.Speed > 20 && !p.TrackCircuits.Any(c => c.StartsWith("TH67_23")) && p.Zones.Count > 0)
            && w.Ai.List().Any(t => !t.Status.Contains("新野崎"))), $"番線を経て発車する（{State(w)}）");
        need(w.Errors.Lines.IsEmpty, $"周期で例外が出た（{string.Join(" ", w.Errors.Lines.Take(1))}）");
    }

    /// <summary>実在しない入換・向きの合わない列番は断る。</summary>
    private static void Refused(string root, Action<bool, string> need)
    {
        var (w, rinji) = Start(root, "18:40:00");
        using var _w = w;
        var st = w.Rail.Stations[Daidoji];
        w.Ai.Add("1880C", 0, null);
        var move = st.ShuntMoves.First(m => m.Out && m.ToCircuit == Yard);
        var wrong = move.Dir == Dir.Down ? "臨回9002" : "臨回9001";
        var right = move.Dir == Dir.Down ? "臨回9001" : "臨回9002";
        need(rinji.Create(Shunt("1880C", Daidoji, right, $"{st.TrackCircuit[1]}>{st.TrackCircuit[2]}", "18:50")) != null, "進路のない組み合わせは断る");
        need(rinji.Create(Shunt("1880C", Daidoji, right, "x", "18:50")) != null, "でたらめな入換は断る");
        need(st.ShuntMoves.Any(m => m.Key == move.Key && m.Dir != move.Dir) || rinji.Create(Shunt("1880C", Daidoji, wrong, move.Key, "18:50")) != null, "向きの合わない列番は断る");
        need(rinji.Create(Shunt("1880C", Daidoji, right, $"{Yard}>{st.TrackCircuit[3]}", "18:50")) != null, "番線に着く列車に、引上げ線からの入換は選べない");
        need(rinji.Create(Shunt("1880C", Daidoji, right, move.Key, "")) != null, "時刻が空なら断る");
        need(rinji.View().Count == 0, "断ったものは残らない");
    }

    /// <summary>FAX は信号制御盤の駅と電子連動装置の駅にある。</summary>
    private static void Fax(string root, Action<bool, string> need)
    {
        var (w, _) = Start(root, "12:00:00");
        using var _w = w;
        var log = new IncidentManager(GameData.Load(Path.Combine(root, "Gokko.Server", "Data")), w.Clock, new RandomOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<IncidentManager>.Instance);
        using var panels = new RelayPanels(new PanelOpposingCheck.Env(Path.Combine(root, "Gokko.Server", "wwwroot")), w.Players, w.Central, log, Microsoft.Extensions.Logging.Abstractions.NullLogger<RelayPanels>.Instance, w.Rail);
        foreach (var st in new[] { Daidoji, "TH61", "TH59", "TH66S" }) need(RelayFaxEndpoints.IsPanel(panels, st), $"{st} に FAX がある");
        need(!RelayFaxEndpoints.IsPanel(panels, "TH99"), "ない駅にはない");
    }
}
