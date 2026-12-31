using Gokko.Common;

namespace Gokko.Server.Services;

// 進路の回路の重なりだけでは分からない鎖錠。
// ・単線区間へ出る出発進路: 列車が出発信号機を越えてから駅間に入るまでと、信号制御盤が鎖錠している間も、区間の向きを押さえる
// ・同時に開通させない場内と出発の組（RouteRules.json の routePairs）
public sealed partial class RouteEngine
{
    // =========================================================================================
    // 単線区間へ出る出発
    // =========================================================================================

    private Dictionary<(int Lo, int Hi, Dir Dir), HashSet<string>>? _departCircuits;

    /// <summary>単線区間（両端の駅のゾーン lo・hi）へ dir 向きに出る出発進路の回路（番線の回路を除く）。</summary>
    private IReadOnlySet<string> DepartCircuits(int lo, int hi, Dir dir)
    {
        if (_departCircuits == null)
        {
            var map = new Dictionary<(int, int, Dir), HashSet<string>>();
            foreach (var def in _data.Routes.Values)
            {
                if (DepartSection(def, Dir.Up) is not { } ds) continue;
                var (za, zb) = (_data.Line.ZoneOfStation(ds.Section.Item1), _data.Line.ZoneOfStation(ds.Section.Item2));
                var key = (Math.Min(za, zb), Math.Max(za, zb), ds.Dir);
                if (!map.TryGetValue(key, out var set)) map[key] = set = new();
                var tracks = _data.Stations.TryGetValue(def.StationId, out var st) ? st.TrackCircuit.Values.ToHashSet() : [];
                set.UnionWith(def.Circuits.Where(c => !tracks.Contains(c)));
            }
            _departCircuits = map;
        }
        return _departCircuits.TryGetValue((lo, hi, dir), out var found) ? found : _noCircuits;
    }

    private static readonly HashSet<string> _noCircuits = new();

    /// <summary>
    /// 列車が、単線区間へ出る出発進路の内方（番線より先の回路）にいるか。進路の記録は見ない（盤で取った進路・引き継ぎ・列番の変更では、列車の記録に残らない）。
    /// 列車の向きの出発進路だけを見るので、反対向きに着いた列車の最後尾は数えない。側線（Y線・E線）への入換も数えない
    /// </summary>
    private bool LeavingInto(TrainRun p, int lo, int hi)
    {
        var circuits = DepartCircuits(lo, hi, p.Dir);
        if (!p.Player.TrackCircuits.Any(circuits.Contains)) return false;
        var siding = SidingShuntCircuits(p);
        return p.Player.TrackCircuits.Any(c => circuits.Contains(c) && !siding.Contains(c));
    }

    /// <summary>信号制御盤が鎖錠している進路（列車が通り終わるまで・接近鎖錠の時素の間を含む）と、司令員の進路のうち、単線区間へ出る出発進路。</summary>
    private List<(RouteDef Def, (string, string) Section, Dir Dir, bool Panel)> HeldDepartures()
    {
        var list = new List<(RouteDef, (string, string), Dir, bool)>();
        void Add(RouteDef def, bool panel) { if (DepartSection(def, Dir.Up) is { } ds) list.Add((def, ds.Section, ds.Dir, panel)); }
        foreach (var k in _central.PanelSetRoutes())
            if (_data.Routes.TryGetValue(k, out var def)) Add(def, true);
        foreach (var d in _dispatch) Add(d.Def, false);
        return list;
    }

    /// <summary>
    /// 単線区間 section へ、dir と反対向きに出る進路を、信号制御盤か司令員が取っていれば、その理由。
    /// 方向てこ（_levers）は周期の終わりに決めるので、その前に取られた進路と、向かいの駅の方向てこで向きが決まっている区間は、ここで見る
    /// </summary>
    private string? OpposingDeparture((string, string) section, Dir dir)
    {
        foreach (var h in HeldDepartures())
            if (h.Section == section && h.Dir != dir)
                return $"{(h.Panel ? "信号制御盤" : "司令員")}の進路（{_data.Line.StationName(h.Def.StationId)} {h.Def.Name}）";
        return null;
    }

    /// <summary>単線区間へ出る出発進路の内方に列車がいる区間と、その列車の向き。信号制御盤が、向かい合う出発を止めるのに使う。</summary>
    private List<((string, string) Section, Dir Dir)> LeavingSections()
    {
        lock (_lock)
        {
            var list = new List<((string, string), Dir)>();
            foreach (var s in _data.SingleTrackSections)
            {
                var (za, zb) = (_data.Line.ZoneOfStation(s.Item1), _data.Line.ZoneOfStation(s.Item2));
                foreach (var r in _runs.Values)
                    if (r.HasPosition && LeavingInto(r, Math.Min(za, zb), Math.Max(za, zb))) list.Add((s, r.Dir));
            }
            return list;
        }
    }

    // =========================================================================================
    // 同時に開通させない場内と出発の組
    // =========================================================================================

    /// <summary>列車が進入した場内の鎖錠。SettledUtc は番線の回路だけになった時刻（まだなら null）。</summary>
    private sealed record ArrivalLock(string Train, DateTime? SettledUtc);

    // 組の場内 → 番線にいる列車の鎖錠。番線に列車がいなくなったら消す。鎖錠が解けても、列車がいる間は残す（もう一度数え始めないように）
    private readonly Dictionary<(string Interlock, string Route), ArrivalLock> _arrivalLocks = new();

