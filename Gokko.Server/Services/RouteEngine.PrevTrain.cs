namespace Gokko.Server.Services;

// 乗務タブレットのスタフの、始発駅の「着」の行に出す、前の列車（折り返し前の列車・途中の駅で列番が変わる前の列車）。
// 車両を受け取って交代する乗務員が、いつ・どの番線に着くかを見る。後運用の差し替え・途中折返し・運休・番線の指示を反映する
public sealed partial class RouteEngine
{
    /// <summary>
    /// 列車が駅に着いて止まった時刻（ロープレの秒）と番線。前の列車は、終点で折り返すと（列番が変わると）_runs からいなくなるので、別に覚えておく。
    /// </summary>
    private readonly Dictionary<(string Train, string Station), (double At, int? Track)> _arrivedAt = new();

    /// <summary>前の列車の着いた時刻を使うのは、これより新しいものだけ（前の日のものを出さない。秒）。</summary>
    private const double ArrivedKeepSeconds = 6 * 3600;

    /// <summary>列車が駅に着いて止まったことを覚える（時刻を戻したら、それより後に覚えたものは使わない）。</summary>
    private void NoteArrived(TrainRun run, StationRun st) =>
        _arrivedAt[(run.Dia?.Number ?? run.Train, st.St.Id)] = (NowSec(), st.Track);

    /// <summary>
    /// 列番が次の列車のもの（後運用・途中で変わる列番）に変わった。自動運転列車は、止まったのと同じ周期で列番が変わり、
    /// 止まった時刻を覚える前にいなくなるので、まだ覚えていなければ、ここで着いたことにする。
    /// </summary>
    private void NoteTurned(TrainRun run, string next)
    {
        if (run.Dia is not { } dia) return;
        var station = _data.Turns.TurnOf(dia) is { Kind: "折返", Number: { } n } && n == next ? _data.Turns.MidwayInto(next)?.Station ?? dia.Stops.LastOrDefault()?.StationId
            : dia.Next is { } nx && nx.Number == next ? nx.StationId : null;
        if (run.Stations.FirstOrDefault(s => s.St.Id == station) is { HereUtc: not null, IsStart: false } st && !run.ActualArr.ContainsKey(st.St.Id)) NoteArrived(run, st);
    }

    private (double At, int? Track)? ArrivedAt(string train, string station)
    {
        if (!_arrivedAt.TryGetValue((train, station), out var a)) return null;
        var ago = DiaTime.Wrap(NowSec() - a.At);
        return ago is >= -1 and < ArrivedKeepSeconds ? a : null;
    }

    // 途中の駅で列番が変わるつなぎの逆引き（変わったあとの列番 → 変わる前の列番）。ダイヤが変わったときだけ作り直す
    private (Dictionary<string, DiaTrain>? Dia, Dictionary<string, string> Map) _nextPreds = (null, new());

    private string? RenumberedFrom(string train)
    {
        var dia = _data.Dia;
        if (!ReferenceEquals(_nextPreds.Dia, dia))
        {
            var map = new Dictionary<string, string>();
            foreach (var d in dia.Values)
                if (d.Next is { } nx) map.TryAdd(nx.Number, d.Number);
            _nextPreds = (dia, map);
        }
        return _nextPreds.Map.GetValueOrDefault(train);
    }

    /// <summary>前の列車の列番（いまのつなぎ）。なければ null。候補が2本あれば（1993・2193 → 2192）、走っている・もう着いたほうを先に。</summary>
    private string? PreviousTrainOf(string train, string? station)
    {
        if (TurnPredecessors().TryGetValue(train, out var preds) && preds.Count > 0)
            return preds.FirstOrDefault(p => RunByTrain(p) is { HasPosition: true } || station != null && ArrivedAt(p, station) != null) ?? preds[0];
        if (RenumberedFrom(train) is { } before) return before;
        // 切り離した車両（解874）は、切り離す前の列車（874）
        return train.StartsWith('解') && _data.DiaOf(train[1..]) is { } parent ? parent.Number : null;
    }

    /// <summary>
    /// 乗務タブレットの「前の列車」。station は、それを出す駅（走り始める駅）。前の列車がなければ train が null。全区間運休の列車には出さない（null）。
    /// arr は計画の着、actArr は着いた時刻、expected は遅れの見込みの着（計画 ＋ 今の遅れ。1分以上のときだけ）。
    /// newTrack は所定と違う番線、shunt は入換をはさむ、changed は後運用の差し替え、trouble は前の列車がこの駅まで来ない（運休・打ち切り）。
    /// </summary>
    private object? PreviousTrainView(DiaTrain dia)
    {
        if (_data.Cancelled.TryGetValue(dia.Number, out var own) && own.Kind == CancelInfo.All) return null;
        var station = _data.Turns.MidwayInto(dia.Number)?.Station ?? dia.Stops.FirstOrDefault()?.StationId;
        var number = PreviousTrainOf(dia.Number, station);
        if (number == null)
        {
            // 前の列車が運休で、つなぎが切れている: 所定の前の列車を、運休と書いて出す（差し替えた・手で切ったつなぎは出さない）
            var lost = own != null ? null : _data.BaseDia.Values.FirstOrDefault(d =>
                (d.Turn is { Kind: "折返", Number: { } n } && n == dia.Number || d.Next?.Number == dia.Number) && _data.Cancelled.ContainsKey(d.Number));
            return lost == null
                ? new { station, train = (string?)null }
                : new { station, train = lost.Number, trouble = CancelLabel(_data.Cancelled[lost.Number], lost.Number) };
        }

        var prev = _data.DiaOf(number);
        var index = prev == null ? -1 : station == null ? prev.Stops.Count - 1 : prev.Stops.FindLastIndex(s => s.StationId == station);
        if (prev == null || index < 0) return new { station, train = number };
        var stop = prev.Stops[index];
        var run = RunByTrain(number);
        var arrived = station != null ? ArrivedAt(number, station) : null;
        var track = stop.Track ?? (station != null && prev.Stations.TryGetValue(station, out var ds) ? ds.Track : null);
        // 番線: 着いた番線 → 確定した番線 → 番線の指示 → 走っている列車の番線の見込み
        var st = run?.Stations.LastOrDefault(s => s.St.Id == station);
        var nowTrack = arrived?.Track ?? (st is { Locked: true } ? st.Track : null)
                       ?? (station == null ? null : _central.TrackOverride(number, station)) ?? st?.Track;
        // この駅より手前での打ち切り（司令員の指示）
        var cut = arrived != null ? null : prev.Stops.Take(index).FirstOrDefault(s => s.StationId != null && _central.StopKind(number, s.StationId) == "打ち切り");
        var plan = stop.Arr ?? stop.Dep;
        return new
        {
            station,
            train = number,
            arr = plan,
            actArr = arrived is { } a ? DiaTime.Format(a.At) : null,
            expected = arrived == null && cut == null && run is { HasPosition: true, Delay: >= 60 } && DiaTime.Sec(plan) is { } p ? DiaTime.Format(p + run.Delay!.Value) : null,
            track,
            newTrack = nowTrack != null && nowTrack != track ? nowTrack : null,
            shunt = _data.Turns.TurnOf(prev) is { Kind: "折返", How: "入換" } turn && turn.Number == dia.Number && !_data.StaysOnTrack(prev),
            changed = _data.Turns.IsChanged(number),
            trouble = cut == null ? null : $"{cut.Name}で打ち切り"
        };
    }
}
