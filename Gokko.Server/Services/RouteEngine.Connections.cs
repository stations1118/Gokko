namespace Gokko.Server.Services;

// 接続待ち（ダイヤ運転中）。組は ConnectionTable（ダイヤの注記「(接)」）から。
public sealed partial class RouteEngine
{
    /// <summary>遅れ見込みの警告を一度でも出した組（ログに何度も書かないため）。</summary>
    private readonly HashSet<string> _connectionNoted = new();

    /// <summary>待つ上限を超えた遅れで「接続を切ってください」と知らせた組（ログに何度も書かないため）。</summary>
    private readonly HashSet<string> _connectionLateNoted = new();

    /// <summary>
    /// 接続待ちの上限: 接続を受ける列車の遅れ見込み（着く見込み − ダイヤの着）がこれを超えたら、司令員がいなければ接続を自動で切る（ゲーム時刻）。
    /// 出勤中は切らず、待ちの理由・司令用管理画面・記録で、切るよう知らせる（ほかの詰まりの形と同じ扱い）。
    /// 値は WaitLimits.GiveUp（あきらめる10分）。
    /// </summary>
    private static readonly TimeSpan ConnectionLateLimit = WaitLimits.GiveUp;

    /// <summary>
    /// 接続待ち: この駅で接続を受ける列車（ダイヤの「(接)…着」）が、まだ着いていなければ出発を開けない。
    /// 相手が走っていなければ（参加している運転士がいない・まだ出てきていない）待たない。相手がこの駅まで来ない（打ち切り）ときも待たない。
    /// 待ち続けると動けない形（下の4つ）は、接続を切る手当ての候補に挙げる（RouteEngine.Jams の入口）。切るのは周期の終わりの ResolveJams で、
    /// 司令員が出勤していなければ。出勤していれば待ったままにし、待ちの理由と司令用管理画面で知らせて司令員に切ってもらう。
    /// ・相手がこの列車のいる番線に着く（この列車が出るまで相手は着けない）
    /// ・相手の前を、この列車の番線に入る列車が走っている（前の列車は番線が空くのを待ち、相手はそれを追い越せない）
    /// ・ほかの詰まりの輪（相手が、まわりまわってこの列車を待っている）
    /// ・相手の遅れ見込みが待つ上限（ConnectionLateLimit）を超えた
    /// </summary>
    private string? ConnectionHold(TrainRun run, StationRun st)
    {
        if (!DiaMode || run.Dia == null) return null;
        foreach (var c in _connections.ForWaiter(st.St.Id, run.Dia.Number))
        {
            if (_connections.IsCut(c)) continue;
            if (ConnectionFeeder(c) is not { } feeder || FeederArrived(feeder, c.StationId) != false) continue;
            string? stuck = null;     // 待ちの理由に足す文（切るよう知らせる）
            Func<string>? why = null; // 自動で切ったときの記録の訳
            var loop = false;
            // 相手がこの列車のいる番線に着く（大道寺の直接折返で 3番線を使い、3番線に着く相手を待つ）: この列車が出るまで相手は着けない
            if (feeder.Stations.FirstOrDefault(s => s.St.Id == st.St.Id) is { Track: { } ft } && ft == st.Track && OnOwnTrack(run, st))
            {
                stuck = $"{feeder.Train} はこの列車のいる {ft}番線に着くので着けません。接続を切るか、{feeder.Train} の番線を変えてください";
                why = () => $"{c.Feeder} は {ft}番線に着くので、{run.Train} が出るまで着けないため";
            }
            else if (FeederBlockedBy(run, st, feeder) is { } blocker)
            {
                stuck = $"{blocker.Train} が番線に入れないため着けません。接続を切ってください";
                why = () => $"{blocker.Train} が番線に入れず、{c.Feeder} が着けないため";
            }
            // ほかの詰まり（接続を受ける列車が、まわりまわってこの列車を待っている輪。出発順序・走行順と組んだ形など）も同じ扱い
            else if (InJam(run, feeder))
            {
                stuck = $"{feeder.Train} もこの列車を待っていて、互いに動けません。接続を切ってください";
                why = () => $"{c.Feeder} もまわりまわってこの列車を待っていて、どちらも動けないため。{JamLoopText(run.Train)}";
                loop = true;
            }
            // 待つ上限: 相手の遅れ見込みが上限を超えた（何時間も遅れた相手を、上限なしで待ち続けないように）
            else if (FeederLate(feeder, c) is { } late && late > ConnectionLateLimit.TotalSeconds)
            {
                var min = Math.Ceiling(late / 60);
                stuck = $"{feeder.Train} が約{min}分遅れる見込みで、待つ上限（{ConnectionLateLimit.TotalMinutes:0}分）を超えています。接続を切ってください";
                why = () => $"{c.Feeder} の遅れ見込みが約{min}分で、接続を待つ上限（{ConnectionLateLimit.TotalMinutes:0}分）を超えたため";
            }

            if (stuck == null || why == null) return Tagged($"接続待ち（{feeder.Train} の{c.StationName}着を待つ）", WaitKind.Connection, feeder.Train);
            // 接続待ちは、司令員が切るか決めるもの。ここでは候補に挙げるだけ（切るのは ResolveJams で、司令員が出勤していないときだけ）
            OfferConnectionCut(c, run, feeder, loop, why);
            return Tagged($"接続待ち（{feeder.Train} の{c.StationName}着を待つ。{stuck}）", WaitKind.Connection, feeder.Train);
        }
        return null;
    }

