using System.Globalization;
using Gokko.Common;
using TrainCrew;

namespace Gokko.Client;

/// <summary>
/// 自動運転（車掌モードの［自動運転］。運転士がいない列車で、自分のゲームのノッチを決める）。サーバーには何も聞かない。
/// ・止まる位置: 次の停車駅の停目までの残り（<see cref="StopDistance"/> が出す。入る番線・両数に合った停目。通過駅は使わない）。
///   確定（信号機から出した値）か、シナリオどおりの番線なら停目をめがけ、シナリオと違う番線でおおまかなうちは少し手前をめがける
/// ・発車: ドアが閉まっていて、車掌のブザー（発車の合図）が鳴り始めたら。運転停車（ドアを開けない停車）は発車時刻に出る。
///   発車時刻は、ダイヤ運転中はサーバーの時刻（Step の planDeparture。時刻がなければブザーでだけ出る）、ほかはシナリオの時刻
/// ・走り方: いつも制限速度いっぱい（入換は 25km/h）まで力行して惰行する。次の停車駅の着時刻に余裕があるときは、
///   惰行から力行に戻る速度を下げて長く惰行する（目指す速度は下げない）。遅れている・着時刻が分からないときは少し下がったら力行する。
///   着時刻は、ダイヤ運転中はサーバーの発車時刻からの見込み（Step の planArrival）、ほかはシナリオの時刻
/// ・ATS のパターン表示中: 表示の理由がもう速度に入れてある（速度制限の照査・先の制限・停止位置）なら力行する。分からなければ 15km/h を超えて力行しない
/// ・守るもの: 制限速度・先の制限・ATS の速度と「接近」・前方の停止信号・注意（Y）・警戒（YY）・減速（YG）の信号機を過ぎる速度
/// ・止まり方: 停目の手前で速度を落とさず、走ってきた速さのまま停止パターン（B5 の目安）に当たったところで入れ始める。
///   段を変えたら効ききるまで 2秒保ち、そのあと実際の減速度で止まる位置を見込んで、はっきりずれたときだけ段を変える（B5 → B3 のように下げる）。
///   8km/h からは B2 で止める（B1 は抑速ブレーキの列車があるので使わない）。目安と実際の効き方の比は走りながら覚える
/// 常用最大は B7（B8 は直通非常なので使わない）。
/// </summary>
public sealed class AutoDriver
{
    private const int MaxBrake = 7;            // 常用最大（B8 は直通非常なので使わない）
    private const int HoldBrake = 5;           // 止まっている間のブレーキ（止まりきってから入れる。発車のときは力行に移るときにゆるむ）
    private const int MaxPower = 5;            // 力行の一番強い段の見込み
    private const double ShuntSpeed = 25;      // 入換で動くときの速度の上限（km/h）
    private const double LimitMargin = 2;      // 制限速度・ATS の速度より、これだけ下を上限にする（km/h）
    private const double MinRestricted = 5.1;  // 速度規制で目指す速度の下限（発車の条件が 5km/h 超なので、それより少し上。km/h）
    private const double DefaultLead = 500;    // 駅構内の速度規制で、先頭から停止位置までの長さが届かないとき（古いサーバー）の見込み（m）
    private const double PlanDecel = 2.0;      // 先の制限・停止信号まで減速しきれるかを見るときの減速度（km/h/s）
    private const double PlanMargin = 20;      // 同じく、減速しきるのに要る距離に足す余裕（m）
    private const int PatternNotch = 5;        // この段の目安の減速度（2.8km/h/s）が要るようになったら入れ始める（停目からの距離で決まるので両数によらない。4両停目なら 80m 手前 40km/h、6両停目なら 120m 手前 50km/h 前後）。
                                               // 覚えた効き方が目安より弱い列車は、足りる段（B6 など）を選ぶ（運転士の基本制動 B4＝ゲームの B5、足りなければ1段上げる）
    private const double DefaultLag = 0.8;     // ブレーキが効き始めるまでの遅れ（秒）の目安。見込みの表に形式の値があればそれ
    private const int DefaultHoldMs = 2000;    // 段を変えたら、これだけは保つ（ブレーキシリンダの圧が上がって効ききるまで。行ったり来たりしない）。表に遅れがあれば遅れ＋1.2秒
    private const double StopTolerance = 1.0;  // 保ったあと、このままの減速度で止まる位置の見込みがこれ以上ずれたら段を変える（m）
    private const double FinalSpeed = 5;       // この速度（km/h）からは B2 で止める（それまでは B5 前後を保つ。人の運転の記録で、10m 手前でも 12km/h・B5）（B1 は抑速ブレーキの列車があるので使わない）
    private const int FinalNotch = 2;
    private const double SteadyFactor = 1.0;   // 効ききったあとの減速度 ÷ 目安（本番の記録で、効ききった減速度は目安とほぼ同じだった）
    private const double StepBand = 0.1;       // 段を選ぶときの余裕（km/h/s）
    private const double SignalMargin = 15;    // 停止信号の、これだけ手前に止まる（m）
    private const double RoughMargin = 10;     // シナリオと違う番線で、停目までの残りがおおまかなうちは、これだけ手前をめがける（m。確定すれば外す）
    private const double JumpMeters = 2;       // 停目までの残りが1周期でこれ以上変わったら、すぐ段を合わせ直す（m）
    private const double CoastBand = 8;        // 惰行で、目指す速度よりこれだけ下がったら、また力行する（km/h）
    private const double ScheduleFactor = 1.25; // 間に合う平均の速さに掛ける（加速・減速の分、巡航は平均より速くする）
    private const double EarlyResume = 0.75;   // 余裕があるとき、また力行する速度は、目指す速度のこの割合より下げない
    private const double PatternFreeSpeed = 15; // ATS のパターン表示中も、この速度（km/h）までは力行する
    private const double PatternRange = 700;   // パターン表示は、先の制限（P）・止まる位置（停P）がこの距離（m）以内なら、それが理由とみなす
    private const double StopBias = 0.4;       // 停目より、これだけ先をめがける（試験で、どの駅も 0.3〜1.0m 手前に止まったため。m）
    private const double YellowSpeed = 45;     // 注意（Y）の信号機を過ぎるときの速度（km/h）
    private const double DoubleYellowSpeed = 25; // 警戒（YY）の信号機を過ぎるときの速度（km/h）
    private const double YellowGreenSpeed = 80; // 減速（YG）の信号機を過ぎるときの速度（km/h）

