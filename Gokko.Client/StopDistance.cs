using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>ゲームの停車駅1つ（TrainCrewInput の stationList から）。TotalLength はその駅の停止位置を走った距離で（シナリオの番線・両数に合った停目）。
/// Operation は運転停車か。ScenarioPasses は、シナリオでは通過するが列番のダイヤで止まる駅か（<see cref="StopPlan.Apply"/>）。</summary>
public sealed record GameStop(string Name, string StopPosName, bool Stops, double TotalLength, bool Operation = false, bool ScenarioPasses = false)
{
    /// <summary>停車駅の見分け（駅名と停止位置名）。ダイヤの駅名が同じでも、引上線の停目と番線の停目は別の駅として見分ける。</summary>
    public string Key => KeyOf(Name, StopPosName);

    public static string KeyOf(string? name, string? stopPosName) => $"{name}|{stopPosName}";
}

/// <summary>ゲームの信号機1つ（名前・現示・そこまでの距離 m）。</summary>
public sealed record GameSignal(string Name, string Phase, double Distance);

/// <summary>
/// 停目までの距離を出すのに要る、ゲームの今の値。Traveled は走った距離（TrainState.TotalLength）、Speed は km/h、
/// OwnCircuits は自列車のいる軌道回路（なければ空）。Manual は人の運転か（自動運転のブレーキは、番線の保持と過走した駅の扱いを使わない）。
/// </summary>
public sealed record StopDistanceInput(
    double Traveled,
    double Speed,
    int Cars,
    IReadOnlyList<GameStop> Stations,
    IReadOnlyList<GameSignal> Signals,
    IReadOnlyCollection<string> OwnCircuits,
    bool Manual = false);

/// <summary>残り m の確かさ。Rough はゲームの距離から出した値（数 m〜数十 m ずれることがある）、Confirmed は信号機から出した値。</summary>
public enum StopDistanceKind { None, Rough, Confirmed }

/// <summary>
/// 次に止まる停目までの残り（m。行き過ぎていれば負）。Station はダイヤの駅名、Track は実際に入る（入った）番線、
/// ScenarioTrack はシナリオの番線（番線のない駅は ""）。Kind が None なら止まる駅がない（Remaining は使わない）。
/// 記録用: Rough はゲームの距離から出した残り（確定のときも入る。確定との差がずれ）、Signal・SignalDistance は止まる番線の信号機と、
/// そこまでの距離（200m より遠くても、見えていれば入る。見えなければ null）。
/// TrackSeen は、自列車の軌道回路で Track に入ったことを確かめたか（番線の分かれない駅は true）。false なら Track は場内信号機かシナリオからの見込み。
/// </summary>
public sealed record StopDistanceResult(double Remaining, StopDistanceKind Kind, string Station, string Track, string ScenarioTrack,
    double Rough = 0, string? Signal = null, double? SignalDistance = null, string Dir = "", string Key = "", double? Game = null, bool TrackSeen = false)
{
    public static readonly StopDistanceResult Nothing = new(0, StopDistanceKind.None, "", "", "");

    /// <summary>
    /// この残りが、その停車駅（<see cref="GameStop.Key"/>）のものか。自動運転は、目指す駅のものでなければ使わない。
    /// ダイヤの駅名（Station）で比べると、引上線から出る始発で、引上線の停目の残り（停止位置名から読むと駅名は「新野崎」。止まっていればほぼ 0m）を
    /// 新野崎のものと取り違え、引上線で新野崎に着いたことにして、新井川を目指して4番線の停目を通過した（1667）。
    /// </summary>
    public bool IsFor(string key) => Kind != StopDistanceKind.None && Key == key;
}

/// <summary>
/// 次に止まる停目までの残り距離を出す（クライアントの自動運転のブレーキに渡す。サーバーには毎回聞かない）。
///
/// ・ゲームの stationList の停車駅の位置（TotalLength）は、シナリオの番線の、その列車の両数に合った停目（測定記録で確認）。
///   ただし走った距離は実際の道筋なので、シナリオと違う番線を通ると、その先の駅の距離がずれていく。そこで
///   (1) 停目に止まるたびに、そこを起点に付け直す（その駅間のずれだけになり、積み重ならない）
///   (2) 止まる番線の信号機が見えたら、信号機までの距離 − 6両停目の位置 − 両数の停目の距離 で出す（確定）
/// ・実際に入る番線は、自列車の軌道回路がその番線の回路か、その番線に入る場内信号機が R でないかで見分ける。分からなければシナリオの番線
/// ・表（<see cref="StopTargetTable"/>）は GET /api/stop-targets を乗務の初めに1回だけ読む。読めなければ、ゲームの距離だけで出す（ずっと Rough）
/// </summary>
public sealed partial class StopDistance
{
    /// <summary>止まったとみなす速度（km/h）と、止まった駅とみなす残りの幅（m）。</summary>
    private const double StoppedSpeed = 0.5, StoppedWithin = 15;

