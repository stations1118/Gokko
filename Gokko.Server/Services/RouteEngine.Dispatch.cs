using Gokko.Common;

namespace Gokko.Server.Services;

// 司令員の進路（司令用管理画面の手動進路構成「手動介入」（全員に送る））。
// 集中の駅で、司令員が配線図のボタンから進路を取る・取り消す。信号制御盤で取った進路と同じく、全員のゲームに送る
// （CentralControl.PanelRoutes → OtherRoutes・自動運転列車）。取るときは連動を確かめる（在線・ほかの列車の進路・ほかの司令員の進路と重ならない、単線区間の向き）。
// 自動進路構成は、司令員の進路と重なる進路を取らず、その信号機で待つ（抑止にはしない。司令員の進路が解けたら、ふつうに取る）。
// 司令員の進路が、その列車が自動で取るはずの進路と同じなら、待たずにそのまま要求する（ゲームでは同じ進路なので二重には開かない）。
// 列車が進路に入ったら一覧から外す（盤の進路と同じ。クライアントが取り消し、ゲームは列車が抜けたら解く）。
// 駅扱い・人間卒業モードの駅は断る（盤・人間卒業モードの画面が扱う）。そうなった駅に残っていた司令員の進路は外す
public sealed partial class RouteEngine
{
    private sealed class DispatchRouteItem
    {
        public required RouteDef Def { get; init; }
        /// <summary>組の進路として一緒に取ったときの、主の進路（25LD と一緒に取った 22L）。主の取消で一緒に取り消す。</summary>
        public RouteDef? With { get; init; }
        public required RouteCommand Command { get; init; }
        public DateTime TakenUtc { get; init; }

        /// <summary>だれかのゲームの進路の一覧に出た（開通した）。</summary>
        public bool Seen { get; set; }
    }

    // _lock の中で読み書きする。ゲームへ送る一覧（_dispatchCommands）は、ほかのロックの中からも読めるように、作り直して差し替える
    private readonly List<DispatchRouteItem> _dispatch = new();
    // 列車が入って一覧から外した司令員の進路。ゲームでは列車が抜けるまで開通しているので、信号制御盤の灯（AutoOpenRoutes）のために持つ
    private readonly List<RouteDef> _dispatchEntered = new();
    // 取り消した司令員の進路のうち、まだだれかのゲームに残っているもの。残っている間は、反対向きの進路を取らない（OpposingHold）
    private readonly List<RouteDef> _dispatchCancelled = new();
    private volatile IReadOnlyList<RouteCommand> _dispatchCommands = Array.Empty<RouteCommand>();
    private static long _dispatchIdSeq = 8_000_000_000_000;

    private void PublishDispatch() =>
        _dispatchCommands = _dispatch.Select(d => d.Command).ToList();

    /// <summary>
    /// 司令員の進路を取る（set）・取り消す。返すのは (取れた・取り消せたか, 文)。
    /// 盤で発点てこを倒して着点ボタンを押す・てこを戻すのと同じ。取消の接近鎖錠はゲームが受け持つ。
    /// </summary>
    public (bool Ok, string Message) DispatchRoute(string interlock, string routeName, bool set)
    {
        lock (_lock)
        {
            if (!_data.Routes.TryGetValue((interlock, routeName), out var def)) return (false, $"{interlock} に進路 {routeName} はありません");
            var stName = _data.Line.StationName(def.StationId);
            var mine = _dispatch.FirstOrDefault(d => d.Def == def);
            // 組で開ける入換の進路（新野崎の 25LD と 22L = 第2入換）。ゲームは関連進路を自動で開けないので、一緒に取る・取り消す
            var related = def.Kind.Contains("入換") ? def.Related.Select(n => _data.Routes.GetValueOrDefault((interlock, n))).OfType<RouteDef>().ToList() : [];
            if (!set)
            {
                if (mine == null) return (false, $"{stName} {routeName} は司令員の進路として取っていません");
                _dispatchCancelled.AddRange(_dispatch.Where(d => d.Seen && (d == mine || d.With == def)).Select(d => d.Def));
                _dispatch.Remove(mine);
                _dispatch.RemoveAll(d => d.With == def);
                PublishDispatch();
                _log.Note($"{InstructionSource.Dispatcher.Label}: 進路 {stName} {routeName} を取消（手動介入）");
                return (true, $"{stName} {routeName} を取り消しました");
            }

            if (mine != null) return (false, $"{stName} {routeName} はもう取っています");
            if (_central.PanelControlReason(def.StationId) is { } why) return (false, $"{routeName} は取れません（{stName}は{why}）");

            var added = related.Where(r => _dispatch.All(d => d.Def != r)).Prepend(def).ToList();
            var circuits = added.SelectMany(d => d.Circuits).ToHashSet();
            var occupied = new Dictionary<string, TrainRun>();
            foreach (var run in _runs.Values)
            foreach (var c in run.Player.TrackCircuits)
                occupied[c] = run;
            foreach (var c in circuits)
                if (occupied.TryGetValue(c, out var o)) return (false, $"{routeName} は取れません（在線: {o.Train}）");

            foreach (var other in _runs.Values)
            {
                if (other.Requests.FirstOrDefault(r => added.Contains(r.Def) && StillHeld(other, r) && !r.Entered) is not null)
                    return (false, $"{routeName} は {other.Train} の進路として自動で取っています");
                if (other.Requests.FirstOrDefault(r => StillHeld(other, r) && LiveCircuits(other, r).Any(circuits.Contains)) is { } hit)
                    return (false, $"{routeName} は取れません（{other.Train} の進路 {hit.Def.Name} と重なります。先に取り消してください）");
            }
            foreach (var p in _central.PanelRoutes())
                if (_data.Routes.TryGetValue((p.Interlocking, p.RouteName), out var pd) && pd.Circuits.Any(circuits.Contains))
                    return (false, $"{routeName} は取れません（取ってある進路 {pd.Name} と重なります）");

            if (OpposingHold(null, added) is { } opposing) return (false, $"{routeName} は取れません（{opposing}）");

            if (DepartSection(def, Dir.Up) is { } ds)
            {
                var secName = $"{_data.Line.StationName(ds.Section.Item1)}〜{_data.Line.StationName(ds.Section.Item2)}";
                if (_levers.TryGetValue(ds.Section, out var lv) && lv.Locked && lv.Dir != ds.Dir)
                    return (false, $"{routeName} は取れません（方向てこが{lv.Dir.Label()}向きに鎖錠中: {secName}）");
                if (OpposingDeparture(ds.Section, ds.Dir) is { } facing) return (false, $"{routeName} は取れません（{facing}）");
                var (za, zb) = (_data.Line.ZoneOfStation(ds.Section.Item1), _data.Line.ZoneOfStation(ds.Section.Item2));
                if (_runs.Values.FirstOrDefault(o => o.Dir != ds.Dir && InSection(o, Math.Min(za, zb), Math.Max(za, zb))) is { } inSec)
                    return (false, $"{routeName} は取れません（単線区間 {secName} に {inSec.Train} がいます）");
                _levers[ds.Section] = (ds.Dir, true); // すぐに倒す（次の周期を待たずに、対向の出発を止める）
            }

            foreach (var d in added)
                _dispatch.Add(new DispatchRouteItem
                {
                    Def = d,
                    With = d == def ? null : def,
                    TakenUtc = DateTime.UtcNow,
                    Command = new RouteCommand
                    {
                        Id = Interlocked.Increment(ref _dispatchIdSeq), Interlocking = d.Interlock, RouteName = d.Name,
                        Indicator = d.IsDepartureSignal ? "" : d.Indicator, UseTrainType = d.IsDepartureSignal, StopType = "停車"
                    }
                });
            PublishDispatch();
            _log.Note($"{InstructionSource.Dispatcher.Label}: 進路 {stName} {routeName} を開通（手動介入）");
            return (true, $"{stName} {routeName} を開通させます");
        }
    }

