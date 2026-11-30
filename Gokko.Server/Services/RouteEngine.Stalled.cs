namespace Gokko.Server.Services;

// 止まったままのユーザーの列車を、順序の待ち（出発順序・単線の走行順）で待たない（ユーザーが決めた。2026-11-30）。
public sealed partial class RouteEngine
{
    /// <summary>ユーザーの列車（接続ID）→ いる回路・止まったまま待たせていない時間（ロープレ時刻の秒）・止まったとみなしたか。</summary>
    private readonly Dictionary<string, (string Where, double Seconds, bool Stalled)> _userStill = new();
    private DateTime _userStillAt;

    /// <summary>
    /// ユーザーの列車が止まったままの時間を数える（自動運転列車の周期 <see cref="AiTrains"/> から 200ms ごとに呼ぶ。ロックの外から呼ぶ）。
    /// 運転画面にいるユーザーの列車が、動かず（0.5km/h 未満で、いる回路も変わらない）、待たせてよい訳もないまま（<see cref="StillExcused"/>）
    /// <see cref="WaitLimits.GiveUp"/>（10分。ロープレ時刻）たったら、止まったままとみなす（<see cref="StalledUser"/>）。動いたら、すぐ元に戻す。
    /// 数えるのはロープレ時刻が動いている間だけ。呼ばれないとき（自動運転列車の周期が回らない）は、どの列車も止まったままとみなさない。
    /// </summary>
    public void UpdateStalledUsers()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            var dt = _userStillAt == default ? 0 : Math.Clamp((now - _userStillAt).TotalSeconds, 0, 2);
            _userStillAt = now;
            var game = _clock.IsRunning ? dt * Math.Max(0.1, _clock.Speed) : 0;
            foreach (var id in _userStill.Keys.Where(id => !_runs.ContainsKey(id)).ToList()) _userStill.Remove(id);
            foreach (var (id, run) in _runs)
            {
                if (PlayerRegistry.IsVirtual(run.ConnId) || !run.Player.InGame || !run.HasPosition) { _userStill.Remove(id); continue; }
                var where = string.Join(",", run.Player.TrackCircuits.Order(StringComparer.Ordinal));
                var had = _userStill.TryGetValue(id, out var s);
                if (!had || run.Player.Speed >= StopSpeedKmh || s.Where != where || StillExcused(run, now))
                {
                    if (had && s.Stalled) RouteLogLine(now, $"止まったユーザーの列車: {run.Train} が動いた（または待つ訳ができた）ので、順序の待ちでまた待ちます");
                    _userStill[id] = (where, 0, false);
                    continue;
                }
                var seconds = s.Seconds + game;
                var stalled = seconds >= WaitLimits.GiveUp.TotalSeconds;
                if (stalled && !s.Stalled)
                    RouteLogLine(now, $"止まったユーザーの列車: {run.Train} は運転画面にいるのに{WaitLimits.GiveUp.TotalMinutes:0}分動かないので、出発順序・単線の走行順では待ちません（動いたら元に戻します）");
                _userStill[id] = (where, seconds, stalled);
            }
        }
    }

    /// <summary>
    /// 運転画面にいるのに <see cref="WaitLimits.GiveUp"/>（10分）動かないユーザーの列車か。順序の待ち（<see cref="OrderHold"/>・<see cref="SingleTrackHold"/>）で、
    /// この列車は待たない（「抑止中の列車は待たない」「走っていない列車は待たない」と同じ形。ユーザーの列車は消せないので、止まったままだと
    /// ダイヤで後の列車がみな待ち続ける）。在線・進路の重なりなど物の上の待ちは変えない。司令員の出勤中も同じ（待つのをやめるだけで、指示は変えない）。
    /// </summary>
    private bool StalledUser(TrainRun p) => _userStill.TryGetValue(p.ConnId, out var s) && s.Stalled;

    /// <summary>
    /// ユーザーの列車が止まっていても、止まったままに数えない訳があるか（人が止めている・待てば動く・サーバーが待たせている）:
    /// 赤山町で代わりの列車を待っている、この先の駅がない、抑止中、発車時刻前（ダイヤの時刻・◆でずらした時刻）、
    /// 自分の進路がまだ出ていない（サーバーが待たせている。ただし出発要求をしないで止まっているのはユーザーの都合なので数える）。
    /// </summary>
    private bool StillExcused(TrainRun run, DateTime now)
    {
        if (PlayerRegistry.IsStandInWaiting(run.Player)) return true;
        if (run.Stations.FirstOrDefault(s => !s.Done) is not { } st) return true;
        if (_central.Hold(run.Train, st.St.Id) != HoldKind.None) return true;
        if (DiaMode && DiaSec(run, st.St.Id, depart: true) is { } dep && Until(dep) > 0) return true;
        if (_central.OpenAt(run.Train, st.St.Id) is { } open && now < open) return true;
        var routeOpen = run.Requests.Any(r => !r.Released && r.CancelledUtc == null && !r.Entered);
        return !routeOpen && !WaitingForRequest(run, st);
    }
}