    /// <summary>
    /// 段ごとの減速度の目安（km/h/s。平坦・VVVF 車で、この段でブレーキをかけ続けて止まれる値。ブレーキの遅れ込み）。
    /// 「残り何両でこの速度ならこの段で止まれる」の目安（1両 20m）から出した値で、運転の記録の値とも合う。添字が段（0・1 は使わない）
    /// </summary>
    internal static readonly double[] BrakeDecel = [0, 0, 1.0, 1.65, 2.27, 2.8, 3.4, 3.8];

    private int _lastStopIndex = -2;           // 最後に止まった（発車を待っている）停車駅の番号。-2 はまだ決めていない
    private bool _departOk;                    // 発車してよい（ブザーが鳴った・運転停車の発車時刻）
    private bool _waitStart;                   // 始めたとき、どの停車駅にもいない（引上線など）で、次が最初の停車駅: 発車の合図（ブザー）を待つ
    private bool _shunting;                    // 終着から入換で動いている
    private long _shuntMs;                     // 入換で動き始めた時刻
    private string _dia = "";                  // 今のダイヤ名（変わったら停車駅を数え直す）
    private bool _powering;
    private double _signalCap = double.PositiveInfinity; // 注意・警戒の信号機を過ぎてから、次の信号機が見えるまでの速度の上限
    private bool _stopping;
    private int _brake;
    private long _brakeMs;
    private double _lastTarget = double.NaN; // 前の周期の、止まる位置までの残り（m）
    private long _lastTargetMs;
    private double _gain = 1.0;                // 実際の減速度 ÷ 目安（走りながら覚える）
    private List<Station> _stations = [];
    private readonly Queue<(long Ms, float Speed)> _speeds = new();

    /// <summary>覚えたブレーキの効き方（実際の減速度 ÷ 目安。ランカーブに残す）。</summary>
    public double Gain => _gain;

    /// <summary>
    /// ランカーブから集計した見込みの値（形式ごとの段の効き方・効き始めの遅れ、駅ごとの補正）。乗務を始めたときにサーバーから1回だけ読む。
    /// なければ（読めなかった・まだ集計していない）目安で走る。
    /// </summary>
    public BrakeProfileTable? Profiles { get; set; }

    /// <summary>今の駅で、停目までの残りに足している補正（m。ランカーブに残す）。</summary>
    public double StopOffset { get; private set; }

    private BrakeProfile? _profile;  // 今の形式の効き方（表になければ null）
    private string? _profileModel; // 効き方を選んだ形式（まだ選んでいなければ null）
    private double BrakeLag => _profile is { LagSec: > 0 } p ? Math.Clamp(p.LagSec, 0.3, 2.0) : DefaultLag;
    private long HoldMs => _profile is { LagSec: > 0 } p ? (long)Math.Clamp(p.LagSec * 1000 + 1200, 1500, 3000) : DefaultHoldMs;

    /// <summary>サーバーから届いた、この列車に関係する速度規制（なければ null）。</summary>
    public IReadOnlyList<SpeedRestrictionView>? Restrictions { get; set; }

    /// <summary>今していること（操作盤に出す）。</summary>
    public string Note { get; private set; } = "";

    /// <summary>
    /// 目指す速度（km/h）。停目・停止信号に向けて止まりにいっている間は null、止めている間は 0。ランカーブに残すためのもので、走り方には使わない。
    /// </summary>
    public double? TargetSpeed { get; private set; }

    /// <summary>目指す速度を決めたもの（「制限」「先の制限」「信号の現示」「ATS P」など。ランカーブに残す）。</summary>
    public string TargetReason { get; private set; } = "";

