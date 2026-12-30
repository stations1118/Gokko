using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 駅での乗務員の交代。参加したときの役（_baseRole）のまま、交代の間だけゲームの扱いを変える。
/// ・交代を待つ間: 駅係員と同じに、到着する列車の運転士のブレーキとドアだけを自分のゲームに映す（力行は 0）
/// ・交代したあと: 添乗と同じに、交代した運転士の操作に追従する
/// </summary>
public sealed partial class CrewController
{
    /// <summary>運転士の操作がこれだけ途切れたら、送り元が替わったかもしれないので、番号の大小を見ずに受け取る。</summary>
    private const int SenderGapMs = 1500;

    /// <summary>次の駅までの距離で比べたずれと、走った距離で比べたずれの差がこれより大きければ、同じ駅を指していないとみなす（m）。</summary>
    private const double StationGapMax = 45;

    private readonly CrewRole _baseRole;
    private int _reverserBefore; // 交代を待ち始める前のレバーサー

    // 運転士のゲームとは始発が違うことがあるので、走った距離・残り距離のずれを、止まっている間に合わせておく
    private bool _calibrate;
    private double _driverShift; // 走った距離の差（自分 - 運転士）
    private double _gapBias; // 追従: 次の駅までの距離で比べたときの、始めのずれ
    private bool _biasPending; // 追従: _gapBias がまだ決まっていない（次の駅までの距離では比べない）
    private float? _driverTraveled;

    /// <summary>自分のゲームでブレーキが入っているか。</summary>
    public bool BrakeOn => _lastState is { InGame: true, Brake: > 0 };

    /// <summary>交代したあと、交代した運転士に追従しているか。</summary>
    private bool Following => _role == CrewRole.Rider && _baseRole != CrewRole.Rider;

    /// <summary>交代の状態と、自分の列番から、乗る列車とゲームの扱いを決める（毎周期）。</summary>
    public void SetHandover(HandoverState? h, string train)
    {
        var role = _baseRole;
        if (_baseRole is CrewRole.Driver or CrewRole.Conductor)
            switch (h)
            {
                case { FollowTrain: { Length: > 0 } follow }: (role, train) = (CrewRole.Rider, follow); break;
                case { FollowTrain: not null }: train = ""; break;
                case { WatchTrain: { Length: > 0 } watch }: (role, train) = (CrewRole.StationStaff, watch); break;
            }

        if (role != _role)
        {
            SwitchRole(role);
            // 交代したばかりの車掌: 始発の違う運転士のゲームとは走った距離が違うので、止まっている今の位置で合わせる
            if (role == CrewRole.Conductor && h is { Completed: true }) _calibrate = true;
        }

        SetTrain(train);
    }

    /// <summary>ゲームの扱いを変える。前の役で押していたもの・入れていたものは全部戻し、相手から届いた値は捨てる。</summary>
    private void SwitchRole(CrewRole role)
    {
        ReleaseAllHeld();
        StopAiTrain();
        if (_auto != null) StopAuto("乗務員の交代のため、自動運転を切りました");
        ClosePanel(); // 操作盤で入れた非常・再開閉・乗降促進も戻す（乗務していない間は扱わせない）
        if (_role == CrewRole.Driver)
        {
            StopConductor();
            ApplyConductorState(false, false, false, false);
        }
        else
        {
            foreach (var name in _heldDriverActions.Concat(_heldPanelButtons)) _tci.SetButton(name, false);
            _heldDriverActions.Clear();
            _heldPanelButtons.Clear();
            if (_driverPanelEmergency) _tci.SetAtoNotch(0);
            _driverPanelEmergency = false;
            _driverBuzzer = false;
            UpdateLocalBuzzer();
            // 映していたブレーキのままにせず、常用最大で止めておく（ここからは自分で扱う）
            if (_role == CrewRole.StationStaff || _haveDriver) _tci.SetNotch(0, ServiceMaxBrake, force: true);
            if (_role == CrewRole.StationStaff) _tci.SetReverser(_reverserBefore);
        }

        if (role == CrewRole.StationStaff) _reverserBefore = _lastState?.Reverser ?? 0;
        _tci.ForgetSent();
        _haveDriver = _linkBrake = false;
        _latestInput = _appliedInput = null;
        Interlocked.Exchange(ref _latestInputMs, 0);
        Interlocked.Exchange(ref _lastSeq, -1);
        _driverActions.Clear();
        _fromConductor.Clear();
        _driverKeyEvents.Clear();
        _conductorMs = 0;
        _conductorDistance = null;
        _conductorAllClose = _ownAllClose = null;
        _ownSpeeds.Clear();
        _driverSpeeds.Clear();
        _ownDecel = _driverDecel = double.NaN;
        _notchMismatchMs = 0;
        _doorMismatchSinceMs = 0;
        _lastSent = null;
        Platform = null;
        ResetCatchUp();
        CloseLog();
        ForgetDriverShift();
        _role = role;
        if (role == CrewRole.Conductor) ShowPanel();
        _calibrate = _biasPending = Following;
        if (!Following) return;
        // 交代した運転士の操作が届くまで、常用最大で止めておく（届かないままでも走り出さないように）
        _tci.SetNotch(0, ServiceMaxBrake, force: true);
        _haveDriver = _linkBrake = true;
    }

    private void ForgetDriverShift()
    {
        _driverShift = _gapBias = 0;
        _driverTraveled = null;
        _calibrate = _biasPending = false;
    }

    /// <summary>
    /// 位置のずれの基準を合わせる。追従を始めたときと、乗っている列車の運転士が替わって走った距離が飛んだとき（止まっている間だけ）。
    /// 追従では、始めたときの位置の差を 0 とみなす（止まっている列車を、差を詰めるために動かさないように）。
    /// </summary>
    private void CalibrateGap(DriverInput input, TciState s, long ageMs)
    {
        var jumped = _driverTraveled is { } before && Math.Abs(input.TraveledDistance - before) > 200 && s.Speed < 1;
        _driverTraveled = input.TraveledDistance;
        if (_game.Latest is not { } game) return;
        if (_calibrate || jumped)
        {
            _calibrate = false;
            _driverShift = game.TraveledDistance - input.TraveledDistance;
            _biasPending = Following;
        }

        // 次の駅までの距離に切り替えるときに、ずれの値が飛ばないようにする（飛ぶと、差を詰めようとして急に加減速する）
        if (!_biasPending || input.NextStation.Length == 0 || input.NextStation != s.NextStation) return;
        var bias = StationGap(input, s, ageMs) - (game.TraveledDistance - input.TraveledDistance - _driverShift);
        if (Math.Abs(bias) > StationGapMax) return; // 同じ駅を指していない。次の駅で決め直す
        _gapBias = bias;
        _biasPending = false;
    }

    /// <summary>次の駅までの残り距離で比べた位置のずれ（m。自分が前にいればプラス）。</summary>
    private double StationGap(DriverInput input, TciState s, long ageMs) => input.NextStationDistance - MovedSince(input, ageMs) - s.NextStationDistance;
}