    /// <summary>
    /// 毎周期（進路の要求を処理する前）: 組の場内に列車が進入しているか、番線に収まって何秒たったかを見る。
    /// 列車の在線で決めるので、盤・司令員が取った場内でも、サーバーの再起動や引き継ぎで記録が消えても効く
    /// </summary>
    private void UpdateArrivalLocks(DateTime now)
    {
        foreach (var pair in _data.RoutePairs)
        {
            var key = (pair.Interlock, pair.Arrive);
            var def = _data.Routes[key];
            var track = def.Circuits[^1];
            var on = _runs.Values.Where(r => r.Player.TrackCircuits.Contains(track)).ToList();
            if (on.Count == 0) { _arrivalLocks.Remove(key); continue; }

            if (on.FirstOrDefault(r => Straddles(r, def, track)) is { } entering)
                _arrivalLocks[key] = new ArrivalLock(entering.Train, null);
            else if (_arrivalLocks.TryGetValue(key, out var cur))
            {
                if (cur.SettledUtc == null) _arrivalLocks[key] = cur with { SettledUtc = now };
            }
            else
            {
                // 手前の回路にかかっているところを見ないまま番線に現れた: この場内で入ったのなら今から数える。始発など、場内を通っていない列車は鎖錠しない
                var viaRoute = on.Any(r => r.Requests.Any(q => q.Def == def && q.Entered && !q.Released))
                               || _dispatchEntered.Contains(def) || _central.PanelSetRoutes().Contains(key);
                _arrivalLocks[key] = new ArrivalLock(on[0].Train, viaRoute ? now : DateTime.MinValue);
            }
        }
    }

    /// <summary>列車が、進路の行き先の回路 track と、その手前（接近の区間・進路のほかの回路）にまたがっているか。</summary>
    private static bool Straddles(TrainRun r, RouteDef def, string track) =>
        r.Player.TrackCircuits.Contains(track) && r.Player.TrackCircuits.Any(c => c != track && (def.Approach.Contains(c) || def.Circuits.Contains(c)));

    /// <summary>組の進路 key を、列車か司令員が取っている（列車が進入した場内は、まだ鎖錠している）なら、その列車と待つ理由。信号制御盤の進路は見ない。</summary>
    private (TrainRun? Run, string Why)? PairRouteHeld((string Interlock, string Route) key, DateTime now)
    {
        var arrival = _data.RoutePairs.FirstOrDefault(p => (p.Interlock, p.Arrive) == key);
        foreach (var other in _runs.Values)
            if (other.Requests.Any(r => (r.Def.Interlock, r.Def.Name) == key && StillHeld(other, r) && !(arrival != null && r.Entered)))
                return (other, $"進路が重なる（{other.Train}）");
        if (arrival != null && _arrivalLocks.TryGetValue(key, out var l) && (l.SettledUtc is not { } at || now < at.AddSeconds(arrival.ReleaseSeconds)))
            return (null, $"進路 {key.Route} の鎖錠中（{l.Train}）");
        // 列車が入った場内は、上の在線で見る
        if (_dispatch.Select(d => d.Def).Concat(_dispatchCancelled).Concat(arrival == null ? _dispatchEntered : []).Any(d => (d.Interlock, d.Name) == key))
            return (null, $"司令員の進路（{key.Route}）");
        return null;
    }

    /// <summary>path の進路と組になっている進路が取られていれば、待つ理由。</summary>
    private string? PairHold(TrainRun? run, List<RouteDef> path)
    {
        if (_data.RoutePairs.Count == 0) return null;
        var now = DateTime.UtcNow;
        foreach (var key in path.SelectMany(r => _data.PairedRoutes(r.Interlock, r.Name).Select(n => (r.Interlock, n))))
        {
            if (PairRouteHeld(key, now) is { } held) return held.Run != null && held.Run == run ? $"進路 {key.n} の取消待ち" : held.Why;
            if (_central.PanelSetRoutes().Contains(key)) return $"信号制御盤の進路（{key.n}）";
        }
        return null;
    }

    /// <summary>組の進路のうち、列車か司令員が取っているもの・鎖錠が残っているもの。信号制御盤が、組のもう一方を開通させないために使う。</summary>
    private List<(string Interlock, string Route)> PairRoutesHeld()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            return _data.RoutePairs.SelectMany(p => new[] { (p.Interlock, p.Arrive), (p.Interlock, p.Depart) })
                .Where(k => PairRouteHeld(k, now) != null).Distinct().ToList();
        }
    }

    /// <summary>
    /// ほかの列車が、進路 def の中を進んでいるか（その列車のゲームで開通していて、行き先の回路に収まっていない）。
    /// 番線に入りきらずに止まった列車は、収まったものとみなす
    /// </summary>
    private bool InUseByOther(TrainRun run, RouteDef def)
    {
        if (def.Circuits.Count == 0) return false;
        var tracks = _data.Stations.TryGetValue(def.StationId, out var st) ? st.TrackCircuit.Values.ToHashSet() : [];
        var dest = def.Circuits.FirstOrDefault(tracks.Contains) ?? DestCircuitOf(def) ?? def.Circuits[^1];
        return _runs.Values.Any(o => o != run && o.Player.GameRoutes.Contains((def.Interlock, def.Name))
            && !o.Stations.Any(s => s.St.Id == def.StationId && s.Overhang)
            && (Straddles(o, def, dest) || o.Player.TrackCircuits.Any(c => c != dest && def.Circuits.Contains(c))));
    }
}
