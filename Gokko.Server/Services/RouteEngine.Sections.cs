using Gokko.Common;

namespace Gokko.Server.Services;

// 単線区間の方向（SectionDirections）へ、区間の回路・在線・列車の向き・自動と司令員が鎖錠している出発進路を渡す。
// 出発進路を取るところ（自動・駅扱いの強制進路・手動進路・司令員）は、どれも TakeSections を通す
public sealed partial class RouteEngine
{
    private const string SectionOwner = "進路構成"; // 鎖錠の持ち主（盤は駅ID）

    private void DefineSections()
    {
        var departs = _data.Routes.Values.Select(r => (Def: r, To: DepartSection(r, Dir.Up))).Where(x => x.To != null).ToList();
        foreach (var s in _data.SingleTrackSections)
        {
            var (za, zb) = (_data.Line.ZoneOfStation(s.Item1), _data.Line.ZoneOfStation(s.Item2));
            var (lo, hi) = (Math.Min(za, zb), Math.Max(za, zb));
            HashSet<string> TracksOf(Dir d) =>
                _data.Line.StationAtZone(d == Dir.Down ? lo : hi) is { } id && _data.Stations.TryGetValue(id, out var st) ? st.TrackCircuit.Values.ToHashSet() : [];
            _sections.Define(s, Enumerable.Range(lo + 1, hi - lo - 1).SelectMany(_data.Line.CircuitsOfZone),
                d => departs.Where(x => x.To!.Value.Section == s && x.To.Value.Dir == d).SelectMany(x => x.Def.Circuits).Except(TracksOf(d)), TracksOf);
        }
    }

    /// <summary>毎周期、進路の要求を処理する前。</summary>
    private void UpdateSections(List<PlayerInfo> players, long readAt)
    {
        _sections.Observe(players, readAt);
        var shunting = new Dictionary<string, HashSet<string>>();
        foreach (var run in _runs.Values)
            if (SidingShuntCircuits(run) is { Count: > 0 } circuits) shunting[run.ConnId] = circuits;
        _sections.Describe(players.Select(p => (p.ConnectionId, Dir: _runs.TryGetValue(p.ConnectionId, out var run) ? run.Dir : TrainInfo(p.TrainNumber)?.Dir))
            .Where(x => x.Dir != null).ToDictionary(x => x.ConnectionId, x => x.Dir!.Value), shunting);
        HoldSections();
        var levers = _central.PanelSectionDirs();
        _sections.Settle(k => levers.TryGetValue(k, out var d) || levers.TryGetValue((k.Item2, k.Item1), out d) ? d : null);
    }

    /// <summary>自動・手動進路・司令員の出発進路の鎖錠。取り消した進路も、ゲームに残っている間は鎖錠している。</summary>
    private void HoldSections()
    {
        var holds = new List<((string, string), Dir)>();
        foreach (var run in _runs.Values)
        foreach (var r in run.Requests.Where(r => StillHeld(run, r)))
            if (DepartSection(r.Def, run.Dir) is { } ds && !(ds.Dir == run.Dir && PassedSection(run, r, ds.Section))) holds.Add(ds);
        foreach (var def in _dispatch.Select(d => d.Def).Concat(_dispatchCancelled))
            if (DepartSection(def, Dir.Up) is { } ds) holds.Add(ds);
        _sections.SetHolds(SectionOwner, holds);
    }

    /// <summary>列車が、進路 r で出た区間を抜けたか（進路の記録が残っていても、もう使わない）。</summary>
    private bool PassedSection(TrainRun run, RouteReq r, (string A, string B) section)
    {
        if (!run.HasPosition || !SectionCleared(run, section.A, section.B)) return false;
        var (za, zb) = (_data.Line.ZoneOfStation(section.A), _data.Line.ZoneOfStation(section.B));
        return r.Entered && run.Front != _data.Line.ZoneOfStation(r.Def.StationId)
               || (run.Front - (run.Dir == Dir.Down ? Math.Max(za, zb) : Math.Min(za, zb))) * run.Dir.Step() >= 0;
    }

    /// <summary>進路が単線区間へ出るなら、区間の方向を（要るなら転換して）鎖錠する。取れなければ待つ理由。</summary>
    private string? TakeSections(List<RouteDef> path, Dir fallback, string? self = null)
    {
        var departures = path.Select(r => DepartSection(r, fallback)).OfType<((string, string) Section, Dir Dir)>().ToList();
        if (departures.Count == 0) return null;
        return _sections.Take(departures, SectionOwner, self) is { } no
            ? SectionWait(no, _data.Line.StationName(departures[0].Section.Item1), _data.Line.StationName(departures[0].Section.Item2)) : null;
    }

    /// <summary>待つ理由の文。区間をふさいでいる列車が分かれば、詰まりの検知が待ちの相手をたどれるように印を付ける。</summary>
    private string SectionWait(SectionRefusal no, string from, string to)
    {
        var blocker = no.Conn is { } conn && _runs.TryGetValue(conn, out var run) ? run.Train : null;
        var why = no.Facing is { } dir ? $"方向てこが{dir.Label()}向き（{from}〜{to}）"
            : no.Conn != null ? $"単線区間 {from}〜{to} に対向列車{(blocker != null ? $"（{blocker}）" : "")}"
            : $"方向てこの向きが決まっていません（{from}〜{to}）";
        return blocker != null ? Tagged(why, WaitKind.Opposing, blocker) : why;
    }

    private List<((string A, string B) Section, Dir Dir, string Name)>? _departSignals;

    /// <summary>単線区間へ出る出発信号機と、その中継信号機。</summary>
    private List<((string A, string B) Section, Dir Dir, string Name)> DepartSignals()
    {
        if (_departSignals != null) return _departSignals;
        var list = _data.Routes.Values.Where(r => r.Signal.Length > 0).Select(r => (r.Signal, To: DepartSection(r, Dir.Up)))
            .Where(x => x.To != null).Select(x => (x.To!.Value.Section, x.To.Value.Dir, Name: x.Signal)).ToList();
        foreach (var rep in _data.Signals.Values.Where(s => s.IsRepeater && s.Next.Count > 0))
            if (list.Where(x => rep.Next.Contains(x.Name)).ToList() is { Count: > 0 } mains && mains.Count == rep.Next.Count) list.Add((mains[0].Section, mains[0].Dir, rep.Name));
        return _departSignals = list.Select(x => ((x.Section.Item1, x.Section.Item2), x.Dir, x.Name)).ToList();
    }
}
