namespace Gokko.Server.Services;

/// <summary>
/// 自動運転列車と踏切の特発（特殊発光信号機の作動。<see cref="IncidentManager"/>）。
///
/// ・道筋の先に、特発が出ている踏切があり、踏切まで <see cref="CrossingSight"/> 以内なら、特発を見たとして踏切の <see cref="CrossingMargin"/> 手前で止まる。
///   踏切の位置は、踏切の手前で最後に通る信号機の区間の始まり＋その信号機から踏切までの距離（Data/CrossingStops.csv。<see cref="CrossingStops"/>）。
/// ・ふつうのブレーキで止まりきれない近さで見えたら、強めのブレーキ（<see cref="CrossingEmergencyDecel"/> まで）で止まる。それでも踏切の手前で止まりきれなければ、
///   止まれる所で止まる。先頭がもう踏切を過ぎていれば止まらない。
/// ・止まっている間は特発が復帰するのを待ち、復帰したら <see cref="CrossingConfirmSeconds"/> 確かめてから動き出す。
///   止まりきる前に復帰した（一瞬の作動）ときも、いったん止まってから確かめる（ユーザーが決めた。2026-12-05）。
/// ・駅に止まっている・入換中の列車は見ない。踏切より手前に止まる駅があれば、その駅を出てから見る（踏切が番線のすぐ先なら、番線を出たところで止まる）。
/// ・止まっている・確かめている間は、防護無線と同じく遅れに数えない（司令員不在で10分遅れたら消す決まりで消さない）。
///
/// 深刻な特発（Reasons.json の protect）を見たら、防護無線も発報する（ユーザーが決めた。2026-12-05）。
/// いまは protect を付けた理由はない（自動車の立ち往生も発報しない。2026-12-20 ユーザーが決めた）。仕組みは残し、試験では表に付けて確かめる。
/// ・発報するのは特発を見た時点。範囲は運転士の発報と同じ（<see cref="ProtectionRadio.StartAuto"/>）。1つの特発で発報するのは、最初に見た1本だけ
/// ・発報した列車は、踏切の手前で止まるまでは自分の発報では止まらない（踏切の止まる所で止まる）。止まったあとは、ほかの列車と同じく発報が続く間は動かない
/// ・止めるのは、司令員の出勤中は司令員（司令用管理画面の「作動中の特発」の欄）。司令員不在なら、特発の復帰を確かめたところで自動で解除する。
///   列車がいなくなったら解除する
/// 司令への報告（文だけ）: 止まった・防護無線を発報した・運転を再開した、を <see cref="CrossingReports"/> に残し、司令用管理画面の「作動中の特発」の欄に出す。
/// 司令員の有無にかかわらず残す（記録 logs/incidents にも、止まった・発報・解除・再開の行が出る）。
/// </summary>
public sealed partial class AiTrains
{
    private const double CrossingSight = 800;           // 特発が見える距離（m。踏切まで）
    private const double CrossingMargin = 20;           // 踏切の何 m 手前で止まるか
    private const double CrossingEmergencyDecel = 1.25; // m/s²（踏切の特発が近くで見えたときのブレーキ。約 4.5km/h/s）
    private const double CrossingConfirmSeconds = 20;   // 復帰してから動き出すまで（ロープレ時刻の秒）
    private const double CrossingApproachSpeed = 45 / 3.6; // 特発が出ている間に、踏切の手前の止まる所へ近づく速さの上限

    private readonly CrossingStops _crossingStops;
    private Dictionary<string, Incident> _activeCrossings = new(); // 作動中の特発（踏切名 → 特発）。周期ごとに写す
    private const int CrossingReportKeep = 30; // 司令への報告を、新しいほうから何件残すか

