namespace Gokko.Client;

/// <summary>自動車掌の性格（閉め始め・乗降促進・ブザーの頃合い）。</summary>
public enum ConductorPersona { Basic, Slow, Fast }

/// <summary>自動車掌のブザー（発車合図・停車予告で別に選ぶ）。Long は「－」（1秒）、ShortLong は「・－」、ShortShort は「・・」、None は鳴らさない（知らせ灯式）。</summary>
public enum ConductorBuzzer { Long, ShortLong, ShortShort, None }

/// <summary>運転士のブザーの合図。</summary>
/// BuzzerTest は「・・－・・」（ブザー試験）、Dot は「・」（試験の良好。試験の返事を待っているときだけ読む）。
public enum DriverSignal { None, WaitOrResume, Close, Reopen, BuzzerTest, Dot }

/// <summary>
/// 自動車掌が1周期に見るもの。DepTime はみなす前の発車時刻（なければ null）。Kind は "停車"・"運転停車"・"通過"。
/// DoorSide は開く側の表の値（"Left"・"Right"・"None"。表にない・番線が確定しなければ null）。
/// WithinStop は停目の幅に止まっているか（判定しない位置なら null）。SignalClear は出発信号機（なければ次の閉塞信号機）が停止でないか。
/// Remaining は次に止まる停目までの残り（m。停車予告に使う）。Occupancy は全編成の車両ごとの乗車率（乗降が終わったかを見る）。
/// </summary>
public sealed record AutoConductorInput(
    bool InGame, float Speed, bool AllClose, TimeSpan NowTime,
    string StopKey, string Station, string Kind, TimeSpan? DepTime, bool Terminal,
    string? DoorSide, bool? WithinStop, bool SignalClear, double? Remaining = null, float[]? Occupancy = null);

/// <summary>
/// 自動ツーマンの車掌（クライアントだけで動く。ゲームは強制ワンマンのまま、運転士のゲームのドアをクライアントが扱う）。
/// ・完全に止まって 0.8 秒で、開く側の表の側を開ける（運転停車・通過は開けない。終着は開けたまま。終着でも、続けて同じ駅の引上線へ動くときは閉める）
/// ・みなす発車時刻 = max(発車時刻, 開けた時刻 + 性格の最短)。そこから性格の秒数前に、出発信号機が停止でなければ乗降促進 → 閉 → 全閉 → ブザー
/// ・運転士のブザー「・・」で待つ（もう1回で再開）、「－」ですぐ閉める、「・・・」で開け直す
/// ・ブザー試験: 止まっている間に運転士が「・・－・・」→ 車掌「・・－・・」→ 運転士「・」（良好）→ 車掌「・」。返す間合いは性格のまま
/// ・運転士が手で扱ったら、その駅は運転士に任せる。おかしなことがあれば止めて運転士に知らせる
/// 送るのは <see cref="Press"/>（DoorOpnLeft など）と <see cref="Hold"/>（JoukouSokusin・Buzzer の入切）だけ。
/// </summary>
public sealed class AutoConductor
{
    private enum Phase { Running, Stopped, Opening, Open, Joukou, Closing, Closed, Done, Terminal, HandedOver }

    /// <summary>止まったとみなす速度（km/h）・開けるまで（ms）・開ききるのを待つ（ms）・閉めきるのを待つ（ms）。</summary>
    private const float StoppedSpeed = 0.05f;
    private const int OpenTimeoutMs = 3000, CloseTimeoutMs = 10_000;

    /// <summary>ドアが開ききるまで（ms）。開けてからこの間は、次の動作（乗降促進など）に移らない。</summary>
    private const int DoorOpenMs = 4000;

