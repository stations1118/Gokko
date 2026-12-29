using System.Collections;
using System.Reflection;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 自動運転列車が、開いている進路に始まりの側からだけ入ること。サーバーは起動せず、自動運転列車だけを作って道筋を延ばす（数秒）。
/// --data・--relay と、既定の走らせる試験の初めに見る。
///
/// 本番 2026-12-22 の大道寺: 信号制御盤で 13LD（着点 44T）を取り、6L が未開通の間に、入換 28L で4番線に入って発車を待っていた 1199C が、
/// 13LD を終わりの側から拾って 44T へ戻った。
/// </summary>
public static class RouteEntryCheck
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const string Daidoji = "大道寺連動装置";

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"進路に入る向き: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return Math.Max(bad.Count == 0 ? 0 : 1, ThroughWithDepartCheck.Run(root)); // 大道寺の出発と一緒に取る進路も続けて見る
    }

    private static void Check(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-entry-");   // 乗務員の記録はリポジトリのものを使わない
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
                new ProtectionRadio(data, players, null!, log), null!, StopMarkers.Load(dir, rail.BaseDia.Values.SelectMany(d => d.Stops).Select(s => s.Name)));
            central.SetDiaMode(true);
            clock.Set(new TimeSpan(11, 42, 0), false);
            // 自動で出すときの Add を使う
            var add = typeof(AiTrains).GetMethods(Any).Single(m => m.Name == "Add" && m.GetParameters().Length == 8);
            var (ok, message) = ((bool, string))add.Invoke(ai, ["1199C", 0, "大道寺", true, null, null, false, null])!;
            need(ok, $"前提: 1199C を大道寺に出せる（{message}）");
            if (!ok) return;
            var train = new Probe(ai, rail);
            Waiting(train, clock, need);
            Entries(train, rail, TrackAdjacency.Load(Path.Combine(dir, "TrackCircuits.json")), need);
            Chains(train, rail, need);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }

    /// <summary>入換 28L で4番線に入って発車を待つ列車は、13LD が開いても戻らず、6L が開いたら出る。</summary>
    private static void Waiting(Probe t, GameClock clock, Action<bool, string> need)
    {
        t.Place("TH65_12LT", (Daidoji, "28L"));
        t.Open((Daidoji, "13LD"));
        t.Set("PlanIndex", 0);
        t.Set("DwellIndex", 0);
        t.Set("Dwelling", true);
        t.Set("Received", true);
        t.Set("Head", t.End - 5);   // 停止位置の表の信号機が道筋の先にないときは、番線の回路の終わりの 5m 手前に止まる
        var head = t.Head;
        clock.Set(new TimeSpan(11, 43, 5), true);   // 発車時刻を過ぎた
        for (var i = 0; i < 60; i++) t.Step(1);
        need(t.Circuits.SequenceEqual(["TH65_12LT"]), $"4番線で待つ列車の道筋は、開いている 13LD へ延びない（いま {string.Join(" ", t.Circuits)}）");
        need(t.Get<bool>("Dwelling") && t.Head == head, $"6L が開くまで4番線で発車を待つ（{t.Get<string>("Status")}）");
        t.Open((Daidoji, "13LD"), (Daidoji, "6L"));
        for (var i = 0; i < 10; i++) t.Step(1);
        need(t.Circuits.Take(3).SequenceEqual(["TH65_12LT", "TH65_42イT", "TH65_TST"]) && !t.Get<bool>("Dwelling") && t.Head > head,
            $"6L が開いたら、6L で発車する（いま {string.Join(" ", t.Circuits)}。{t.Get<string>("Status")}）");
    }

    /// <summary>全部の駅の全部の進路: 接近の区間の回路（始まりの側）からは入り、終わりの側の隣の回路からは入らない。</summary>
    private static void Entries(Probe t, RailData rail, Dictionary<string, HashSet<string>> adj, Action<bool, string> need)
    {
        var (entered, refused) = (0, 0);
        foreach (var (key, route) in rail.Routes)
        {
            if (route.Circuits.Count == 0) continue;
            need(route.Approach.Count == 0 || route.Approach.Any(adj[route.Circuits[0]].Contains),
                $"前提: {route.Interlock} {route.Name} の接近の区間に、進路の最初の回路の隣の回路がある（ないと、どこからも入れない）");
            foreach (var from in route.Approach.Where(c => adj[route.Circuits[0]].Contains(c) && !route.Circuits.Contains(c)))
            {
                entered++;
                need(t.Pick(from, key) == route.Circuits[0], $"{route.Interlock} {route.Name}: 始まりの側の {from} から入れる");
            }
            if (route.Approach.Count == 0) continue;   // 接近の区間がない進路は、1回路だとどちらの側か分からない
            foreach (var from in adj[route.Circuits[^1]].Where(c => !route.Circuits.Contains(c) && !route.Approach.Contains(c)))
            {
                refused++;
                need(t.Pick(from, key) == null, $"{route.Interlock} {route.Name}: 終わりの側の {from} から逆向きに入らない");
            }
        }
        need(entered > 100 && refused > 100, $"前提: 進路のデータを読めている（始まりの側 {entered}・終わりの側 {refused}）");
    }

    /// <summary>入換（引上げ・番線への入換・途中で向きを変える入換）の進路は、書いてある順に続けて入れる。途中で向きを変えた所からも入れる。</summary>
    private static void Chains(Probe t, RailData rail, Action<bool, string> need)
    {
        var count = 0;
        foreach (var st in rail.Stations.Values)
        foreach (var dir in st.Routes.Values)
        {
            void Chain(string? from, IEnumerable<RouteDef> chain, string what)
            {
                if (from == null) return;
                foreach (var r in chain)
                {
                    if (r.Circuits.Contains(from)) continue;   // 前の進路が、この進路の先まで取っている（新野崎の 25LC と 21L）
                    count++;
                    need(t.Pick(from, (r.Interlock, r.Name)) == r.Circuits[0], $"{st.Name} {what}: {from} から {r.Name} に入れる");
                    from = r.Circuits[^1];
                }
            }
            foreach (var s in dir.Shunts)
                Chain(s.FromCircuit ?? (s.From is { } f ? st.TrackCircuit.GetValueOrDefault(f) : null), s.Routes.Concat(s.ThenRoutes), $"入換 {s.FromLabel} → {s.To}番線");
            foreach (var o in dir.ShuntOuts)
                Chain(st.TrackCircuit.GetValueOrDefault(o.From), o.Routes.Concat(o.ThenRoutes), $"入換 {o.From}番線 → {o.Label}");
            foreach (var (track, departs) in dir.Depart)
                if (departs.Count > 0) Chain(st.TrackCircuit.GetValueOrDefault(track), departs.Take(1), $"{track}番線の出発");
        }
        need(count > 50, $"前提: 入換と出発のデータを読めている（{count}）");
    }

    /// <summary>自動運転列車1本の中身（公開していない）を、リフレクションで読み書きする。</summary>
    private sealed class Probe
    {
        private readonly AiTrains _ai;
        private readonly RailData _rail;
        private readonly object _train;
        private readonly IList _path;
        private readonly PlayerInfo _info;

        public Probe(AiTrains ai, RailData rail)
        {
            (_ai, _rail) = (ai, rail);
            _train = ((IDictionary)typeof(AiTrains).GetField("_trains", Any)!.GetValue(ai)!).Values.Cast<object>().Single();
            _path = Get<IList>("Path");
            _info = Get<PlayerInfo>("Info");
        }

        public T Get<T>(string name) => (T)_train.GetType().GetProperty(name, Any)!.GetValue(_train)!;
        public void Set(string name, object value) => _train.GetType().GetProperty(name, Any)!.SetValue(_train, value);
        public double Head => Get<double>("Head");
        public double End => Get<double>("PathEnd");
        public List<string> Circuits => _path.Cast<object>().SelectMany(CircuitsOf).ToList();

        private static IEnumerable<string> CircuitsOf(object seg) =>
            ((IEnumerable)seg.GetType().GetProperty("Circuits")!.GetValue(seg)!).Cast<object>().Select(c => (string)c.GetType().GetProperty("Name")!.GetValue(c)!);

        public void Open(params (string, string)[] routes)
        {
            _info.GameRoutes.Clear();
            _info.GameRoutes.UnionWith(routes);
        }

        /// <summary>道筋を、その回路1つだけにする（by はそこへ入った進路）。</summary>
        public void Place(string circuit, (string, string)? by = null)
        {
            const double Length = 200;
            var route = by is { } k ? _rail.Routes[k] : null;
            var c = Activator.CreateInstance(typeof(AiTrains).GetNestedType("SegCircuit", Any)!, circuit, 0.0, Length)!;
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(c.GetType()))!;
            list.Add(c);
            _path.Clear();
            _path.Add(Activator.CreateInstance(typeof(AiTrains).GetNestedType("Seg", Any)!, route?.Signal, route, 0.0, Length, list));
        }

        /// <summary>その回路にいる列車が、開いている進路 key に入るときの最初の回路（入らなければ null）。</summary>
        public string? Pick(string from, (string, string) key)
        {
            Place(from);
            Open(key);
            var seg = typeof(AiTrains).GetMethod("OpenRouteFrom", Any)!.Invoke(_ai, [_train, _path[0], null]);
            return seg == null ? null : CircuitsOf(seg).First();
        }

        public void Step(double seconds) => typeof(AiTrains).GetMethod("Step", Any)!.Invoke(_ai, [_train, seconds, DateTime.UtcNow, false]);
    }
}
