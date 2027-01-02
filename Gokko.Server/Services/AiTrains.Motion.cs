using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 駅係員の画面に映す自動運転列車の1本。Remaining は先頭から6両停目までの残り（m。過ぎたらマイナス）。
/// Station・Dir・Track は停目の表（<see cref="StopTargetTable"/>）と同じ表記。
/// </summary>
public sealed record AiMotionTrain(string Train, string Station, string Dir, string Track, double Remaining, int Cars, bool DoorsOpen, AiTrainMotion Motion);

/// <summary>
/// 駅係員のゲームにブレーキと扉を映すための情報。列車の状態を読むだけで、走りは変えない。
/// 走行の計算は駅係員のクライアントがするので、速度・止まる位置までの残り・発車までの秒数だけを送る。
/// </summary>
public sealed partial class AiTrains
{
    /// <summary>駅を過ぎても、その駅のままにする距離（m。クライアントの PlatformPassedBeyond と同じ）。</summary>
    private const double MotionPassedBeyond = 260;

    /// <summary>扉が開いている見込み: 着いてからの秒数と、閉め始める発車前の秒数。</summary>
    private const double DoorsOpenAfter = 6, DoorsCloseBefore = 7;

    /// <summary>送る間隔（秒。走行中・停車中）と、すぐ送る残りの跳び（m）。</summary>
    private const double MotionRunningInterval = 0.5, MotionStoppedInterval = 1.0, MotionJump = 5;

    /// <summary>
    /// 近づいている駅。X は6両停目の位置（道筋の上）。列番・向きが変わったら（折り返し・置き直し）道筋の座標も変わるので作り直す。
    /// </summary>
    private sealed class MotionSpot
    {
        public required string Number { get; init; }
        public required Dir Dir { get; init; }
        public required PlanStop Stop { get; init; }
        public string Track { get; set; } = "";
        public double X { get; set; }
        public string Previous { get; set; } = ""; // この駅で折り返す前の列番
        public bool Stopped { get; set; }   // この駅に着いた
        public bool Past { get; set; }      // MotionPassedBeyond より先へ出た（次の駅へ）

        public bool Of(Train t) => Number == t.Number && Dir == t.Dir;
    }

    private sealed record MotionSent(DateTime At, AiTrainMotion Motion, HashSet<string> Staff);

    private readonly CrewRelay _relay;
    private volatile IReadOnlyList<AiMotionTrain> _motion = [];
    private readonly Dictionary<string, MotionSent> _motionSent = new(); // 周期の処理だけが触る
    private long _motionSeq;

    /// <summary>駅係員が1人でもいるか（Program で後から入れる）。いなければ何も作らない。</summary>
    public Func<bool>? StationStaffPresent { get; set; }

    /// <summary>周期の終わりに作り直す一覧（中身は変えない。ほかのスレッドは鍵を取らずに読む）。</summary>
    public IReadOnlyList<AiMotionTrain> MotionTrains => _motion;

    private void NoteMotionTarget(Train t, double? stopX, double target)
    {
        var isStop = stopX is { } sx && Math.Abs(sx - target) < 0.01;
        if (t.CrossingHold != null && t.CrossingStopX < target) (target, isStop) = (t.CrossingStopX, false);
        (t.MotionTarget, t.MotionTargetIsStop) = (target, isStop);
    }

    /// <summary>一覧を作り直し、駅係員が映している列番へ送る（周期の終わりに呼ぶ）。表示のためのものなので、失敗しても列車の周期は止めない。</summary>
    public void PublishMotion(DateTime utcNow)
    {
        try
        {
            BuildMotion(utcNow);
        }
        catch (Exception ex)
        {
            _motion = [];
            LogCycleError(ex, utcNow);
        }
    }

    private void BuildMotion(DateTime utcNow)
    {
        var present = StationStaffPresent?.Invoke() == true;
        var list = new List<AiMotionTrain>();
        lock (_lock)
        {
            var numbers = new HashSet<string>();
            foreach (var t in _trains.Values.OrderBy(t => t.Seq))
            {
                if (!present) { t.Spot = null; continue; }
                try
                {
                    if (MotionOf(t, utcNow) is { } item && numbers.Add(item.Train)) list.Add(item);
                }
                catch (Exception ex)
                {
                    LogCycleError(ex, utcNow); // その列車だけ出さない
                }
            }
        }

        _motion = list;
        SendMotion(list, utcNow);
    }