    /// <summary>止まってから開けるまで（ms）・「－」のブザーの長さ（ms）。性格で変える。ブザーの長さと間は、運転士が押したお手本を測った値（基本）。</summary>
    private int OpenDelayMs => Persona switch { ConductorPersona.Slow => 1500, ConductorPersona.Fast => 200, _ => 800 };
    private int LongBuzzerMs => Persona switch { ConductorPersona.Slow => 600, ConductorPersona.Fast => 400, _ => 500 };
    private int DashInPairMs => Persona switch { ConductorPersona.Slow => 500, ConductorPersona.Fast => 300, _ => 400 }; // 「・－」の「－」
    private int GapMs => Persona switch { ConductorPersona.Slow => 200, ConductorPersona.Fast => 100, _ => 150 }; // 音と音の間
    private int DotMs => Persona switch { ConductorPersona.Slow => 150, ConductorPersona.Fast => 70, _ => 100 }; // 「・」（「・・」は2打とも同じ）

    /// <summary>ブザー試験で、運転士の合図が終わってから返し始めるまで（ms）。性格で変える。</summary>
    private int ReplyDelayMs => Persona switch { ConductorPersona.Slow => 1000, ConductorPersona.Fast => 300, _ => 600 };

    /// <summary>ブザー試験で「・・－・・」を返してから、運転士の「・」（良好）を待つ長さ（ms）。過ぎたら試験は終わりにする。</summary>
    private const int TestOkWaitMs = 15_000;

    /// <summary>全編成の乗車率が変わらなくなってから閉めるまで（ms）。性格で変える。</summary>
    private int SettleMs => Persona switch { ConductorPersona.Slow => 1000, ConductorPersona.Fast => 0, _ => 500 };

    /// <summary>乗車率が変わり続けても、閉める時刻からこれだけ過ぎたら閉める（ms）。</summary>
    private const int SettleLimitMs = 30_000;

    /// <summary>乗車率がこれだけ変わらなければ、乗降が終わったとみなす（ms）。乗客は1人ずつ乗り、間が 2秒あまり空くことがある。</summary>
    private const int QuietMs = 3000;

    // 全編成の乗車率（どれか1両でも変わったら、乗降中とみなす）
    private float[]? _occ;
    private long _occChangedMs;

    private void WatchOccupancy(float[]? occ, long now)
    {
        if (occ == null || occ.Length == 0) { _occ = null; return; }
        var changed = _occ == null || _occ.Length != occ.Length;
        for (var i = 0; !changed && i < occ.Length; i++) changed = Math.Abs(occ[i] - _occ![i]) > 1e-4f;
        if (changed) { _occ = (float[])occ.Clone(); _occChangedMs = now; }
    }

    /// <summary>乗降が終わったか（全編成の乗車率が 3秒変わらず＝乗降の終わり、そこから性格の秒数が過ぎた。乗車率が読めなければ見ない）。</summary>
    private bool BoardingDone(long now, long closeAtMs) =>
        _occ == null || now - _occChangedMs >= QuietMs + SettleMs || now - closeAtMs >= SettleLimitMs;

    public ConductorPersona Persona { get; set; } = ConductorPersona.Basic;
    /// <summary>最短の開いている時間（秒）の上書き。null なら性格の値。</summary>
    public double? MinOpenSeconds { get; set; }
    /// <summary>この駅の扱いが終わった（閉めて発車の合図をした・扉を開けない停車）。</summary>
    public bool Finished => _phase == Phase.Done;
    private double MinOpen => MinOpenSeconds ?? Times.MinOpen;
    /// <summary>発車合図（全閉のあと）と、停車予告（止まる駅の <see cref="NoticeDistance"/> m 手前）のブザー。</summary>
    public ConductorBuzzer DepartBuzzer { get; set; } = ConductorBuzzer.Long;
    public ConductorBuzzer StopBuzzer { get; set; } = ConductorBuzzer.ShortShort;

    /// <summary>停車予告を鳴らす、停目までの残り（m）。</summary>
    public const double NoticeDistance = 500;

    /// <summary>停目までこれより遠く（m）に止まったら、駅に止まったとみなさない（信号待ち、ダイヤで通過の駅にシナリオに合わせて止まったとき）。</summary>
    private const double StationWithin = 100;

