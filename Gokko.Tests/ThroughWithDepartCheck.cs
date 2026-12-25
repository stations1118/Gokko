using System.Text.Json;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 大道寺の下り出発を開けるとき、江ノ原信号場の通過 5LE も取れるなら一緒に取り、出発信号機を注意のままにしないこと。
/// サーバーは起動せず、在線を渡して進路の判断の周期だけを進める（数秒）。--data で見る。
///
/// Y線・E線で入換を待つ江ノ原信号場止まりの回送が、江ノ原信号場では「前を走る列車」になり、列車が大道寺を出て回送を追い抜くまで 5LE を取らなかった。
/// </summary>
public static class ThroughWithDepartCheck
{
    public static int Run(string root)
    {
        var bad = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var cases = new (string Name, TimeSpan At, Action<World, Action<bool, string>> Play)[]
        {
            ("Y線の 回2185 が入換を待つ間に、4番線の 1907A が出る", new(20, 51, 0), (w, need) => { w.Put("回2185", "TH65_YT"); Leave(w, need, "1907A", "TH65_12LT", "6L"); }),
            ("E線の 回2131 が入換を待つ間に、3番線の 2183C が出る", new(21, 16, 0), (w, need) => { w.Put("回2131", "TH65_ET"); Leave(w, need, "2183C", "TH65_11LT", "5L"); }),
            ("回送がいなければ、今までどおり一緒に取る", new(20, 39, 0), (w, need) => Leave(w, need, "2099C", "TH65_11LT", "5L")),
            ("江ノ原信号場に先行列車がいれば、通過は取らずに待つ", new(20, 51, 0), (w, need) =>
            {
                w.Put("回2185", "TH65_YT");
                w.Put("2099C", "TH66S_5LT");
                Arrive(w, "1907A", "TH65_12LT");
                need(!w.Has("1907A", "5LE"), "先行列車がいるのに 5LE を取った");
                w.Put("2099C", "下り143T");
                w.Ticks(5);
                need(w.Has("1907A", "6L") && w.Has("1907A", "5LE"), "先行列車が抜けたのに 6L・5LE がそろわない");
            }),
            ("回送が先に 6L を取ったら、あとの列車は通過を取らない", new(21, 0, 40), (w, need) =>
            {
                w.Put("回2185", "TH65_YT");
                w.Ticks(3);
                w.Put("回2185", "TH65_ET"); w.Ticks(2);
                w.Put("回2185", "TH65_12LT"); w.Ticks(6);
                need(w.Has("回2185", "6L"), "前提: 回2185 が 6L を取る");
                Arrive(w, "1869D", "TH65_11LT");
                need(!w.Has("1869D", "5L") && !w.Has("1869D", "5LD"), "回2185 より先に 5L・5LD を取った");
            }),
            ("大道寺を通過する列車の取り方は変えない", new(20, 51, 0), (w, need) =>
            {
                w.Pass("1907A", "TH65");
                w.Put("回2185", "TH65_YT");
                Arrive(w, "1907A", "TH65_12LT");
                need(w.Has("1907A", "6L") && !w.Has("1907A", "5LE"), "通過する列車が、入換を待つ回送より先に 5LE を取った");
            }),
            ("大道寺の出発をあとから抑止にしても、出発と通過の片方だけが残らない", new(20, 51, 0), (w, need) =>
            {
                w.Put("回2185", "TH65_YT");
                Leave(w, need, "1907A", "TH65_12LT", "6L");
                w.HoldDepart("1907A", "TH65");
                w.Ticks(4);
                need(w.Has("1907A", "6L") == w.Has("1907A", "5LE"), "6L と 5LE の片方だけが残った");
            })
        };
        Parallel.ForEach(cases, c =>
        {
            var temp = Directory.CreateTempSubdirectory("gokko-through-");
            try
            {
                var w = new World(Path.Combine(root, "Gokko.Server", "Data"), temp.FullName, c.At);
                c.Play(w, (ok, what) => { if (!ok) bad.Enqueue($"{c.Name}: {what}（{w.Text()}）"); });
            }
            catch (Exception e) { bad.Enqueue($"{c.Name}: {e}"); }
        });
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Console.WriteLine($"大道寺の下り出発と江ノ原信号場の通過: {(bad.IsEmpty ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.IsEmpty ? 0 : 1;
    }

    private static void Leave(World w, Action<bool, string> need, string train, string platform, string exit)
    {
        Arrive(w, train, platform);
        need(w.Has(train, exit), $"{train} が発車時刻を過ぎても {exit} を取らない");
        need(w.Has(train, "5LE"), $"{train} が {exit} を取ったのに、江ノ原信号場の 5LE を取らない");
    }

    /// <summary>藤江のほうから来て、大道寺の番線に止まる。</summary>
    private static void Arrive(World w, string train, string platform)
    {
        foreach (var c in new[] { "TH64_15LT", "DF1T", "TH65_47T", platform }) { w.Put(train, c); w.Ticks(4); }
        w.Ticks(4);
    }

    private sealed class World
    {
        private readonly PlayerRegistry _players;
        private readonly CentralControl _central;
        private readonly RouteEngine _routes;
        private readonly Dictionary<string, string> _at = new();

        public World(string dir, string temp, TimeSpan now)
        {
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            _central = new CentralControl(clock);
            _players = new PlayerRegistry(data, _central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            _routes = new RouteEngine(rail, new RunTimeModel(rail), _central, _players, log, clock, new ConnectionTable(rail), new CrewRoster(temp), new EventStops());
            _central.SetDiaMode(true);
            clock.Set(now, false);
        }

        public void Put(string train, string circuit)
        {
            if (!_at.ContainsKey(train)) _players.Add(train, ShareMode.Shared);
            _at[train] = circuit;
            Ticks(1);
        }

        public void Pass(string train, string station) => _central.SetStop(train, station, "通過", InstructionSource.Dispatcher);
        public void HoldDepart(string train, string station) => _central.SetHold(train, station, true, InstructionSource.Dispatcher, HoldKind.Depart);

        public void Ticks(int n)
        {
            for (var i = 0; i < n; i++)
            {
                foreach (var (train, circuit) in _at)
                    _players.ApplyReport(train, new ClientReport
                    {
                        TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, Speed = circuit.StartsWith("TH65") ? 0 : 40, TrackCircuits = [circuit],
                        GameRoutes = (_routes.GetOutput(train)?.Routes ?? []).Select(r => new RouteKey { Interlocking = r.Interlocking, RouteName = r.RouteName }).ToList()
                    });
                _routes.Tick();
            }
        }

        public bool Has(string train, string route) => (_routes.GetOutput(train)?.Routes ?? []).Any(r => r.RouteName == route);

        public string Text() => string.Join(" / ", _at.Select(x => $"{x.Key} {x.Value} {string.Join("・", (_routes.GetOutput(x.Key)?.Routes ?? []).Select(r => r.RouteName))}")) + "、待ち "
            + string.Join(" / ", JsonSerializer.SerializeToElement(typeof(RouteEngine).GetField("_queue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(_routes)).EnumerateArray()
                .Select(q => $"{q.GetProperty("train")} {q.GetProperty("station")} {q.GetProperty("kind")}: {q.GetProperty("wait")}"));
    }
}
