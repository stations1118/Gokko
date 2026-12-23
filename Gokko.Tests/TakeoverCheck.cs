using Gokko.Common;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 自動運転の列車とユーザーの引き継ぎ（2026-12-23 ユーザー）: 列番を入れただけでは自動運転の列車を消さないこと、運転画面に入ったら1本のまま引き継ぐこと、
/// 抜けて残った在線を操作・強制切断で自動運転がすぐに引き継ぐこと。サーバーは起動せず、参加者の一覧・進路の判断・自動運転の列車の周期だけを動かす。
/// </summary>
public static class TakeoverCheck
{
    // 1284C: 館浜 12:44:00 発 → 駒野2番線 → 浜園1番線 12:52:10 着・12:52:40 発 → 新野崎2番線 → 大道寺2番線
    private const string Train = "1284C", Hamazono = "TH70_1RAT", Conn = "user", Other = "other";

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var check in new Action<string, Action<bool, string>>[] { TypedOnly, Enter, NoGap, ReportWhileHanding, Leave, Forced, FollowOns })
            try { check(root, Need); }
            catch (Exception e) { bad.Add($"{check.Method.Name}: {e}"); }
        Console.WriteLine($"自動運転の列車の引き継ぎ: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static RunOnCheck.World Start(string root, string at = "12:50:00")
    {
        var w = new RunOnCheck.World(root);
        w.Clock.Set(TimeSpan.Parse(at), false);
        w.Players.Add(Other, ShareMode.Shared);
        return w;
    }

    /// <summary>自動運転の列車の周期を動かしながら、done になるまで（長くて seconds 秒）進める。その間、同じ列番の在線が2本になった回数を返す。</summary>
    private static int Live(RunOnCheck.World w, double seconds, Func<bool>? done = null, Action? report = null)
    {
        var twice = 0;
        using var stop = new CancellationTokenSource();
        w.Ai.StartAsync(stop.Token).Wait();
        for (var until = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < until && done?.Invoke() != true; Thread.Sleep(50))
        {
            report?.Invoke();
            w.Turn();
            if (w.Players.Snapshot().Count(p => p.InGame && p.TrackCircuits.Count > 0 && p.AppearReason == null && p.TrainNumber == Train) > 1) twice++;
        }
        w.Ai.StopAsync(default).Wait();
        return twice;
    }

    private static bool Ai(RunOnCheck.World w) => w.Ai.List().Any(t => t.Train == Train);
    private static string? Reason(RunOnCheck.World w, string conn = Conn) => w.Players.Get(conn)?.AppearReason;

    private static void Spawn(RunOnCheck.World w, string station, Action<bool, string> need)
    {
        var (ok, message) = w.Ai.Add(Train, 0, station);
        need(ok, $"前提: 自動運転の {Train} を{station}に出す（{message}）");
    }

    /// <summary>列番を入れただけ: 出せる・消えない。始めずに抜けても、列番を変えても走り続ける。</summary>
    private static void TypedOnly(string root, Action<bool, string> need)
    {
        using var w = Start(root);
        w.Report(Train, [], inGame: false);
        Spawn(w, "浜園", need);
        Live(w, 1);
        need(Ai(w), "列番を入れただけで、自動運転の列車が消えた");
        w.Report("1385C", [], inGame: false);
        Live(w, 0.6);
        need(Ai(w), "列番を変えたら、前の列番の自動運転の列車が消えた");
        w.Report(Train, [], inGame: false);
        w.Players.Remove(Conn);
        Live(w, 0.6);
        need(Ai(w) && w.Players.Ghosts().Count == 0, "始めずに抜けたら、自動運転の列車が消えた");

        // ダイヤ運転中に列番を手入力していない人（列車として扱われない）が、シナリオの列番のまま運転画面に入った
        w.Players.ApplyReport(Other, new ClientReport { TrainNumber = Train, TrainCrewConnected = true, InGame = true, TrackCircuits = ["TH76_5LAT"] });
        Live(w, 0.6);
        need(Ai(w), "手入力していない列番で、自動運転の列車が消えた");
        need(w.Errors.Lines.IsEmpty, $"周期で例外が出た（{string.Join(" ", w.Errors.Lines.Take(1))}）");
    }

    /// <summary>運転画面に入った: 同じ番線なら進路ごと引き継ぐ。これから着く駅なら着くまで待つ。過ぎた駅・違う番線なら自動運転の列車を消す。</summary>
    private static void Enter(string root, Action<bool, string> need)
    {
        using (var w = Start(root, "12:52:20"))
        {
            Spawn(w, "浜園", need);
            Live(w, 1);
            var ai = w.Trains(PlayerRegistry.AiPrefix)[0].ConnectionId;
            var own = w.Routes.OwnRoutes(ai);
            need(own.Count > 0, $"前提: 自動運転の列車が浜園の進路を持っている（{w.Ai.List()[0].Status}）");
            w.Report(Train, [Hamazono]);
            need(PlayerRegistry.IsStandInWaiting(w.Players.Get(Conn)!), $"着いている番線で始めたら、引き継ぎを待つ（{Reason(w)}）");
            var twice = Live(w, 3, () => !Ai(w), () => w.Report(Train, [Hamazono]));
            w.Turn();
            need(!Ai(w) && Reason(w) == null && twice == 0, $"同じ番線で始めたら、1本のまま引き継ぐ（自動運転 {Ai(w)}・{Reason(w)}・2本 {twice}回）");
            need(own.IsSubsetOf(w.Routes.OwnRoutes(Conn)), "自動運転の列車の進路を引き継いだ");
        }
        using (var w = Start(root, "12:45:30"))
        {
            Spawn(w, "駒野", need);
            w.Report(Train, [Hamazono]);
            Live(w, 0.6);
            w.Report(Train, [Hamazono]);
            need(Ai(w) && PlayerRegistry.IsIgnorable(Reason(w)) && w.On(Hamazono) == 0, $"着く前の駅で始めたら、自動運転の列車を走らせたまま待つ（自動運転 {Ai(w)}・{Reason(w)}）");
            w.Report(Train, [], inGame: false);
            Live(w, 0.6);
            need(Ai(w), "待っている人が運転画面を出ても、自動運転の列車は走り続ける");

            // 折り返しの列番（大道寺2番線に着いて 1385C になる）も、着くまで待たせる
            w.Report("1385C", [w.Rail.Stations["TH65"].TrackCircuit[2]]);
            need(PlayerRegistry.IsStandInWaiting(w.Players.Get(Conn)!), $"折り返す前の列車が着く番線で、折り返しの列番を始めたら待つ（{Reason(w)}）");
            w.Report("1385C", [], inGame: false);

            w.Report(Train, [Hamazono]);
            w.Players.IgnoreAppearCheck(Conn);
            w.Report(Train, [Hamazono]);
            var twice = Live(w, 3, () => !Ai(w), () => w.Report(Train, [Hamazono]));
            need(!Ai(w) && Reason(w) == null, $"「無視して続ける」で、すぐに始められる（自動運転 {Ai(w)}・{Reason(w)}・2本 {twice}回）");
        }
        using (var w = Start(root, "12:45:30"))
        {
            Spawn(w, "駒野", need);
            w.Report(Train, [Hamazono]);
            w.Report("1385C", [Hamazono]);
            Live(w, 0.6);
            need(Reason(w) == null && Ai(w), $"待っている間に列番を変えたら、待つのをやめ、前の列番の自動運転の列車は残る（{Reason(w)}・自動運転 {Ai(w)}）");
        }
        // 運転画面に入った直後の、位置がまだ分からない報告: 位置が分かるまで自動運転の列車を消さず、分かったら待つ
        using (var w = Start(root, "12:45:30"))
        {
            Spawn(w, "駒野", need);
            w.Report(Train, []);
            Live(w, 0.6);
            need(Ai(w), "位置が分からない報告で、自動運転の列車が消えた");
            w.Report(Train, [Hamazono]);
            need(PlayerRegistry.IsStandInWaiting(w.Players.Get(Conn)!), $"位置が分かったら、着くまで待つ（{Reason(w)}）");
        }
        // 終点で折り返す列番で運転画面に入り、位置がまだ分からない: 前の列車は終点で待ち、位置が分かったら引き継ぐ
        using (var w = Start(root, "13:00:20"))
        {
            Spawn(w, "大道寺", need);
            w.Report("1385C", []);
            Live(w, 1);
            need(Ai(w), "後運用の列番の位置が分からない報告で、終点の自動運転の列車が消えた");
            var id = w.Trains(PlayerRegistry.AiPrefix).FirstOrDefault()?.ConnectionId;
            var on = w.Rail.Stations["TH65"].TrackCircuit[2];
            w.Report("1385C", [on]);
            Live(w, 3, () => !Ai(w), () => w.Report("1385C", [on]));
            need(!Ai(w) && id != null && w.Players.Get(Conn)!.TakesOver == id, $"位置が分かったら、終点の列車を引き継ぐ（自動運転 {Ai(w)}・{Reason(w)}・引き継いだ列車 {w.Players.Get(Conn)!.TakesOver ?? "なし"}）");
        }
        // 位置が届かないまま: 前の列車をいつまでも待たせない
        using (var w = Start(root, "13:00:20"))
        {
            Spawn(w, "大道寺", need);
            w.Report("1385C", []);
            Live(w, 15, () => !Ai(w));
            need(!Ai(w), "後運用の列番の位置が届かないまま、終点の自動運転の列車が残り続けた");
        }
        // 同じ列番を先の駅と手前の駅で待っている: 先に着く番線の人が引き継ぐ
        using (var w = Start(root, "12:52:20"))
        {
            Spawn(w, "浜園", need);
            w.Report(Train, [w.Rail.Stations["TH65"].TrackCircuit[2]], conn: Other);
            w.Report(Train, [Hamazono]);
            need(PlayerRegistry.IsStandInWaiting(w.Players.Get(Other)!) && PlayerRegistry.IsStandInWaiting(w.Players.Get(Conn)!), $"前提: 2人とも待っている（{Reason(w, Other)}・{Reason(w)}）");
            Live(w, 3, () => !Ai(w), () => w.Report(Train, [Hamazono]));
            need(!Ai(w) && Reason(w) == null, $"着いた番線で待っていた人が引き継ぐ（自動運転 {Ai(w)}・{Reason(w)}）");
        }
        foreach (var (what, circuit) in new[] { ("もう過ぎた駅", "TH76_5LAT"), ("違う番線", "TH70_2RAT") })
        {
            using var w = Start(root);
            Spawn(w, "浜園", need);
            Live(w, 0.6);
            w.Report(Train, [circuit]);
            need(Reason(w) == null, $"{what}で始めたら待たない（{Reason(w)}）");
            Live(w, 3, () => !Ai(w), () => w.Report(Train, [circuit]));
            need(!Ai(w), $"{what}で始めたら、自動運転の列車を消す");
        }
    }

    /// <summary>
    /// 引き継ぐ瞬間に進路の判断が一覧を作っても、列車はちょうど1本いる（0本だと、止めていた対向列車の進路が開く。2本だと、番線がふさがって見える）。
    /// 一覧は、参加者を複製してから自動運転の列車を足す。その間に引き継ぎを終わらせる（足す前・足した後）
    /// </summary>
    private static void NoGap(string root, Action<bool, string> need)
    {
        foreach (var (what, number, station, circuit, at) in new[]
                 {
                     ("同じ列番", Train, "浜園", Hamazono, "12:52:20"),
                     ("終点で待つ後運用の列番", "1385C", "大道寺", "", "13:00:20")
                 })
            foreach (var late in new[] { false, true })
            {
                using var w = Start(root, at);
                Spawn(w, station, need);
                var on = circuit.Length > 0 ? circuit : w.Rail.Stations["TH65"].TrackCircuit[2];
                w.Report(number, [on]);
                need(PlayerRegistry.IsStandInWaiting(w.Players.Get(Conn)!), $"前提: {what}で待つ（{Reason(w)}）");
                var ai = w.Players.VirtualTrains!;
                var me = Environment.CurrentManagedThreadId;
                bool Done() => SpinWait.SpinUntil(() => !Ai(w), 8000);
                w.Players.VirtualTrains = () =>
                {
                    if (Environment.CurrentManagedThreadId != me) return ai();
                    if (!late) { Done(); return ai(); }
                    var before = ai().ToList();
                    Done();
                    return before;
                };
                w.Ai.StartAsync(default).Wait();
                var trains = w.Players.Snapshot().Where(p => p.InGame && p.TrackCircuits.Contains(on)).Select(p => p.ConnectionId).ToList();
                w.Ai.StopAsync(default).Wait();
                need(!Ai(w), $"前提: {what}で引き継ぎが終わった（{w.Ai.List().FirstOrDefault()?.Status}・{Reason(w)}）");
                need(trains is [Conn], $"{what}: 引き継ぐ瞬間も、ユーザーの列車が1本だけいる（一覧を作る途中で、自動運転の列車を{(late ? "足した後" : "足す前")}に引き継ぐ。いた列車: {string.Join(" ", trains)}）");
            }
    }

    /// <summary>
    /// 周期が引き継ぐ列車を決めてから、引き継がせる（PlayerRegistry.HandOver）までの間に、待っている人の報告が届いても、待ちは解けず、1本のまま引き継ぐ。
    /// 前は、その報告が「待つ列車がもういない」とみなして引き継がずに出てきて、次の周期まで在線が2本になり、進路も移らなかった（2026-12-23 CI で1回）。
    /// 終点で待つ後運用の列番は、位置が分からないまま運転画面に入り、周期の途中（参加者を複製したあと）で待ち始めても同じ（2026-12-24）
    /// </summary>
    private static void ReportWhileHanding(string root, Action<bool, string> need)
    {
        foreach (var (what, train, number, station, track, at, late) in new[]
                 {
                     ("浜園", Train, Train, "浜園", 1, "12:52:20", false),
                     ("終点で待つ後運用の列番", Train, "1385C", "大道寺", 2, "13:00:20", false),
                     ("周期の途中で待ち始めた後運用の列番", Train, "1385C", "大道寺", 2, "13:00:20", true),
                     ("赤山町", "1325A", "1325A", "赤山町", 3, "13:51:30", false)
                 })
        {
            var hit = false;
            for (var i = 0; i < 5 && !hit; i++) hit = Interrupt(root, need, what, train, number, station, track, at, late); // 順を固定できなかった回は判定に使わない
            need(hit, $"前提: {what}で、割り込む順を固定できた");
        }
    }

    /// <summary>
    /// 引き継がせる手前で周期を止めて、待っている人の報告を入れる。その順にできたら、引き継いだかを確かめて true（PC が遅くて順を固定できなければ false）。
    /// 周期が参加者を複製し終えて AiTrains のロックで止まっている間に、待っている人のロックを取ると、周期は HandOver か次の複製の手前で止まる。引き継ぐまで毎周期くり返す
    /// </summary>
    /// <param name="late">位置が分からないまま運転画面に入り、2周目の周期が参加者を複製したあとで待ち始める</param>
    private static bool Interrupt(string root, Action<bool, string> need, string what, string train, string number, string station, int track, string at, bool late)
    {
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        using var w = Start(root, at);
        object? Field(string name) => typeof(AiTrains).GetField(name, Private)!.GetValue(w.Ai);
        w.Ai.SetEnabled(true);
        var (ok, message) = w.Ai.Add(train, 0, station);
        var on = w.Rail.Stations.Values.First(s => s.Name == station).TrackCircuit[track];
        void Wait()
        {
            w.Report(number, [on]);
            need(ok && PlayerRegistry.IsStandInWaiting(w.Players.Get(Conn)!), $"前提: {what}で待つ（{message}・{Reason(w)}）");
        }
        if (late) w.Report(number, []); // 運転画面に入った直後で、位置がまだ分からない
        else Wait();
        var id = w.Trains(PlayerRegistry.AiPrefix).First(p => p.TrainNumber == train).ConnectionId;
        var gate = Field("_lock")!;
        var me = ((System.Collections.Concurrent.ConcurrentDictionary<string, PlayerInfo>)typeof(PlayerRegistry).GetField("_players", Private)!.GetValue(w.Players)!)[Conn];

        bool hit = false, done = false;
        Monitor.Enter(gate);
        w.Ai.StartAsync(default).Wait();
        if (late) // 1周目は、列車がまだ終点の処理に入らないので、止めずに通す
        {
            var first = Field("_handPoints");
            Monitor.Exit(gate);
            SpinWait.SpinUntil(() => Field("_handPoints") != first, 5000);
            Thread.Sleep(50); // 1周目の残り（2周目は200ミリ秒後）
            Monitor.Enter(gate);
        }
        for (var i = 0; i < 20 && !done; i++)
        {
            Thread.Sleep(300); // 周期が、参加者の複製を終えてロックで止まるまで
            if (late && i == 0) Wait();
            Monitor.Enter(me);
            var before = Field("_handPoints");
            Monitor.Exit(gate);
            var decided = SpinWait.SpinUntil(() => Field("_handPoints") != before, 500); // 周期が、引き継ぐ列車を決め終えた
            if (decided) w.Report(number, [on]);
            Monitor.Enter(gate); // 先に取り直す（次の周期が、止める前に引き継ぎまで進まないように。この周期は me を待つ間 gate を持たない）
            // 待ち始めた周期の複製に、待っている人がまだいない
            if (late && i == 0) hit = decided && !((HashSet<string>)Field("_waitNumbers")!).Contains(number);
            Monitor.Exit(me);
            done = SpinWait.SpinUntil(() => Reason(w) == null, 300);
            if (done && !late) hit = decided;
        }
        Monitor.Exit(gate);
        var gone = SpinWait.SpinUntil(() => w.Ai.List().All(t => t.Train != train), 5000);
        w.Ai.StopAsync(default).Wait();
        if (!hit) return false;
        var user = w.Players.Get(Conn)!;
        need(done && gone && user.TakesOver == id, $"{what}: 引き継ぐ途中に報告が届いても、自動運転の列車を引き継ぐ（{user.AppearReason}・引き継いだ列車 {user.TakesOver ?? "なし"}）");
        return true;
    }

    /// <summary>抜けた列車: 駅に停車中・駅間を操作ですぐに引き継ぐ。戻ってきたとき・別の人が入ったときも1本のまま。</summary>
    private static void Leave(string root, Action<bool, string> need)
    {
        foreach (var (what, speed) in new[] { ("駅に停車中", 0f), ("駅間", 60f) })
        {
            using var w = Start(root);
            string[] on = speed > 0 ? [BeforeHamazono(w)] : [Hamazono];
            w.Report(Train, on, speed); w.Turn();
            w.Report(Train, on, speed); w.Turn();
            var own = w.Routes.OwnRoutes(Conn);
            w.Report(Train, [], inGame: false); w.Turn();
            need(w.Players.Ghosts().Count == 1, $"前提: {what}で抜けて在線が残った");
            var (ok, message) = w.Ai.TakeOverNow(w.Players.Ghosts()[0].Id);
            w.Turn();
            need(ok && Ai(w) && w.Players.Ghosts().Count == 0 && on.All(c => w.On(c) == 1), $"{what}: 操作ですぐに、同じ場所で引き継ぐ（{message}・自動運転 {Ai(w)}・在線 {string.Join(",", on.Select(w.On))}）");
            var ai = w.Trains(PlayerRegistry.AiPrefix).FirstOrDefault()?.ConnectionId ?? "";
            need(own.IsSubsetOf(w.Routes.OwnRoutes(ai)), $"{what}: 進路を引き継いだ");
            need(!w.Ai.TakeOverNow("継続/ない/0").Ok, "もうない在線は断る");

            // 戻ってきた本人・別の人が、自動運転の列車がこれから止まる（止まっている）浜園1番線で始める
            foreach (var conn in new[] { Conn, Other })
            {
                w.Report(Train, [Hamazono], conn: conn);
                need(PlayerRegistry.IsStandInWaiting(w.Players.Get(conn)!), $"{what}: 引き継いだあとに浜園で始めたら、着くまで待つ（{Reason(w, conn)}）");
                w.Report(Train, [], inGame: false, conn: conn);
            }
            Live(w, 0.6);
            need(Ai(w), $"{what}: 待っていた人が出ても、自動運転の列車は残る");
        }

        // 引き継ぐ前に、別の人が同じ列番・同じ番線で入った: 在線を引き継ぎ、自動運転の列車は出ない
        using (var w = Start(root))
        {
            w.Report(Train, [Hamazono]); w.Turn();
            w.Report(Train, [], inGame: false); w.Turn();
            var id = w.Players.Ghosts()[0].Id;
            w.Report(Train, [Hamazono], conn: Other); w.Turn();
            need(w.Players.Ghosts().Count == 0 && Reason(w, Other) == null && w.On(Hamazono) == 1, $"別の人が同じ番線で入ったら、在線を引き継ぐ（{Reason(w, Other)}）");
            need(!w.Ai.TakeOverNow(id).Ok && !Ai(w), "そのあとの操作では、自動運転の列車を出さない");
        }

        // 30分遅れの列車を引き継いでも、遅れで消さない（司令員不在）
        using (var w = Start(root, "13:22:40"))
        {
            w.Report(Train, [Hamazono]); w.Turn();
            w.Report(Train, [], inGame: false); w.Turn();
            var (ok, message) = w.Ai.TakeOverNow(w.Players.Ghosts()[0].Id);
            w.Clock.Set(new TimeSpan(13, 22, 40), true);
            Live(w, 1.5);
            need(ok && Ai(w), $"遅れた列車を引き継いだら、すぐに消えた（{message}）");
        }
    }

    /// <summary>強制切断: ダイヤ運転中は、3分待たずに自動運転の列車が引き継ぐ。フリー運転では今までどおり消える。</summary>
    private static void Forced(string root, Action<bool, string> need)
    {
        using (var w = Start(root))
        {
            w.Report(Train, [Hamazono]); w.Turn();
            w.Players.Kick(Conn);
            w.Players.Remove(Conn);
            need(w.On(Hamazono) == 1, "切断した直後も在線が1本ある");
            Live(w, 5, () => Ai(w));
            need(Ai(w) && w.Players.Ghosts().Count == 0 && w.On(Hamazono) == 1, "切断した人の列車を、すぐに自動運転の列車が引き継ぐ");
        }
        using (var free = new RunOnCheck.World(root, dia: false))
        {
            free.Report(Train, [Hamazono]); free.Turn();
            free.Players.Kick(Conn);
            free.Players.Remove(Conn);
            need(free.On(Hamazono) == 0 && free.Players.Ghosts().Count == 0, "フリー運転で切断した列車は、在線を残さない");
        }
    }

    /// <summary>
    /// 走行順に入れる後運用の一覧（AiTrains.FollowPending）: 前の列車が走っている間だけ、前の列車の列番つきで入る。前の列車を手前で打ち切ったら外れる。
    /// 途中駅で次の列番に読み替わった列車（1651 → 回1651）の後運用（回1750）からも、走っている列車が見つかる
    /// </summary>
    private static void FollowOns(string root, Action<bool, string> need)
    {
        using (var w = Start(root))
        {
            w.Clock.Set(new TimeSpan(12, 50, 0), true);
            Spawn(w, "浜園", need);
            w.Ai.SetEnabled(true);
            string? After() => w.Ai.FollowPending.FirstOrDefault(p => p.Number == "1385C")?.After;
            Live(w, 8, () => After() != null);
            need(After() == Train && w.Ai.Pending.Concat(w.Ai.UserPending).All(p => p.Number != "1385C"), $"走っている {Train} の後運用 1385C は、後運用の一覧にだけ入る（前の列車 {After()}）");
            w.Central.SetStop(Train, "TH67", "打ち切り", InstructionSource.Dispatcher);
            Live(w, 8, () => After() == null);
            need(After() == null && Ai(w), $"{Train} を新野崎で打ち切ったら、1385C は外れる（前の列車 {After()}）");
            w.Central.SetStop(Train, "TH67", null, InstructionSource.Dispatcher);
            Live(w, 8, () => After() != null);
            need(After() == Train, "打ち切りを外したら、また入る");
        }
        using (var w = Start(root, "16:42:00"))
        {
            w.Clock.Set(new TimeSpan(16, 42, 0), true);
            var (ok, message) = w.Ai.Add("1651", 0, "大道寺");
            w.Ai.SetEnabled(true);
            object? Followed() => typeof(RouteEngine).GetMethod("FollowedRun", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(w.Routes, [w.Ai.FollowPending.FirstOrDefault(p => p.Number == "回1750")?.After ?? ""]);
            string? Run() => Followed() is { } r ? (string?)r.GetType().GetProperty("Train")!.GetValue(r) : null;
            Live(w, 10, () => Run() == "回1651");
            need(ok && Run() == "回1651", $"読み替えた列車が、後運用 回1750 の前の列車として見つかる（{message}・{Run()}・前の列車 {w.Ai.FollowPending.FirstOrDefault(p => p.Number == "回1750")?.After}）");
        }
    }

    /// <summary>津崎と浜園の間の、1284C が走る向きの閉塞信号機が守る回路。</summary>
    private static string BeforeHamazono(RunOnCheck.World w)
    {
        var (a, b) = (w.Rail.Line.ZoneOfStation("TH71"), w.Rail.Line.ZoneOfStation("TH70"));
        var dir = w.Routes.DirOfTrain(Train);
        return w.Rail.Signals.Values.Where(s => s.Direction == dir && w.Rail.Routes.Values.All(r => r.Signal != s.Name)).SelectMany(s => s.Protects)
            .First(c => w.Rail.Line.ZoneOfCircuit(c) is { } z && z > Math.Min(a, b) && z < Math.Max(a, b));
    }
}
