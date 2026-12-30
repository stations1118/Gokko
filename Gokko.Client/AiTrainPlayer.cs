using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 駅係員: 映している自動運転列車の走行を自分で計算して、毎周期のブレーキの段（ゲームの Bnotch）と扉の操作を出す。
/// サーバーから届くのは速度・止まる位置までの残り・発車までの秒数だけで、位置と速度は自分の値を持つ。
/// ・停車のブレーキは、足りる弱い段へ緩めていき（ふつうは 5→3→2）、最後は 2（運転士の B1）で止まる。1 は抑速なので使わない。足りないときは 6・7
/// ・扉は自動車掌（<see cref="AutoConductor"/>）が扱う
/// </summary>
public sealed class AiTrainPlayer
{
    private const long StaleMs = 3000, SenderGapMs = 1500, HoldAfterStopMs = 800, NotchHoldMs = 1000, ReleaseMs = 500,
        GiveUpDoorsMs = 10_000, CloseRetryMs = 3000, RateSpanMs = 400;
    private const int HoldNotch = 5, FinalNotch = 2, EmergencyNotch = 7;
    private const double Lag = 0.4;            // 段を変えてから効くまでの一次遅れの時定数（秒）
    private const double EaseTolerance = 0.5;  // この過走の見込みまでは弱い段に緩める（m）
    private const double ShortTolerance = 1.5; // これより過走しそうなら強める（m）
    private const double FinalSpeed = 4;       // これ以下では 2 にする（km/h）
    private const double CoastDecel = 0.8;     // サーバーの速度の下がり方がこれより大きければブレーキを入れる（km/h/s）
    private const double StopDecel = 2.0;      // 停止位置へこれ以上の減速が要れば、停車のブレーキに入っているとみなす（km/h/s）
    private const double MinDepartToOpen = 12; // 途中から映した停車中の列車は、発車までこれ以上あれば開ける（秒）

    private enum Mode { Coast, Braking, Stopped }

    private readonly Action<string> _press;
    private readonly AutoConductor _conductor;

    private AiTrainMotion? _motion;
    private long _receivedMs, _stepMs, _departAtMs, _notchMs, _stoppedMs, _departedMs, _readyMs, _closePressedMs, _rateMs;
    private bool _hasDepart, _atStation, _midJoin, _skipDoors, _conducting;
    private string _stopKey = "";
    private Mode _mode;
    private int _notch;
    private double _v, _a, _rate, _rateSpeed; // 速度 km/h・効いている減速度と、サーバーの速度の下がり方 km/h/s
    private double? _r;                       // 止まる位置までの残り（m）

    /// <param name="press">ドアのボタンを押す。</param>
    /// <param name="hold">押している間だけのボタンの入切（JoukouSokusin だけ通す）。</param>
    public AiTrainPlayer(Action<string> press, Action<string, bool> hold)
    {
        _press = press;
        _conductor = new AutoConductor
        {
            MinOpenSeconds = 0, DepartBuzzer = ConductorBuzzer.None, StopBuzzer = ConductorBuzzer.None, Press = press,
            Hold = (name, on) => { if (name == "JoukouSokusin") hold(name, on); }
        };
    }

    /// <summary>自分で計算している速度（km/h）。</summary>
    public double Speed => _v;

    /// <summary>自分で計算している、止まる位置までの残り（m）。</summary>
    public double? Remaining => _r;

    /// <summary>やめる（押しっぱなしのものを戻す）。</summary>
    public void Stop()
    {
        StopConductor();
        _motion = null;
    }

    private void StopConductor()
    {
        if (_conducting) _conductor.Stop();
        _conducting = false;
    }

    public void Receive(AiTrainMotion m, long now)
    {
        if (_motion is { } before)
        {
            if (m.Seq <= before.Seq && now - _receivedMs < SenderGapMs) return;
            if (m.TrainNumber != before.TrainNumber && _atStation)
            {
                // 止まったあとに折り返して列番が変わった: 新しい列番の停車として、今の扉から続ける
                StopConductor();
                (_atStation, _midJoin) = (false, true);
            }

            // 移動と減速は、届いた時刻でなくサーバーの時計の差で見る（通信が揺れても残りの跳びと取り違えない）
            if (m.ServerMs - _rateMs >= RateSpanMs)
            {
                _rate = (_rateSpeed - m.Speed) / ((m.ServerMs - _rateMs) / 1000.0);
                (_rateMs, _rateSpeed) = (m.ServerMs, m.Speed);
            }

            if (_mode == Mode.Coast) (_v, _r) = (m.Speed, m.TargetRemaining);
            else if (m.TargetRemaining is not { } remaining) _r = null;
            else if (before.TargetRemaining is not { } was) _r = remaining;
            else if (m.TrainNumber == before.TrainNumber)
            {
                // 停車のブレーキ中は自分の値で走り、残りが跳んだときだけ、その分を足し引きする。サーバーが先に止まったあとの 0 は跳びではない
                var moved = (before.Speed + m.Speed) / 2 / 3.6 * (m.ServerMs - before.ServerMs) / 1000.0;
                var jump = remaining - Math.Max(0, was - moved);
                if (Math.Abs(jump) >= 5 && !(m.Speed < 0.1 && remaining < 1)) _r = (_r ?? remaining - jump) + jump;
            }
        }
        else Begin(m, now);

        _hasDepart = m.DepartInSec != null;
        if (m.DepartInSec is { } depart) _departAtMs = now + (long)(depart * 1000);
        _motion = m;
        _receivedMs = now;
    }