    /// <summary>
    /// 1周期ぶん。返すのは力行・ブレーキの段（どちらかは 0）。
    /// stop: 停目までの残り（<see cref="StopDistance.Update"/> の結果）。departSignal: 車掌のブザーが今鳴り始めた。emergency: 車掌の非常ブレーキが入っている。
    /// planArrival: 駅名から着時刻を出す。null ならシナリオの着時刻を使う。渡したときはその値だけを使う（null が返れば着時刻は分からない）。
    /// planDeparture: 駅名から発車時刻を出す。扱いは planArrival と同じで、null が返れば発車時刻は分からない（ブザーでだけ出る）。
    /// </summary>
    public (int Power, int Brake) Step(TciState s, TrainState raw, IReadOnlyList<SignalInfo> signals, StopDistanceResult stop, bool departSignal, bool emergency, long now,
        (List<(double Dist, double Kmh)> Actual, List<(double Dist, double Kmh)> Scenario)? routeLimits = null,
        Func<string, TimeSpan?>? planArrival = null, Func<string, TimeSpan?>? planDeparture = null)
    {
        var accel = Accel(now, s.Speed); // km/h/s（減速はマイナス）
        // 停車駅の一覧は途中で届かなくなることがあるので、前に届いたものを使い続ける
        if (raw.stationList is { Count: > 0 } list) _stations = list.ToList();
        var stations = _stations;
        // 形式が変わったら（運転を始めた・別の列車）、見込みの表からその形式の効き方を選び直す
        var model = raw.CarStates is { Count: > 0 } cars ? cars[0].CarModel ?? "" : "";
        if (model != _profileModel)
        {
            _profileModel = model;
            _profile = Profiles?.Models.FirstOrDefault(p => p.Model == model);
        }
        // ダイヤが変わった（終着で折り返した・入換の列番になった）: 停車駅の並びが変わるので、止まった駅から数え直す
        if ((raw.diaName ?? "") != _dia)
        {
            _dia = raw.diaName ?? "";
            _lastStopIndex = -2;
            _stopping = false; // 入換で動いている間は、そのまま（入換の列番に変わることがある）
            if (raw.stationList is { Count: > 0 } fresh) _stations = fresh.ToList();
            stations = _stations;
        }
        var pos = raw.TotalLength;
        if (stations.Count == 0) return Hold("停車駅の一覧を待っています", MaxBrake); // 届くまでは走らない（止まる駅が分からない）

        if (_lastStopIndex == -2)
        {
            // 始めたとき: 止まっていて、近くに停車駅があれば、その駅で発車を待っているものとする。
            // 近いかは、ゲームの「次の駅」ならその残りで見る（停車駅の一覧の位置だけで見ると、引上線から出る始発で、
            // 引上線にいるのに新野崎に止まっていることにして新井川を目指し、入換で新野崎を通過しようとした。1667）
            _lastStopIndex = -1;
            _waitStart = false;
            if (s.Speed < 0.5f)
            {
                for (var i = 0; i < stations.Count; i++)
                    if (stations[i].stopType != StopType.Passing
                        && StopDistance.StoppedAt(stations[i].Name ?? "", stations[i].TotalLength, pos, s.NextStation, s.NextStationDistance)) _lastStopIndex = i;
                _waitStart = _lastStopIndex < 0;
            }
        }

        if (emergency)
        {
            _departOk = false; // 緩めたあとは、また発車の合図（ブザー）を待つ
            _stopping = false;
            return Hold("車掌の非常ブレーキ", MaxBrake);
        }

        // 次の停車駅（通過駅は飛ばす）
        var target = -1;
        for (var i = Math.Max(0, _lastStopIndex + 1); i < stations.Count; i++)
        {
            if (stations[i].stopType == StopType.Passing) continue;
            // まだどの駅にも止まっていなければ、もう過ぎた駅は飛ばす（ゲームの「次の駅」は、位置がずれていても飛ばさない）
            if (_lastStopIndex < 0 && stations[i].Name != s.NextStation && stations[i].TotalLength < pos - 15) continue;
            target = i;
            break;
        }
        // ゲームの「次の駅」が停車駅で、まだ先にある（残り 5m より先）なら、それより先の駅は目指さない。
        // 止まった駅の決め方（一覧の位置・入れた瞬間の判断）がずれても、ゲームが「次は新野崎」と言っている間は新野崎に止まる
        // （1667: 引上線から4番線への入換で、新野崎に止まったことになっていて、新井川を目指して4番線の停目を通過した）
        var gameNext = s.NextStationDistance > 5 ? stations.FindIndex(x => x.Name == s.NextStation && x.stopType != StopType.Passing) : -1;
        if (gameNext >= 0 && target > gameNext)
        {
            target = gameNext;
            if (_lastStopIndex >= gameNext)
            {
                if (!_departOk) _waitStart = true; // まだ発車の合図を受けていなければ、ブザーを待つ
                _lastStopIndex = gameNext > 0 ? stations.FindLastIndex(gameNext - 1, x => x.stopType != StopType.Passing) : -1;
            }
        }
        // 発車の合図を待つのは、次が最初の停車駅のとき（引上線から出る始発）だけ。途中の信号待ちで入れたときは待たない
        if (_waitStart && target != stations.FindIndex(x => x.stopType != StopType.Passing)) _waitStart = false;

        var dStop = double.PositiveInfinity;
        var targetName = "";
        var confirmed = true;
        if (target >= 0)
        {
            var st = stations[target];
            targetName = st.Name ?? "";
            // 停目までの残りが、この駅のものならそれを使う（止まった直後は、まだ止まった駅の残りが来る）。なければゲームの値
            double meters = s.NextStation == targetName ? s.NextStationDistance : st.TotalLength - pos;
            // 目指す駅（駅名と停止位置名が同じ停車駅）の残りのときだけ。ダイヤの駅名だけで比べると、引上線の停目の残りを新野崎のものと取り違える（1667）
            if (stop.IsFor(GameStop.KeyOf(st.Name, st.StopPosName)))
            {
                meters = stop.Remaining;
                confirmed = stop.Kind == StopDistanceKind.Confirmed || stop.Track == stop.ScenarioTrack;
            }
            // 駅ごとの補正（自動運転がこの駅・番線でいつも手前・先に止まる分を打ち消す。確定のときだけ）
            StopOffset = confirmed && Profiles?.Stops.FirstOrDefault(c => c.StopPosName == (st.StopPosName ?? "") && c.Track == stop.Track) is { } corr ? corr.Offset : 0;
            dStop = meters + StopOffset + (confirmed ? StopBias : -RoughMargin);
        }

        // 止まっている
        if (s.Speed < 0.3f && !_powering)
        {
            // 停目に着いた（おおまかなら、余裕を取って手前に止まったところも着いたとみなす）
            if (target >= 0 && dStop < 15)
            {
                _lastStopIndex = target;
                _departOk = false;
                _waitStart = false;
                _stopping = false;
                return Hold(confirmed ? $"{targetName} に停車（残り {dStop - StopBias:0.0}m）" : $"{targetName} に停車（停目の位置はおおまか）", HoldBrake);
            }

            if (target < 0)
            {
                // 終着: 入換の進路が開いて（いちばん手前の信号機が停止でない）、車掌のブザーが鳴ったら、入換で動く（25km/h まで。停止信号の手前で止まる）。
                // 止まったら、また進路とブザーを待つ
                if (_shunting && now - _shuntMs > 5000) _shunting = false;
                var open = OnRoute(signals).FirstOrDefault() is { } first0 && !IsStop(first0.phase);
                if (!_shunting && departSignal && s.AllClose && open)
                {
                    _shunting = true;
                    _shuntMs = now;
                }
                if (!_shunting) return Hold(open ? "終着（入換の進路が開いています。ブザーで動きます）" : "終着", HoldBrake);
            }

            // 発車を待つ（引上線などから出る始発は、どの駅にも止まっていないが、ブザーで動く）
            if (_waitStart && !_departOk)
            {
                if (departSignal && s.AllClose) _departOk = true;
                else return Hold(!s.AllClose ? "ドアが開いています" : "発車の合図（ブザー）を待っています", HoldBrake);
            }
            if (_lastStopIndex >= 0 && !_departOk)
            {
                var here = stations[_lastStopIndex];
                var depTime = planDeparture != null ? planDeparture(here.Name ?? "") : here.DepTime;
                double? wait = depTime is { } at ? Seconds(at - raw.NowTime) : null; // 発車時刻まで（秒）。分からなければ null
                if (departSignal && s.AllClose) _departOk = true;
                else if (here.stopType == StopType.StopForOperation && s.AllClose && wait <= 0) _departOk = true;
                if (!_departOk)
                {
                    var dep = wait is not { } w ? "" : w > 0 ? $"（発車まで {w:0}秒）" : "（発車時刻を過ぎています）";
                    return Hold((!s.AllClose ? "ドアが開いています" : "発車の合図（ブザー）を待っています") + dep, HoldBrake);
                }
            }
        }

        if (!s.AllClose) return Hold("ドアが開いています", MaxBrake);

        // 前方の停止信号
        var dSignal = double.PositiveInfinity;
        var signalName = "";
        signals = OnRoute(signals);
        foreach (var sig in signals)
        {
            if (!IsStop(sig.phase) || sig.distance < 0) continue;
            if (sig.distance - SignalMargin < dSignal)
            {
                dSignal = sig.distance - SignalMargin;
                signalName = sig.name ?? "";
            }
        }

        // 注意（Y）・警戒（YY）・減速（YG）の信号機: その先の信号機は停止かもしれない（信号機は手前 200〜350m からしか見えない）。
        // 信号機までに決めた速度まで落とし、過ぎたら次の信号機が見えるまでその速度を超えない
        var first = signals.Where(x => x.distance >= 0).OrderBy(x => x.distance).FirstOrDefault();
        var vSignal = double.PositiveInfinity;
        if (first != null)
        {
            var cap = Caution(first.phase);
            if (double.IsInfinity(cap)) _signalCap = double.PositiveInfinity; // 次の信号機が進行
            else
            {
                vSignal = Math.Sqrt(cap * cap + 7.2 * PlanDecel * Math.Max(0, first.distance - 10));
                if (first.distance < 30) _signalCap = cap;
            }
        }
        vSignal = Math.Min(vSignal, _signalCap);

        // 今出してよい速度（制限速度・ATS・先の制限）
        // 進路ごとの制限: 入る番線がシナリオと違うと、ゲームの制限はシナリオの番線の進路のもの（分岐の 40km/h など）。
        // その駅の前後（記録のある範囲）では、ゲームの制限の代わりに、入る番線の記録の制限を使う
        UpdateZones(stop, routeLimits, pos);
        var trainLength = (raw.CarStates?.Count ?? 6) * 20.0;
        var zone = _zones.FirstOrDefault(z => pos >= z.From && pos - trainLength <= z.To);
        double limit = s.SpeedLimit > 0 ? s.SpeedLimit : 120f;
        if (zone != null && Math.Min(zone.At(pos), zone.At(pos - trainLength)) is var za && !double.IsInfinity(za)) limit = za; // 最後尾が抜けるまで低い方。記録の手前ならゲームの制限
        var reason = zone != null && !double.IsInfinity(Math.Min(zone.At(pos), zone.At(pos - trainLength))) ? "番線の制限" : "制限";
        if (s.AtsSpeed > 0 && s.AtsSpeed < limit) reason = "ATS 照査速度";
        if (s.AtsSpeed > 0) limit = Math.Min(limit, s.AtsSpeed);
        var vAllow = limit - LimitMargin;
        // v が今の上限より低ければ、そちらを上限にして理由を替える
        void Lower(ref double speed, double v, string why)
        {
            if (v >= speed) return;
            speed = v;
            reason = why;
        }
        foreach (var z in _zones)
            foreach (var (abs, kmh) in z.Actual)
                if (abs > pos && abs - pos < 1500)
                    Lower(ref vAllow, Math.Sqrt(Math.Pow(Math.Max(0, kmh - LimitMargin), 2) + 7.2 * PlanDecel * Math.Max(0, abs - pos - PlanMargin)), "先の番線の制限");
        var nextInZone = s.NextSpeedLimitDistance >= 0 && _zones.Any(z => pos + s.NextSpeedLimitDistance >= z.From - 30 && pos + s.NextSpeedLimitDistance <= z.To + 30);
        if (s.NextSpeedLimit >= 0 && s.NextSpeedLimitDistance >= 0 && !nextInZone)
        {
            var vn = Math.Max(0, s.NextSpeedLimit - LimitMargin);
            Lower(ref vAllow, Math.Sqrt(vn * vn + 7.2 * PlanDecel * Math.Max(0, s.NextSpeedLimitDistance - PlanMargin)), "先の制限");
        }
        Lower(ref vAllow, vSignal, "信号の現示");
        // 司令員の速度規制。範囲に入っているか（最後尾が抜けるまで）はサーバーが軌道回路で見る。先のものは範囲の先頭までに減速する
        foreach (var r in Restrictions ?? [])
        {
            if (r.Lifted) continue;
            var vr = Math.Max(MinRestricted, r.Kmh - LimitMargin);
            if (r.Inside) Lower(ref vAllow, vr, "速度規制");
            else if (RestrictionStart(r, stations) is { } start)
                Lower(ref vAllow, Math.Sqrt(vr * vr + 7.2 * PlanDecel * Math.Max(0, start - pos - PlanMargin)), "先の速度規制");
        }
        var atsWarning = s.AtsBrake || s.AtsState.Contains("接近");
        // ATS のパターン（P・停P・終端P）の表示中
        var atsPattern = !atsWarning && s.AtsState.Length > 0 && s.AtsState != "無表示";

        // 止まる位置（停目か停止信号の近い方）
        var dTarget = Math.Min(dStop, dSignal);
        var what = dSignal < dStop ? $"{signalName} の手前" : targetName;
        // 1周期で進んだ分より大きく変わった: 停目までの残りが付け直された（信号機が見えて確定した、など）か、停止信号が出た・消えた
        var jumped = !double.IsNaN(_lastTarget) && Math.Abs(dTarget - (_lastTarget - s.Speed / 3.6 * (now - _lastTargetMs) / 1000.0)) > JumpMeters;
        _lastTarget = double.IsInfinity(dTarget) ? double.NaN : dTarget;
        _lastTargetMs = now;
        // 止まり方: 停目の手前の「減速しきる点」（そこから B2 で FinalSpeed から止まりきれる距離 df）までに FinalSpeed へ落とし、そこから B2 で止める。
        // need は減速しきる点までに要る減速度（目安は効き始めの遅れ込みなので、遅れの分は引かない）。FinalSpeed 以下では停目までに要る減速度
        var v = (double)s.Speed;
        var df = FinalSpeed * FinalSpeed / (7.2 * Steady(FinalNotch));
        var dMain = dTarget - df;
        var need = v > FinalSpeed
            ? (dMain > 0.3 ? (v * v - FinalSpeed * FinalSpeed) / (7.2 * dMain) : 99)
            : (dTarget > 0.1 ? v * v / (7.2 * dTarget) : (v > 0.5 ? 99 : 0));

        if (dTarget < -1 && s.Speed > 0.5f) return Hold($"{what}を行き過ぎました", MaxBrake);

        if (!_stopping && !double.IsInfinity(dTarget) && (v > FinalSpeed ? need >= BrakeDecel[PatternNotch] : need >= Steady(FinalNotch) * 0.9))
        {
            // 走ってきた速さのまま、停止パターンに当たったところで入れ始める（最初の段は目安から。ふつうは B5）
            _stopping = true;
            _brake = 0;
            SetBrake(v > FinalSpeed ? NotchFor(need) : FinalNotch, now);
        }

        // 止まる先が先へ跳んだ（停止信号が進行に変わった・停目までの残りが付け直された）: ブレーキをやめる
        if (_stopping && jumped && need < 1.0 && v > 10) _stopping = false;

        if (_stopping)
        {
            _powering = false;
            if (s.Speed < 0.3f)
            {
                _stopping = false;
                return Hold($"{what}に停車（残り {dTarget:0.0}m）", HoldBrake);
            }

            var since = now - _brakeMs;
            if (v > FinalSpeed)
            {
                if (jumped)
                {
                    SetBrake(Math.Max(NotchFor(need), FinalNotch), now); // 残りが付け直された: 保つ時間を待たずに選び直す
                }
                else if (since >= HoldMs && !double.IsNaN(accel) && accel < -0.2)
                {
                    // 効ききった: 今の減速度のままなら、減速しきる点のどれだけ手前・先で FinalSpeed になるか。はっきりずれたときだけ段を変える
                    var meas = -accel;
                    Learn(meas, v);
                    var room = dTarget - df;
                    var err = room - (v * v - FinalSpeed * FinalSpeed) / (7.2 * meas); // プラスなら手前で落ちきる（効きすぎ）
                    if (err < -StopTolerance) SetBrake(Math.Min(_brake + 1, MaxBrake), now);
                    else if (err > StopTolerance && room > 0.3)
                    {
                        // 効きすぎ: 足りる一番弱い段まで下げる（B5 → B3 のように飛んでよい）
                        var want = (v * v - FinalSpeed * FinalSpeed) / (7.2 * room);
                        var n = FinalNotch;
                        while (n < MaxBrake && Steady(n) < want + StepBand) n++;
                        if (n < _brake) SetBrake(n, now);
                    }
                }
                else if (since >= 500 && need > Decel(_brake) + 0.8)
                {
                    SetBrake(Math.Min(_brake + 1, MaxBrake), now); // 効く前でも、明らかに足りない（残りが急に縮んだなど）
                }
            }
            else
            {
                // 最後は B2 で止める（B1 は抑速ブレーキの列車があるので使わない）。B2 で止まりきれないときだけ強い段を残す
                // B2 で止まれる距離（ゆるめているときは、効き始めるまでに進む分も）
                var b2 = v * v / (7.2 * Steady(FinalNotch)) + (_brake == 0 ? v / 3.6 * BrakeLag : 0);
                if (_brake > FinalNotch && b2 <= dTarget + 0.3) SetBrake(FinalNotch, now);
                else if (_brake == FinalNotch && b2 > dTarget + 1.0 && since >= 1000) SetBrake(FinalNotch + 1, now);
                else if (_brake == FinalNotch && b2 < dTarget - 2.0 && v > 2 && since >= 1000) SetBrake(0, now); // 手前で止まりそう: 少しゆるめて転がす
                else if (_brake == 0 && b2 >= dTarget - 0.3) SetBrake(FinalNotch, now);
            }

            if (atsWarning) _brake = Math.Max(_brake, 4);
            (TargetSpeed, TargetReason) = (null, dSignal < dStop ? "停止信号で停車" : "停止位置で停車");
            Note = string.Create(CultureInfo.InvariantCulture, $"{what}に止まります（残り {dTarget:0.0}m{(confirmed ? "" : "・おおまか")}、B{_brake}）");
            return (0, _brake);
        }

        // 目指す速度は、いつも出してよい速度いっぱい。着時刻の余裕は、惰行からまた力行する速度だけに使う
        var cruise = vAllow;
        var allowReason = reason; // 下の制限超過の減速は vAllow に合わせるので、入換・停止信号で替わる前の理由を取っておく
        var vNeed = double.PositiveInfinity; // 着時刻に間に合う速さ（遅れ・分からないときは上限なし）
        if (_shunting) Lower(ref cruise, ShuntSpeed, "入換"); // 入換
        var late = "";
        if (target >= 0 && !double.IsInfinity(dStop))
        {
            var arrival = planArrival != null ? planArrival(targetName) : stations[target].ArvTime;
            if (arrival is { } at)
            {
                var left = Seconds(at - raw.NowTime);
                if (left > 5)
                {
                    vNeed = dStop / left * 3.6 * ScheduleFactor;
                    late = $"着まで {left:0}秒";
                }
                else
                {
                    late = "遅れ";
                }
            }
        }

        // 止まる位置（停目・停止信号）の手前で減速しきれる速度
        if (!double.IsInfinity(dSignal)) Lower(ref cruise, Math.Sqrt(7.2 * PlanDecel * Math.Max(0, dSignal - PlanMargin)), "停止信号");
        if (s.Speed < 0.5f && cruise < 5) return Hold(dSignal < dStop ? $"{signalName} の信号待ち" : "停目の手前で止まっています", HoldBrake);

        if (atsWarning || s.Speed > vAllow + 1)
        {
            // 少し超えただけなら B2（下り坂で、強いブレーキと惰行を行ったり来たりしないように）。大きく超えたら強く
            _powering = false;
            var over = s.Speed - vAllow;
            var b = atsWarning ? 5 : over > 15 ? 7 : over > 8 ? 6 : over > 5 ? 5 : over > 2.5 ? 3 : 2;
            (TargetSpeed, TargetReason) = (vAllow, atsWarning ? $"ATS {(s.AtsBrake ? "ブレーキ" : s.AtsState)}" : allowReason);
            Note = atsWarning ? "ATS で減速" : allowReason.Contains("速度規制") ? "速度規制で減速" : "制限速度で減速";
            return (0, b);
        }

        if (atsPattern)
        {
            // 止まっている・低速のときは、パターンが出ていても発車する
            if (PatternCap(s, dStop, dSignal, confirmed) is { } cap) Lower(ref cruise, Math.Max(PatternFreeSpeed, cap), $"ATS {s.AtsState}");
            else if (s.Speed > PatternFreeSpeed) Lower(ref cruise, s.Speed - 1, $"ATS {s.AtsState}（理由不明）");
        }
        (TargetSpeed, TargetReason) = (cruise, reason);
        // 低速では 目指す速度 × EarlyResume の方が高くなるので、cruise - CoastBand を超えないようにする
        var resume = Math.Min(cruise - CoastBand, Math.Max(vNeed, cruise * EarlyResume));
        if (_powering && s.Speed >= cruise) _powering = false;
        else if (!_powering && s.Speed <= resume) _powering = true;
        else if (!_powering && s.Speed < 3 && cruise > 5) _powering = true; // 発車

        if (_powering)
        {
            var p = s.Speed < cruise - 10 ? MaxPower : 3;
            Note = string.Create(CultureInfo.InvariantCulture, $"力行 → {cruise:0}km/h（{targetName}　{late}）");
            return (p, 0);
        }

        Note = string.Create(CultureInfo.InvariantCulture, $"惰行（{targetName}　{late}）");
        return (0, 0);
    }

