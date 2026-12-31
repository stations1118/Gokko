namespace Gokko.Server.Services;

// 盤で扱っている駅（信号制御盤で駅扱い。あとで人間卒業モードも同じしくみ）の、進路の取り遅れの記録。
// 盤で扱う駅では自動の進路は止まり「盤の操作を待つ」（PanelWait）になる。そのあいだも、自動なら進路を取っていた時が来たかを見ておき、
// その時になっても人が進路を取れていなければ、進路の記録（司令用管理画面の「在線の記録」）に「取り遅れ」と書く。
// 人が取れたら（盤の進路・ゲームの進路に出たら）「N秒遅れて取れた」、取り遅れる前に取れていれば「遅れなく取れた」と書く。
// 場内・出発それぞれ、列車・駅ごとに1回ずつ（取り遅れ1行、取れた1行）。入換・引上げは見ない。
//
// 「自動なら取っていた時」は、自動の進路の判断（Process）のうち、時刻・近づき方・停車・順序など「待つ理由」がなくなり、
// 連動の上でも進路を取れる（在線・ほかの進路と重ならない）とき。詰まりの扱い（JamSkip）・待避・接続のように、
// 判断のついでに状態を変えるものはここでは呼ばない（記録のためだけに自動の判断を動かさない）。
public sealed partial class RouteEngine
{
    /// <summary>盤で扱う駅の、場内・出発ごとの取り遅れの記録の状態。</summary>
    private sealed class PanelLateMark
    {
        /// <summary>自動なら取っていた時（取り遅れを書いた時）。まだ来ていなければ null。</summary>
        public DateTime? LateSinceUtc { get; set; }

        /// <summary>取れたことを書いた（もう見ない）。</summary>
        public bool Done { get; set; }

        /// <summary>盤の扱いで、進路が取れずに待っているのを見た（これがなければ「取れた」も書かない）。</summary>
        public bool Waited { get; set; }
    }

    // 盤の進路（連動装置, 進路名）。周期ごとに1回だけ読む
    private (DateTime At, HashSet<(string, string)> Keys) _panelRouteKeys = (DateTime.MinValue, new());

    private HashSet<(string, string)> PanelRouteKeys(DateTime now)
    {
        if (_panelRouteKeys.At != now)
            _panelRouteKeys = (now, _central.PanelRoutes().Select(r => (r.Interlocking, r.RouteName)).ToHashSet());
        return _panelRouteKeys.Keys;
    }

    /// <summary>進路のどれかが、盤の進路かその列車のゲームの進路に出ているか（人が取った・開通した）。</summary>
    private bool PanelPathTaken(TrainRun run, List<RouteDef> path, DateTime now)
    {
        var panel = PanelRouteKeys(now);
        return path.Any(r => panel.Contains((r.Interlock, r.Name)) || run.Player.GameRoutes.Contains((r.Interlock, r.Name)));
    }

    /// <summary>
    /// 盤で扱う駅の取り遅れを見る（Process の終わりで毎周期）。panel は今その駅を盤で扱っているか。
    /// 取り遅れを書いたあとに盤の扱いでなくなった（強制進路など）ときも、進路を取れたら「取れた」を書く。
    /// </summary>
    private void PanelLateCheck(TrainRun run, StationRun st, bool panel, HoldKind hold, string? orderHold, Dictionary<string, TrainRun> occupied, DateTime now)
    {
        if (!st.IsStart && st.ArrivePath.Count > 0)
            PanelLateStep(run, st, "場内", st.ArrivePath, st.PanelArrive, st.Arrive == GroupState.Requested, panel,
                () => PanelArriveReady(run, st, hold, occupied, now), now);
        if (st.DepartPath.Count > 0)
            PanelLateStep(run, st, "出発", st.DepartPath, st.PanelDepart, st.Depart == GroupState.Requested, panel,
                () => PanelDepartReady(run, st, hold, orderHold, occupied, now), now);
    }

    private void PanelLateStep(TrainRun run, StationRun st, string kind, List<RouteDef> path, PanelLateMark mark, bool requested, bool panel, Func<bool> ready, DateTime now)
    {
        if (mark.Done || !panel && mark.LateSinceUtc == null) return;
        if (requested || PanelPathTaken(run, path, now))
        {
            mark.Done = true;
            // 盤の扱いになる前に自動が取っていた進路（盤で待っているのを見ていない）は書かない
            if (!mark.Waited) return;
            RouteLogLine(now, mark.LateSinceUtc is { } since
                ? $"{run.Train} {st.St.Name} {kind} {Math.Round(GameSecondsBetween(since, now)):0}秒遅れて取れた"
                : $"{run.Train} {st.St.Name} {kind} 遅れなく取れた");
            return;
        }
        if (!panel) return;
        mark.Waited = true;
        if (mark.LateSinceUtc != null || !ready()) return;
        mark.LateSinceUtc = now;
        RouteLogLine(now, $"{run.Train} {st.St.Name} {kind} 取り遅れ（自動なら今 {string.Join("→", Enumerable.Reverse(path).Select(r => r.Name))} を取る）");
    }

    /// <summary>実際の時刻の2点の間を、ロープレ時刻の秒で（記録の時刻と同じく、進む速さを掛ける。ロープレ時刻がなければ実際の秒）。</summary>
    private double GameSecondsBetween(DateTime fromUtc, DateTime toUtc) =>
        (toUtc - fromUtc).TotalSeconds * (_clock.Now != null && _clock.IsRunning ? _clock.Speed : 1);

