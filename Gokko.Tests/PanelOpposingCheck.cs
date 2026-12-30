using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 単線の片方の駅を信号制御盤で、もう片方を自動で扱うとき、向かい合う出発が両方とも開通しないこと。
/// 進路の判断（RouteEngine）と盤（RelayPanels）を本物のまま組み合わせる。盤は実時間で動くので、十数秒かかる。
/// </summary>
public static class PanelOpposingCheck
{
    public static int Run(string root)
    {
        var bad = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var cases = new (string Name, Action<World, Action<bool, string>> Play)[]
        {
            ("自動が先に水越 15R を取ったら、盤で高見沢 13L は開通しない。列車が通り終えたら開通する", (w, need) =>
            {
                w.At("回1598S", "TH63_15LT");
                w.Run(3);
                need(w.Auto("水越連動装置", "15R"), "前提: 自動で水越 15R を取る");
                w.Take("TH62", "11", "L", "13", "L");
                w.Run(9);
                need(w.Auto("水越連動装置", "15R"), "前提: 水越 15R が残っている");
                need(!w.Panel("高見沢連動装置", "13L"), "水越 15R が出ているのに、盤で高見沢 13L が開通した");
                need(w.Section == Dir.Up, "水越 15R が出ているのに、高見沢の方向てこで区間の向きが下りに変わった");
                foreach (var on in new[] { new[] { "TH63_15LT", "TH63_22ロT" }, ["TH63_22ロT"], ["TH63_22ロT", "MT1T"], ["MT1T"] })
                {
                    w.At("回1598S", on); w.Run(1.5);
                    need(!w.Panel("高見沢連動装置", "13L"), $"対向列車が {string.Join("・", on)} にいるのに開通した");
                }
                w.At("回1598S", "MT2T"); w.Run(1);
                need(!w.Panel("高見沢連動装置", "13L"), "駅間に対向列車がいるのに開通した");
                w.At("回1598S", "TH62_21T", "TH62_12LT"); w.Run(1);
                w.At("回1598S", "TH62_12RT"); w.Run(9);
                need(w.Panel("高見沢連動装置", "13L"), "対向列車が1番線に着いたのに、高見沢 13L が開通しない");
            }),
            ("自動が先に赤山町 7R を取ったら、人間卒業モードで三郷 12L は開通しない。列車が三郷に着いたら開通する", (w, need) =>
            {
                w.At("回1598S", "TH58_2RBT");
                w.Run(3);
                need(w.Auto("赤山町連動装置", "7R"), "前提: 自動で赤山町 7R を取る");
                w.Graduate("TH57", "12L");
                w.Run(9);
                need(w.Auto("赤山町連動装置", "7R"), "前提: 赤山町 7R が残っている");
                need(!w.Panel("三郷連動装置", "12L"), "赤山町 7R が出ているのに、三郷 12L が開通した");
                foreach (var on in new[] { new[] { "TH58_23ロT", "TH58_25T" }, ["TH58_9LT"], ["AS1T"], ["AS2T"], ["TH57_21T", "TH57_12RT"] })
                {
                    w.At("回1598S", on); w.Run(1.5);
                    need(!w.Panel("三郷連動装置", "12L"), $"対向列車が {string.Join("・", on)} にいるのに開通した");
                }
                w.At("回1598S", "TH57_12RT"); w.Run(9);
                need(w.Panel("三郷連動装置", "12L"), "対向列車が1番線に着いたのに、三郷 12L が開通しない");
            }),
            ("人間卒業モードの高見沢 13L が出ていれば司令員は水越 15R を取れず、13L を取り消した時素の間に取ったら、13L を取り直しても進行にならない", (w, need) =>
            {
                w.At("1541", "TH62_15LT");   // 13L の接近区間（2番線）にいる。取り消しても時素の間は進路が残る
                w.Graduate("TH62", "13L");
                w.Run(8);
                need(w.Panel("高見沢連動装置", "13L"), "前提: 人間卒業モードで高見沢 13L が開通する");
                need(!w.Dispatch("水越連動装置", "15R"), "高見沢 13L が出ているのに、司令員が水越 15R を取れた");
                w.Operate("TH62", "cancel", "13L");
                w.Run(1.5);
                need(w.Dispatch("水越連動装置", "15R"), "前提: 13L を取り消したら、司令員が水越 15R を取れる");
                w.Operate("TH62", "take", "13L");
                w.Run(2);
                need(!w.Panel("高見沢連動装置", "13L"), "水越 15R が出ているのに、取り直した高見沢 13L が進行になった");
                w.Dispatch("水越連動装置", "15R", false);
                w.Run(2);
                need(w.Panel("高見沢連動装置", "13L"), "水越 15R を取り消したのに、高見沢 13L が進行にならない");
            }),
            ("盤で先に高見沢 13L を取ったら、自動は水越 15R を取らない", (w, need) =>
            {
                w.Take("TH62", "11", "L", "13", "L");
                w.Run(9);
                need(w.Panel("高見沢連動装置", "13L"), "前提: 盤で高見沢 13L が開通する");
                w.At("回1598S", "TH63_15LT");
                w.Run(3);
                need(!w.Auto("水越連動装置", "15R"), "高見沢 13L が出ているのに、自動で水越 15R を取った");
            }),
            ("自動が先に浜園 4R を取ったら、盤で反対向きの 2L は開通しない。列車が出たら開通する", (w, need) =>
            {
                w.At("回9696", "TH70_5LBT");
                w.Run(2);
                need(w.Auto("浜園連動装置", "4R"), "前提: 自動で浜園 4R を取る");
                w.Take("TH70", "", "", "2", "L");
                w.Run(6);
                need(w.Auto("浜園連動装置", "4R"), "前提: 浜園 4R が残っている");
                need(!w.Panel("浜園連動装置", "2L"), "4R が出ているのに、盤で 2L が開通した");
                w.At("回9696", "TH70_21イT", "TH70_21ロT"); w.Run(1);
                w.At("回9696", "上り108T"); w.Run(6);
                need(w.Panel("浜園連動装置", "2L"), "列車が出たのに、盤で 2L が開通しない");
            })
        };
        Parallel.ForEach(cases, c =>
        {
            var temp = Directory.CreateTempSubdirectory("gokko-opposing-");
            try
            {
                using var w = new World(root, temp.FullName);
                c.Play(w, (ok, what) => { if (!ok) bad.Enqueue($"{c.Name}: {what}（{w.Text()}）"); });
            }
            catch (Exception e) { bad.Enqueue($"{c.Name}: {e}"); }
        });
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Console.WriteLine($"単線の片方だけを盤で扱うときの出発: {(bad.IsEmpty ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.IsEmpty ? 0 : 1;
    }

    internal sealed class Env(string www) : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = www;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "Gokko.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = www;
        public string EnvironmentName { get; set; } = "Test";
    }