    /// <summary>
    /// ATS のパターン表示の理由が、もう速度に入れてあるものなら、力行してよい速度の上限。理由が分からなければ null。
    /// 実走の記録では「P」は制限の手前から曲線を抜けるまで出るので、表示だけでは力行をやめない。
    /// </summary>
    private static double? PatternCap(TciState s, double dStop, double dSignal, bool confirmed)
    {
        if (s.AtsState == "P")
            return s.AtsSpeed is > 0 and < 1000 || (s.NextSpeedLimit >= 0 && s.NextSpeedLimitDistance is >= 0 and <= (float)PatternRange) ? double.PositiveInfinity : null;
        var dTarget = Math.Min(dStop, dSignal);
        if (s.AtsState == "停P" && dTarget <= PatternRange && (dSignal < dStop || confirmed))
            return Math.Sqrt(7.2 * PlanDecel * Math.Max(0, dTarget - PlanMargin));
        return null;
    }

    /// <summary>
    /// 速度規制の範囲の先頭（走った距離の位置）。軌道回路の境目は分からないので、早めに減速する側で見込む:
    /// 駅間は手前の駅の停止位置、駅構内はその駅の停止位置から Lead だけ手前（ひとつ前の駅の停止位置よりは手前にしない）。駅が見つからなければ null。
    /// </summary>
    internal static double? RestrictionStart(SpeedRestrictionView r, List<Station> stations)
    {
        int Find(string name) => stations.FindIndex(x => x.Name == name || (name == "江ノ原信号場" && x.Name is ("江原信" or "江原検"))); // ダイヤの駅名は、サーバーの駅名と違う所がある
        if (r.Stations.Count == 0) return null;
        var i = Find(r.Stations[0]);
        if (r.Stations.Count > 1)
        {
            if (i < 0) i = Find(r.Stations[1]) - 1; // 手前の駅が一覧になければ、一覧でその前にある駅
            return i < 0 ? null : stations[i].TotalLength;
        }
        if (i < 0) return null;
        double at = stations[i].TotalLength - (r.Lead > 0 ? r.Lead : DefaultLead);
        return i == 0 ? at : Math.Max(stations[i - 1].TotalLength, at);
    }