    private void Begin(AiTrainMotion m, long now)
    {
        StopConductor();
        (_v, _r, _a, _notch, _rate) = (m.Speed, m.TargetRemaining, 0, 0, 0);
        (_rateMs, _rateSpeed, _stepMs) = (m.ServerMs, m.Speed, now);
        (_atStation, _skipDoors, _departedMs, _readyMs) = (false, false, 0, 0);
        _midJoin = m.Dwelling && m.Speed < 0.1;
        _mode = m.Speed < 0.1 ? Mode.Stopped : Mode.Coast;
        if (_mode != Mode.Stopped)
        {
            // もう停止位置へ減速している途中なら、ブレーキは効いているものとして続ける
            if (m is { TargetIsStop: true, TargetRemaining: { } r } && _v * _v / (7.2 * Math.Max(r, 1)) is >= StopDecel and var need)
                (_mode, _a, _notch, _notchMs) = (Mode.Braking, Math.Min(need, AutoDriver.BrakeDecel[EmergencyNotch]), _v > FinalSpeed ? HoldNotch : FinalNotch, now - NotchHoldMs);
            return;
        }
        (_v, _notch, _stoppedMs) = (0, HoldNotch, now - HoldAfterStopMs);
    }

    /// <summary>1周期ぶん。返すのはブレーキの段。null は何も出さない（届いていない・運転画面の外）。</summary>
    public int? Step(bool inGame, bool allClose, string? doorSide, long now)
    {
        if (!inGame) { Stop(); return null; }
        if (_motion is not { } m) return null;
        if (now - _receivedMs > StaleMs)
        {
            // 届かない: 止まっていれば今のまま。走っていれば何も出さない
            StopConductor();
            _stepMs = now;
            _midJoin = _atStation; // 自動車掌が初めからになるので、届き直したときは途中から映したのと同じに扱う
            if (_mode == Mode.Stopped) return _notch;
            _motion = null;
            return null;
        }

        var dt = Math.Clamp((now - _stepMs) / 1000.0, 0, 0.5);
        _stepMs = now;
        Move(dt);
        if (m.Emergency) Emergency(now);
        else if (_mode == Mode.Coast) Coast(m, now);
        else if (_mode == Mode.Braking) Brake(now);
        if (_mode != Mode.Stopped && _v <= 0.05) (_mode, _v, _stoppedMs) = (Mode.Stopped, 0, now);
        if (_mode == Mode.Stopped) Stopped(m, allClose, now);
        Doors(m, allClose, doorSide, now);
        return _notch;
    }

    private void Move(double dt)
    {
        if (_mode == Mode.Stopped) { _a = 0; return; }
        var next = _v;
        if (_mode == Mode.Braking)
        {
            _a += (AutoDriver.BrakeDecel[_notch] - _a) * (1 - Math.Exp(-dt / Lag));
            next = Math.Max(0, _v - _a * dt);
        }
        else _a = AutoDriver.BrakeDecel[_notch];
        _r -= (_v + next) / 2 / 3.6 * dt;
        _v = next;
    }

    private void Set(int notch, long now)
    {
        if (notch == _notch) return;
        _notch = notch;
        _notchMs = now;
    }

    private void Emergency(long now)
    {
        if (_mode == Mode.Coast) _mode = Mode.Braking;
        Set(EmergencyNotch, now);
    }

    private void Coast(AiTrainMotion m, long now)
    {
        if (_v <= 0.05) return;
        if (_r is { } r)
        {
            var start = _v > 18 ? 5 : _v > 5 ? 3 : FinalNotch;
            var serverStopping = m.TargetIsStop && _rate > CoastDecel && _v * _v / (7.2 * Math.Max(r, 1)) >= StopDecel;
            if (serverStopping || r <= StopDistance(_v, _a, start, smooth: true))
            {
                _mode = Mode.Braking;
                Set(start, now);
                Strengthen(r, now);
                return;
            }
        }

        // 停車ではない減速（制限速度など）は、近い段を入れる
        var notch = 0;
        if (_rate > CoastDecel)
            for (var n = notch = FinalNotch; n <= EmergencyNotch; n++)
                if (Math.Abs(AutoDriver.BrakeDecel[n] - _rate) < Math.Abs(AutoDriver.BrakeDecel[notch] - _rate)) notch = n;
        Set(notch, now);
    }