    internal sealed class World : IDisposable
    {
        private readonly PlayerRegistry _players;
        private readonly CentralControl _central;
        private readonly RouteEngine _routes;
        private readonly RelayPanels _panels;
        private readonly Dictionary<string, string[]> _at = new();

        public RouteEngine Routes => _routes;
        public RailData Rail { get; }

        public World(string root, string temp, TimeSpan? time = null)
        {
            var dir = Path.Combine(root, "Gokko.Server", "Data");
            var data = GameData.Load(dir);
            var rail = Rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            _central = new CentralControl(clock);
            _players = new PlayerRegistry(data, _central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            _routes = new RouteEngine(rail, new RunTimeModel(rail), _central, _players, log, clock, new ConnectionTable(rail), new CrewRoster(temp), new EventStops());
            _panels = new RelayPanels(new Env(Path.Combine(root, "Gokko.Server", "wwwroot")), _players, _central, log, NullLogger<RelayPanels>.Instance, rail);
            _central.SetDiaMode(true);
            clock.Set(time ?? new TimeSpan(16, 16, 30), false);
        }

        public void At(string train, params string[] circuits)
        {
            if (!_at.ContainsKey(train)) _players.Add(train, ShareMode.Shared);
            _at[train] = circuits;
        }

        /// <summary>駅を盤で扱い、方向てこと信号てこを倒す。</summary>
        public void Take(string station, string direction, string dir, string lever, string side)
        {
            _central.SetMode(station, "local");
            var s = _panels.Get(station)!;
            void Op(string op, string id, string? to = null) { if (s.Operate(op, id, to, true, null) is { } e) throw new InvalidOperationException($"{station} {op} {id}: {e}"); }
            Op("key", "insert"); Op("key", "turn", "R");
            foreach (var a in s.Data.Areas) Op("area", a.Id, "R");
            if (direction.Length > 0) Op("direction", direction, dir);
            Op("signal", lever, side);
            if (s.Data.Routes.First(r => r.Lever == lever && r.Side == side).Dest is { } d) Op("dest", d);
        }

        /// <summary>駅を盤で扱う（鍵を差して、取り扱う範囲を全部受け取る）。</summary>
        public RelayStation Local(string station)
        {
            _central.SetMode(station, "local");
            var s = _panels.Get(station)!;
            Op(station, "key", "insert"); Op(station, "key", "turn", "R");
            foreach (var a in s.Data.Areas) Op(station, "area", a.Id, "R");
            return s;
        }

        public void Op(string station, string op, string id, string? to = null)
        {
            if (_panels.Get(station)!.Operate(op, id, to, true, null) is { } e) throw new InvalidOperationException($"{station} {op} {id}: {e}");
        }

        public bool Holds(string station, string route) => _panels.Get(station)!.SetRoutes.Contains(route);
        public void Leave(string train) { _at.Remove(train); _players.Remove(train); }
        public bool Joined(string train) => _players.Snapshot().Any(p => p.ConnectionId == train && p.TrackCircuits.Count > 0);

        /// <summary>駅を人間卒業モードで扱い、進路を取る。</summary>
        public void Graduate(string station, string route)
        {
            foreach (var s in GraduateSections.All.Where(s => s.Stations.Contains(station))) _central.SetGraduateAllowed(s.Id, true);
            if (_panels.Get(station)!.Operate("graduate", "on", null, true, null) is { } e) throw new InvalidOperationException(e);
            Run(1);
            Operate(station, "take", route);
        }

        public void Operate(string station, string op, string id)
        {
            if (_panels.Get(station)!.Operate(op, id, null, true, null) is { } e) throw new InvalidOperationException($"{station} {op} {id}: {e}");
        }

        /// <summary>司令員が進路を取る・取り消す。断られたら false。</summary>
        public bool Dispatch(string interlock, string route, bool set = true) => _routes.DispatchRoute(interlock, route, set).Ok;

        /// <summary>実時間で進める。届いた進路は、列車のゲームで全部開通する。</summary>
        public void Run(double seconds)
        {
            for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; Thread.Sleep(200))
            {
                foreach (var (train, circuits) in _at)
                    _players.ApplyReport(train, new ClientReport
                    {
                        TrainNumber = train.Replace(PlayerRegistry.AiPrefix, ""), TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, Speed = circuits[0].StartsWith("TH6") ? 0 : 40, TrackCircuits = [.. circuits],
                        GameRoutes = (_routes.GetOutput(train)?.Routes ?? []).Select(r => new RouteKey { Interlocking = r.Interlocking, RouteName = r.RouteName }).ToList()
                    });
                _routes.Tick();
                foreach (var train in _at.Keys) _routes.RequestDeparture(train);   // 始発の列車は、出発要求で進路を取る
            }
        }

        public bool Auto(string interlock, string route) => _central.AutoOwnedRoutes().Contains((interlock, route));
        public bool Panel(string interlock, string route) => _central.PanelRoutes().Any(r => r.Interlocking == interlock && r.RouteName == route);
        public Dir? Section => _central.SectionDir(("TH62", "TH63"));
        public string Text() => $"自動 {string.Join("・", _central.AutoOwnedRoutes().Select(r => r.Interlock[..^4] + r.Route))}、盤 {string.Join("・", _central.PanelRoutes().Select(r => r.Interlocking[..^4] + r.RouteName))}、区間の向き {_central.SectionDir(("TH62", "TH63"))}、待ち {string.Join(" / ", System.Text.Json.JsonSerializer.SerializeToElement(typeof(RouteEngine).GetField("_queue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(_routes)).EnumerateArray().Select(q => $"{q.GetProperty("train")} {q.GetProperty("station")} {q.GetProperty("kind")}: {q.GetProperty("wait")}"))}";
        public void Dispose() => _panels.Dispose();
    }
}