    /// <summary>接続を切る手当ての候補を挙げる（切るのは ResolveJams。司令員不在のときだけ）。loop: 詰まりの輪の形（効かせる時にも輪が続いているときだけ切る）。</summary>
    private void OfferConnectionCut(ConnectionTable.Connection c, TrainRun run, TrainRun feeder, bool loop, Func<string> why)
    {
        List<JamDone> Cut()
        {
            if (_connections.IsCut(c)) return [];
            _connections.SetCut(c.Key, true, InstructionSource.StuckConnectionCut);
            return [new JamDone($"接続: {c.StationName} {c.Waiter} の {c.Feeder} 待ちを自動で切りました", why())];
        }
        OfferJamFix(JamWait.Connection, c.Key, run.Train, feeder.Train, loop ? WhileInJam(run.Train, feeder.Train, Cut) : Cut);
    }

    /// <summary>接続を受ける列車の遅れ見込み（秒。その駅に着く見込み − ダイヤの着）。見込みが出なければ null。</summary>
    private double? FeederLate(TrainRun feeder, ConnectionTable.Connection c) =>
        FeederEta(feeder, c.StationId) is { } eta ? eta - c.FeederArr : null;

    /// <summary>
    /// 接続を受ける列車 feeder がこの駅 st に着けない理由の列車。feeder のすぐ前を同じ向きで走り、st で run と同じ番線に入る列車（追い越せない）。
    /// どちらも次に止まる駅が st（途中に追い越せる駅がない）ときだけ。なければ null。
    /// </summary>
    private TrainRun? FeederBlockedBy(TrainRun run, StationRun st, TrainRun feeder)
    {
        if (!feeder.HasPosition || NextStation(feeder) is not { } fs || fs.St.Id != st.St.Id) return null;
        // この列車がまだ番線にいなければ（引上線・留置線から入換で入る前）、前の列車は番線に入れる。この列車はそのあとに入換で入ればよい
        // （大道寺 Y線の 991C が 4番線へ入る前に、819A が 4番線を使うのを「詰まり」としていた。2026-11-30）
        if (!OnOwnTrack(run, st)) return null;
        return _runs.Values.FirstOrDefault(p => p != run && p != feeder && SameTrackBehind(run, st, p)
            && p.Dir == feeder.Dir && NextStation(p)?.St.Id == st.St.Id && Behind(feeder, p, fs));

        static StationRun? NextStation(TrainRun r) => r.Stations.FirstOrDefault(s => !s.Done);
        // f が p の後ろか。同じ駅間（Front が同じ）にいれば、駅間の中の位置で比べる。f の場内がまだ p を待っていても後ろ
        static bool Behind(TrainRun f, TrainRun p, StationRun fs) =>
            (PlotY(f) - PlotY(p)) * p.Dir.Step() < 0 || fs.ArriveWait.Contains($"（{p.Train}）", StringComparison.Ordinal);
    }

    /// <summary>列車が、駅 st で決まっている番線に、いま実際にいるか（番線の回路に乗っている）。</summary>
    private static bool OnOwnTrack(TrainRun run, StationRun st) =>
        st.Track is { } t && st.St.TrackCircuit.TryGetValue(t, out var tc) && run.Player.TrackCircuits.Contains(tc);

    private TrainRun? ConnectionFeeder(ConnectionTable.Connection c) =>
        _runs.Values.FirstOrDefault(r => r.HasPosition && r.Dia?.Number == c.Feeder);