    /// <summary>ドアのボタンを押す（DoorOpnLeft・DoorClsLeft・DoorOpnRight・DoorClsRight）。</summary>
    public Action<string>? Press { get; set; }

    /// <summary>押している間だけのもの（JoukouSokusin・Buzzer）の入切。</summary>
    public Action<string, bool>? Hold { get; set; }

    /// <summary>運転士へのお知らせ（任せたとき・おかしなとき）。</summary>
    public Action<string>? Message { get; set; }

    /// <summary>今の様子（本体とブラウザの車掌盤に出す）。</summary>
    public string Note { get; private set; } = "待機中";

    /// <summary>この駅を運転士に任せているか・待っているか。</summary>
    public bool HandedOver => _phase == Phase.HandedOver;
    public bool Waiting { get; private set; }

    private Phase _phase = Phase.Running;
    private string _key = "", _side = "";
    private long _stoppedMs, _sentMs, _openedMs, _closedMs, _joukouMs, _buzzerMs;
    private TimeSpan _openedAt;
    private bool _joukouOn, _buzzerOn, _forceClose;
    private bool _outside; // 停車駅の手前に止まっている（予定が変わって、ここが停車駅になれば扱う）
    private bool _offStop; // 停目からずれて止まったので任せている（停目に戻れば開け直す）
    private long _reopenUntilMs;
    private bool _sawRunning; // 入れてから走ったか（走る前に止まっていてドアが開いていれば、シナリオの始めの所定）
    private string _noticedKey = "";
    private long _noticeMs;

    // ブザー試験: 返すブザー（null なら返していない）と、返し始める時刻。返し終えたら「・」を待つ
    private (int At, bool On)[]? _testReply;
    private long _testAtMs;
    private bool _testIsCheck;    // 返しているのが「・・－・・」（終えたら運転士の「・」を待つ）
    private long _testOkUntilMs;  // この時刻まで、運転士の「・」を良好として受ける
    private bool _stopped;        // 前の周期に止まっていたか（ブザー試験は止まっている間だけ受ける）

    /// <summary>性格ごとの秒数: 最短の開いている時間・閉め始め（乗降促進）の何秒前・乗降促進の長さ・乗降促進から閉までの間・全閉からブザーまで。</summary>
    private (double MinOpen, double Start, double Joukou, double ToClose, double Buzzer) Times => Persona switch
    {
        ConductorPersona.Slow => (30, 5, 4, 6, 3),
        ConductorPersona.Fast => (10, 10, 1, 2, 0.2),
        _ => (20, 10, 2, 3, 1),
    };

    /// <summary>ブザー試験の「・・－・・」（「－」は発車合図の「－」と同じ長さ）と「・」。</summary>
    private (int At, bool On)[] TestCheckPattern()
    {
        var marks = new[] { DotMs, DotMs, LongBuzzerMs, DotMs, DotMs };
        var list = new List<(int, bool)>();
        var t = 0;
        foreach (var len in marks)
        {
            list.Add((t, true));
            list.Add((t + len, false));
            t += len + GapMs;
        }
        return list.ToArray();
    }

    private (int At, bool On)[] TestDotPattern() => [(0, true), (DotMs, false)];

    /// <summary>ブザーの鳴らし方（入・切の時刻 ms）。</summary>
    private (int At, bool On)[] Pattern(ConductorBuzzer b) => b switch
    {
        ConductorBuzzer.Long => [(0, true), (LongBuzzerMs, false)],
        ConductorBuzzer.ShortLong => [(0, true), (DotMs, false), (DotMs + GapMs, true), (DotMs + GapMs + DashInPairMs, false)],
        ConductorBuzzer.ShortShort => [(0, true), (DotMs, false), (DotMs + GapMs, true), (DotMs + GapMs + DotMs, false)],
        _ => [],
    };