    private readonly List<(string Train, int Center, string Crossing)> _crossingRadioStarts = new(); // 発報する（自分のロックの外で ProtectionRadio へ）
    private readonly HashSet<(string Crossing, DateTime Started)> _crossingProtected = new();        // 防護無線を出した特発（1つの特発で1本だけ）
    private Dictionary<string, string> _autoProtection = new();                                      // 自動運転列車の発報（列番 → 踏切）。周期ごとに写す
    private readonly List<CrossingReport> _crossingReports = new();
    private readonly object _reportLock = new();

    /// <summary>司令への報告1つ（自動運転列車から。踏切の特発で止まった・防護無線を発報した・運転を再開した など）。</summary>
    public sealed record CrossingReport(DateTime Utc, string? GameTime, string Train, string Crossing, string Text);

    /// <summary>司令への報告（新しい順）。司令用管理画面の「作動中の特発」の欄に出す。</summary>
    public List<CrossingReport> CrossingReports()
    {
        lock (_reportLock) return _crossingReports.AsEnumerable().Reverse().ToList();
    }

    private void Report(string train, string crossing, string text)
    {
        lock (_reportLock)
        {
            _crossingReports.Add(new CrossingReport(DateTime.UtcNow, _clock.NowText, train, crossing, text));
            if (_crossingReports.Count > CrossingReportKeep) _crossingReports.RemoveRange(0, _crossingReports.Count - CrossingReportKeep);
        }
    }

    /// <summary>
    /// 踏切の特発で止まる所を決め、止まっている列車は復帰を確かめる（周期ごとに Step から。dt はロープレ時刻の秒）。
    /// 止まる所・ブレーキは <see cref="Train.CrossingStopX"/>・<see cref="Train.CrossingDecel"/> に入れ、走らせる所で使う。
    /// stationStopX は次に止まる駅の停止位置（道筋の上。分からなければ null）。
    /// </summary>
    private void UpdateCrossingHold(Train t, double dt, double? stationStopX)
    {
        // 駅に着いた・入換を始めた: 止まる所は捨てる（駅を出るときに、また見る）
        if (t.Dwelling || t.Shunting)
        {
            t.CrossingHold = null;
            return;
        }

        if (t.CrossingHold is { } held)
        {
            if (_activeCrossings.ContainsKey(held))
            {
                t.CrossingConfirmLeft = CrossingConfirmSeconds;
                t.CrossingReadySent = false; // また作動した: 列車無線の運転再開の許可は、復帰してから取り直す
                _resumeGrants.Remove(t.Number);
            }
            else if (t.Speed <= 0)
            {
                // 復帰した: 止まってから確かめて、動き出す（止まりきるまではブレーキを続ける）
                t.CrossingConfirmLeft -= dt;
                if (t.CrossingConfirmLeft <= 0)
                {
                    // 列車無線の声があるときは、司令の「運転を再開してください」を待ってから動き出す（AiTrains.Voice.cs）
                    if (VoiceGate && !_resumeGrants.Remove(t.Number))
                    {
                        if (!t.CrossingReadySent)
                        {
                            t.CrossingReadySent = true;
                            _voiceEvents.Enqueue(new CrossingVoiceEvent(CrossingVoiceKind.Cleared, t.Number, held, "", false, _autoProtection.ContainsKey(t.Number)));
                        }
                    }
                    else
                    {
                        t.CrossingHold = null;
                        t.CrossingReadySent = false;
                        OnCrossingCleared(t, held);
                    }
                }
            }
            if (t.CrossingHold != null) return;
        }

        if (_activeCrossings.Count == 0 || CrossingAhead(t) is not { } ahead) return;
        // 踏切より手前の駅に止まる: 駅に止まってから（駅を出るときに）見る
        if (stationStopX is { } sx && sx <= ahead.X - CrossingMargin) return;

        var stopX = ahead.X - CrossingMargin;
        var room = stopX - t.Head;
        var v = t.Speed;
        double decel;
        var short_ = false;
        if (room >= v * v / (2 * Decel)) decel = Decel;
        else if (room > 0 && room >= v * v / (2 * CrossingEmergencyDecel)) decel = v * v / (2 * room);
        else
        {
            // 踏切の手前の止まる所では止まりきれない（止まっていれば、その場で止まったまま）
            decel = v > 0 ? CrossingEmergencyDecel : Decel;
            stopX = t.Head + v * v / (2 * CrossingEmergencyDecel);
            short_ = v > 0 && stopX > ahead.X;
        }

        t.CrossingHold = ahead.Crossing;
        t.CrossingStopX = stopX;
        t.CrossingDecel = Math.Max(Decel, decel);
        t.CrossingConfirmLeft = CrossingConfirmSeconds;
        OnCrossingSeen(t, _activeCrossings[ahead.Crossing], ahead.X - t.Head, short_);
    }