    /// <summary>手前の駅の出発（通過なら場内）を、盤で人が取ったか。盤で扱う駅では Depart が Requested にならないので、こちらで見る。</summary>
    private static bool PrevTakenOnPanel(TrainRun run, StationRun st) =>
        run.Stations.TakeWhile(s => s != st).LastOrDefault(s => !s.Done) is { } prev
        && (prev.PanelDepart.Done || prev.Track == null && prev.PanelArrive.Done);

    /// <summary>自動なら、今この駅の場内（通過を含む）を取っていたか。</summary>
    private bool PanelArriveReady(TrainRun run, StationRun st, HoldKind hold, Dictionary<string, TrainRun> occupied, DateTime now)
    {
        if ((hold & HoldKind.Arrive) != 0) return false;
        if ((SingleEntryHold(run, st) ?? PrevDepartHold(run, st)) != null && !PrevTakenOnPanel(run, st)) return false;
        if (ApproachHold(run, st) != null) return false;
        if (st.Track == null && DepartTimeHold(run, st, now) != null) return false;
        if (st.CoupleWaiting != null) return false;
        // 連結で番線に増結車がいれば、番線の手前までの進路（CoupleArrivePath と同じ。あちらは状態を書くので呼ばない）
        var path = st.CouplePartner != null && st.ArrivePath.Count >= 2 ? st.ArrivePath.Take(st.ArrivePath.Count - 1).ToList() : st.ArrivePath;
        return InterlockConflict(run, path, occupied, st.CouplePartner) == null;
    }

    /// <summary>自動なら、今この駅の出発を取っていたか。</summary>
    private bool PanelDepartReady(TrainRun run, StationRun st, HoldKind hold, string? orderHold, Dictionary<string, TrainRun> occupied, DateTime now)
    {
        if ((hold & HoldKind.Depart) != 0) return false;
        if (st.IsStart && !st.DepartureRequested) return false;
        if (!st.IsStart)
        {
            var arriveTaken = st.ArrivePath.Count == 0 || st.Arrive == GroupState.Requested || st.PanelArrive.Done;
            if (DepartBeforeArrive(st))
            {
                if ((PrevDepartHold(run, st) != null && !PrevTakenOnPanel(run, st)) || ApproachHold(run, st) != null) return false;
            }
            else if (!arriveTaken) return false;
        }
        if (st.CouplePartner != null || st.CoupleWaiting != null) return false;
        if (orderHold != null || st.Passing) return false;
        if (TypeChangesAt(run, st)) return false;
        if (st.DepartStop && !st.IsStart && !FullyInTrack(run, st)) return false;
        if (LoopDwellHold(run, st, now) != null || NeedsLoopDepartRequest(run, st)) return false;
        if (TrackDelayHold(run, st, now) != null || DepartTimeHold(run, st, now) != null || DiaDepartHold(run, st) != null) return false;
        if (PanelSingleTrackWait(run, st)) return false;
        return InterlockConflict(run, st.DepartPath, occupied) == null;
    }

    /// <summary>
    /// 単線区間へ出る出発を、自動なら待つか（SingleTrackHold のうち、状態を変えない分）: 駅に近づく前・区間に対向列車・
    /// 相手の駅から対向列車の出発・方向てこが逆向き・相手の駅の番線がふさがる・走行順で先の列車がいる。
    /// ダイヤの見込みで対向列車を先に通す判断（状態を書く）は見ない。
    /// </summary>
    private bool PanelSingleTrackWait(TrainRun run, StationRun st)
    {
        if (NextControlStation(run, st) is not { } next || !_data.IsSingleTrack(st.St.Id, next)) return false;
        var step = run.Dir.Step();
        var here = (run.Front - st.Zone) * step >= 0;
        var approaching = run.Front == st.Zone - step;
        var approachPassed = ApproachOf(run, st) is { } ap && PassedApproach(run, st, ap);
        if (!st.IsStart && !here && !approaching && !approachPassed) return true;

        var nextZone = _data.Line.ZoneOfStation(next);
        var (lo, hi) = (Math.Min(st.Zone, nextZone), Math.Max(st.Zone, nextZone));
        foreach (var other in _runs.Values.Where(o => o != run && o.HasPosition && o.Dir != run.Dir))
        {
            if (InSection(other, lo, hi)) return true;
            if (other.Requests.Any(r => !r.Released && r.CancelledUtc == null && r.Departure && r.Station.St.Id == next) && !SectionCleared(other, st.St.Id, next))
                return true;
        }
        var section = _data.SingleTrackSections.FirstOrDefault(s => s.Item1 == st.St.Id && s.Item2 == next || s.Item2 == st.St.Id && s.Item1 == next);
        if (_levers.TryGetValue(section, out var lever) && lever.Locked && lever.Dir != run.Dir) return true;
        if (OpposingDeparture(section, run.Dir) != null) return true;
        if (NextTrackBlocker(run, next) != null) return true;
        return EffectiveSectionOrder(st.St.Id, next) is { } order && order.Contains(run.Train)
            && order.TakeWhile(t => t != run.Train).Any(t => RunByTrain(t) is { } p && SectionOrderWaitsFor(run, st, next, p));
    }
}