    /// <summary>やめる（押しっぱなしのものを戻す）。</summary>
    public void Stop()
    {
        Release();
        _phase = Phase.Running;
        _sawRunning = false;
        _outside = false;
        _noticeMs = 0;
        EndTest();
        Note = "待機中";
    }

    /// <summary>運転士が手で扱った（ブラウザ・車掌スイッチ・ゲームのキー）。止まっている駅は、発車まで運転士に任せる。</summary>
    public void DriverTookOver()
    {
        if (_phase is Phase.Running or Phase.HandedOver) return;
        HandOver("運転士が扱ったので、この駅は運転士に任せます", notify: false);
    }

    /// <summary>運転士のブザーの合図。</summary>
    public void Signal(DriverSignal signal, long now)
    {
        // ブザー試験の返事を鳴らしている間に届いた合図は捨てる（返事が来るまで待ちきれずに押したもの）
        if (_testReply != null) return;
        // 試験の「・」を待っている間は、「・」だけの合図（・・、・・・ も）を良好とみなす（待って・開け直してとは読まない）
        if (_testOkUntilMs > 0 && now <= _testOkUntilMs && signal is DriverSignal.WaitOrResume or DriverSignal.Reopen) signal = DriverSignal.Dot;
        switch (signal)
        {
            // ブザー試験: 止まっていて、ほかのブザー（発車合図・停車予告・試験の返事）を鳴らしていないときだけ受ける
            case DriverSignal.BuzzerTest when _stopped && !_buzzerOn && _testReply == null && _noticeMs == 0 && !(_phase == Phase.Closed && _buzzerMs > 0):
                _testReply = TestCheckPattern();
                _testIsCheck = true;
                _testAtMs = now + ReplyDelayMs;
                _testOkUntilMs = 0;
                Note = "ブザー試験: 「・・－・・」を返します";
                break;
            case DriverSignal.Dot when _stopped && _testReply == null && now <= _testOkUntilMs:
                _testReply = TestDotPattern();
                _testIsCheck = false;
                _testAtMs = now + ReplyDelayMs;
                _testOkUntilMs = 0;
                Note = "ブザー試験: 良好。「・」を返します";
                break;
            case DriverSignal.WaitOrResume when _phase is Phase.Open or Phase.Joukou:
                Waiting = !Waiting;
                if (Waiting && _joukouOn) { Hold?.Invoke("JoukouSokusin", false); _joukouOn = false; _phase = Phase.Open; }
                if (!Waiting) _reopenUntilMs = now; // 再開: すぐ（信号が開いていれば）乗降促進から
                Note = Waiting ? "運転士の合図で待っています（「・・」で再開）" : "再開しました";
                if (Waiting) Message?.Invoke("自動車掌: 運転士の合図「・・」で、閉めずに待っています（もう一度「・・」で再開）");
                break;
            case DriverSignal.Close when _phase is Phase.Open or Phase.Joukou:
                Waiting = false;
                _forceClose = true;
                break;
            case DriverSignal.Reopen when _phase is Phase.Closing or Phase.Closed or Phase.Done && _side.Length > 0 && _key.Length > 0:
                Release();
                Press?.Invoke("DoorOpn" + _side);
                _phase = Phase.Opening;
                _sentMs = now;
                _reopenUntilMs = now + 5000; // 開け直したら、少なくとも 5 秒は開けておく
                Note = "運転士の合図で開け直します";
                break;
        }
    }

