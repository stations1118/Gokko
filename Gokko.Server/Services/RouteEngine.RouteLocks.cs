using Gokko.Common;

namespace Gokko.Server.Services;

// 自動・自動運転列車・手動進路・司令員の進路の、転てつ器の鎖錠（PointLocks）。進路を取るところは、どれも TakePoints を通す
public sealed partial class RouteEngine
{
    private const string PointOwner = "進路構成"; // 鎖錠の持ち主（盤は駅ID）

    /// <summary>列車が進入した進路の、鎖錠の進みぐあい。</summary>
    private sealed class Passage
    {
        /// <summary>行き先の回路に収まった時刻。</summary>
        public DateTime? SettledUtc;
        /// <summary>行き先の回路に入って止まった時刻。</summary>
        public DateTime? StoppedUtc;
    }

    // 列車が進入した進路。列番や進路の要求の記録が変わっても残るように、接続IDで持つ。列車が進路から出たら消す
    private readonly Dictionary<(string Conn, RouteDef Def), Passage> _passages = new();
    private Dictionary<string, PlayerInfo> _pointPlayers = new();   // 在線を数える列車（出現待ちで _runs にいない列車も）

    private List<PointHold> PointsOf(RouteDef def, string? conn, string holder) =>
        _data.PointsOf(def.Interlock, def.Name).Select(p => new PointHold(def.Interlock, p.Point, p.Position, def.Name, conn, holder)).ToList();

    /// <summary>毎周期（進路の要求を処理する前）と、画面から進路を取る前: 自動・手動進路・司令員の進路が鎖錠している転てつ器を渡し直す。</summary>
    private void HoldPoints(DateTime now)
    {
        var holds = new List<PointHold>();
        foreach (var run in _runs.Values)
            foreach (var r in run.Requests)
                if (!r.Entered)
                {
                    if (StillHeld(run, r)) holds.AddRange(PointsOf(r.Def, run.ConnId, run.Train));
                }
                else if (!r.PointsPassed)
                {
                    r.PointsPassed = true;
                    _passages[(run.ConnId, r.Def)] = new Passage();
                }

        foreach (var def in _dispatch.Select(d => d.Def).Concat(_dispatchCancelled)) holds.AddRange(PointsOf(def, null, InstructionSource.Dispatcher.Label));

        FindPassages(now);
        foreach (var ((conn, def), passage) in _passages) holds.AddRange(PassageHolds(_pointPlayers[conn], def, passage, now));
        _points.SetHolds(PointOwner, holds);
    }

    /// <summary>記録のない進路に進入している列車をさがす: 番線の回路とその手前にまたがっている列車と、司令員・盤の進路で番線に入った列車。</summary>
    private void FindPassages(DateTime now)
    {
        foreach (var key in _passages.Keys.Where(k => !_pointPlayers.TryGetValue(k.Conn, out var p) || p.TrackCircuits.Count > 0 && !k.Def.Circuits.Any(p.TrackCircuits.Contains)).ToList())
            _passages.Remove(key);
        var panel = _central.PanelSetRoutes().ToHashSet();
        foreach (var run in _runs.Values)
        {
            if (run.Player.TrackCircuits.Count == 0 || !_pointPlayers.ContainsKey(run.ConnId)) continue;
            foreach (var def in _dispatchEntered.Where(d => d.Circuits.Any(run.Player.TrackCircuits.Contains))) _passages.TryAdd((run.ConnId, def), new Passage());
            foreach (var (def, dir, dest) in OverrunArrivals())
            {
                if (run.Dir != dir || !run.Player.TrackCircuits.Contains(dest) || _passages.ContainsKey((run.ConnId, def))) continue;
                // この番線へ入る進路の記録があれば、そちらで見る
                if (_passages.Keys.Any(k => k.Conn == run.ConnId && PassageDest(k.Def) == dest)) continue;
                // またがっているところを見ないまま番線に現れた列車は、盤の進路で入ったときだけ今から数える（始発の列車は鎖錠しない）
                if (Straddles(run.Player, def, dest) || panel.Contains((def.Interlock, def.Name))) _passages[(run.ConnId, def)] = new Passage();
            }
        }
    }

    private List<(RouteDef Def, Dir Dir, string Dest)>? _overrunArrivals;

    /// <summary>進路の外（過走余裕など）の転てつ器を鎖錠する、番線に入る進路。</summary>
    private List<(RouteDef Def, Dir Dir, string Dest)> OverrunArrivals() => _overrunArrivals ??=
        (from st in _data.Stations.Values
         from routes in st.Routes
         from def in routes.Value.Arrive.Values.SelectMany(p => p).Distinct()
         where _data.PointsOf(def.Interlock, def.Name).Any(p => p.Circuits.Count == 0)
         select (def, routes.Key, PassageDest(def))).ToList();

