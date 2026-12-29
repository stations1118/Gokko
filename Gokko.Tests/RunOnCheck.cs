using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 赤山町1番線に着いてゲームを終えたユーザーの上り列車を、自動運転の列車が引き継いで三郷まで走ること（2026-12-22 要望 F）と、
/// 途中で抜けた・赤山町で終わる・三郷へ行かない列車では、引き継がずに今までどおり消えること。
/// サーバーは起動せず、参加者の一覧・進路の判断・自動運転の列車だけを作る。--data と、既定の走らせる試験の初めに見る。
/// </summary>
public static class RunOnCheck
{
    private const string Platform = "TH58_2RAT", Conn = "user", Train = "1750"; // 1750: 赤山町1番線 17:20:15着・17:29:00発、三郷へ

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try
        {
            Skipped(root, Need);
            Takeover(root, Need);
            Redone(root, Need);
            RunsToMisato(root, Need);
        }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"赤山町に着いた列車の引き継ぎ: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    /// <summary>自動運転の列車の周期で出た例外を集める。</summary>
    internal sealed class ErrorLog : ILogger<AiTrains>
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Error;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
        {
            if (level >= LogLevel.Error) Lines.Enqueue($"{format(state, e)} {e}");
        }
    }

    internal sealed class World : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("gokko-runon-");
        public readonly GameClock Clock = new();
        public readonly CentralControl Central;
        public readonly PlayerRegistry Players;
        public readonly RouteEngine Routes;
        public readonly AiTrains Ai;
        public readonly RailData Rail;
        public readonly ErrorLog Errors = new();
        private readonly IncidentManager _log;
        private readonly HashSet<(string, string)> _game = new(); // ユーザーのゲームに開通している進路

        public World(string root, bool dia = true)
        {
            var dir = Path.Combine(root, "Gokko.Server", "Data");
            var data = GameData.Load(dir);
            var rail = Rail = RailData.Load(dir, data.Line);
            Central = new CentralControl(Clock);
            Players = new PlayerRegistry(data, Central) { DiaUnyo = rail.UnyoOfNumber };
            var log = _log = new IncidentManager(data, Clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            var crew = new CrewRoster(_temp.FullName);
            Routes = new RouteEngine(rail, new RunTimeModel(rail), Central, Players, log, Clock, new ConnectionTable(rail), crew, new EventStops());
            var relay = new CrewRelay(null!, NullLogger<CrewRelay>.Instance);
            var radio = new TrainRadio(Players, relay, crew, new RadioPhones(Players, relay), TimeProvider.System);
            Ai = new AiTrains(dir, rail, Players, Clock, Routes, Central, log, crew, new DutyRosters(dir, rail), relay,
                new ProtectionRadio(data, Players, relay, log), new DispatcherProtection(data, radio, log), StopMarkers.Load(dir, rail.BaseDia.Values.SelectMany(d => d.Stops).Select(s => s.Name)), Errors);
            Central.SetDiaMode(dia);
            Clock.Set(new TimeSpan(17, 21, 0), false);
            Players.Add(Conn, ShareMode.Shared);
        }

        public void Report(string train, string[] on, float speed = 0, bool inGame = true, bool connected = true, int cars = 4, bool ends = false, string conn = Conn) =>
            Players.ApplyReport(conn, new ClientReport
            {
                TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = connected, InGame = inGame, TrackCircuits = [.. on], Speed = speed,
                CarModels = inGame ? Enumerable.Repeat("4000", cars).ToArray() : [],
                EndChoices = ends ? new() { ["TH58"] = 1 } : new(),
                GameRoutes = inGame ? _game.Select(r => new RouteKey { Interlocking = r.Item1, RouteName = r.Item2 }).ToList() : []
            });

        /// <summary>場内から1番線に入って止まる。</summary>
        public void Arrive(string train = Train, bool ends = false)
        {
            foreach (var (on, speed) in new[] { (new[] { "TH58_21T", Platform }, 30f), ([Platform], 15f), ([Platform], 0f), ([Platform], 0f) })
            {
                Report(train, on, speed, ends: ends);
                Turn();
            }
        }

        /// <summary>進路の判断を1回進め、自動運転の列車に返す。</summary>
        public void Turn()
        {
            Routes.Tick();
            foreach (var r in Routes.GetOutput(Conn)?.Routes ?? []) _game.Add((r.Interlocking, r.RouteName));
            foreach (var p in Trains(PlayerRegistry.AiPrefix))
            {
                var o = Routes.GetOutput(p.ConnectionId);
                Ai.Receive(p.ConnectionId, new ClientState { Routes = o?.Routes ?? [], DeleteRoutes = o?.Deletes ?? [] }, null);
            }
        }

        /// <summary>自動運転の列車の周期のうち、残した在線の引き継ぎだけを動かす。</summary>
        public void TakeOver() => typeof(AiTrains).GetMethod("TakeOverStaleGhosts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(Ai, null);

        public List<PlayerInfo> Trains(string prefix) => Players.Snapshot().Where(p => p.ConnectionId.StartsWith(prefix)).ToList();

        /// <summary>その回路にいる列車の数（本人・残した在線・自動運転）。</summary>
        public int On(string circuit) => Players.Snapshot().Count(p => p.InGame && p.TrackCircuits.Contains(circuit));

        /// <summary>出来事の記録の文（新しい順）。</summary>
        public List<string> Notes() => _log.RecentLog().Select(l => l.Message).ToList();

        public void Dispose()
        {
            Ai.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { _temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }

    /// <summary>引き継がない場面: 在線も自動運転の列車も残らない。</summary>
    private static void Skipped(string root, Action<bool, string> need)
    {
        void Gone(string what, Action<World> play, bool dia = true)
        {
            using var w = new World(root, dia);
            play(w);
            w.Turn();
            w.TakeOver();
            need(w.On(Platform) == 0 && w.Ai.List().Count == 0, $"{what}: 引き継がずに消える（在線 {w.On(Platform)}・自動運転 {w.Ai.List().Count}）");
        }
        Gone("ゲームの強制終了", w => { w.Arrive(); w.Report(Train, [], inGame: false, connected: false); });
        Gone("サーバーとの切断・退出", w => { w.Arrive(); w.Players.Remove(Conn); });
        Gone("止まる前に抜けた", w => { w.Report(Train, [Platform], 30); w.Turn(); w.Report(Train, [], inGame: false); });
        Gone("赤山町で打ち切りの指示", w => { w.Central.SetStop(Train, "TH58", "打ち切り", InstructionSource.Dispatcher); w.Arrive(); w.Report(Train, [], inGame: false); });
        Gone("赤山町で打ち切りを選んだ", w => { w.Arrive(ends: true); w.Report(Train, [], inGame: false); });
        Gone("着いたあとに打ち切りになった", w => { w.Arrive(); w.Report(Train, [], inGame: false); w.Central.SetStop(Train, "TH58", "打ち切り", InstructionSource.Dispatcher); });
        Gone("ダイヤにない列番", w => { w.Arrive("9998"); w.Report("9998", [], inGame: false); });
        Gone("フリー運転", w => { w.Arrive(); w.Report(Train, [], inGame: false); }, dia: false);

        // 同じ列番の自動運転の列車がもう走っている: 2本目を出さない
        using (var twice = new World(root))
        {
            var (ok, message) = twice.Ai.Add(Train, 0, "日野森");
            need(ok, $"前提: 自動運転の {Train} が日野森にいる（{message}）");
            twice.Arrive(); twice.Report(Train, [], inGame: false); twice.Turn(); twice.TakeOver();
            need(twice.Ai.List().Count == 1 && twice.On(Platform) == 0 && twice.Players.Ghosts().Count == 0, "同じ列番の自動運転の列車がいれば、2本目を出さずに在線を消す");
        }

        // 途中の駅で抜けた列車は、今までどおり継続乗務の在線が残る（すぐには引き継がない）
        using var mid = new World(root);
        mid.Report(Train, ["TH70_1RAT"]); mid.Turn();
        mid.Report(Train, [], inGame: false); mid.Turn(); mid.TakeOver();
        need(mid.Players.Ghosts() is [{ RunOn: false }] && mid.Ai.List().Count == 0, "途中の駅で抜けた列車は、継続乗務の在線のまま残る");
    }

    /// <summary>引き継ぎ: 在線が1本のまま続き、同じ列番・番線・両数の列車になる。次に始めた列車とは混ざらない。</summary>
    private static void Takeover(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        w.Arrive();
        w.Report(Train, [], inGame: false);
        need(w.On(Platform) == 1, $"ゲームを終えた直後も在線が1本ある（いま {w.On(Platform)}）");
        w.TakeOver();
        need(w.On(Platform) == 1 && w.Ai.List().Count == 0, "進路・駅の状態が移るまでは、残した在線のまま待つ");
        w.Turn();
        w.TakeOver();
        need(w.On(Platform) == 1, $"引き継いだあとも在線が1本（いま {w.On(Platform)}）");
        need(w.Ai.List() is [{ Train: Train, Cars: 4 }], $"同じ列番・同じ4両の列車が1本だけ走る（いま {string.Join("・", w.Ai.List().Select(t => $"{t.Train} {t.Cars}両"))}）");
        need(w.Players.Ghosts().Count == 0, "残した在線は外れている");
        w.Turn(); w.TakeOver();
        need(w.Ai.List().Count == 1, "続けて動かしても2本にならない");
        w.Report("1751", ["TH70_1RAT"]);
        need(w.Players.Get(Conn) is { AppearReason: null } && w.Ai.List().Count == 1, $"ユーザーは別の列車をすぐに始められる（{w.Players.Get(Conn)?.AppearReason}）");

        // 引き継ぐ前（在線を残した直後）に次の列車を始めた
        using var quick = new World(root);
        quick.Arrive();
        quick.Report(Train, [], inGame: false); quick.Turn();
        quick.Report("882", ["TH70_1RAT"]);
        need(quick.Players.Get(Conn) is { AppearReason: null }, $"引き継ぐ前でも、別の列車を始められる（{quick.Players.Get(Conn)?.AppearReason}）");
        quick.TakeOver();
        need(quick.Ai.List() is [{ Train: Train }], "別の列車を始めても、着いた列車は引き継がれる");

        // 同じ列番をやり直した: ユーザーの列車だけになる
        using var again = new World(root);
        again.Arrive();
        again.Report(Train, [], inGame: false); again.Turn();
        again.Report(Train, ["TH70_1RAT"]);
        again.TakeOver();
        need(again.Players.Get(Conn) is { AppearReason: null } && again.Players.Ghosts().Count == 0 && again.Ai.List().Count == 0, "同じ列番をやり直したら、着いた列車は残らない");
    }

    /// <summary>自動運転の列車が引き継いだあとに、ユーザーが同じ列番をやり直した: 自動運転の列車は消える（同じ列番が2本にならない）。</summary>
    private static void Redone(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        w.Arrive();
        w.Report(Train, [], inGame: false); w.Turn(); w.TakeOver();
        need(w.Ai.List().Count == 1, "前提: 自動運転の列車が引き継いだ");
        w.Report(Train, ["TH70_1RAT"]);
        w.Ai.StartAsync(default).Wait();
        SpinWait.SpinUntil(() => w.Ai.List().Count == 0, TimeSpan.FromSeconds(5));
        w.Ai.StopAsync(default).Wait();
        need(w.Ai.List().Count == 0 && w.Players.Get(Conn) is { AppearReason: null }, "引き継いだあとに同じ列番をやり直したら、ユーザーの列車だけになる");
    }

    /// <summary>発車時刻まで1番線で待ち、三郷を通って線区の外へ出て消える（時計を速めて、実際の周期で動かす）。遅れて着いた列車も消されない。</summary>
    private static void RunsToMisato(string root, Action<bool, string> need)
    {
        var gate = new object();
        void Check(bool ok, string what) { lock (gate) need(ok, what); }
        Parallel.ForEach(new[] { ("定刻", new TimeSpan(17, 28, 0)), ("30分遅れ", new TimeSpan(17, 59, 0)) }, run =>
        {
            var (what, at) = run;
            using var w = new World(root);
            w.Clock.Set(at, false);
            w.Arrive();
            w.Report(Train, [], inGame: false);
            w.Clock.SetSpeed(20);
            w.Clock.Set(at, true);
            w.Ai.StartAsync(default).Wait();
            var (left, misato, gap, early, seen) = (false, false, 0, false, false);
            var until = DateTime.UtcNow.AddSeconds(40);
            while (DateTime.UtcNow < until)
            {
                w.Turn();
                var now = w.Players.Snapshot().Where(p => p.TrackCircuits.Count > 0).ToList();
                var ai = w.Ai.List().Count > 0;
                seen |= ai;
                if (seen && !ai || !seen && DateTime.UtcNow > until.AddSeconds(-30)) break; // 走り終えた・引き継がれない
                if (now.Count != 1) gap++;
                else
                {
                    if (!left && !now[0].TrackCircuits.Contains(Platform) | now[0].TrackCircuits.Count > 1)
                    {
                        left = true;
                        early = w.Clock.Now is { } n && n < new TimeSpan(17, 29, 0);
                    }
                    misato |= now[0].TrackCircuits.Contains("TH57_13RT");
                }
                Thread.Sleep(50);
            }
            w.Ai.StopAsync(default).Wait();
            Check(w.Errors.Lines.IsEmpty, $"{what}: 周期で例外が出ない（{string.Join(" ", w.Errors.Lines.Take(1))}）");
            Check(seen, $"{what}: 自動運転の列車が引き継いだ");
            Check(left && !early, $"{what}: 発車時刻を待って赤山町を出た（出た {left}・早発 {early}）");
            Check(misato, $"{what}: 三郷の出口（13RT）まで走った（いま {string.Join("・", w.Ai.List().Select(t => $"{t.Where} {t.Status}"))}）");
            Check(gap == 0, $"{what}: 走っている間、在線がいつも1本だけある（外れた回数 {gap}）");
            Check(w.Ai.List().Count == 0, $"{what}: 線区の外へ出て消えた");
        });
    }
}
