using Gokko.Common;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 同じ番線から反対向きに出る進路が同時に取れないこと（浜園2番線の 4R と 2L）と、
/// ダイヤで待避する列車が、遅れている通過列車を待つこと（津崎・新野崎）。
/// サーバーは起動せず、参加者の一覧・進路の判断だけを動かす。
/// </summary>
public static class OpposingRouteCheck
{
    private const string User = "user", Other = "other", Hamazono = "浜園連動装置";

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var check in new Action<string, Action<bool, string>>[] { FollowerWaits, BerthTaken, TurnbackCancels, Leftover, LeftoverInUse, ManualPair, DispatchCancelled, AllPairs, ManualRoute, LoopWaits, LoopReleases, LoopBlocked })
            try { check(root, Need); }
            catch (Exception e) { bad.Add($"{check.Method.Name}: {e}"); }
        Console.WriteLine($"反対向きの進路の鎖錠・待避: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static RunOnCheck.World Start(string root, string at)
    {
        var w = new RunOnCheck.World(root);
        w.Clock.Set(TimeSpan.Parse(at), false);
        w.Players.Add(Other, ShareMode.Shared);
        return w;
    }

    private static List<string> Open(RunOnCheck.World w, string conn) => (w.Routes.GetOutput(conn)?.Routes ?? []).Select(r => r.RouteName).ToList();

    /// <summary>列車を回路に置いて数周期進める。game を渡すと、ゲームに開通している進路をそのとおりに届ける（浜園の進路名）。</summary>
    private static void Put(RunOnCheck.World w, string conn, string train, string[] on, float speed = 0, params string[] game)
    {
        w.Players.ApplyReport(conn, new ClientReport
        {
            TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, TrackCircuits = [.. on], Speed = speed,
            CarModels = [.. Enumerable.Repeat("4000", 4)],
            GameRoutes = game.Select(r => new RouteKey { Interlocking = Hamazono, RouteName = r }).ToList()
        });
        for (var i = 0; i < 3; i++) w.Routes.Tick();
    }

    /// <summary>浜園2番線で 回9597 → 回9696 に折り返す間、後ろの 1565 は 2L を取らない。回9696 が出たら取る。</summary>
    private static void FollowerWaits(string root, Action<bool, string> need)
    {
        using var w = Start(root, "15:58:30");
        Put(w, User, "回9696", ["TH70_5LBT"]);
        Put(w, Other, "1565", ["下り111T"], 60);
        need(!Open(w, Other).Contains("2L"), "2番線に折り返しの列車がいるのに、後ろの 1565 が 2L を取った");
        w.Routes.RequestDeparture(User);
        for (var i = 0; i < 3; i++) w.Routes.Tick();
        need(Open(w, User).Contains("4R"), $"折り返した 回9696 が 4R を取れない（{w.Routes.GetOutput(User)?.Message}）");
        need(!Open(w, Other).Contains("2L"), "4R と 2L が同時に取れた");
        Put(w, User, "回9696", ["TH70_21イT", "TH70_21ロT"], 30, "4R");
        need(!Open(w, Other).Contains("2L"), "回9696 が 4R の進路を抜ける前に、1565 が 2L を取った");
        Put(w, User, "回9696", ["上り108T"], 60);
        need(Open(w, Other).Contains("2L") && Open(w, Other).Contains("5L"), $"回9696 が出ても、1565 の 5L・2L が開かない（{string.Join(" ", Open(w, Other))}）");
    }

    /// <summary>2L を取ったまま浜園で列番を変えて折り返したら、2L を取り消し、ゲームから消えるまで 4R を取らない。</summary>
    private static void TurnbackCancels(string root, Action<bool, string> need)
    {
        using var w = Start(root, "15:58:30");
        Put(w, User, "1565", ["TH70_5LBT"]);
        w.Routes.RequestDeparture(User);
        w.Clock.Set(TimeSpan.Parse("16:05:00"), false);
        for (var i = 0; i < 3; i++) w.Routes.Tick();
        need(Open(w, User).Contains("2L"), $"前提: 1565 が 2L を取る（{w.Routes.GetOutput(User)?.Message}）");
        Put(w, User, "1565", ["TH70_5LBT"], 0, "2L");

        Put(w, User, "回9696", ["TH70_5LBT"], 0, "2L");
        w.Routes.RequestDeparture(User);
        Put(w, User, "回9696", ["TH70_5LBT"], 0, "2L");
        need(w.Routes.GetOutput(User)!.Deletes.Any(d => d.RouteName == "2L"), "折り返しても、前の列番の 2L を取り消さない");
        need(!Open(w, User).Contains("4R"), "前の列番の 2L がゲームに残っているのに、4R を取った");
        Put(w, User, "回9696", ["TH70_5LBT"]);
        need(Open(w, User).Contains("4R"), $"2L が消えても、4R を取れない（{w.Routes.GetOutput(User)?.Message}）");
    }

    /// <summary>1565 が場内を取れずに 2L だけを取ったあと、2番線に 回9696 が現れたら、2L を戻して 4R を開ける（互いに待って止まらない）。</summary>
    private static void BerthTaken(string root, Action<bool, string> need)
    {
        using var w = Start(root, "15:58:30");
        w.Central.SetHold("1565", "TH70", true, InstructionSource.Dispatcher, HoldKind.Arrive);
        Put(w, Other, "1565", ["下り111T"], 60);
        need(Open(w, Other).Contains("2L") && !Open(w, Other).Contains("5L"), $"前提: 1565 が 2L だけを取る（{string.Join(" ", Open(w, Other))}）");
        Put(w, User, "回9696", ["TH70_5LBT"]);
        w.Routes.RequestDeparture(User);
        for (var i = 0; i < 3; i++) w.Routes.Tick();
        need(!Open(w, Other).Contains("2L"), "2番線に列車がいるのに、1565 の 2L が残っている");
        Put(w, User, "回9696", ["TH70_5LBT"]);
        need(Open(w, User).Contains("4R"), $"1565 が 2L を戻しても、4R が開かない（{w.Routes.GetOutput(User)?.Message}）");
    }

    /// <summary>サーバーが覚えていない 2L（つなぎ直し・列番の変え直し）がゲームに残っていても、消えるまで 4R を取らない。</summary>
    private static void Leftover(string root, Action<bool, string> need)
    {
        using var w = Start(root, "15:58:30");
        Put(w, User, "回9696", ["TH70_5LBT"], 0, "2L");
        w.Routes.RequestDeparture(User);
        Put(w, User, "回9696", ["TH70_5LBT"], 0, "2L");
        need(!Open(w, User).Contains("4R"), "ゲームに 2L が残っているのに、4R を取った");
        need(w.Routes.GetOutput(User)!.Deletes.Any(d => d.RouteName == "2L"), "ゲームに残っている 2L を消さない");
        Put(w, User, "回9696", ["TH70_5LBT"]);
        need(Open(w, User).Contains("4R"), $"残っていた 2L が消えても、4R を取れない（{w.Routes.GetOutput(User)?.Message}）");
    }

    /// <summary>開通しない 4R をふさいで残っている 1R も、ほかの列車が 1R に進入している間と、転てつ器の鎖錠が残っている30秒は消さない。</summary>
    private static void LeftoverInUse(string root, Action<bool, string> need)
    {
        using var w = Start(root, "15:58:30");
        Put(w, User, "回9696", ["TH70_5LBT"], 0, "1R");
        w.Routes.RequestDeparture(User);
        Put(w, User, "回9696", ["TH70_5LBT"], 0, "1R");
        need(Open(w, User).Contains("4R"), "前提: 回9696 が 4R を取る");
        Put(w, Other, "1698C", ["上り92T", "TH70_1RAT"], 27, "1R");
        Thread.Sleep(5500);   // 開通しないとみなす時間
        Put(w, User, "回9696", ["TH70_5LBT"], 0, "1R");
        need(!w.Routes.GetOutput(User)!.Deletes.Any(d => d.RouteName == "1R"), "1698C が進入している 1R を消した");
        Put(w, Other, "1698C", ["TH70_1RAT"], 0, "1R");
        need(!w.Routes.GetOutput(User)!.Deletes.Any(d => d.RouteName == "1R"), "転てつ器の鎖錠が残っているのに 1R を消した");
        Thread.Sleep(30_500);
        Put(w, Other, "1698C", ["TH70_1RAT"], 0, "1R");
        need(w.Routes.GetOutput(User)!.Deletes.Any(d => d.RouteName == "1R"), "転てつ器の鎖錠が解けても、残っている 1R を消さない");
    }

    /// <summary>1698C が 1R を取っている間は、手動進路でも 4R を開通させない。</summary>
    private static void ManualPair(string root, Action<bool, string> need)
    {
        using var w = Start(root, "16:16:30");
        w.Central.SetHold("1698C", "TH70", true, InstructionSource.Dispatcher, HoldKind.Depart);
        Put(w, Other, "1698C", ["上り92T"], 40);
        need(Open(w, Other).Contains("1R") && !Open(w, Other).Contains("3R"), $"前提: 1698C が 1R だけを取る（{string.Join(" ", Open(w, Other))}）");
        Put(w, User, "回9696", ["TH70_5LBT"]);
        var reply = w.Routes.ManualRoute("回9696", Hamazono, "4R", true);
        need(reply.Contains("開通させません") && !Open(w, User).Contains("4R"), $"1R が開通しているのに、手動進路で 4R を取れた（{reply}）");
    }

    /// <summary>司令員が 4R を取り消しても、ゲームに残っている間は 2L を取れない。</summary>
    private static void DispatchCancelled(string root, Action<bool, string> need)
    {
        using var w = Start(root, "02:30:00");
        need(w.Routes.DispatchRoute(Hamazono, "4R", true).Ok, "前提: 司令員が 4R を取る");
        Put(w, User, "回9696", ["TH70_1RAT"], 0, "4R");
        w.Routes.DispatchRoute(Hamazono, "4R", false);
        need(!w.Routes.DispatchRoute(Hamazono, "2L", true).Ok, "取り消した 4R がゲームに残っているのに、司令員が 2L を取れた");
        Put(w, User, "回9696", ["TH70_1RAT"]);
        need(w.Routes.DispatchRoute(Hamazono, "2L", true).Ok, "4R が消えても、司令員が 2L を取れない");
    }

    /// <summary>同じ番線から反対向きに出る組は、どの駅でも、回路が重ならなくても、両方は取れない。</summary>
    private static void AllPairs(string root, Action<bool, string> need)
    {
        using var w = Start(root, "02:30:00");
        static char Side(string n) => n.SkipWhile(char.IsDigit).FirstOrDefault();
        var pairs = 0;
        foreach (var g in w.Rail.Routes.Values.Where(r => r.From.Length > 0).GroupBy(r => (r.Interlock, r.From)))
        foreach (var a in g.Where(r => Side(r.Name) == 'R'))
        foreach (var b in g.Where(r => Side(r.Name) == 'L' && !r.Circuits.Intersect(a.Circuits).Any()))
        foreach (var (first, second) in new[] { (a, b), (b, a) })
        {
            pairs++;
            if (!w.Routes.DispatchRoute(first.Interlock, first.Name, true).Ok) { need(false, $"前提: {first.Interlock} {first.Name} を取れない"); continue; }
            need(!w.Routes.DispatchRoute(second.Interlock, second.Name, true).Ok, $"{first.Interlock} {first.Name} と {second.Name}（{g.Key.From}から反対向き）が同時に取れた");
            w.Routes.DispatchRoute(first.Interlock, first.Name, false);
            w.Routes.DispatchRoute(second.Interlock, second.Name, false);
            w.Routes.Tick();
        }
        need(pairs > 20, $"前提: 回路の重ならない反対向きの組がある（{pairs}）");
    }

    /// <summary>進路名を指定した手動進路・司令員の進路も、列車が取っている進路と反対向きなら断る。</summary>
    private static void ManualRoute(string root, Action<bool, string> need)
    {
        using var w = Start(root, "02:30:00");
        Put(w, User, "回9696", ["TH70_5LBT"]);
        w.Routes.RequestDeparture(User);
        for (var i = 0; i < 3; i++) w.Routes.Tick();
        need(Open(w, User).Contains("4R"), "前提: 回9696 が 4R を取る");
        w.Routes.ManualRoute("回9696", Hamazono, "2L", true);
        w.Routes.Tick();
        need(!Open(w, User).Contains("2L"), "4R が出ているのに、手動進路で 2L を取れた");
        need(!w.Routes.DispatchRoute(Hamazono, "2L", true).Ok, "4R が出ているのに、司令員が 2L を取れた");
    }

    private sealed record Loop(string Name, string Train, string Track, string Route, string Fast, string Arrived, string Late, string[] Far, string[] Beyond);

    private static readonly Loop[] Loops =
    [
        new("津崎の下り", "1561", "TH71_6LDT", "3L", "1407A", "15:42:30", "15:47:00", ["下り145T"], ["下り71T"]),
        new("新野崎の下り", "1583C", "TH67_5LT", "3L", "1423A", "15:07:00", "15:11:30", ["TH65_12LT"], ["下り123T"]),
        new("津崎の上り", "1566", "TH71_1RAT", "4R", "1604A", "16:04:30", "16:09:00", ["TH76_5LAT"], ["上り86T"]),
    ];

    private static RunOnCheck.World StartLoop(string root, Loop l)
    {
        var w = Start(root, l.Arrived);
        Put(w, User, l.Train, [l.Track]);
        w.Routes.RequestDeparture(User);
        return w;
    }

    /// <summary>発車時刻を過ぎても、遅れている通過列車が通過するまで、待避列車の出発進路を取らない。通過したら取る。</summary>
    private static void LoopWaits(string root, Action<bool, string> need)
    {
        foreach (var l in Loops)
        {
            using var w = StartLoop(root, l);
            Put(w, Other, l.Fast, l.Far, 80);
            w.Clock.Set(TimeSpan.Parse(l.Late), false);
            Put(w, User, l.Train, [l.Track]);
            need(!Open(w, User).Contains(l.Route), $"{l.Name}: 遅れている {l.Fast} の通過を待たずに、{l.Train} が {l.Route} を取った");
            need(w.Routes.GetOutput(User) != null, $"前提: {l.Name}: {l.Train} が走っている");
            Put(w, Other, l.Fast, l.Beyond, 80);
            Put(w, User, l.Train, [l.Track]);
            need(Open(w, User).Contains(l.Route), $"{l.Name}: {l.Fast} が通過しても、{l.Train} の {l.Route} が開かない（{w.Routes.GetOutput(User)?.Message}）");
        }
    }

    /// <summary>通過列車がいない・運休・司令員が順序を変えたときは待たない。</summary>
    private static void LoopReleases(string root, Action<bool, string> need)
    {
        foreach (var l in Loops)
        foreach (var (what, act) in new (string, Action<RunOnCheck.World>)[]
                 {
                     ("通過列車がいない", _ => { }),
                     ("通過列車が途中でいなくなった", w => { Put(w, Other, l.Fast, l.Far, 80); w.Players.Remove(Other, leaveGhost: false); }),
                     ("通過列車が手前から運休", w =>
                     {
                         Put(w, Other, l.Fast, l.Far, 80);
                         w.Rail.SetExtraTrains("test", [], cancels: new Dictionary<string, CancelInfo> { [l.Fast] = new(CancelInfo.All, null, null, "test") });
                     }),
                     ("司令員が待避列車を先にした", w =>
                     {
                         Put(w, Other, l.Fast, l.Far, 80);
                         var st = l.Name.StartsWith("津崎") ? "TH71" : "TH67";
                         w.Central.SetOrder(st, l.Name.EndsWith("上り") ? Dir.Up : Dir.Down, [l.Train, l.Fast], InstructionSource.Dispatcher);
                     })
                 })
        {
            using var w = StartLoop(root, l);
            act(w);
            w.Clock.Set(TimeSpan.Parse(l.Late), false);
            Put(w, User, l.Train, [l.Track]);
            need(Open(w, User).Contains(l.Route), $"{l.Name}（{what}）: {l.Train} の {l.Route} が開かない（{w.Routes.GetOutput(User)?.Message}）");
        }
    }

    /// <summary>待避列車のあとに出る 1565 が、遅れた 1407A の前をもうふさいでいるなら、1561 は待たずに出る（待つと3本とも動けない）。</summary>
    private static void LoopBlocked(string root, Action<bool, string> need)
    {
        var l = Loops[0];
        using var w = StartLoop(root, l);
        w.Players.Add("third", ShareMode.Shared);
        Put(w, Other, l.Fast, l.Far, 80);
        Put(w, "third", "1565", ["TH70_2LT"], 40);
        w.Clock.Set(TimeSpan.Parse(l.Late), false);
        Put(w, User, l.Train, [l.Track]);
        need(Open(w, User).Contains(l.Route), $"1565 が 1407A の前をふさいでいるのに、1561 が 1407A を待って止まる（{w.Routes.GetOutput(User)?.Message}）");
    }
}
