using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 継続乗務で残した在線と、それを引き継いだ自動運転の列車が、ゲームに写した進路を持ち続けないこと。サーバーは起動せず、
/// 参加者の一覧・進路の判断・自動運転の列車だけを作って、参加者の報告と周期を自分で進める（数秒）。--data と、既定の走らせる試験の初めに見る。
///
/// 本番 2026-12-16 の駒野: 信号制御盤で 8R が開いている間に、先を走る 1284C の人が運転画面を出た。その人のゲームに写してあった 8R が、
/// 残した在線と、それを引き継いだ自動運転の列車に「ゲームに開通している進路」として固まり、てこ 8 を定位に戻してもラインライトが消えなかった。
/// </summary>
public static class GhostCheck
{
    private static readonly (string, string) Panel = ("駒野連動装置", "8R");

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"残した在線の進路: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Check(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-ghost-");   // 乗務員の記録はリポジトリのものを使わない
        try
        {
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            var central = new CentralControl(clock);
            var players = new PlayerRegistry(data, central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            var crew = new CrewRoster(temp.FullName);
            var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), crew, new EventStops());
            var ai = new AiTrains(dir, rail, players, clock, routes, central, log, crew, new DutyRosters(dir, rail), null!,
                new ProtectionRadio(data, players, log), null!, StopMarkers.Load(dir, rail.BaseDia.Values.SelectMany(d => d.Stops).Select(s => s.Name)));
            central.SetDiaMode(true);
            clock.Set(new TimeSpan(12, 56, 0), false);
            ai.SetEnabled(true);

            // 信号制御盤で駒野 8R が開いている。先の浜園1番線に、ユーザーの 1284C がいる
            var open = new List<RouteCommand> { new() { Id = 1, Interlocking = Panel.Item1, RouteName = Panel.Item2, StopType = "停車" } };
            central.RelayRoutes = () => open;
            const string conn = "user";
            players.Add(conn, ShareMode.Shared);
            var game = new HashSet<(string, string)>();   // ユーザーのゲームに開通している進路（届いた進路は全部開通する）
            void Report(bool inGame) => players.ApplyReport(conn, new ClientReport
            {
                TrainNumber = "1284C", TrainNumberTyped = true, TrainCrewConnected = true, InGame = inGame,
                TrackCircuits = inGame ? ["TH70_1RAT"] : [],
                GameRoutes = inGame ? game.Select(r => new RouteKey { Interlocking = r.Item1, RouteName = r.Item2 }).ToList() : []
            });
            for (var i = 0; i < 4; i++)
            {
                Report(true);
                routes.Tick();
                foreach (var r in routes.OtherRoutes(conn).Concat(routes.GetOutput(conn)?.Routes ?? [])) game.Add((r.Interlocking, r.RouteName));
            }
            var own = (routes.GetOutput(conn)?.Routes ?? []).Select(r => (r.Interlocking, r.RouteName)).ToList();
            need(game.Contains(Panel), "前提: ユーザーのゲームに 8R が写っている");
            need(own.Count > 0, "前提: 1284C が自分の進路（浜園の出発）を持っている");

            HashSet<(string, string)> Held(string prefix) => players.Snapshot().Where(p => p.ConnectionId.StartsWith(prefix)).SelectMany(p => p.GameRoutes).ToHashSet();
            string Text(IEnumerable<(string, string)> set) => string.Join("・", set.Select(r => r.Item2));

            // 運転画面を出る → 在線を残す
            Report(false);
            need(players.Ghosts().Count == 1, "前提: 1284C の在線が残っている");
            routes.Tick();
            var ghost = Held(PlayerRegistry.GhostPrefix);
            need(!ghost.Contains(Panel), $"残した在線は、写した 8R を持たない（いま {Text(ghost)}）");
            need(own.All(ghost.Contains), $"残した在線は、自分の進路 {Text(own)} を持ち続ける（いま {Text(ghost)}）");

            // 自動運転の列車が引き継ぐ（在線を消すと、すぐ引き継ぐ）
            players.RemoveGhost(players.Ghosts()[0].Id);
            void Turn()
            {
                routes.Tick();
                foreach (var p in players.Snapshot().Where(p => p.ConnectionId.StartsWith(PlayerRegistry.AiPrefix)))
                {
                    var o = routes.GetOutput(p.ConnectionId);
                    ai.Receive(p.ConnectionId, new ClientState { Routes = o?.Routes ?? [], DeleteRoutes = o?.Deletes ?? [] }, null);
                }
            }
            need(players.Snapshot().Any(p => p.ConnectionId.StartsWith(PlayerRegistry.AiPrefix) && p.TrainNumber == "1284C"), "前提: 自動運転の 1284C が引き継いだ");
            Turn(); Turn();
            need(Held(PlayerRegistry.AiPrefix).Contains(Panel), "盤で開いている間は、引き継いだ列車にも 8R が写る");
            open = [];   // てこ 8 を定位に戻す
            Turn(); Turn();
            var train = Held(PlayerRegistry.AiPrefix);
            need(!train.Contains(Panel), $"てこを戻したら、引き継いだ列車からも 8R が消える（いま {Text(train)}）");
            need(own.All(train.Contains), $"引き継いだ列車は、自分の進路 {Text(own)} を持ち続ける（いま {Text(train)}）");

            Boundary(ai, rail, need);
            Dispatched(central, players, routes, need);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }

    /// <summary>
    /// 盤の進路へ入る境で、在線が出たり消えたりしない。列車の在線が進路の回路に出ると、盤は進路を一覧から外す。そのとき列車が
    /// 「まだ入っていない」とみなすと、道筋を縮めて在線が消え、てこが倒れたままの進路ができ直して、在線と信号が点滅する。
    /// </summary>
    private static void Boundary(AiTrains ai, RailData rail, Action<bool, string> need)
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var type = typeof(AiTrains);
        var t = ((System.Collections.IDictionary)type.GetField("_trains", Any)!.GetValue(ai)!).Values.Cast<object>().First();
        T Get<T>(string name) => (T)t.GetType().GetProperty(name, Any)!.GetValue(t)!;
        var path = Get<System.Collections.IList>("Path");
        var info = Get<PlayerInfo>("Info");
        var panel = Get<HashSet<(string, string)>>("PanelRoutes");
        var route = rail.Routes[Panel];
        var circuit = route.Circuits[0];
        var start = Get<double>("PathEnd");
        var before = path.Count;
        var occupied = 0;
        for (var step = -20; step <= 10; step++)
        {
            while (path.Count > before) path.RemoveAt(before);
            var circuits = Activator.CreateInstance(type.GetNestedType("SegCircuit", Any)!, circuit, start, start + 100)!;
            var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(circuits.GetType()))!;
            list.Add(circuits);
            path.Add(Activator.CreateInstance(type.GetNestedType("Seg", Any)!, "8R", route, start, start + 100, list));
            info.GameRoutes.Add(Panel); panel.Add(Panel);
            t.GetType().GetProperty("Head", Any)!.SetValue(t, start + step * 0.1);
            void Update() => type.GetMethod("UpdateInfo", Any)!.Invoke(ai, [t]);
            Update();
            if (!info.TrackCircuits.Contains(circuit)) continue;
            occupied++;
            type.GetMethod("SyncPanelRoutes", Any)!.Invoke(null, [t, new HashSet<(string, string)>()]);   // 列車が入ったので、盤の一覧から外れた
            Update();
            need(info.TrackCircuits.Contains(circuit), $"先頭が境の {step * 0.1:0.0}m にいる列車の在線が、盤の一覧から進路が外れても残る");
        }
        need(occupied > 0, "前提: 境を越えた列車は、進路の最初の回路にいる");
    }

    /// <summary>司令員が手動で取った進路は、列車が入ると一覧から外れる。信号制御盤の灯のために、列車が抜けるまでは開通した進路として数える。</summary>
    private static void Dispatched(CentralControl central, PlayerRegistry players, RouteEngine routes, Action<bool, string> need)
    {
        const string conn = "dispatched", interlock = "大道寺連動装置", route = "8R";
        players.Add(conn, ShareMode.Shared);
        bool Open(string circuit, bool game)
        {
            players.ApplyReport(conn, new ClientReport
            {
                TrainNumber = "9998", TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, TrackCircuits = [circuit],
                GameRoutes = game ? [new RouteKey { Interlocking = interlock, RouteName = route }] : []
            });
            routes.Tick();
            return central.AutoOpenRoutes!().Contains((interlock, route));
        }
        need(!Open("TH65_3RT", false), "前提: まだ取っていない");
        var (ok, message) = routes.DispatchRoute(interlock, route, true);
        need(ok, $"前提: 司令員が 8R を取れる（{message}）");
        need(Open("TH65_3RT", true), "司令員の進路は、ゲームで開通したら開通した進路に数える");
        need(Open("TH65_45T", true), "列車が入って一覧から外れても、開通した進路に数える");
        need(Open("TH65_50イT", true), "列車が途中にいる間も、開通した進路に数える");
        need(!Open("TH65_50イT", false), "ゲームで解けたら、開通した進路から外す");
    }
}