    /// <summary>接続を受ける列車が、その駅に着いたか。true: 着いた（始発でそこにいる・もう過ぎたを含む）、false: まだ、null: その駅まで来ない。</summary>
    private bool? FeederArrived(TrainRun feeder, string stationId)
    {
        var fs = feeder.Stations.FirstOrDefault(s => s.St.Id == stationId);
        if (fs == null || IsCutOff(feeder, fs)) return null;
        if (fs.IsStart || fs.Done || feeder.ActualArr.ContainsKey(stationId)) return true;
        return false;
    }

    /// <summary>接続を受ける列車がその駅に着く見込み（運転日の秒）。始発駅で発車を待っていれば、ダイヤの発車時刻から数える。</summary>
    private double? FeederEta(TrainRun feeder, string stationId)
    {
        if (ReadyAt(feeder, stationId) is not { } secs) return null;
        var from = NowSec();
        if (feeder.Stations.FirstOrDefault(s => s.IsStart && !s.Done && s.St.Id != stationId) is { } start
            && DiaSec(feeder, start.St.Id, depart: true) is { } dep && dep > from)
            from = dep;
        return from + secs;
    }

    /// <summary>接続の組の、いまの様子（司令用管理画面の一覧と、周期の記録で同じものを使う）。</summary>
    private sealed record ConnectionState(
        TrainRun? Waiter, TrainRun? Feeder, bool? Arrived, double? Eta, bool Cut, double? Delay, bool Waiting,
        string? Blocked, bool OwnTrack, bool Jam, double? FeederLate, bool OverLimit, bool Alert);

    /// <summary>
    /// 接続の組の、いまの様子。待つ列車か接続を受ける列車が走っていて、待つ列車がまだその駅を出ていない組だけ（ほかは null）。
    /// _lock の中で呼ぶ。
    /// </summary>
    private ConnectionState? StateOf(ConnectionTable.Connection c, double now)
    {
        var waiter = _runs.Values.FirstOrDefault(r => r.HasPosition && r.Dia?.Number == c.Waiter);
        var ws = waiter?.Stations.FirstOrDefault(s => s.St.Id == c.StationId);
        if (waiter != null && (ws == null || ws.Done || IsCutOff(waiter, ws))) return null; // もう出た・来ない
        var feeder = ConnectionFeeder(c);
        if (waiter == null && feeder == null) return null;

        var arrived = feeder == null ? (bool?)null : FeederArrived(feeder, c.StationId);
        var eta = feeder != null && arrived == false ? FeederEta(feeder, c.StationId) : null;
        var cut = _connections.IsCut(c);
        var delay = eta is { } e ? e - c.WaiterDep : (double?)null;
        var waiting = ws != null && TagOf(ws.DepartWait) is { Kind: WaitKind.Connection, Wrapped: false } && ws.Depart != GroupState.Requested;
        var live = waiter != null && ws != null && feeder != null && !cut && arrived == false;
        // 詰まり: 接続を受ける列車がこの列車のいる番線に着く（この列車が出るまで着けない。ConnectionHold のいちばん目の形）
        var ownTrack = live && feeder!.Stations.FirstOrDefault(s => s.St.Id == c.StationId) is { Track: { } ft } && ft == ws!.Track && OnOwnTrack(waiter!, ws);
        // 詰まり: 接続を受ける列車の前の列車が、待つ列車の番線に入れず、接続を受ける列車が着けない（切らないとお互いに動けない）。
        // 番線に着けないのが接続を受ける列車そのもの（ownTrack）なら、その列車を出す（画面は「X が番線に入れず、着けません」と出す）
        var blocked = ownTrack ? feeder!.Train : live ? FeederBlockedBy(waiter!, ws!, feeder!)?.Train : null;
        // ほかの詰まり（接続を受ける列車も、まわりまわってこの列車を待っている輪）
        var jam = blocked == null && live && InJam(waiter!, feeder!);
        // 待つ上限: 接続を受ける列車の遅れ見込みが上限（ConnectionLateLimit）を超えた（ConnectionHold と同じ判定。不在なら自動で切る）
        var feederLate = feeder != null && arrived == false ? FeederLate(feeder, c) : null;
        var overLimit = blocked == null && !jam && waiter != null && !cut && feederLate > ConnectionLateLimit.TotalSeconds;
        var alert = waiter != null && !cut && arrived == false && (delay > 0 || waiting && now > c.WaiterDep) || blocked != null || jam || overLimit;
        return new ConnectionState(waiter, feeder, arrived, eta, cut, delay, waiting, blocked, ownTrack, jam, feederLate, overLimit, alert);
    }