    /// <summary>入る番線の制限の記録（走った距離の位置で）。From・To は、入る番線・シナリオの番線どちらかの記録がある範囲。</summary>
    private sealed record Zone(string Key, List<(double Abs, double Kmh)> Actual, double From, double To)
    {
        /// <summary>その位置の制限（範囲の手前は上限なし）。</summary>
        public double At(double p)
        {
            var v = double.PositiveInfinity;
            foreach (var (abs, kmh) in Actual)
                if (abs <= p) v = kmh; else break;
            return v;
        }
    }

    private readonly List<Zone> _zones = new();

    /// <summary>入る番線がシナリオと違う駅の、制限の記録を走った距離の位置に直して持つ（発車したあとの出口側にも使うので、通り過ぎるまで残す）。</summary>
    private void UpdateZones(StopDistanceResult stop, (List<(double Dist, double Kmh)> Actual, List<(double Dist, double Kmh)> Scenario)? limits, double pos)
    {
        _zones.RemoveAll(z => z.To + 200 < pos);
        if (limits is not { } l || l.Actual.Count == 0) return;
        var key = stop.Dir + stop.Station + stop.Track;
        var actual = l.Actual.Select(x => (pos + x.Dist, x.Kmh)).OrderBy(x => x.Item1).ToList();
        var all = actual.Select(x => x.Item1).Concat(l.Scenario.Select(x => pos + x.Dist)).ToList();
        _zones.RemoveAll(z => z.Key == key);
        _zones.Add(new Zone(key, actual, all.Min(), all.Max()));
    }