    private void Brake(long now)
    {
        if (_r is not { } r)
        {
            // 止まる位置がなくなった
            _mode = Mode.Coast;
            Set(0, now);
            return;
        }

        // 信号が開いたなどで止まる位置がずっと先になった: ブレーキをやめてサーバーに合わせる
        if (r > StopDistance(_v, _a, _v > 18 ? 5 : 3, smooth: true) + 50 && _motion is { } m)
        {
            (_mode, _v) = (Mode.Coast, m.Speed);
            Set(0, now);
            return;
        }

        // 最後は 2 で止める
        if (_v <= FinalSpeed)
        {
            Set(FinalNotch, now);
            return;
        }

        if (now - _notchMs >= NotchHoldMs)
        {
            // 弱い段で足りるようになったら緩める
            var weaker = _notch switch { > 5 => _notch - 1, 5 or 4 => 3, 3 => FinalNotch, _ => 0 };
            if (weaker > 0 && StopDistance(_v, _a, weaker) <= r + EaseTolerance) Set(weaker, now);
        }

        Strengthen(r, now);
    }

    private void Strengthen(double r, long now)
    {
        if (_v <= FinalSpeed || StopDistance(_v, _a, _notch) <= r + ShortTolerance) return;
        var notch = _notch;
        while (notch < EmergencyNotch)
        {
            notch = notch switch { FinalNotch => 3, 3 or 4 => 5, _ => notch + 1 };
            if (StopDistance(_v, _a, notch) <= r + EaseTolerance) break;
        }

        Set(notch, now);
    }

    /// <summary>今この段を入れ、5km/h で 2 に緩めて止まるまでに走る距離（m）。smooth は 18km/h で 3 も挟む（込め始めを決めるとき）。</summary>
    private static double StopDistance(double v, double a, int notch, bool smooth = false)
    {
        const double Dt = 0.05;
        var k = 1 - Math.Exp(-Dt / Lag);
        double distance = 0;
        for (var i = 0; i < 4000 && v > 0; i++)
        {
            if (smooth && notch > 3 && v <= 18) notch = 3;
            if (v <= 5) notch = FinalNotch;
            a += (AutoDriver.BrakeDecel[notch] - a) * k;
            var next = Math.Max(0, v - a * Dt);
            distance += (v + next) / 2 / 3.6 * Dt;
            v = next;
        }

        return distance;
    }

    private void Stopped(AiTrainMotion m, bool allClose, long now)
    {
        if (m.Emergency) Set(EmergencyNotch, now);
        else if (now - _stoppedMs >= HoldAfterStopMs) Set(HoldNotch, now);

        if (m.Dwelling)
        {
            if (!_atStation) (_atStation, _stopKey) = (true, m.TrainNumber + "|" + m.Station);
            if (_midJoin)
                // 途中から映した停車中の列車: 扉が閉まっていて発車まで間がなければ開けない
                _skipDoors = allClose && !m.Terminal && m.DepartInSec is < MinDepartToOpen;
            _midJoin = false;
            (_departedMs, _readyMs) = (0, 0);
            return;
        }

        // 届かない間に出ていった: 扉が閉まっていれば、開けない
        if (_midJoin) (_skipDoors, _midJoin) = (allClose, false);

        if (m.Speed <= 0.5 || m.Emergency) return;
        if (!_atStation)
        {
            // 停止信号の手前などで止まった: サーバーの列車が先へ走り出したら緩める
            if (m.TargetRemaining is null or > 15) Release(m, now);
            return;
        }

        if (_departedMs == 0) _departedMs = now;
        var done = !m.Passenger || _skipDoors || _conductor.Finished || _conductor.HandedOver;
        if (done && allClose)
        {
            if (_readyMs == 0) _readyMs = now;
            if (now - _readyMs >= ReleaseMs) Release(m, now);
        }
        else if (now - _departedMs >= GiveUpDoorsMs)
        {
            // 扉が閉まらないまま出ていった: 閉めて緩める
            StopConductor();
            Close();
            Release(m, now);
        }
    }

    /// <summary>発車: ブレーキを緩めて、サーバーの列車に合わせ直す。</summary>
    private void Release(AiTrainMotion m, long now)
    {
        (_mode, _v, _r, _a) = (Mode.Coast, m.Speed, m.TargetRemaining, 0);
        (_atStation, _skipDoors, _departedMs, _readyMs) = (false, false, 0, 0);
        Set(0, now);
    }

    private void Close()
    {
        _press("DoorClsLeft");
        _press("DoorClsRight");
    }

    private void Doors(AiTrainMotion m, bool allClose, string? doorSide, long now)
    {
        // 走っているのに開いている（前に映した列車の扉）
        if (!allClose && _v > 1 && now - _closePressedMs >= CloseRetryMs)
        {
            _closePressedMs = now;
            Close();
        }

        var time = TimeSpan.FromMilliseconds(now);
        // 発車時刻が分からない間は開けたままにする。サーバーの列車が出たら、すぐ閉める
        TimeSpan? depart = !m.Dwelling ? time : _hasDepart ? TimeSpan.FromMilliseconds(_departAtMs) : time + TimeSpan.FromHours(1);
        _conducting = true;
        _conductor.Step(new AutoConductorInput(true, (float)_v, allClose, time, _atStation && !_skipDoors ? _stopKey : "", m.Station,
            m.Passenger ? "停車" : "運転停車", depart, m.Terminal, string.IsNullOrEmpty(doorSide) ? null : doorSide, true,
            m.SignalClear || !m.Dwelling, 0), now);
    }
}
