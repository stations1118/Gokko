using System.Collections;
using System.Reflection;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 自動運転列車が番線に入るとき、出発信号機が開く前でも後でも、両数に合った同じ停止位置に止まること。
/// 全駅・両方向・全番線について、場内と入換の進路で実際に1周期ずつ走らせ、出発を「先に・番線に入ったとき・止まる直前・止まったあと」に開ける。
/// 番線に入ったときに開けて止まる直前に取り消す場面と、止まったあとに開けて取り消し、開け直す場面も見る。
/// 進路は、自動進路構成・信号制御盤・司令員の手動介入のそれぞれの受け取り方で渡す（盤と司令員では、ダイヤと違う番線に入れる）。
/// サーバーは起動しない。--data・--platform-stop で見る（--list を付けると、全部の結果と、停止位置の表にない番線を出す）。
///
/// 本番で、新野崎の引上線から4番線へ入換で入った4両の列車が、止まる直前に出発が開いて停止位置が約48m手前へ変わり、
/// 行き過ぎたまま着いたことにならず動かなくなった。
/// </summary>
public static class PlatformStopCheck
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private enum Open { Before, Entering, Stopping, After, Cancelled }
    private enum By { Auto, Panel, Dispatcher }

    public static int Run(string root, bool list = false)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        var temp = Directory.CreateTempSubdirectory("gokko-pstop-");
        var count = 0;
        try { count = Check(root, temp.FullName, Need, list); }
        catch (Exception e) { bad.Add(e.ToString()); }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
        Console.WriteLine($"番線の停止位置: {(bad.Count == 0 ? $"合格（{count}通り）" : $"不合格 {bad.Count}件（{count}通り）")}");
        foreach (var b in bad.Take(list ? int.MaxValue : 40)) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static int Check(string root, string temp, Action<bool, string> need, bool list)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var data = GameData.Load(dir);
        var rail = RailData.Load(dir, data.Line);
        var markers = StopMarkers.Load(dir, rail.BaseDia.Values.SelectMany(d => d.Stops).Select(s => s.Name));
        var clock = new GameClock();
        var central = new CentralControl(clock);
        var players = new PlayerRegistry(data, central);
        var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
        var crew = new CrewRoster(temp);
        var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), crew, new EventStops());
        using var ai = new AiTrains(dir, rail, players, clock, routes, central, log, crew, new DutyRosters(dir, rail), null!,
            new ProtectionRadio(data, players, null!, log), null!, markers);
        central.SetDiaMode(true);
        clock.Set(new TimeSpan(11, 42, 0), false);
        var add = typeof(AiTrains).GetMethods(Any).Single(m => m.Name == "Add" && m.GetParameters().Length == 8);
        var (ok, message) = ((bool, string))add.Invoke(ai, ["1199C", 0, "大道寺", true, null, null, false, null])!;
        need(ok, $"前提: 1199C を大道寺に出せる（{message}）");
        if (!ok) return 0;
        clock.Set(new TimeSpan(11, 50, 0), true);
        var t = new Probe(ai, rail);
        var adj = TrackAdjacency.Load(Path.Combine(dir, "TrackCircuits.json"));
        var byHand = new List<RouteCommand>();
        t.ByHand = byHand;
        var stops = ai.StopSignals().ToList();
        var names = rail.BaseDia.Values.SelectMany(d => d.Stops).Where(s => s.StationId != null).GroupBy(s => s.StationId!).ToDictionary(g => g.Key, g => g.Select(s => s.Name).Distinct().ToList());
        var count = 0;

        foreach (var st in rail.Stations.Values.Where(s => s.RouteControl))
        foreach (var (d, r) in st.Routes)
        foreach (var track in r.Arrive.Keys.Concat(r.Depart.Keys).Concat(r.Shunts.Select(s => s.To)).Distinct().Order())
        {
            if (!st.TrackCircuit.TryGetValue(track, out var platform)) continue;
            var name = names.GetValueOrDefault(st.Id)?.FirstOrDefault(n => stops.Any(s => s.Station == n && s.Dir == d)) ?? names.GetValueOrDefault(st.Id)?.FirstOrDefault() ?? st.Name;
            var spec = stops.FirstOrDefault(s => s.Station == name && s.Dir == d && s.Track == track);
            var departs = r.Depart.GetValueOrDefault(track) ?? [];
            var entries = new List<(string What, string From, List<RouteDef> Routes, bool Shunt)>();
            foreach (var a in r.Arrive.GetValueOrDefault(track) ?? [])
                foreach (var from in a.Approach.Where(c => a.Circuits.Count > 0 && adj[a.Circuits[0]].Contains(c) && !a.Circuits.Contains(c)).Take(1))
                    entries.Add(($"場内 {a.Name}", from, r.Arrive[track].ToList(), false));
            foreach (var s in r.Shunts.Where(s => s.To == track))
            {
                var from = s.ThenRoutes.Count > 0 ? s.Routes[^1].Circuits[^1] : s.FromCircuit ?? st.TrackCircuit.GetValueOrDefault(s.From ?? -1);
                if (from != null) entries.Add(($"入換 {s.FromLabel} {string.Join("・", s.Routes.Concat(s.ThenRoutes).Select(x => x.Name))}", from, s.ThenRoutes.Count > 0 ? s.ThenRoutes : s.Routes, true));
            }
            if (list && spec.Signal == null) Console.WriteLine($"  表にない: {name} {d.Label()} {track}番線（出発 {string.Join("・", departs.Select(x => x.Name))}、入る進路 {entries.Count}）");

            foreach (var e in entries.DistinctBy(e => (e.Shunt, e.From, string.Join(",", e.Routes.Select(x => x.Name)))))
            foreach (var by in Enum.GetValues<By>())
            foreach (var cars in by == By.Auto ? new[] { 2, 3, 4, 5, 6 } : [4, 6])
            {
                t.By = by;
                central.RelayRoutes = () => by == By.Panel ? byHand.ToList() : [];
                central.DispatchRoutes = () => by == By.Dispatcher ? byHand.ToList() : [];
                // 盤・司令員は、ダイヤと違う番線に入れる
                var planned = by == By.Auto ? track : st.TrackCircuit.Keys.Where(k => k != track).DefaultIfEmpty(track).First();
                var results = new List<(Open When, double Before, bool Dwelled, bool Left, string Detail)>();
                foreach (var when in Enum.GetValues<Open>())
                {
                    if (departs.Count == 0 && when != Open.After) continue;
                    count++;
                    results.Add(Drive(t, clock, st, d, name, track, platform, cars, e, departs, when, planned));
                }
                var what = $"{name} {d.Label()} {track}番線 {cars}両 {e.What}（{by}）";
                var offset = markers.Choose(d, name, track.ToString(), cars)?.Offset ?? 0;
                var text = string.Join("、", results.Select(x => $"{x.When} {(x.Dwelled ? "" : "着かず ")}{x.Before:0.0}{(x.Left ? "" : " 発車せず")} {(x.Dwelled && x.Left ? "" : x.Detail)}"));
                if (list) Console.WriteLine($"  {what} 表 {(spec.Signal == null ? "なし" : spec.After is { } af ? $"+{af}" : $"{spec.Before + offset:0.0}")}: {text}");
                need(results.All(x => x.Dwelled), $"{what}: 着いたことになる（{text}）");
                need(departs.Count == 0 || d == Dir.Up && st.Id == "TH57" || results.All(x => x.Left), $"{what}: 発車する（{text}）");
                if (spec.Signal == null) continue;
                need(results.Max(x => x.Before) - results.Min(x => x.Before) < 0.6, $"{what}: 出発がいつ開いても同じ位置に止まる（{text}）");
                // 長い編成が表の位置では番線の回路に収まらない2か所だけは、収まるところ（出発信号機の手前まで）へ前へ出す
                if (spec.After == null && (name, d, track, cars) is not (("江原検", Dir.Up, 13, >= 5) or ("水越", Dir.Down, 1, 6)))
                    need(results.All(x => Math.Abs(x.Before - spec.Before - offset) < 0.6), $"{what}: 両数に合った停止位置（{spec.Before + offset:0.0}m 手前）に止まる（{text}）");
            }
        }
        need(count > 1500, $"前提: 番線と進路のデータを読めている（{count}）");
        var yard = rail.Stations["TH67"];
        t.By = By.Auto;
        Overshoot(t, yard, need);
        LateRule(t, yard, rail.Stations["TH65"], need);
        return count;
    }

    private static readonly (string, string)[] IntoFour = [("新野崎連動装置", "22L"), ("新野崎連動装置", "25LD")];

    /// <summary>新野崎4番線への入換で、先頭を停止位置から over m 過ぎた所に止める。</summary>
    private static double PlaceInFour(Probe t, StationDef st, double over)
    {
        t.Start(st, Dir.Down, "新野崎", 4, st.TrackCircuit[5], 4, true);
        t.Add(IntoFour);
        t.Step(0);
        var head = t.Platform(st.TrackCircuit[4]).End - 53.3 + over;
        t.Set("Head", head);
        t.Set("Speed", 0.0);
        return head;
    }

    /// <summary>番線の中で止まっていれば、行き過ぎが大きくても着いたことになる。番線の手前・番線を移っただけの列車は、着いたことにしない。</summary>
    private static void Overshoot(Probe t, StationDef st, Action<bool, string> need)
    {
        foreach (var over in new[] { 5.0, 38.8 })
        {
            PlaceInFour(t, st, over);
            t.Step(0.2);
            need(t.Get<bool>("Dwelling"), $"停止位置を {over}m 過ぎて番線の中に止まったら、着いたことになる（{t.Get<string>("Status")}）");
        }
        // 番線を移って向きを変えた直後（駒野の5番線から1番線へ移る前など）: 番線の回路にいるが、出発する番線ではない
        PlaceInFour(t, st, 38.8);
        t.Set("PlatformShifted", true);
        t.Set("ShuntMoved", false);
        t.Step(0.2);
        need(!t.Get<bool>("Dwelling"), "番線を移る途中で入換を待つ列車は、着いたことにしない");
        // 出発が開いていて、番線の先まで出て止まった
        PlaceInFour(t, st, 0);
        t.Add([("新野崎連動装置", "3L")]);
        t.Step(0);
        t.Set("Dwelling", false);
        t.Set("Head", t.Platform(st.TrackCircuit[4]).End + 30);
        t.Step(0);
        need(t.Circuits.Contains("TH67_31T") && !t.Get<bool>("Dwelling"), $"番線を出た所に止まった列車は、着いたことにしない（{t.Get<string>("Status")} {string.Join(" ", t.Circuits)}）");
        PlaceInFour(t, st, -150);
        t.Step(0.2);
        need(!t.Get<bool>("Dwelling"), "番線の停止位置より手前にいる列車は、着いたことにしない");
    }

    /// <summary>10分遅れで消す決まり: 番線に入って止まった列車は対象にし、入換の途中の列車は消さない。</summary>
    private static void LateRule(Probe t, StationDef st, StationDef daidoji, Action<bool, string> need)
    {
        t.Start(st, Dir.Down, "新野崎", 4, st.TrackCircuit[5], 4, true);
        need(t.Kept(), "引上線で番線への入換を待つ列車は、遅れても消さない");
        t.Add(IntoFour);
        t.Step(0);
        need(t.Kept(), "入換の進路が開いただけの列車は、遅れても消さない");
        PlaceInFour(t, st, -150);
        need(t.Kept(), "番線の手前で止まっている入換の途中の列車は、遅れても消さない");
        PlaceInFour(t, st, 0);
        t.Set("Head", t.Platform(st.TrackCircuit[4]).Start + 20);
        need(t.Kept(), "最後尾が番線に入っておらず、停止位置にも着いていない列車は、遅れても消さない");
        PlaceInFour(t, st, 38.8);
        need(!t.Kept(), "番線に入って止まった列車は、着いたことになっていなくても、遅れたら消す決まりに入る");
        t.Set("Speed", 5.0);
        need(t.Kept(), "入換で動いている列車は、遅れても消さない");
        PlaceInFour(t, st, 0);
        t.Set("MidTurned", true);
        t.Step(0.2);
        need(t.Get<bool>("Dwelling") && !t.Kept(), "途中の線で向きを変えた列車も、番線に着いたら遅れたら消す決まりに入る");
        t.Start(daidoji, Dir.Up, "大道寺", 2, "TH65_5T", 4, true);
        t.Add([("大道寺連動装置", "25RX")]);
        for (var i = 0; i < 2000 && !t.Get<bool>("MidTurned"); i++) t.Step(0.2);
        need(t.Get<bool>("MidTurned") && t.Kept(), $"途中の線（X線）で向きを変えて番線への入換を待つ列車は、遅れても消さない（{t.Get<string>("Status")}）");
        t.Add([("大道寺連動装置", "31LB")]);
        for (var i = 0; i < 2000 && !t.Get<bool>("Dwelling"); i++) t.Step(0.2);
        need(t.Get<bool>("Dwelling") && !t.Kept() && Math.Abs(t.ToEnd(daidoji.TrackCircuit[2]) - 8) < 0.6, $"X線で向きを変えたあと、2番線の停止位置に着く（{t.Get<string>("Status")}）");
    }

    private static (Open, double, bool, bool, string) Drive(Probe t, GameClock clock, StationDef st, Dir dir, string name, int track, string platform, int cars,
        (string What, string From, List<RouteDef> Routes, bool Shunt) e, List<RouteDef> departs, Open when, int planned)
    {
        t.Start(st, dir, name, planned, e.From, cars, e.Shunt);
        t.Red = departs.Select(d => d.Signal).ToList();
        var open = e.Routes.Select(r => (r.Interlock, r.Name)).ToList();
        var depart = departs.Take(1).Select(r => (r.Interlock, r.Name)).ToList();
        var opened = false;
        void Depart() { if (!opened) { opened = true; t.Add(depart); } }
        t.Add(open);
        if (when == Open.Before) Depart();
        double? before = null;
        var moved = false;
        var still = 0;
        var entered = false;
        for (var i = 0; i < 3000; i++)
        {
            t.Step(0.2);
            if (t.Get<double>("Speed") > 0) moved = true;
            var (start, end) = t.Platform(platform);
            if (!entered && t.Head > start + 20) { entered = true; t.Entered(open); }
            if (when is Open.Entering or Open.Cancelled && !opened && t.Head > start + 20) Depart();
            // 止まる直前: 今めがけている位置の 10m 手前
            if (moved && t.Get<double?>("MotionTarget") is { } target && t.Head > start && target - t.Head < 10)
            {
                if (when == Open.Stopping) Depart();
                if (when == Open.Cancelled) t.Remove(depart);
            }
            if (t.Get<bool>("Dwelling")) { before = end - t.Head; break; }
            if (moved && t.Get<double>("Speed") == 0 && i > 50 && ++still > 100) break;
            if (t.Get<double>("Speed") > 0) still = 0;
        }
        var status = $"[{t.Get<string>("Status")} {string.Join(" ", t.Circuits)}]";
        if (before == null) return (when, t.Platform(platform).End - t.Head, false, false, status);
        // 止まったあとに、発車できるようになる前に開けて取り消す: 動かない
        var at = t.ToEnd(platform);
        if (when is Open.After or Open.Cancelled)
            foreach (var open2 in new[] { true, false, true, false })
            {
                if (open2) t.Add(depart); else t.Remove(depart);
                for (var i = 0; i < 5; i++) t.Step(0.2);
                if (!t.Get<bool>("Dwelling") || Math.Abs(t.ToEnd(platform) - at) > 0.01) return (when, before.Value, true, false, $"[止まったあとの開け直しで動いた {t.Get<string>("Status")}]");
            }
        t.Add(depart);
        t.Set("ArrivedUtc", DateTime.UtcNow.AddMinutes(-5));
        var left = false;
        for (var i = 0; i < 100 && !left; i++) { t.Step(0.2); left = !t.Get<bool>("Dwelling") && t.Get<double>("Speed") > 0; }
        return (when, before.Value, true, left, left ? "" : $"[{t.Get<string>("Status")} {string.Join(" ", t.Circuits)}]");
    }

    /// <summary>自動運転列車1本の中身（公開していない）を、リフレクションで読み書きする。</summary>
    private sealed class Probe
    {
        private readonly AiTrains _ai;
        private readonly RailData _rail;
        private readonly object _train;
        private readonly IList _path, _plan;
        private readonly PlayerInfo _info;
        private readonly Dictionary<string, PropertyInfo> _props = new();
        private readonly MethodInfo _step = typeof(AiTrains).GetMethod("Step", Any)!;
        private static readonly Type PlanType = typeof(AiTrains).GetNestedType("PlanStop", Any)!;

        public Probe(AiTrains ai, RailData rail)
        {
            (_ai, _rail) = (ai, rail);
            _train = ((IDictionary)typeof(AiTrains).GetField("_trains", Any)!.GetValue(ai)!).Values.Cast<object>().Single();
            _path = Get<IList>("Path");
            _plan = Get<IList>("Plan");
            _info = Get<PlayerInfo>("Info");
        }

        private PropertyInfo P(string name) => _props.TryGetValue(name, out var p) ? p : _props[name] = _train.GetType().GetProperty(name, Any)!;
        public T Get<T>(string name) => (T)P(name).GetValue(_train)!;
        public void Set(string name, object? value) => P(name).SetValue(_train, value);
        public double Head => Get<double>("Head");

        private IEnumerable<(string Name, double Start, double End)> All() => _path.Cast<object>()
            .SelectMany(s => ((IEnumerable)s.GetType().GetProperty("Circuits")!.GetValue(s)!).Cast<object>())
            .Select(c => ((string)c.GetType().GetProperty("Name")!.GetValue(c)!, (double)c.GetType().GetProperty("Start")!.GetValue(c)!, (double)c.GetType().GetProperty("End")!.GetValue(c)!));
        public List<string> Circuits => All().Select(c => c.Name).ToList();

        /// <summary>道筋の上の番線の回路（長さ0の区間は除く）。</summary>
        public (double Start, double End) Platform(string circuit) =>
            All().Where(c => c.Name == circuit && c.End > c.Start).Select(c => (c.Start, c.End)).DefaultIfEmpty((double.MaxValue, double.MaxValue)).Last();

        /// <summary>進路の渡し方。盤・司令員は ByHand（CentralControl の人が取った進路の一覧）、自動は配信の Routes・DeleteRoutes。</summary>
        public By By { get; set; }
        public List<RouteCommand> ByHand { get; set; } = [];
        private readonly HashSet<(string Interlock, string Route)> _open = new();
        /// <summary>開いていない間は停止現示を送る信号機。</summary>
        public List<string> Red { get; set; } = [];

        public void Add(IEnumerable<(string, string)> routes) => Deliver(() => _open.UnionWith(routes), []);
        public void Remove(IEnumerable<(string, string)> routes) { var gone = routes.ToList(); Deliver(() => _open.ExceptWith(gone), gone); }

        /// <summary>列車が入った進路は、盤・司令員の一覧から外れる（道筋には残る）。</summary>
        public void Entered(List<(string, string)> routes) { if (By != By.Auto) Deliver(() => _open.ExceptWith(routes), []); }

        private void Deliver(Action change, List<(string Interlock, string Route)> gone)
        {
            change();
            List<RouteCommand> Commands(IEnumerable<(string Interlock, string Route)> keys) => keys.Select(k => new RouteCommand { Interlocking = k.Interlock, RouteName = k.Route }).ToList();
            ByHand.Clear();
            if (By != By.Auto) ByHand.AddRange(Commands(_open));
            var signals = Red.Where(s => !_open.Any(o => _rail.Routes[o].Signal == s)).Select(s => new SignalCommand { Name = s, Phase = "R" }).ToList();
            _ai.Receive((string)P("Id").GetValue(_train)!, new ClientState { Routes = By == By.Auto ? Commands(_open) : [], DeleteRoutes = By == By.Auto ? gone.Select(k => new RouteKey { Interlocking = k.Interlock, RouteName = k.Route }).ToList() : [], Signals = signals }, null);
        }

        /// <summary>先頭から番線の回路の終わりまで。</summary>
        public double ToEnd(string circuit) => Platform(circuit).End - Head;

        /// <summary>from の回路の端に止まっていて、番線 track へ入るところにする（shunt は引上線などから折り返したあとの入換）。</summary>
        public void Start(StationDef st, Dir dir, string name, int track, string from, int cars, bool shunt)
        {
            const double Length = 400;
            var c = Activator.CreateInstance(typeof(AiTrains).GetNestedType("SegCircuit", Any)!, from, 0.0, Length)!;
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(c.GetType()))!;
            list.Add(c);
            _path.Clear();
            _path.Add(Activator.CreateInstance(typeof(AiTrains).GetNestedType("Seg", Any)!, null, null, 0.0, Length, list));
            _info.GameRoutes.Clear();
            _open.Clear();
            Red = [];
            Get<HashSet<(string, string)>>("PanelRoutes").Clear();
            Get<HashSet<string>>("RedSignals").Clear();
            Get<HashSet<(string, string)>>("PassedRoutes").Clear();
            _plan.Clear();
            _plan.Add(Activator.CreateInstance(PlanType, name, st.Id, true, track, null, (TimeSpan?)new TimeSpan(11, 45, 0), null, null, false, false));
            // この先の駅（ダイヤの折り返しや終点の扱いにしないため）。どの番線からも届かない、線区の端の駅にする
            var far = dir == Dir.Down ? ("TH76", "館浜") : ("TH57", "三郷");
            _plan.Add(Activator.CreateInstance(PlanType, far.Item2, far.Item1, true, 1, null, (TimeSpan?)new TimeSpan(12, 40, 0), null, null, false, false));
            foreach (var (k, v) in new (string, object?)[]
                     {
                         ("Dir", dir), ("Cars", cars), ("Length", cars * 20.0), ("StartStation", st.Name), ("StartTrack", -1), ("PlanIndex", 0), ("DwellIndex", 0),
                         ("Head", Length), ("StartHead", Length), ("Speed", 0.0), ("Blocked", true), ("EndSignal", null), ("Received", true), ("Dwelling", false),
                         ("FromShunt", shunt), ("ShuntMoved", false), ("ShuntOrigin", shunt ? from : null), ("MidLine", !shunt), ("MidTurned", false), ("Shunting", false),
                         ("PlatformShunt", false), ("PlatformShifted", false), ("StableTurned", false), ("Parked", false), ("CoupleStage", 0), ("TurnHoldSeconds", 0), ("ArrivedGame", null),
                         ("DepartureAsked", false), ("FinishedUtc", null), ("ExitUtc", null), ("UnplacedSince", null), ("Spot", null), ("Status", "")
                     }) Set(k, v);
        }

        /// <summary>遅れても消さない列車か。</summary>
        public bool Kept() => (bool)typeof(AiTrains).GetMethod("KeepFromLateRule", Any)!.Invoke(_ai, [_train, new Dictionary<string, string>()])!;

        public void Step(double seconds) => _step.Invoke(_ai, [_train, seconds, DateTime.UtcNow, false]);
    }
}