    /// <summary>
    /// 接続の遅れ見込み・待つ上限を記録に出す（周期ごと。_lock の中で）。司令用管理画面をだれも開いていなくても書く。1組に1度。
    /// </summary>
    private void NoteConnections()
    {
        if (!DiaMode) return;
        var now = NowSec();
        foreach (var c in _connections.All)
        {
            if (StateOf(c, now) is not { } s) continue;
            if (s.Alert && _connectionNoted.Add(c.Key))
                _log.Note($"接続の遅れ見込み: {c.StationName} {c.Waiter}（{DiaTime.Format(c.WaiterDep)}発）が {c.Feeder} を待って"
                          + (s.Delay is { } dl && dl > 0 ? $"約{Math.Ceiling(dl / 60)}分遅れる見込み" : "遅れています"));
            // 出勤中は自動で切らないので、遅れの知らせに加えて、切るよう知らせる（1組に1度）
            if (s.OverLimit && !AutoInstructionRule.MayUntangle(JamWaitKind.Instruction, _crew) && _connectionLateNoted.Add(c.Key))
                _log.Note($"接続の待つ上限: {c.StationName} {c.Waiter} の {c.Feeder} 待ち。{c.Feeder} が約{Math.Ceiling(s.FeederLate!.Value / 60)}分遅れる見込みで、"
                          + $"待つ上限（{ConnectionLateLimit.TotalMinutes:0}分）を超えています。接続を切ってください（司令員が出勤中のため、自動では切りません）");
        }
    }

    /// <summary>
    /// ロープレ時刻を設定したとき（CentralControl.ResetManual から）: 切った接続（司令員が切った組も、自動で切った組も）を戻し、
    /// 知らせた組の覚えも消す。ほかの指示（番線・抑止・順序など）が同じ操作で消えるのに合わせる。戻した組（記録用の文）を返す。
    /// </summary>
    private List<string> ResetConnections()
    {
        var restored = _connections.ResetCuts();
        lock (_lock)
        {
            _connectionNoted.Clear();
            _connectionLateNoted.Clear();
        }
        return restored;
    }

    /// <summary>
    /// 司令用管理画面の接続待ちの一覧。待つ列車か接続を受ける列車が走っていて、待つ列車がまだその駅を出ていない組だけ。
    /// alert: 接続を受ける列車の着く見込みが、待つ列車のダイヤの発車時刻を過ぎる（接続で待つ列車が遅れる見込み）。
    /// 記録（遅れ見込み・待つ上限）は周期の側（NoteConnections）で書く。
    /// </summary>
    public object ConnectionsView()
    {
        lock (_lock)
        {
            var now = NowSec();
            var rows = new List<object>();
            foreach (var c in _connections.All)
            {
                if (StateOf(c, now) is not { } s) continue;
                var (waiter, feeder, arrived, eta, cut, delay, waiting, blocked, jam, feederLate, overLimit, alert) =
                    (s.Waiter, s.Feeder, s.Arrived, s.Eta, s.Cut, s.Delay, s.Waiting, s.Blocked, s.Jam, s.FeederLate, s.OverLimit, s.Alert);

                rows.Add(new
                {
                    key = c.Key,
                    station = c.StationName,
                    waiter = c.Waiter,
                    waiterTrack = c.WaiterTrack,
                    waiterDep = DiaTime.Format(c.WaiterDep),
                    waiterRunning = waiter != null,
                    feeder = c.Feeder,
                    feederTrack = c.FeederTrack,
                    feederArr = DiaTime.Format(c.FeederArr),
                    // 接続を受ける列車: 走っていない（待たない）・着いた・来ない・見込み
                    feederState = feeder == null ? "走っていない" : arrived switch { true => "到着", null => "この駅に来ない", _ => "接近中" },
                    feederEta = eta is { } x ? DiaTime.Format(x) : null,
                    delaySeconds = delay is { } d2 ? (int)Math.Round(Math.Max(0, d2)) : (int?)null,
                    waiting,
                    blocked,
                    // blocked のうち、接続を受ける列車そのものが、待つ列車のいる番線に着く形（この列車が出るまで着けない）
                    ownTrack = s.OwnTrack,
                    jam,
                    // 接続を受ける列車の遅れ見込み（秒）と、待つ上限を超えたか（超えたら、切るよう知らせる。不在なら自動で切る）
                    feederLateSeconds = feederLate is { } fl ? (int)Math.Round(Math.Max(0, fl)) : (int?)null,
                    overLimit,
                    cut,
                    cutBy = _connections.CutMark(c)?.View(), // 切った出所（司令員・自動）
                    alert
                });
            }
            return new { total = _connections.All.Count, rows };
        }
    }
}