    private AiMotionTrain? MotionOf(Train t, DateTime utcNow)
    {
        // 入換中・線路の外は出さない（番線から引上線へ出ていく間は、ホームを抜けるまで出す）。ユーザーが同じ列番で運転していれば、ユーザーの列車だけ
        if (t.Shunting && !(t.Spot is { Stopped: true } from && from.Of(t) && from.X - t.Head >= -MotionPassedBeyond) || t.Info.TrackCircuits.Count == 0)
        {
            t.Spot = null;
            return null;
        }
        if (IsUserTrain(t.Number) || SpotOf(t) is not { } spot) return null;

        var dwelling = t.Dwelling;
        var index = dwelling ? t.DwellIndex : t.Plan.FindIndex(Math.Clamp(t.PlanIndex, 0, t.Plan.Count), p => p.Stops);
        var next = index >= 0 && index < t.Plan.Count ? t.Plan[index] : null;
        var terminal = next != null && KeepsDoorsAt(t, index);
        var passenger = next != null && Carries(t, next);
        var signalClear = t.Received && t.PathEnd - (t.Blocked ? SignalMargin : 2) > t.Head + 5;
        var departIn = dwelling && next != null ? DepartIn(t, next, utcNow) : null;
        var doorsOpen = dwelling && passenger && (utcNow - t.ArrivedUtc).TotalSeconds >= DoorsOpenAfter
                        && (terminal || !signalClear || departIn is not { } left || left > DoorsCloseBefore);
        var motion = new AiTrainMotion
        {
            TrainNumber = t.Number,
            Previous = spot.Previous,
            ServerMs = Environment.TickCount64,
            // 実時間での速さ（時計が止まっていれば列車も止まっている）
            Speed = _clock.IsRunning ? t.Speed * 3.6 * _clock.Speed : 0,
            TargetRemaining = dwelling ? 0 : t.MotionTarget is { } x ? Math.Max(0, x - t.Head) : null,
            TargetIsStop = dwelling || t.MotionTargetIsStop,
            Station = next?.Name ?? spot.Stop.Name,
            Passenger = passenger,
            Terminal = terminal,
            Dwelling = dwelling,
            DepartInSec = departIn,
            SignalClear = signalClear,
            Emergency = t.MotionEmergency
        };
        return new AiMotionTrain(t.Number, spot.Stop.Name, spot.Dir == Dir.Up ? "up" : "down", spot.Track, spot.X - t.Head, t.Cars, doorsOpen, motion);
    }

    /// <summary>
    /// 近づいている駅（通過駅も）。止まった・過ぎた駅は、6両停目を <see cref="MotionPassedBeyond"/> m 過ぎるまでその駅のままにし、
    /// 過ぎたときの位置から数える。位置が分からなければ null。
    /// </summary>
    private MotionSpot? SpotOf(Train t)
    {
        var spot = t.Spot is { } s && s.Of(t) ? s : null;
        if (t.Dwelling)
        {
            var stop = t.Plan[t.DwellIndex];
            if (spot == null || spot.Past || spot.Stop.StationId != stop.StationId)
            {
                var before = t.Spot is { Past: false } b && b.Number != t.Number && b.Stop.StationId == stop.StationId ? b.Number : "";
                // 途中から作るとき、停止位置が分からなければ停目に止まっているとする
                spot = NewSpot(t, stop) ?? new MotionSpot
                {
                    Number = t.Number, Dir = t.Dir, Stop = stop, Track = TrackLabelOf(t, stop),
                    X = t.Head + MarkerOffset(t, stop.Name, t.Dir, TrackOf(t, stop).Track, t.Plan[^1].StationId == stop.StationId)
                };
                spot.Previous = before;
            }
            spot.Stopped = true;
            return t.Spot = spot;
        }

        if (spot is { Past: false } && (spot.Stopped || spot.X <= t.Head))
        {
            if (spot.X - t.Head >= -MotionPassedBeyond) return spot;
            spot.Past = true;
        }

        // まだ過ぎていない一番手前の駅。過ぎた駅が一覧に残っていれば（通過は最後尾が抜けるまで残る）、その次から
        var from = Math.Max(0, t.PlanIndex);
        if (spot is { Past: true })
        {
            var done = t.Plan.FindIndex(p => p.StationId == spot.Stop.StationId);
            from = Math.Max(from, done + 1);
        }
        if (from >= t.Plan.Count) return null;

        var p = t.Plan[from];
        var now = NewSpot(t, p);
        if (spot is { Past: false } && spot.Stop.StationId == p.StationId)
        {
            if (now != null) (spot.X, spot.Track) = (now.X, now.Track);
            return t.Spot = spot;
        }
        // 次の駅の位置がまだ分からなければ、過ぎた駅の印を残して待つ
        if (now != null) t.Spot = now;
        return now;
    }

    private string TrackLabelOf(Train t, PlanStop p) =>
        _rail.Stations.TryGetValue(p.StationId, out var st) && st.RouteControl && TrackOf(t, p).Track is { } n and > 0
            ? n.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "";

    /// <summary>
    /// 駅の6両停目の位置。道筋に停止位置があれば <see cref="StopX"/>、なければ <see cref="EstimateDistance"/>。
    /// どちらも両数の停目までの値なので、<see cref="MarkerOffset"/> を足して6両停目に直す。
    /// </summary>
    private MotionSpot? NewSpot(Train t, PlanStop p)
    {
        var terminal = t.Plan.Count > 0 && t.Plan[^1].StationId == p.StationId;
        double x;
        if (StopX(t, p) is { } stopX)
        {
            var (track, platform) = TrackOf(t, p);
            var spec = SpecOf(t, p, track);
            x = stopX + (spec != null && StopBoundary(t, p, spec, platform) != null ? MarkerOffset(t, p.Name, t.Dir, spec.Track, terminal) : 0);
        }
        else if (EstimateDistance(t, p) is { } distance
                 && (FindStop(p.Name, t.Dir, p.Track ?? 0) ?? StopOf(p.Name, t.Dir)) is { } spec)
            x = t.Head + distance + MarkerOffset(t, p.Name, t.Dir, spec.Track, terminal);
        else return null;

        return new MotionSpot { Number = t.Number, Dir = t.Dir, Stop = p, Track = TrackLabelOf(t, p), X = x };
    }