    /// <summary>止める・止めたままにする。</summary>
    private (int, int) Hold(string note, int brake)
    {
        _powering = false;
        _lastTarget = double.NaN;
        (TargetSpeed, TargetReason) = (0, note.Split('（')[0]); // かっこの中の秒数・残りは毎周期変わるので除く
        Note = note;
        return (0, brake);
    }

    private void SetBrake(int brake, long now)
    {
        if (brake == _brake) return;
        _brake = brake;
        _brakeMs = now;
    }

    /// <summary>この段で見込める減速度（入れてから止まるまでの平均。効き始めの遅れ込み。目安 × 覚えた比）。</summary>
    private double Decel(int notch) => Steady(notch) / SteadyFactor;

    /// <summary>この段が効ききったあとの減速度（目安 × 効ききった分 × 覚えた比）。</summary>
    private double Steady(int notch) => Base(notch) * _gain;

    /// <summary>この段の効ききった減速度の見込み（表に形式の値があればそれ、なければ目安 × 効ききった分）。</summary>
    private double Base(int notch)
    {
        var n = Math.Clamp(notch, 2, MaxBrake);
        return _profile is { } p && n < p.Decel.Length && p.Decel[n] > 0 ? p.Decel[n] : BrakeDecel[n] * SteadyFactor;
    }

