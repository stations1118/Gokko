using System.Collections.Concurrent;
using System.Reflection;
using Gokko.Common;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 終着駅の引上線・留置線に、着いた列番のまま残った継続乗務の在線の引き継ぎ（2026-12-25 本番: 大道寺Y線の 1880C が3分で消え、後続の引上げがY線へ開いた）。
/// その駅で折り返す次の列番が決まっていれば、その列番の自動運転の列車として残り、番線へ出る。決まらなければ在線を消す。
/// サーバーは起動せず、参加者の一覧・進路の判断・自動運転の列車の周期だけを動かす。
/// </summary>
public static class YardTakeoverCheck
{
    // 1880C: 大道寺2番線 18:46 着 → Y線 → 1981C（3番線 19:08 発）
    private const string Arrived = "1880C", Next = "1981C", Yard = "TH65_YT", Conn = "user", Other = "other", Daidoji = "TH65";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static int Run(string root)
    {
        var bad = new ConcurrentQueue<string>();
        void Need(bool ok, string what) { if (!ok) bad.Enqueue(what); }
        // 場面ごとに別の World を使うので、並べて動かす
        Parallel.ForEach(new Action<string, Action<bool, string>>[] { ToPlatform, Followed, Shinnozaki, Komano, Straddle, Stabled, NoNext, InUse, NextGhost, UserStarts, Deleted, Relinked },
            new ParallelOptions { MaxDegreeOfParallelism = 8 }, check =>
            {
                try { check(root, Need); }
                catch (Exception e) { bad.Enqueue($"{check.Method.Name}: {e}"); }
            });
        Console.WriteLine($"引上線に残った在線の引き継ぎ: {(bad.IsEmpty ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.IsEmpty ? 0 : 1;
    }

    private static RunOnCheck.World Start(string root, string at)
    {
        var w = new RunOnCheck.World(root);
        w.Clock.Set(TimeSpan.Parse(at), false);
        w.Players.Add(Other, ShareMode.Shared);
        return w;
    }

    /// <summary>列番のまま回路に止まり、運転画面を出て在線を残す。</summary>
    private static void Leave(RunOnCheck.World w, string train, string circuit, Action<bool, string> need)
    {
        w.Report(train, [circuit]); w.Turn();
        w.Report(train, [circuit]); w.Turn();
        w.Report(train, [], inGame: false); w.Turn();
        need(w.Players.Ghosts().Any(g => g.Info.TrainNumber == train && g.Info.TrackCircuits.Contains(circuit)), $"前提: {train} の在線が {circuit} に残った");
    }

    /// <summary>残した在線を、3分より前に残したことにして、引き継ぎの判断を1回動かす。</summary>
    private static void Stale(RunOnCheck.World w, double minutes = 3.1)
    {
        var ghosts = (Dictionary<string, PlayerRegistry.Ghost>)typeof(PlayerRegistry).GetField("_ghosts", Private)!.GetValue(w.Players)!;
        lock (ghosts)
            foreach (var g in ghosts.Values.ToList()) ghosts[g.Id] = g with { SinceUtc = DateTime.UtcNow.AddMinutes(-minutes) };
        w.TakeOver();
        w.Turn();
    }

    private static bool Live(RunOnCheck.World w, double seconds, Func<bool> done, Action? each = null)
    {
        w.Ai.StartAsync(default).Wait();
        var ok = false;
        for (var until = DateTime.UtcNow.AddSeconds(seconds); !ok && DateTime.UtcNow < until; Thread.Sleep(50))
        {
            each?.Invoke();
            w.Turn();
            ok = done();
        }
        w.Ai.StopAsync(default).Wait();
        return ok;
    }

    private static void Run(RunOnCheck.World w, string at)
    {
        w.Clock.Set(TimeSpan.Parse(at), true);
        w.Clock.SetSpeed(10);
    }

    private static int Count(RunOnCheck.World w, string train) => w.Ai.List().Count(t => t.Train == train);
    private static bool AiOn(RunOnCheck.World w, string train, string circuit) => w.Trains(PlayerRegistry.AiPrefix).Any(p => p.TrainNumber == train && p.TrackCircuits.Contains(circuit));
    private static string State(RunOnCheck.World w) => string.Join("・", w.Ai.List().Select(t => $"{t.Train} {t.Status}")) + $"・在線 {string.Join(" ", w.Players.Ghosts().Select(g => g.Info.TrainNumber))}";

    /// <summary>Y線に残った 1880C は、1981C としてY線に残り、発車の前に3番線へ出る。遅れて引き継いでも消えない。</summary>
    private static void ToPlatform(string root, Action<bool, string> need)
    {
        foreach (var at in new[] { "19:02:20", "19:25:00" })
        {
            using var w = Start(root, at);
            Leave(w, Arrived, Yard, need);
            w.TakeOver();
            need(w.Players.Ghosts().Count == 1 && w.Ai.List().Count == 0, $"3分たつまでは在線のまま（{State(w)}）");
            Stale(w);
            need(AiOn(w, Next, Yard) && Count(w, Next) == 1 && Count(w, Arrived) == 0 && w.Players.Ghosts().Count == 0 && w.On(Yard) == 1, $"{at}: {Arrived} は {Next} としてY線に残る（{State(w)}）");
            Run(w, at);
            var platform = w.Rail.Stations[Daidoji].TrackCircuit[3];
            need(Live(w, 45, () => AiOn(w, Next, platform) && w.On(Yard) == 0), $"{at}: {Next} が3番線へ出る（{w.Clock.Now}・{State(w)}）");
            need(w.Errors.Lines.IsEmpty, $"周期で例外が出た（{string.Join(" ", w.Errors.Lines.Take(1))}）");
        }
    }

    /// <summary>後続の 1890C が2番線に着いても、1981C がY線にいる間は、Y線への引上げの進路は開かない。</summary>
    private static void Followed(string root, Action<bool, string> need)
    {
        using var w = Start(root, "19:02:20");
        Leave(w, Arrived, Yard, need);
        var (ok, message) = w.Ai.Add("1890C", 0, "大道寺");
        need(ok, $"前提: 1890C を大道寺に出す（{message}）");
        var wrong = 0;
        var shunted = false;
        Live(w, 1.5, () => false, Watch); // 在線が残っている間に、後続が引上げを待つ
        Stale(w);
        need(AiOn(w, Next, Yard), $"後続が引上げを待っていても引き継ぐ（{State(w)}）");
        Run(w, "19:02:20");
        Live(w, 60, () => shunted, Watch);
        need(wrong == 0, $"Y線がふさがっているのに、1890C のY線への進路が開いた（{wrong}回）");
        need(shunted, $"{Next} がY線を出たら、1890C のY線への進路が開く（{w.Clock.Now}・{State(w)}）");

        void Watch()
        {
            var open = w.Trains(PlayerRegistry.AiPrefix).Where(p => p.TrainNumber == "1890C").SelectMany(p => p.GameRoutes)
                .Any(k => w.Rail.Routes.TryGetValue(k, out var r) && r.Circuits.Contains(Yard));
            var busy = AiOn(w, Next, Yard) || w.Players.Ghosts().Count > 0;
            if (open && busy) wrong++;
            shunted = open && !busy;
        }
    }

    /// <summary>新野崎5番線（引上線）から番線への入換。</summary>
    private static void Shinnozaki(string root, Action<bool, string> need)
    {
        using (var w = Start(root, "14:06:00"))
        {
            Leave(w, "1360", "TH67_23RT", need);
            Stale(w);
            need(AiOn(w, "1461", "TH67_23RT") && Count(w, "1360") == 0, $"新野崎5番線の 1360 は 1461 になる（{State(w)}）");
            Run(w, "14:10:00");
            need(Live(w, 45, () => AiOn(w, "1461", w.Rail.Stations["TH67"].TrackCircuit[4]) && w.On("TH67_23RT") == 0), $"1461 が新野崎4番線へ出る（{w.Clock.Now}・{State(w)}）");
        }
    }

    /// <summary>駒野5・6番線: 着いた番線のまま折り返す。</summary>
    private static void Komano(string root, Action<bool, string> need)
    {
        foreach (var (train, next, circuit) in new[] { ("回1302A", "回1303A", "TH75_5T"), ("回1314A", "回1415A", "TH75_6T") })
        {
            using var w = Start(root, "13:40:00");
            var before = (TimeSpan.Parse(w.Rail.DiaOf(next)!.Stops[0].Dep!) - TimeSpan.FromMinutes(1.5)).ToString();
            w.Clock.Set(TimeSpan.Parse(before), false);
            Leave(w, train, circuit, need);
            Stale(w);
            Run(w, before);
            need(Live(w, 20, () => AiOn(w, next, circuit) && Count(w, train) == 0), $"駒野の {train} は、同じ番線で {next} になる（{State(w)}）");
            need(Live(w, 45, () => Count(w, next) == 1 && w.On(circuit) == 0), $"{next} が駒野を出る（{w.Clock.Now}・{State(w)}）");
        }
    }

    /// <summary>次の列番がない・打ち切り・次の列番の番線へ入換がない: 今までどおり在線を消し、引上線を空ける。</summary>
    private static void NoNext(string root, Action<bool, string> need)
    {
        foreach (var (what, train, set) in new (string, string, Action<RunOnCheck.World>?)[]
                 {
                     ("滞泊", "2398", null), ("後運用なし", "2274", null),
                     ("大道寺で打ち切り", Arrived, w => w.Central.SetStop(Arrived, Daidoji, "打ち切り", InstructionSource.Dispatcher)),
                     ("次の列番が大道寺で打ち切り", Arrived, w => w.Central.SetStop(Next, Daidoji, "打ち切り", InstructionSource.Dispatcher)),
                     ("Y線から出られない番線", Arrived, w => w.Central.SetTrack(Next, Daidoji, 6, InstructionSource.Dispatcher))
                 })
        {
            using var w = Start(root, "19:02:20");
            set?.Invoke(w);
            Leave(w, train, Yard, need);
            Stale(w);
            need(w.Players.Ghosts().Count == 0 && w.Ai.List().Count == 0 && w.On(Yard) == 0, $"{what}: 在線を消す（{State(w)}）");
        }
    }

    /// <summary>E線とY線にまたがって止まった（入換の途中）: 今までどおり在線を消す。後ろが分岐にかかっているだけなら引き継ぐ。</summary>
    private static void Straddle(string root, Action<bool, string> need)
    {
        foreach (var (behind, keep) in new[] { ("TH65_ET", false), ("TH65_50ロT", true) })
        {
            using var w = Start(root, "19:02:20");
            foreach (var inGame in new[] { true, true, false }) { w.Report(Arrived, inGame ? [behind, Yard] : [], inGame: inGame); w.Turn(); }
            need(w.Players.Ghosts().Count == 1, $"前提: {behind} にかかった在線が残った");
            Stale(w);
            need(w.Players.Ghosts().Count == 0 && AiOn(w, Next, Yard) == keep && w.Ai.List().Count == (keep ? 1 : 0), $"{behind} にかかった在線（{State(w)}）");
        }
    }

    /// <summary>留置線（大道寺5番線）に入り終わった 1653 は 2152 になる。3分待たない操作でも同じ。</summary>
    private static void Stabled(string root, Action<bool, string> need)
    {
        using var w = Start(root, "21:20:00");
        Leave(w, "1653", "TH65_5T", need);
        var (ok, message) = w.Ai.TakeOverNow(w.Players.Ghosts()[0].Id);
        w.Turn();
        need(ok && AiOn(w, "2152", "TH65_5T") && w.Players.Ghosts().Count == 0, $"大道寺5番線の 1653 は 2152 になる（{message}・{State(w)}）");
    }

    /// <summary>次の列番がもういる: 2本出さず、在線を消す。位置がまだ分からないユーザーなら、分かるまで待つ。</summary>
    private static void InUse(string root, Action<bool, string> need)
    {
        using (var w = Start(root, "19:06:00"))
        {
            Leave(w, Arrived, Yard, need);
            var (ok, message) = w.Ai.Add(Next, 0, "大道寺");
            need(ok, $"前提: {Next} を大道寺に出す（{message}）");
            Stale(w);
            need(Count(w, Next) == 1 && w.Players.Ghosts().Count == 0 && w.On(Yard) == 0, $"自動運転の {Next} が走っていたら在線を消す（{State(w)}）");
        }
        using (var w = Start(root, "19:06:00"))
        {
            Leave(w, Arrived, Yard, need);
            w.Report(Next, [w.Rail.Stations[Daidoji].TrackCircuit[3]], conn: Other); w.Turn();
            Stale(w);
            need(w.Ai.List().Count == 0 && w.Players.Ghosts().Count == 0, $"ユーザーが {Next} を運転していたら在線を消す（{State(w)}）");
        }
        using (var w = Start(root, "19:06:00"))
        {
            Leave(w, Arrived, Yard, need);
            w.Report(Next, [], conn: Other);
            Stale(w);
            need(w.Ai.List().Count == 0 && w.Players.Ghosts().Count == 1, $"{Next} のユーザーの位置が分からない間は待つ（{State(w)}）");
            Stale(w, 6.1);
            need(w.Ai.List().Count == 0 && w.Players.Ghosts().Count == 0, $"位置が分からないまま6分たったら在線を消す（{State(w)}）");
        }
    }

    /// <summary>次の列番の在線も残っている: 2本出さない。</summary>
    private static void NextGhost(string root, Action<bool, string> need)
    {
        using var w = Start(root, "19:06:00");
        var platform = w.Rail.Stations[Daidoji].TrackCircuit[3];
        Leave(w, Arrived, Yard, need);
        // 同じ運行番号の在線があると、ふつうの操作では2本目は残らないので、直接足す
        var ghosts = (Dictionary<string, PlayerRegistry.Ghost>)typeof(PlayerRegistry).GetField("_ghosts", Private)!.GetValue(w.Players)!;
        lock (ghosts)
        {
            var g = ghosts.Values.First();
            var info = g.Info.Clone();
            (info.ConnectionId, info.TrainNumber, info.TrackCircuits) = (g.Id + "1", Next, [platform]);
            ghosts[info.ConnectionId] = g with { Id = info.ConnectionId, Owner = Other, Info = info };
        }
        w.Turn();
        need(w.Players.Ghosts().Count == 2, $"前提: {Next} の在線も残った（{State(w)}）");
        Stale(w);
        need(Count(w, Next) == 1 && AiOn(w, Next, platform) && w.Players.Ghosts().Count == 0 && w.On(Yard) == 0, $"{Next} は番線の在線から1本だけ引き継ぐ（{State(w)}）");
    }

    /// <summary>次の列番を入れただけのユーザーがいても引き継ぎ、そのユーザーがY線・ほかの番線で始めたら譲る。</summary>
    private static void UserStarts(string root, Action<bool, string> need)
    {
        foreach (var track in new int?[] { null, 3 })
        {
            using var w = Start(root, "19:02:20");
            Leave(w, Arrived, Yard, need);
            w.Report(Next, [], inGame: false, conn: Other);
            Stale(w);
            need(AiOn(w, Next, Yard), $"{Next} を入れただけのユーザーがいても引き継ぐ（{State(w)}）");
            var on = track is { } k ? w.Rail.Stations[Daidoji].TrackCircuit[k] : Yard;
            w.Report(Next, [on], conn: Other);
            if (track != null)
            {
                need(PlayerRegistry.IsStandInWaiting(w.Players.Get(Other)!), $"出ていく番線で始めたら、着くまで待つ（{w.Players.Get(Other)!.AppearReason}）");
                Run(w, "19:02:20");
            }
            var done = Live(w, 45, () => w.Ai.List().Count == 0 && w.Players.Get(Other)!.AppearReason == null, () => w.Report(Next, [on], conn: Other));
            need(done && w.On(on) == 1, $"ユーザーが {Next} を{(track == null ? "Y線" : $"{track}番線")}で始めたら譲る（{w.Players.Get(Other)!.AppearReason}・{State(w)}）");
        }
    }

    /// <summary>管理画面で在線を消した: 自動運転列車アリなら次の列番で引き継ぐ。入換で動かすために残した在線は、次の列番にしない。</summary>
    private static void Deleted(string root, Action<bool, string> need)
    {
        foreach (var parked in new[] { false, true })
        {
            using var w = Start(root, "19:02:20");
            Leave(w, Arrived, Yard, need);
            w.Ai.SetEnabled(true);
            if (parked)
            {
                var ghosts = (Dictionary<string, PlayerRegistry.Ghost>)typeof(PlayerRegistry).GetField("_ghosts", Private)!.GetValue(w.Players)!;
                lock (ghosts) ghosts.Values.First().Info.ShuntMove = ShuntMoveState.Parked;
                Stale(w);
                need(w.Players.Ghosts().Count == 1 && w.Ai.List().Count == 0, $"入換で残した在線は、3分たっても引き継がない（{State(w)}）");
            }
            w.Players.RemoveGhost(w.Players.Ghosts()[0].Id);
            need(w.Players.Ghosts().Count == 0 && Count(w, Next) == (parked ? 0 : 1), $"在線を消したとき（入換で残した在線 {parked}）（{State(w)}）");
        }
    }

    /// <summary>後運用を差し替えていれば、差し替えた先の列番になる。</summary>
    private static void Relinked(string root, Action<bool, string> need)
    {
        using var w = Start(root, "19:02:20");
        const string swapped = "1991C"; // 1890C の後運用
        var error = w.Rail.Turns.Set(Arrived, swapped);
        need(error == null && w.Rail.Turns.TurnOf(w.Rail.DiaOf(Arrived)!)?.Number == swapped, $"前提: {Arrived} の後運用を {swapped} に差し替える（{error}・{w.Rail.Turns.TurnOf(w.Rail.DiaOf("1890C")!)?.Number}）");
        Leave(w, Arrived, Yard, need);
        Stale(w);
        need(AiOn(w, swapped, Yard) && Count(w, Next) == 0, $"差し替えた {swapped} になる（{State(w)}）");
    }
}