    public void Step(AutoConductorInput s, long now)
    {
        if (!s.InGame) { Stop(); return; }
        WatchOccupancy(s.Occupancy, now);
        var stopped = s.Speed < StoppedSpeed;
        _stopped = stopped;
        if (!stopped) EndTest(); // 動き出したらブザー試験はやめる
        else StepTest(now);

        // 走り出したら次の駅へ（開いたまま走り出したら知らせる）
        if (!stopped && s.Speed > 1)
        {
            if (_phase is Phase.Open or Phase.Joukou or Phase.Opening or Phase.Terminal && !s.AllClose)
                Message?.Invoke("自動車掌: ドアが開いたまま走り出しました");
            _sawRunning = true;
            _outside = false;
            if (_phase != Phase.Running) { Release(); _phase = Phase.Running; Waiting = false; _forceClose = false; }
            Note = "走行中";
            // 停車予告: 止まる駅の停目の手前で1回
            if (_noticeMs == 0 && s.StopKey.Length > 0 && s.StopKey != _noticedKey && s.Kind is "停車" or "運転停車"
                && s.Remaining is > 0 and <= NoticeDistance && s.Speed > 5)
            {
                _noticedKey = s.StopKey;
                _noticeMs = now;
            }
            if (_noticeMs > 0 && PlayBuzzer(StopBuzzer, now - _noticeMs)) _noticeMs = 0;
            return;
        }

        switch (_phase)
        {
            case Phase.Running:
                if (!stopped || s.StopKey.Length == 0) return;
                _phase = Phase.Stopped;
                _key = s.StopKey;
                _side = "";
                _stoppedMs = now;
                Note = $"{s.Station} に停車";
                return;

            case Phase.Stopped:
                if (now - _stoppedMs < OpenDelayMs) return;
                if (!s.AllClose && !_sawRunning)
                {
                    // シナリオの始めにドアが開いているのは所定。開いているものとして扱う（発車時刻だけで閉める）
                    _side = s.DoorSide is "Left" or "Right" ? s.DoorSide : "";
                    _openedAt = s.NowTime - TimeSpan.FromSeconds(MinOpen);
                    _sentMs = now - DoorOpenMs; // 開ききっている
                    _openedMs = now;
                    _phase = s.Terminal ? Phase.Terminal : Phase.Open;
                    Note = $"{s.Station}: 乗降中";
                    return;
                }
                if (!s.AllClose) { HandOver("止まったときにドアが開いていたので、この駅は運転士に任せます"); return; }
                if (s.Remaining > StationWithin) { _outside = true; _phase = Phase.Done; Note = $"{s.Station} の手前に停車"; return; }
                if (s.Kind is "運転停車" or "通過") { _phase = Phase.Done; Note = $"{s.Station}: 運転停車（ドアは開けません）"; return; }
                if (s.DoorSide == null) { HandOver($"{s.Station}: 入った番線が確定しない・開く側が分からないので、この駅は運転士に任せます"); return; }
                if (s.DoorSide == "None") { HandOver($"{s.Station}: 客扱いしない番線なので開けません。運転士に任せます"); return; }
                if (s.WithinStop == false) { HandOver($"{s.Station}: 停目からずれて止まったので開けません。運転士に任せます（停目に戻れば開けます）"); _offStop = true; return; }
                if (s.WithinStop == null) { _phase = Phase.Done; Note = $"{s.Station}: ここでは開けません"; return; }
                _side = s.DoorSide;
                Press?.Invoke("DoorOpn" + _side);
                _phase = Phase.Opening;
                _sentMs = now;
                _openedAt = s.NowTime;
                Note = $"{s.Station}: 開けます（{(_side == "Left" ? "左" : "右")}）";
                return;

            case Phase.Opening:
                if (!s.AllClose)
                {
                    _phase = s.Terminal ? Phase.Terminal : Phase.Open;
                    _openedMs = now;
                    Note = s.Terminal ? $"{s.Station}: 終着（開けたままにします）" : $"{s.Station}: 乗降中";
                    return;
                }
                if (now - _sentMs > OpenTimeoutMs) HandOver($"{s.Station}: ドアが開かないので、運転士に任せます");
                return;

            case Phase.Open:
            case Phase.Joukou:
                if (s.AllClose) { HandOver($"{s.Station}: ドアが閉まった（自動車掌は閉めていない）ので、この駅は運転士に任せます", notify: false); return; }
                StepOpen(s, now);
                return;

            case Phase.Closing:
                if (s.AllClose)
                {
                    _phase = Phase.Closed;
                    _closedMs = now;
                    Note = $"{s.Station}: 全閉";
                    return;
                }
                if (now - _sentMs > CloseTimeoutMs) HandOver($"{s.Station}: ドアが閉まりきらないので、運転士に任せます");
                return;

            case Phase.Closed:
                if (!s.AllClose) { HandOver($"{s.Station}: ドアが開いた（自動車掌は開けていない）ので、この駅は運転士に任せます", notify: false); return; }
                if (_buzzerMs == 0)
                {
                    if (now - _closedMs < Times.Buzzer * 1000 || !s.SignalClear || _testReply != null) return; // ブザー試験の返事を鳴らし終えてから
                    _buzzerMs = now;
                }
                if (!PlayBuzzer(DepartBuzzer, now - _buzzerMs)) return;
                _phase = Phase.Done;
                Note = $"{s.Station}: 発車の合図をしました";
                return;

            case Phase.HandedOver:
                // 停目からずれて止まって任せた駅は、後退して停目に戻って止まれば、開け直す（ゆっくり戻って走行とみなされなくても）
                if (_offStop && stopped && s.StopKey == _key && s.WithinStop == true)
                {
                    _offStop = false;
                    _phase = Phase.Stopped;
                    _stoppedMs = now;
                    Note = $"{s.Station}: 停目に戻りました";
                }
                return;

            case Phase.Done when _outside && s.Remaining <= StationWithin:
                _outside = false;
                _phase = Phase.Running; // 次の周期から、この駅に止まったものとして扱う
                return;

            case Phase.Terminal:
            case Phase.Done:
                return;
        }
    }