    /// <summary>要る減速度に足りる一番弱い段（B2〜B7）。</summary>
    private int NotchFor(double need)
    {
        for (var n = 2; n <= MaxBrake; n++)
            if (Decel(n) >= need + StepBand) return n;
        return MaxBrake;
    }

    /// <summary>効ききった減速度（段を変えて HoldMs たったあと）から、目安との比を覚える（10km/h 以上のときだけ。止まる間際は効き方が変わる）。</summary>
    private void Learn(double decel, double speed)
    {
        if (_brake < 2 || speed < 10) return;
        var ratio = Math.Clamp(decel / Base(_brake), 0.6, 1.5);
        _gain = Math.Clamp(_gain * 0.8 + ratio * 0.2, 0.6, 1.5);
    }

    /// <summary>停止の現示か（R・停止）。</summary>
    internal static bool IsStop(string? phase) =>
        phase is { Length: > 0 } p && (p.StartsWith("R", StringComparison.OrdinalIgnoreCase) || p.Contains("停止") || p.Equals("Stop", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 並んで建っている信号機（同じ場所の番線ごとの場内など）のうち、自分の進路のものだけを残す。
    /// ゲームは並んでいる信号機をすべて返すので、同じ距離（±10m）の中で一番進める現示を取る。どれも停止なら停止。
    /// </summary>
    internal static List<SignalInfo> OnRoute(IReadOnlyList<SignalInfo> signals)
    {
        var result = new List<SignalInfo>();
        foreach (var sig in signals.Where(x => x.distance >= 0).OrderBy(x => x.distance))
        {
            var same = result.FindIndex(x => Math.Abs(x.distance - sig.distance) < 10);
            if (same < 0) result.Add(sig);
            else if (Rank(sig.phase) > Rank(result[same].phase)) result[same] = sig;
        }
        return result;
    }

    /// <summary>現示の進める順（停止 0 ＜ 警戒 ＜ 注意 ＜ 減速 ＜ 進行）。</summary>
    private static int Rank(string? phase) => phase switch
    {
        "YY" => 1,
        "Y" => 2,
        "YG" => 3,
        "G" => 4,
        _ => IsStop(phase) ? 0 : 2
    };

    /// <summary>注意・警戒・減速の現示なら、その信号機を過ぎるときの速度（それ以外は上限なし）。</summary>
    private static double Caution(string? phase) => phase switch
    {
        "Y" => YellowSpeed,
        "YY" => DoubleYellowSpeed,
        "YG" => YellowGreenSpeed,
        _ => double.PositiveInfinity
    };

    /// <summary>時刻の差（秒）。日付をまたいだら、近い方に直す。</summary>
    private static double Seconds(TimeSpan diff)
    {
        var s = diff.TotalSeconds;
        if (s < -12 * 3600) s += 24 * 3600;
        else if (s > 12 * 3600) s -= 24 * 3600;
        return s;
    }

    /// <summary>1秒ほど前からの加速度（km/h/s）。記録が短すぎれば NaN。</summary>
    private double Accel(long now, float speed)
    {
        _speeds.Enqueue((now, speed));
        while (_speeds.Count > 2 && now - _speeds.Peek().Ms > 1000) _speeds.Dequeue();
        var (ms, v) = _speeds.Peek();
        var dt = (now - ms) / 1000.0;
        return dt < 0.5 ? double.NaN : (speed - v) / dt;
    }
}