    /// <summary>客扱いをする停車か（運転停車・通過・回送・試運転は扉を扱わない）。</summary>
    private static bool Carries(Train t, PlanStop p)
    {
        var dia = p.Dia ?? t.Dia;
        return p.Stops && !p.OpStop && dia.Type is not ("回送" or "試運転") && dia.TypeLabel != "試運転"
               && RouteEngine.TrainInfo(p.Dia?.Number ?? t.Number)?.Type != "回送";
    }

    /// <summary>
    /// この駅がこの列番の終わりで、扉を開けたままにするか。線区の外へ出ていく・次の列番で先へ行く・引上線へ入る列車は、閉めて出るので除く。
    /// </summary>
    private bool KeepsDoorsAt(Train t, int index)
    {
        if (index != t.Plan.Count - 1) return false;
        var station = t.Plan[index].StationId;
        if (t.CutStation == station) return true;
        if (t.Dia.Next?.StationId == station || t.Dia.Stops.LastOrDefault()?.StationId != station || t.Dia.ShuntsOut) return false;
        return _rail.Turns.TurnOf(t.Dia) is not { Kind: "折返", How: "入換" } || _rail.StaysOnTrack(t.Dia) || _routes.TurnsInPlace(t.Dia);
    }

    /// <summary>
    /// 停車中の列車が発車できるようになるまでの実時間の秒（最短の停車・発車時刻・折り返しの停車のうち、いちばん長い残り）。
    /// ロープレ時刻が止まっていれば分からないので null。
    /// </summary>
    private double? DepartIn(Train t, PlanStop p, DateTime utcNow)
    {
        var speed = _clock.Speed;
        if (!_clock.IsRunning || speed <= 0) return null;
        var left = MinDwellSeconds - (utcNow - t.ArrivedUtc).TotalSeconds * speed;
        if (_clock.Now is { } now)
        {
            if ((p.Dep ?? p.Arr) is { } dep) left = Math.Max(left, DiaTime.Wrap(dep - now).TotalSeconds);
            if (t.TurnHoldSeconds > 0 && t.ArrivedGame is { } arrived)
            {
                var hold = DiaTime.Wrap(arrived + TimeSpan.FromSeconds(t.TurnHoldSeconds) - now).TotalSeconds;
                if (hold <= t.TurnHoldSeconds) left = Math.Max(left, hold);
            }
        }

        return Math.Max(0, left) / speed;
    }

    /// <summary>
    /// 駅係員が中継に入っている列番へ送る。状態が変わった・残りが跳んだ・駅係員が新しく入ったときはすぐ、ほかは間隔をあけて。
    /// 送信は待たない（失敗しても周期は止めない）。
    /// </summary>
    private void SendMotion(List<AiMotionTrain> list, DateTime utcNow)
    {
        if (list.Count == 0)
        {
            _motionSent.Clear();
            return;
        }

        var members = _relay.StationStaffMembers().ToLookup(x => x.Train, x => x.ConnectionId);
        foreach (var gone in _motionSent.Keys.Where(k => !members.Contains(k)).ToList()) _motionSent.Remove(gone);
        foreach (var item in list)
        {
            if (!members.Contains(item.Train)) continue;
            var m = item.Motion;
            var staff = members[item.Train].ToHashSet();
            if (_motionSent.TryGetValue(item.Train, out var sent) && !staff.Except(sent.Staff).Any())
            {
                var seconds = (utcNow - sent.At).TotalSeconds;
                var interval = m.Dwelling || m.Speed <= 0 ? MotionStoppedInterval : MotionRunningInterval;
                // 周期（0.2秒）の揺れで1周期遅れないように、少し早めに送る
                if (seconds < interval - 0.05 && !MotionChanged(sent.Motion, m, seconds)) continue;
            }

            m.Seq = ++_motionSeq;
            _motionSent[item.Train] = new MotionSent(utcNow, m, staff);
            _ = _relay.SendAiMotionAsync(item.Train, m);
        }
    }

    private static bool MotionChanged(AiTrainMotion before, AiTrainMotion now, double seconds)
    {
        if (before.Dwelling != now.Dwelling || before.Emergency != now.Emergency || before.SignalClear != now.SignalClear
            || before.TargetIsStop != now.TargetIsStop || before.Station != now.Station
            || before.TargetRemaining.HasValue != now.TargetRemaining.HasValue) return true;
        if (before.TargetRemaining is not { } was || now.TargetRemaining is not { } remaining) return false;
        var moved = (before.Speed + now.Speed) / 2 / 3.6 * seconds;
        return Math.Abs(remaining - Math.Max(0, was - moved)) >= MotionJump;
    }
}