    /// <summary>道筋の先で、特発が出ていて見える所にある、いちばん近い踏切（踏切名と道筋の上の位置）。なければ null。</summary>
    private (string Crossing, double X)? CrossingAhead(Train t)
    {
        (string Crossing, double X)? best = null;
        foreach (var seg in t.Path)
        {
            if (seg.Signal is not { } signal) continue;
            foreach (var g in _crossingStops.After(signal))
            {
                if (!_activeCrossings.ContainsKey(g.Crossing)) continue;
                var x = seg.Start + g.Meters;
                // 先頭がもう踏切を過ぎた・まだ見えない
                if (x < t.Head || x - t.Head > CrossingSight) continue;
                if (best == null || x < best.Value.X) best = (g.Crossing, x);
            }
        }
        return best;
    }

    /// <summary>踏切の特発で止まっている・止まろうとしている列車の状態の文（画面の「状態」）。そうでなければ null。</summary>
    private string? CrossingStatus(Train t)
    {
        if (t.CrossingHold is not { } c) return null;
        if (t.Speed > 0) return $"{c} の特発を見て停止中（制動中）";
        return _activeCrossings.ContainsKey(c)
            ? $"{c} の特発により停車中"
            : $"{c} の特発の復帰を確認中"; // 残りの秒数は書かない（状態が変わるたびに状態の記録に1行書くので、毎秒書くことになる）
    }

    /// <summary>
    /// 特発を見て止まり始めたとき（自分のロックの中）。記録に出し、司令へ報告する。
    /// 深刻な特発なら、防護無線の発報を頼む（発報は自分のロックの外で。<see cref="SyncCrossingProtection"/>）。
    /// </summary>
    private void OnCrossingSeen(Train t, Incident incident, double distance, bool overrun)
    {
        _log.Note(overrun
            ? $"にぎやかし: {t.Number} は {incident.Crossing} の特発を {distance:0}m 手前で見て、非常停止します（踏切の手前では止まりきれません）"
            : $"にぎやかし: {t.Number} は {incident.Crossing} の特発を {distance:0}m 手前で見て、踏切の手前で停止します");
        Report(t.Number, incident.Crossing, (overrun ? "特発で非常停止（踏切の手前で止まりきれず）" : "特発で停止") + $"（{incident.Reason}）");
        _resumeGrants.Remove(t.Number);
        t.CrossingReadySent = false;

        var protect = false;
        if (_log.IsSevere(incident.Reason) && t.Info.Zones.Count > 0 && _crossingProtected.Add((incident.Crossing, incident.StartedUtc))) // 1つの特発で発報は1本だけ
        {
            var front = t.Dir == Dir.Down ? t.Info.Zones.Max() : t.Info.Zones.Min();
            _crossingRadioStarts.Add((t.Number, front, incident.Crossing));
            protect = true;
        }
        if (VoiceGate) _voiceEvents.Enqueue(new CrossingVoiceEvent(CrossingVoiceKind.Seen, t.Number, incident.Crossing, incident.Reason, overrun, protect));
    }