    /// <summary>進路の行き先の回路: 番線の回路か、行き先の名前の回路。どちらでもなければ最後の回路。</summary>
    private string PassageDest(RouteDef def) =>
        (_data.Stations.TryGetValue(def.StationId, out var st) ? def.Circuits.FirstOrDefault(c => st.TrackCircuit.ContainsValue(c)) : null) ?? DestCircuitOf(def) ?? def.Circuits[^1];

    /// <summary>
    /// 列車が進入した進路が、まだ鎖錠している転てつ器。進路の中の転てつ器は、列車がその回路を抜けるまで。
    /// 進路の外の転てつ器は、列車が行き先の回路に収まってから決まった秒数がたつまで。信号やゲームの進路が先に消えても残る
    /// </summary>
    private IEnumerable<PointHold> PassageHolds(PlayerInfo player, RouteDef def, Passage p, DateTime now)
    {
        var on = player.TrackCircuits;
        var dest = PassageDest(def);
        if (on.Contains(dest) && player.Speed < StopSpeedKmh) p.StoppedUtc ??= now;
        else p.StoppedUtc = null;
        // 番線に入りきらない列車は、番線に入って止まれば収まったとみなす
        if (on.Contains(dest) && (!Straddles(player, def, dest) || p.StoppedUtc is { } s && now - s >= ShuntDoneStop)) p.SettledUtc ??= now;

        // 先頭が行き先の回路に入っていれば、使うのは列車のいる回路だけ（回路の並びが、列車の通る順になっていない進路がある）
        var live = on.Contains(dest) ? def.Circuits.Where(on.Contains).ToList() : def.Circuits.SkipWhile(c => on.Count > 0 && !on.Contains(c)).ToList();
        var points = _data.PointsOf(def.Interlock, def.Name)
            .Where(x => x.Circuits.Count > 0 ? x.Circuits.Any(live.Contains) : p.SettledUtc is not { } at || now < at.AddSeconds(x.ReleaseSeconds)).Select(x => x.Point).ToHashSet();
        return PointsOf(def, player.ConnectionId, _runs.TryGetValue(player.ConnectionId, out var run) ? run.Train : player.TrainNumber).Where(h => points.Contains(h.Point));
    }

    /// <summary>列車が、進路の行き先の回路 track と、その手前（接近の区間・進路のほかの回路）にまたがっているか。</summary>
    private static bool Straddles(PlayerInfo p, RouteDef def, string track) =>
        p.TrackCircuits.Contains(track) && p.TrackCircuits.Any(c => c != track && (def.Approach.Contains(c) || def.Circuits.Contains(c)));

    /// <summary>path の転てつ器が逆の向きに鎖錠されていれば、待つ理由。ignore は見ない列車（連結で、番線で待っている増結車）。</summary>
    private string? PointHoldOf(TrainRun? run, List<RouteDef> path, TrainRun? ignore = null) =>
        PointWait(run, _points.Refusal(path.SelectMany(d => PointsOf(d, run?.ConnId, "")).ToList(), ignore: ignore?.ConnId));

    /// <summary>進路を要求する直前に、転てつ器を鎖錠する。判定のあとで信号制御盤に先を越されていたら、待つ理由。</summary>
    private string? TakePoints(TrainRun? run, List<RouteDef> path, TrainRun? ignore = null) =>
        PointWait(run, _points.Take(path.SelectMany(d => PointsOf(d, run?.ConnId, run?.Train ?? InstructionSource.Dispatcher.Label)).ToList(), PointOwner, ignore: ignore?.ConnId));

    private static string? PointWait(TrainRun? run, PointHold? no) =>
        no == null ? null
        : run != null && no.Conn == run.ConnId ? $"進路 {no.Route} の鎖錠中"
        : no.Conn != null ? $"進路 {no.Route} の鎖錠中（{no.Holder}）"
        : $"{no.Holder}の進路（{no.Route}）";

    /// <summary>
    /// ほかの列車が、進路 def の中を進んでいるか（その列車のゲームで開通していて、行き先の回路に収まっていない）。
    /// 番線に入りきらずに止まった列車は、収まったものとみなす
    /// </summary>
    private bool InUseByOther(TrainRun run, RouteDef def)
    {
        if (def.Circuits.Count == 0) return false;
        var dest = PassageDest(def);
        return _runs.Values.Any(o => o != run && o.Player.GameRoutes.Contains((def.Interlock, def.Name))
            && !o.Stations.Any(s => s.St.Id == def.StationId && s.Overhang)
            && (Straddles(o.Player, def, dest) || o.Player.TrackCircuits.Any(c => c != dest && def.Circuits.Contains(c))));
    }
}