    /// <summary>この距離（m）より先へ行き過ぎたら、止まらずにその駅を過ぎたとみなして次の駅へ進む。</summary>
    private const double PassedBeyond = 50;

    /// <summary>
    /// 信号機から出すのは、信号機までこの距離（m）以内のときだけ。それより遠いと、ゲームの信号機の距離が実際より短く出ることがある
    /// （測定記録で、200m 以内は ±2.2m、高見沢2番上りの 300〜350m で 9〜23m 短かった）。
    /// </summary>
    private const double SignalTrustedWithin = 200;

    private readonly Dictionary<(string Dir, string Station, string Track), StopTarget> _rows = new();
    private int _doneIndex = -1;
    private double? _anchorScenario, _anchorTraveled;

    /// <summary>信号機から出せた停目（駅の並びの番号・番線・その停目の位置を走った距離で）。</summary>
    private (int Index, string Track, double At)? _confirmed;
    private (int Index, double At)? _gameMark;

    /// <summary>自列車の軌道回路で確かめた番線と、最後に確かめた位置（駅の並びの番号ごと。走った距離で）。軌道回路の情報が途切れたときと、人の運転で番線の軌道回路を外れたときに使う。</summary>
    private readonly Dictionary<int, (string Track, double At)> _seenTracks = new();

    /// <summary>場内信号機で分かった番線（駅の並びの番号ごと）。人の運転で、場内を過ぎてから軌道回路に入るまで使う。</summary>
    private readonly Dictionary<int, string> _signalTracks = new();

    /// <summary>止まらずに停目を過ぎた駅（駅の並びの番号）。次にどこかの駅に止まるまで。</summary>
    private int? _overrun;

    /// <summary>停目の前後 <see cref="PassedBeyond"/> m に止まったことのある駅（駅の並びの番号）。そのあと停目を過ぎても、過走ではなく発車とみなす。</summary>
    private int? _stoppedAround;

    /// <summary>番線の軌道回路を外れても、最後に確かめた位置からこの距離（m）までなら、まだその番線を出ていないとみなす。</summary>
    private const double TrackHeldWithin = 150;

    /// <summary>
    /// ホームの位置を見るための数え方（駅係員の放送の範囲）: 通過する駅も数え、止まった駅も、走り出してから
    /// <see cref="_passedBeyond"/> m 過ぎるまで（最後尾が範囲を抜けるまで）はその駅のままにする。
    /// </summary>
    private readonly bool _platforms;

    private readonly double _passedBeyond = PassedBeyond;

    public StopDistance(StopTargetTable? table) : this(table, false)
    {
    }

    /// <param name="platforms">true: 通過駅も数え、過ぎてから passedBeyond m まではその駅の残りを出す（<see cref="SixCarRemaining"/> と組で使う）。</param>
    public StopDistance(StopTargetTable? table, bool platforms, double passedBeyond = PassedBeyond)
    {
        _platforms = platforms;
        _passedBeyond = passedBeyond;
        foreach (var t in table?.Targets ?? new List<StopTarget>())
            _rows[(t.Dir, t.Station, t.Track)] = t;
    }

    /// <summary>6両停目までの残り（m。r は <see cref="Update"/> の結果。両数の停目までの残りに、両数の停目の位置を足す）。</summary>
    public double SixCarRemaining(StopDistanceResult r, int cars) => r.Remaining + OffsetFor(r, cars);