    private void StepOpen(AutoConductorInput s, long now)
    {
        var t = Times;
        var opened = s.NowTime;
        var minDep = _openedAt + TimeSpan.FromSeconds(MinOpen);
        var dep = s.DepTime is { } d && Seconds(d - minDep) > 0 ? d : minDep; // みなす発車時刻
        var left = Seconds(dep - opened);

        if (_phase == Phase.Open)
        {
            if (Waiting) return;
            if (now - _sentMs < DoorOpenMs) { Note = $"{s.Station}: ドアが開いています"; return; } // 開ききるまで待つ
            var force = _forceClose;
            if (!force && (left > t.Start || now < _reopenUntilMs)) { Note = $"{s.Station}: 乗降中（あと {Math.Max(0, Math.Ceiling(left))} 秒）"; return; }
            if (!force && !s.SignalClear) { Note = $"{s.Station}: 出発信号機の進行を待っています"; return; }
            if (force) { BeginClose(s, now); return; }
            Hold?.Invoke("JoukouSokusin", true);
            _joukouOn = true;
            _joukouMs = now;
            _phase = Phase.Joukou;
            Note = $"{s.Station}: 乗降促進";
            return;
        }

        // 乗降促進中
        if (_joukouOn && now - _joukouMs >= t.Joukou * 1000) { Hold?.Invoke("JoukouSokusin", false); _joukouOn = false; }
        // 閉める: 乗降促進から性格の秒数が過ぎて、全編成の乗車率が変わらなくなってから（運転士の「－」はすぐ）
        var closeAt = _joukouMs + (long)(t.ToClose * 1000);
        if (_forceClose) BeginClose(s, now);
        else if (now >= closeAt)
        {
            if (BoardingDone(now, closeAt)) BeginClose(s, now);
            else Note = $"{s.Station}: 乗降が終わるのを待っています";
        }
    }

    private void BeginClose(AutoConductorInput s, long now)
    {
        if (_joukouOn) { Hold?.Invoke("JoukouSokusin", false); _joukouOn = false; }
        Press?.Invoke("DoorClsLeft");
        Press?.Invoke("DoorClsRight");
        _phase = Phase.Closing;
        _sentMs = now;
        _buzzerMs = 0;
        _forceClose = false;
        Note = $"{s.Station}: 閉めます";
    }