    /// <summary>司令員の進路の一覧（司令用管理画面に出す）。open はだれかのゲームで開通した。</summary>
    public List<object> DispatchRouteList()
    {
        lock (_lock)
            return _dispatch.Select(d => (object)new
            {
                station = d.Def.StationId,
                interlock = d.Def.Interlock,
                route = d.Def.Name,
                open = d.Seen,
                at = d.TakenUtc
            }).ToList();
    }

    /// <summary>
    /// 毎周期（Process の前）: 開通したか・列車が入ったかを見る。入ったら一覧から外す。
    /// 駅扱い・人間卒業モードになった駅の進路も外す（盤の知らない進路を残さない）。
    /// </summary>
    private void UpdateDispatch(Dictionary<string, TrainRun> occupied)
    {
        _dispatchEntered.RemoveAll(def => !def.Circuits.Any(occupied.ContainsKey) || !_runs.Values.Any(r => r.Player.GameRoutes.Contains((def.Interlock, def.Name))));
        _dispatchCancelled.RemoveAll(def => !_runs.Values.Any(r => r.Player.GameRoutes.Contains((def.Interlock, def.Name))));
        if (_dispatch.Count == 0) return;
        var changed = false;
        foreach (var d in _dispatch.ToList())
        {
            var key = (d.Def.Interlock, d.Def.Name);
            if (!d.Seen && _runs.Values.Any(r => r.Player.GameRoutes.Contains(key))) d.Seen = true;
            var stName = _data.Line.StationName(d.Def.StationId);
            if (d.Def.Circuits.FirstOrDefault(occupied.ContainsKey) is { } c)
            {
                _dispatch.Remove(d);
                if (d.Seen && !_dispatchEntered.Contains(d.Def)) _dispatchEntered.Add(d.Def);
                changed = true;
                RouteLogLine(DateTime.UtcNow, $"司令員の進路: {occupied[c].Train} が {stName} {d.Def.Name} に入ったので一覧から外す");
            }
            else if (_central.PanelControlReason(d.Def.StationId) is { } why)
            {
                _dispatch.Remove(d);
                changed = true;
                _log.Note($"司令員の進路 {stName} {d.Def.Name} を取消（{stName}は{why}）");
            }
        }
        if (changed) PublishDispatch();
    }

    /// <summary>
    /// 自動の進路が、司令員の進路と重なれば、待つ理由。司令員の進路が自動の進路と同じ（path に入っている）なら待たない（満たしている）。
    /// </summary>
    private string? DispatchConflict(List<RouteDef> path, HashSet<string> circuits)
    {
        foreach (var d in _dispatch)
        {
            if (path.Contains(d.Def)) continue;
            if (d.Def.Circuits.Any(circuits.Contains)) return $"司令員の進路（{d.Def.Name}）";
        }
        return null;
    }
}