    /// <summary>特発の復帰を確かめて動き出すとき（自分のロックの中）。自分の防護無線が続いていれば、その解除を待つ。</summary>
    private void OnCrossingCleared(Train t, string crossing)
    {
        if (!_autoProtection.ContainsKey(t.Number))
        {
            _log.Note($"にぎやかし: {t.Number} は {crossing} の特発の復帰を確かめて、運転を再開します");
            Report(t.Number, crossing, "特発の復帰を確認、運転再開");
            return;
        }
        if (!AutoInstructionRule.MayOverridePerson(_crew))
        {
            _log.Note($"にぎやかし: {t.Number} は {crossing} の特発の復帰を確かめました。防護無線の解除（司令員）を待ちます");
            Report(t.Number, crossing, "特発の復帰を確認。防護無線の解除を待つ");
        }
        else
        {
            // 司令員不在: 自分の発報は SyncCrossingProtection が解除し、そこで「運転再開」を報告する
            _log.Note($"にぎやかし: {t.Number} は {crossing} の特発の復帰を確かめて、運転を再開します（防護無線は司令員不在のため自動で解除）");
            Report(t.Number, crossing, "特発の復帰を確認");
        }
    }

    /// <summary>
    /// 自動運転列車の防護無線を、発報・解除する（周期ごと。ProtectionRadio のロックは、自分のロックの外で取る）。
    /// ・頼まれた発報を出す
    /// ・列車がいなくなった発報は解除する。司令員不在なら、特発の復帰を確かめた（踏切で止まっていない・特発が出ていない）列車の発報も解除する
    /// ・発報がなくなった列車（司令員が解除した など）は、運転再開を報告する（踏切で止まったままなら、解除の確認だけ）
    /// </summary>
    private void SyncCrossingProtection()
    {
        List<(string Train, int Center, string Crossing)> starts;
        lock (_lock)
        {
            starts = _crossingRadioStarts.ToList();
            _crossingRadioStarts.Clear();
        }
        foreach (var (train, center, crossing) in starts)
            if (_protectionRadio.StartAuto(train, center, crossing))
            {
                var range = _protectionRadio.AutoTransmissions().FirstOrDefault(a => a.Train == train)?.Range;
                Report(train, crossing, $"防護無線発報（受信範囲 {range}）");
            }

        var autos = _protectionRadio.AutoTransmissions();
        var onDuty = !AutoInstructionRule.MayOverridePerson(_crew);
        List<(string Train, string Why)> stops = new();
        lock (_lock)
        {
            foreach (var a in autos)
            {
                var tr = _trains.Values.FirstOrDefault(x => x.Number == a.Train);
                if (tr == null) stops.Add((a.Train, "列車がいなくなった"));
                else if (!onDuty && tr.CrossingHold == null && !_activeCrossings.ContainsKey(a.Crossing))
                    stops.Add((a.Train, "司令員不在。特発の復帰を確かめた"));
            }
            // 防護無線を出した特発の覚えは、特発が復帰したら要らない
            _crossingProtected.RemoveWhere(k => !_activeCrossings.TryGetValue(k.Crossing, out var i) || i.StartedUtc != k.Started);
        }
        foreach (var (train, why) in stops) _protectionRadio.StopAuto(train, why);

        var now = (stops.Count > 0 ? _protectionRadio.AutoTransmissions() : autos).ToDictionary(a => a.Train, a => a.Crossing);
        lock (_lock)
        {
            foreach (var (train, crossing) in _autoProtection)
            {
                if (now.ContainsKey(train)) continue;
                var tr = _trains.Values.FirstOrDefault(x => x.Number == train);
                if (tr == null) continue;
                var auto = stops.Any(s => s.Train == train);
                Report(train, crossing, tr.CrossingHold != null ? "防護無線の解除を確認（特発の復帰を待つ）"
                    : auto ? "防護無線を解除（司令員不在のため自動）、運転再開" : "防護無線の解除を確認、運転再開");
            }
            _autoProtection = now;
        }
    }
}