    /// <summary>ブザーを鳴らす（鳴らし終えたら true）。</summary>
    private bool PlayBuzzer(ConductorBuzzer b, long at)
    {
        var p = Pattern(b);
        if (p.Length == 0) return true;
        var on = false;
        foreach (var (ms, v) in p) if (at >= ms) on = v;
        if (on != _buzzerOn) { Hold?.Invoke("Buzzer", on); _buzzerOn = on; }
        return at >= p[^1].At;
    }

    /// <summary>ブザー試験の返事を鳴らす（返し始める時刻まで待つ）。「・・－・・」を返し終えたら、運転士の「・」を待つ。</summary>
    private void StepTest(long now)
    {
        if (_testReply == null)
        {
            if (_testOkUntilMs > 0 && now > _testOkUntilMs) _testOkUntilMs = 0;
            return;
        }
        if (now < _testAtMs) return;
        var at = now - _testAtMs;
        var on = false;
        foreach (var (ms, v) in _testReply) if (at >= ms) on = v;
        if (on != _buzzerOn) { Hold?.Invoke("Buzzer", on); _buzzerOn = on; }
        if (at < _testReply[^1].At) return;
        _testReply = null;
        if (_testIsCheck)
        {
            _testOkUntilMs = now + TestOkWaitMs;
            Note = "ブザー試験: 「・・－・・」を返しました（良好なら「・」）";
        }
        else Note = "ブザー試験: 終わりました";
    }

    private void EndTest()
    {
        if (_testReply != null && _buzzerOn) { Hold?.Invoke("Buzzer", false); _buzzerOn = false; }
        _testReply = null;
        _testOkUntilMs = 0;
    }

    private void HandOver(string message, bool notify = true)
    {
        Release();
        _offStop = false;
        _phase = Phase.HandedOver;
        Waiting = false;
        Note = message;
        if (notify) Message?.Invoke("自動車掌: " + message);
    }

    private void Release()
    {
        if (_joukouOn) Hold?.Invoke("JoukouSokusin", false);
        if (_buzzerOn) Hold?.Invoke("Buzzer", false);
        _joukouOn = _buzzerOn = false;
    }

    private static double Seconds(TimeSpan diff)
    {
        var s = diff.TotalSeconds;
        if (s < -12 * 3600) s += 24 * 3600;
        if (s > 12 * 3600) s -= 24 * 3600;
        return s;
    }
}

/// <summary>
/// 運転士のブザーの合図を読む（押した長さ: 0.3 秒未満は「・」、0.3 秒以上は「－」。1.2 秒あいたら合図の終わり）。
/// 運転士のお手本は「－」が 0.46 秒くらい、「・」が 0.09 秒くらい（AutoConductor のブザーの長さと同じ測り方）。
/// 「・・」= 待って／再開、「－」= 閉めて、「・・・」= 開け直して、「・・－・・」= ブザー試験、「・」= 試験の良好。それ以外は読まない。
/// </summary>
public sealed class DriverSignalReader
{
    private const int DashFromMs = 300, EndGapMs = 1200;
    private bool _down;
    private long _downMs, _upMs;
    private string _marks = "";

    /// <summary>毎周期呼ぶ。合図が終わったら、その合図を返す。</summary>
    public DriverSignal Step(bool pressed, long now)
    {
        if (pressed && !_down) { _down = true; _downMs = now; }
        else if (!pressed && _down)
        {
            _down = false;
            _upMs = now;
            var len = now - _downMs;
            _marks += len < DashFromMs ? "・" : "－";
        }
        if (_down || _marks.Length == 0 || now - _upMs < EndGapMs) return DriverSignal.None;
        var m = _marks;
        _marks = "";
        return m switch
        {
            "・・" => DriverSignal.WaitOrResume,
            "－" => DriverSignal.Close,
            "・・・" => DriverSignal.Reopen,
            "・・－・・" => DriverSignal.BuzzerTest,
            "・" => DriverSignal.Dot,
            _ => DriverSignal.None,
        };
    }
}