    /// <summary>表を読む（GET /api/stop-targets）。読めなければ null（そのときもゲームの距離だけで動く）。</summary>
    public static async Task<StopTargetTable?> LoadTableAsync(CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            return await http.GetFromJsonAsync<StopTargetTable>(ServerAddress.Current.TrimEnd('/') + "/api/stop-targets",
                new JsonSerializerOptions(JsonSerializerDefaults.Web), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// 止まっている所が、その停車駅（停目）か（自動運転を入れたときに、どの駅で発車を待っているかを決める）。
    /// ゲームの「次の駅」がその駅なら、ゲームの残り（NextStationDistance）で見る。ほかの駅は、停車駅の一覧の位置（TotalLength）と走った距離で見る。
    /// 一覧の位置だけで見ると、引上線から出る始発で、新野崎の位置が引上線と 30m 以内になっていて（ゲームの残りは 359m）、
    /// 新野崎に止まっていることにしてしまった（1667。次の新井川を目指し、入換で新野崎を通過しようとした）。
    /// </summary>
    public static bool StoppedAt(string name, double totalLength, double traveled, string? nextStation, double nextStationDistance, double within = 30) =>
        name.Length > 0 && name == nextStation ? Math.Abs(nextStationDistance) < within : Math.Abs(totalLength - traveled) < within;

    /// <summary>ゲームの距離から出した値を、信号機から出した値と並べて見るときの、両者のずれの上限（m）。これより離れていれば、ゲームの距離のずれとみなして使わない。</summary>
    public const double GameAgreeWithin = 3;

    /// <summary>
    /// 開く側の表の範囲（停目から手前 before m・先 after m）に止まっているか。信号機から出した値（remaining）と、ゲームの距離から出した値（game）の
    /// どちらかが範囲に入っていれば true（運転士はゲームの停止位置に合わせて止まるが、2つは 1〜2m ずれる。西赤山の 2382B は -2.8m と -1.5m）。
    /// 表に幅がなければ null（判定しない）。
    /// </summary>
    public static bool? WithinDoor(double remaining, double? game, double? before, double? after)
    {
        if (before is not { } b || after is not { } a) return null;
        bool In(double v) => v <= b && -v <= a;
        return In(remaining) || (game is { } g && Math.Abs(g - remaining) <= GameAgreeWithin && In(g));
    }

    /// <summary>起点を捨てる（シナリオが変わった、運転をやり直したなど）。</summary>
    public void Reset()
    {
        _doneIndex = -1;
        _anchorScenario = _anchorTraveled = null;
        _confirmed = null;
        _gameMark = null;
        _seenTracks.Clear();
        _signalTracks.Clear();
        _overrun = _stoppedAround = null;
    }

    /// <summary>
    /// ホームのある側。残りが信号機から確定していて、入った番線を軌道回路で確かめたときだけ引く。
    /// 確かめずにシナリオの番線で引くと、シナリオと違う番線に入ったときに反対側を開けてしまう。
    /// positioned は、残りを自列車の位置から出せたか（<see cref="StopPositionMeter"/>。信号機から確定していなくてもよい）。
    /// </summary>
    public static DoorSide? DoorFor(StopTargetTable? table, StopDistanceResult stop, bool positioned = false) =>
        (positioned || stop.Kind == StopDistanceKind.Confirmed) && stop.Kind != StopDistanceKind.None && table?.FindDoor(stop.Dir, stop.Station, stop.Track) is { } door
        && (door.Track.Length == 0 || stop.TrackSeen) ? door : null;

    /// <summary>
    /// 止まった停目の、シナリオの距離での位置（次の駅までの起点）。シナリオで通過する駅の位置は停目から数十 m ずれることがあるので、
    /// 前の起点から測った距離で決める。起点を付け直す前に呼ぶ（止まっている間に何度呼んでも同じ値になる）。traveled は停目を走った距離で。
    /// </summary>
    private double ScenarioAt(GameStop stop, double traveled) =>
        !stop.ScenarioPasses ? stop.TotalLength
        : _anchorScenario is { } a && _anchorTraveled is { } t ? a + (traveled - t) : traveled;

    /// <summary>今の残り距離。ゲームの値が来るたびに呼ぶ。</summary>
    public StopDistanceResult Update(StopDistanceInput x)
    {
        if (_platforms) return UpdatePlatform(x);

        // 止まった駅にまだいる（起点から動いていない）間は、その駅の残りを出し続ける
        if (_doneIndex >= 0 && _doneIndex < x.Stations.Count && _anchorTraveled is { } at && x.Speed < StoppedSpeed && Math.Abs(x.Traveled - at) < 1)
            return Compute(x, _doneIndex);

        // 止まった駅の停目へ、後退して戻ってきて止まった（過走のあと）: その駅に止まり直したことにする。
        // しないと、一度止まった駅は済んだことになっていて、次の駅を目指したまま、戻った駅で止まった扱いにならない（西赤山の過走）
        if (_doneIndex >= 0 && _doneIndex < x.Stations.Count && x.Speed < StoppedSpeed)
        {
            var back = Compute(x, _doneIndex);
            if (Math.Abs(back.Remaining) <= StoppedWithin)
            {
                _anchorScenario = ScenarioAt(x.Stations[_doneIndex], x.Traveled + back.Remaining);
                _anchorTraveled = x.Traveled + back.Remaining;
                _overrun = null;
                return back;
            }
            // 停目を大きく過ぎて止まったが、まだその駅の番線にいる: 次の駅の手前ではなく、その駅の過走として扱う
            if (x.Manual && _overrun == _doneIndex && back.Remaining < 0 && InTrack(x, back)) return back;
        }

        while (true)
        {
            var target = NextStop(x.Stations);
            if (target < 0) return StopDistanceResult.Nothing;

            var r = Compute(x, target);
            if (x.Speed < StoppedSpeed && Math.Abs(r.Remaining) <= StoppedWithin)
            {
                // 止まった: ここを起点にする（止まっている間はこの駅の残りを出し続け、走り出したら次の駅へ）
                _doneIndex = target;
                _anchorScenario = ScenarioAt(x.Stations[target], x.Traveled + r.Remaining);
                _anchorTraveled = x.Traveled + r.Remaining;
                _overrun = null;
                return r;
            }
            if (r.Remaining < -PassedBeyond)
            {
                _doneIndex = target; // 止まらずに過ぎた。起点はそのまま
                _overrun = _stoppedAround == target ? null : target;
                continue;
            }
            if (x.Speed < StoppedSpeed && r.Remaining <= PassedBeyond) _stoppedAround = target;
            return r;
        }
    }

    /// <summary>
    /// ホームの位置（<see cref="_platforms"/>）: 通過駅も含めて、まだ過ぎきっていないいちばん手前の駅の残り。
    /// 止まったらそこを起点にする（ゲームの距離のずれを駅間だけにするのは止まる駅の数え方と同じ）が、走り出してもすぐ次の駅へは進まない。
    /// </summary>
    private StopDistanceResult UpdatePlatform(StopDistanceInput x)
    {
        while (true)
        {
            var target = NextStop(x.Stations);
            if (target < 0) return StopDistanceResult.Nothing;
            var r = Compute(x, target);
            if (x.Speed < StoppedSpeed && Math.Abs(r.Remaining) <= StoppedWithin && x.Stations[target].Stops)
            {
                _anchorScenario = ScenarioAt(x.Stations[target], x.Traveled);
                _anchorTraveled = x.Traveled;
            }
            if (r.Remaining < -_passedBeyond)
            {
                _doneIndex = target;
                continue;
            }
            return r;
        }
    }

    /// <summary>まだ止まっていない、いちばん手前の停車駅（なければ -1）。ホームの位置を見るときは通過駅も。</summary>
    private int NextStop(IReadOnlyList<GameStop> stations)
    {
        for (var i = _doneIndex + 1; i < stations.Count; i++)
            if (stations[i].Stops || _platforms) return i;
        return -1;
    }

    private StopDistanceResult Compute(StopDistanceInput x, int index)
    {
        var stop = x.Stations[index];
        var (station, scenarioTrack, dir) = ParseStopPos(stop.StopPosName, stop.Name);
        var (track, seen) = ActualTrack(x, index, station, dir, scenarioTrack);
        var actual = Find(dir, station, track);

        // (1) ゲームの距離。止まった駅を起点に、その駅間の距離だけ使う（確定のときも、比べられるように Rough に入れて返す）
        var rough = _anchorScenario is { } a && _anchorTraveled is { } t
            ? stop.TotalLength - a - (x.Traveled - t)
            : stop.TotalLength - x.Traveled;
        if (track != scenarioTrack && Find(dir, station, scenarioTrack) is { } scenario && actual != null)
            rough += scenario.OffsetFor(x.Cars) - actual.OffsetFor(x.Cars); // ゲームの値はシナリオの番線の停目。入る番線の停目に直す

        // ゲームの距離から出した停目の位置（走った距離で）。止まった（過ぎた）駅は、止まったときの起点の付け直しで動かないよう、その直前の値で固定する。
        // 車掌の「停目の範囲」の判定で、信号機から出した値と並べて見る（両者は 1〜2m ずれることがある）
        if (_doneIndex != index || _gameMark is not { } gm || gm.Index != index) _gameMark = (index, x.Traveled + rough);
        var game = _gameMark!.Value.At - x.Traveled;

        // (2) 止まる番線の信号機が見えていれば、信号機から出す
        var signal = actual?.Signal is { } name ? x.Signals.FirstOrDefault(s => s.Name == name) : null;
        if (actual != null && signal is { Distance: <= SignalTrustedWithin })
        {
            var sixCar = actual.After is { } after ? signal.Distance + after : signal.Distance - (actual.Before ?? 0);
            var confirmed = sixCar - actual.OffsetFor(x.Cars);
            _confirmed = (index, track, confirmed + x.Traveled);
            return new StopDistanceResult(confirmed, StopDistanceKind.Confirmed, station, track, scenarioTrack, rough, signal.Name, signal.Distance, dir, stop.Key, game, seen);
        }
        // 一度信号機から出せた駅・番線は、信号機が見えなくなっても（場内を過ぎた、ゲームの信号機の知らせが途切れた）走った距離で数え続ける
        if (_confirmed is { } c && c.Index == index && c.Track == track)
            return new StopDistanceResult(c.At - x.Traveled, StopDistanceKind.Confirmed, station, track, scenarioTrack, rough, signal?.Name, signal?.Distance, dir, stop.Key, game, seen);

        return new StopDistanceResult(rough, StopDistanceKind.Rough, station, track, scenarioTrack, rough, signal?.Name, signal?.Distance, dir, stop.Key, game, seen);
    }

    /// <summary>
    /// 実際に入る（入った）番線と、それを軌道回路で確かめたか。自列車の軌道回路 → 前に確かめた番線 → 開いている場内信号機 →
    /// 前に場内信号機で分かった番線 → シナリオの番線 の順に見る。
    /// 自動運転（Manual でない）では、前に確かめた番線は軌道回路の情報が途切れたときだけ使い、前に場内信号機で分かった番線は使わない。
    /// </summary>
    private (string Track, bool Seen) ActualTrack(StopDistanceInput x, int index, string station, string dir, string scenarioTrack)
    {
        var rows = _rows.Values.Where(r => r.Dir == dir && r.Station == station && r.Track.Length > 0).ToList();
        if (rows.Count == 0) return (scenarioTrack, scenarioTrack.Length == 0);
        if (rows.FirstOrDefault(r => r.Circuit != null && x.OwnCircuits.Contains(r.Circuit)) is { } inside)
        {
            // 同じ駅が続けて並ぶ入換（番線を変える）では、出る前の番線の軌道回路にいる間の番線を、次に入る番線として残さない
            if (!x.Manual || !LeavingSameStation(x, index, station, dir, inside.Track)) _seenTracks[index] = (inside.Track, x.Traveled);
            return (inside.Track, true);
        }
        if (_seenTracks.TryGetValue(index, out var known)
            && (x.Manual ? Math.Abs(x.Traveled - known.At) <= TrackHeldWithin : x.OwnCircuits.Count == 0)) return (known.Track, true);
        // 場内信号機は、1つの番線だけに入るものだけ使う（館浜 5L のように、どの番線にも入る場内では番線が分からない）
        var shared = rows.SelectMany(r => r.ArriveSignals).GroupBy(n => n).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var open = rows
            .SelectMany(r => r.ArriveSignals.Where(n => !shared.Contains(n)).Select(name => (Row: r, Signal: x.Signals.FirstOrDefault(s => s.Name == name))))
            .Where(p => p.Signal != null && p.Signal.Phase.Length > 0 && p.Signal.Phase != "R" && p.Signal.Phase != "None")
            .OrderBy(p => p.Signal!.Distance)
            .FirstOrDefault();
        if (open.Row != null) _signalTracks[index] = open.Row.Track;
        else if (x.Manual && _signalTracks.TryGetValue(index, out var entered)) return (entered, false);
        return (open.Row?.Track ?? scenarioTrack, false);
    }

    /// <summary>1つ前の停車駅も同じ駅・方向で、そこで確かめた番線と同じか（まだ前の番線を出ていない）。</summary>
    private bool LeavingSameStation(StopDistanceInput x, int index, string station, string dir, string track)
    {
        if (_doneIndex < 0 || _doneIndex >= index || !_seenTracks.TryGetValue(_doneIndex, out var before) || before.Track != track) return false;
        var (s, _, d) = ParseStopPos(x.Stations[_doneIndex].StopPosName, x.Stations[_doneIndex].Name);
        return s == station && d == dir;
    }

    /// <summary>自列車が、r の駅・番線の軌道回路にいるか。軌道回路の情報が途切れていれば、前に確かめた番線がまだ使えるかで見る。</summary>
    private bool InTrack(StopDistanceInput x, StopDistanceResult r) =>
        x.OwnCircuits.Count == 0 ? r.TrackSeen && r.Track.Length > 0
            : Find(r.Dir, r.Station, r.Track)?.Circuit is { } circuit && x.OwnCircuits.Contains(circuit);

    /// <summary>その駅・番線の行。番線の行がなければ、番線のない行。</summary>
    /// <summary>
    /// 入る番線とシナリオの番線の、制限速度の変わり目（自列車からの距離 m・km/h）。r は今の残り（<see cref="Update"/> の結果）。
    /// 番線がシナリオと同じ・どちらかの記録がないときは null（ゲームの制限をそのまま使う）。距離は6両停目を目印にする（シナリオの番線も同じ目印で見る）。
    /// </summary>
    public (List<(double Dist, double Kmh)> Actual, List<(double Dist, double Kmh)> Scenario)? RouteLimits(StopDistanceResult r, int cars)
    {
        if (r.Kind == StopDistanceKind.None || r.Track == r.ScenarioTrack || r.Track.Length == 0) return null;
        if (Find(r.Dir, r.Station, r.Track) is not { Limits.Count: > 0 } actual || actual.Track != r.Track) return null;
        if (Find(r.Dir, r.Station, r.ScenarioTrack) is not { Limits.Count: > 0 } scenario || scenario.Track != r.ScenarioTrack) return null;
        var six = r.Remaining + actual.OffsetFor(cars); // 6両停目までの残り
        return (actual.Limits.Select(l => (six - l.Before, l.Kmh)).ToList(), scenario.Limits.Select(l => (six - l.Before, l.Kmh)).ToList());
    }

    /// <summary>
    /// 止まる両数の停目が、0m の停目から何 m 手前か（スマホの車掌盤の停目のバー。0m までの残り = 残り + この値）。
    /// 停目の表は 0m の停目からの距離で書いてある。表がなければ 0（0m の停目を両数の停目とみなす）。
    /// </summary>
    public double OffsetFor(StopDistanceResult r, int cars) =>
        r.Kind == StopDistanceKind.None ? 0 : Find(r.Dir, r.Station, r.Track)?.OffsetFor(cars) ?? 0;

    /// <summary><see cref="OffsetFor"/> と同じ。停目の表にその駅の行がなければ null。</summary>
    public double? MarkerOffset(StopDistanceResult r, int cars) =>
        r.Kind == StopDistanceKind.None ? null : Find(r.Dir, r.Station, r.Track)?.OffsetFor(cars);

    private StopTarget? Find(string dir, string station, string track) =>
        track.Length > 0 && _rows.TryGetValue((dir, station, track), out var row) ? row
        : _rows.TryGetValue((dir, station, ""), out var any) ? any : null;

    [GeneratedRegex(@"^(?<name>.+?)駅?(?:(?<track>\d+)番)?(?<dir>上り|下り)$")]
    private static partial Regex StopPosPattern();

    /// <summary>
    /// 停止位置名（「高見沢駅1番下り」「江ノ原信号場下り」「江ノ原検車区11番上り」）を、ダイヤの駅名・番線・方向（"up"・"down"）に分ける。
    /// 読めなければ駅名はゲームの駅名、番線は ""、方向は ""。
    /// </summary>
    public static (string Station, string Track, string Dir) ParseStopPos(string stopPosName, string gameName)
    {
        var m = StopPosPattern().Match(stopPosName ?? "");
        var name = m.Success ? m.Groups["name"].Value : gameName ?? "";
        if (name.StartsWith("江ノ原検車区", StringComparison.Ordinal) || name.StartsWith("江ノ原車庫", StringComparison.Ordinal)) name = "江原検";
        return (name, m.Success ? m.Groups["track"].Value : "", !m.Success ? "" : m.Groups["dir"].Value == "上り" ? "up" : "down");
    }
}
