using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Gokko.Common;
using TrainCrew;

namespace Gokko.Client;

/// <summary>
/// 乗務（人の運転士と人の車掌が、同じ列車に乗って遊ぶ）の中継。クライアントの本体には何も出さない。
/// ・運転士: 自分のノッチ・レバーサー・戸閉を0.02秒ごとに読み、車掌が乗っていればサーバーの中継（/crew）へ送る。
///   車掌の操作（ドア・ブザー・非常ブレーキ・再開閉・乗降促進）が届いたら、自分のゲームで同じ操作をする
/// ・車掌: 車掌用操作盤（<see cref="ConductorPanelForm"/>。常に最前面の別窓）を出す。届いた運転士のノッチ・レバーサーを
///   自分のゲームへそのまま送る（TrainCrewInput）。操作盤の操作は、自分のゲームと運転士のゲームの両方で行う。
///   運転士の操作が3秒届かなくなったら常用最大ブレーキ（B8 の直通非常は使わない）
/// 1列車に運転士1人・車掌1人まで（サーバーが断る）。
/// 運転の記録は、この exe のフォルダの crew-logs\ にだけ CSV で残す（サーバーには残さない）。
/// </summary>
public sealed partial class CrewController
{
    private const int StaleMs = 3000;

    /// <summary>操作が変わらなくても送る・記録する間隔（走っている間は短く。位置のずれを細かく見るため）。</summary>
    private const int MovingHeartbeatMs = 100;
    private const int StoppedHeartbeatMs = 500;

    /// <summary>
    /// 運転士の操作が届かないとき・車掌をやめるときにかけるブレーキ（常用最大）。
    /// B8 は直通非常で、3000形はブレーキ方式の都合でしばらく動けなくなるので使わない。
    /// </summary>
    private const int ServiceMaxBrake = 7;

    /// <summary>車掌が状態（戸閉・非常・再開閉・乗降促進）を知らせる間隔。</summary>
    private const int StatusMs = 1000;

    /// <summary>運転士のゲームのドアが、車掌のゲームとこれだけ食い違ったままなら、合わせ直す（ドアが動く時間より長く）。</summary>
    private const int DoorMismatchMs = 5000;

    /// <summary>添乗: 運転士のゲームのドアと食い違ったら、これだけ待ってから自分のゲームのドアを合わせる（開くとき・閉まりきったとき）。</summary>
    private const int RiderDoorMs = 300;

    private CrewRole _role; // 駅での交代の間だけ、参加したときの役（_baseRole）から変わる
    private readonly GameLink _game;
    private readonly ClientConfig _config;
    private readonly TciLink _tci;
    private readonly CrewLink _crew = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 20 }; // ゲームの操作を読む・送る周期（表示は0.1秒ごと）
    private long _lastViewMs;
    private ConductorPanelForm? _panel;

    // 運転士
    private long _seq = Environment.TickCount64;
    private DriverInput? _lastSent;
    private long _lastSentMs;
    private readonly ConcurrentQueue<ConductorInput> _fromConductor = new();
    private bool? _conductorAllClose;
    private long _conductorMs;
    private float? _conductorDistance; // 車掌のゲームの走った距離（試験ページからの操作では入らない）
    private long _doorMismatchSinceMs;
    private long _lastDoorFixMs;
    private string _lastOpenAction = "";
    private bool _appliedEmergency, _appliedReOpen, _appliedJoukou, _appliedBuzzer;
    private long _appliedBuzzerOffMs; // 車掌のブザーを止めた時刻（直後のゲームのブザーの状態は、自分が押したものと見なさない）
    private GlobalKeyboardHook? _keyHook; // 運転士: ゲームでブザーに使っているキーを見張る（ゲームのブザーの状態は読めないため）
    private bool _keyBuzzer;
    private readonly JoystickPoller _joystick = new(); // 運転士: コントローラー（マスコン・ゲームパッド）のボタン
    private readonly ConcurrentQueue<string> _driverKeyEvents = new(); // 運転士がキーで扱ったボタン（"ボタン名:1" / ":0"）

    // 車掌
    private volatile DriverInput? _latestInput;
    private long _latestInputMs;
    private long _lastSeq;
    private long _prevArrivalMs;
    private long _arrivalGapMs;
    private bool _haveDriver;
    private bool _linkBrake; // 運転士の操作が届かないのでブレーキをかけている
    private bool _emergency, _reOpen, _joukou, _buzzer;
    private bool _gameBuzzer;      // 車掌がゲームのキー・スイッチでブザーを押している
    private bool _localBuzzerOn;   // 自分のゲームのブザーを入れている（操作盤か、運転士のブザー）
    private long _localBuzzerOffMs;
    private long _lastPanelDoorMs; // 操作盤でドアを扱った時刻（直後のドアの開閉は、操作盤の操作として送ってある）
    private bool? _ownAllClose;
    private long _lastStatusMs;
    private DriverInput? _appliedInput;
    private int _catchUp; // 位置のずれを縮めるために、運転士のノッチへ足している段数（プラスで加速側）
    private long _catchUpMs;
    private int _maxPowerSeen = 1; // 運転士が使った一番強い力行（これより強い力行は足さない）
    private string _catchUpNote = "";
    private bool _brakeMode; // ブレーキ中の寄せ（止まる位置の予測で寄せる）をしている
    private bool _distMode; // 距離優先の寄せをしている
    private int _distNotch; // 距離優先で送っているノッチ（力行はプラス、ブレーキはマイナス）
    private int _gameMaxPower = GuessMaxPower; // 距離優先で使う力行の一番強い段（ゲームが受け付けなかったら下げる）
    private long _distNotchMs;
    // 距離優先で使う、段ごとの加速度（km/h/s。減速はマイナス）を 20km/h ごとに覚えたもの。初めは前の記録から測った値
    private readonly Dictionary<(int Notch, int Band), double> _accelModel = new();
    private int _modelNotch = int.MinValue;
    private long _modelNotchSinceMs;
    private long _notchMismatchMs; // ゲームのノッチが、送ったノッチと違い始めた時刻（0 なら同じ）
    private int _brakeOff; // ブレーキ中に、運転士のブレーキへ足している段数
    private long _brakeOffMs;
    private readonly Queue<(long Ms, float Speed)> _ownSpeeds = new(), _driverSpeeds = new();
    private double _ownDecel = double.NaN, _driverDecel = double.NaN; // 減速度（km/h/s。減速でプラス）
    private StreamWriter? _log;

    public CrewController(CrewRole role, GameLink game, ClientConfig config)
    {
        _role = _baseRole = role;
        _game = game;
        _config = config;
        _tci = new TciLink(config.Joukou);
        _held = new HeldKeys(PhoneHold);
        _crew.DriverInputReceived += OnDriverInput;
        _crew.AiTrainMotionReceived += OnAiTrainMotion;
        _crew.ConductorInputReceived += i => _fromConductor.Enqueue(i);
        _crew.PhoneInputReceived += i => _fromPhone.Enqueue(i);
        _timer.Tick += (_, _) => Tick();
    }

    public CrewRole Role => _role;

    // ---- 通信状況（LinkMonitor が読む） ----

    /// <summary>相手の操作（運転士へは車掌の、車掌・添乗へは運転士の）が最後に届いてからの時間（ミリ秒）。まだ届いていなければ -1。</summary>
    public long PeerInputAgeMs
    {
        get
        {
            var at = _role == CrewRole.Driver ? _conductorMs : Interlocked.Read(ref _latestInputMs);
            return at > 0 ? Environment.TickCount64 - at : -1;
        }
    }

    /// <summary>車掌・添乗: 運転士の操作が届いた間隔（直前の2つの間。ミリ秒）。</summary>
    public long PeerArrivalGapMs => Interlocked.Read(ref _arrivalGapMs);

    /// <summary>中継との往復の時間（ミリ秒。分からなければ -1）。</summary>
    public int CrewRttMs => _crew.RttMs;

    /// <summary>中継につながっているか。</summary>
    public bool CrewConnected => _crew.IsJoined;

    /// <summary>中継で列番の乗務に入っているか（車掌は運転士に許可されているか）。</summary>
    public bool CrewJoined => _crew.IsJoined && _crew.Status is { TrainNumber.Length: > 0 }
                              && (_role != CrewRole.Conductor || _crew.Approval is null or { State: ApprovalState.Approved });

    /// <summary>同じ列番の顔ぶれ（中継から）。</summary>
    public CrewStatus? CrewStatus => _crew.Status;

    /// <summary>中継のお知らせ（断られたなど）。</summary>
    public string CrewMessage => _crew.Message;

    /// <summary>
    /// 位置のずれ（m。車掌の列車が運転士の列車より前にいればプラス）。分からなければ NaN。
    /// 車掌・添乗は自分のゲームと運転士の操作から、運転士は車掌が1秒ごとに知らせる走った距離から（粗い）。
    /// </summary>
    public double LastGap { get; private set; } = double.NaN;

    /// <summary>ランカーブ（1駅間の走り方）が1つできた。サーバーへ送るのは本体（MainForm）。</summary>
    public event Action<RunCurve>? RunRecorded
    {
        add => _recorder.Completed += value;
        remove => _recorder.Completed -= value;
    }

    /// <summary>画面の下のお知らせに出す。</summary>
    public event Action<string>? Message;

    /// <summary>運転士へ: 自分の列車に車掌が乗っているか（本体の情報の行に出す）。</summary>
    public string Summary { get; private set; } = "";

    public void Start(string url, string password, string crewToken)
    {
        _tci.Start();
        _tci.WantStations = _role == CrewRole.Driver; // 運転士はランカーブを記録する（停車駅の一覧が要る）
        _ = LoadStopTableAsync();
        _ = LoadBrakeProfilesAsync();
        _crewToken = crewToken;
        _positionsLoaded = false;
        _positionsNextMs = 0;
        if (_role == CrewRole.Driver && _keyHook == null)
        {
            _keyHook = new GlobalKeyboardHook();
            _keyHook.KeyDown += k => OnDriverInputDevice(k.ToString(), true);
            _keyHook.KeyUp += k => OnDriverInputDevice(k.ToString(), false);
            _keyHook.Start();
        }

        _crew.Start(url, password, _role, crewToken);
        _timer.Start();
        if (_role == CrewRole.Conductor) ShowPanel(); // 添乗には操作盤を出さない（扱えるものがない）
    }

    public async Task StopAsync()
    {
        ReleaseAllHeld(); // 周期の処理を止めると期限切れも効かなくなるので、先に離す
        _timer.Stop();
        StopAiTrain();
        if (_role == CrewRole.Driver) StopConductor(); // 自動車掌が鳴らしている乗降促進・ブザーを止める
        if (_heldPanelButtons.Remove("JoukouSokusin")) _tci.SetButton("JoukouSokusin", false); // 運転士から届いた分（添乗・車掌）
        await _tci.FlushJoukouAsync();
        _keyHook?.Dispose();
        _keyHook = null;
        _keyBuzzer = false;
        _buzzerDown.Clear();
        await _crew.StopAsync();
        if (_role != _baseRole) SwitchRole(_baseRole); // 交代の途中で抜けた: 映していたノッチを残さない
        ReleaseControl();
        ClosePanel();
        await _tci.FlushJoukouAsync();
        CloseLog();
    }

    /// <summary>割り当ての文字列（"N"、"Joy0:5"、両方なら "N|Joy0:5"）を分ける。</summary>
    public static string[] SplitBindings(string? text) => (text ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private readonly HashSet<string> _buzzerDown = new(); // ブザーに割り当てたキー・ボタンのうち、押しているもの

    // 運転士のブザーを押した・離した時刻を crew-logs に残す（自動車掌のブザーの間合いを、運転士の押し方に合わせるため。ローカルで試すときだけ）
    private readonly System.Diagnostics.Stopwatch _buzzerWatch = System.Diagnostics.Stopwatch.StartNew();
    private readonly Dictionary<string, long> _buzzerLast = new();
    private bool _driverGameBuzzer;

    // 止まっている間の全編成の乗車率の変わり方を記録する（乗降の終わりの見方を決めるため。ローカルで試すときだけ）
    private string _occLogLast = "";
    private readonly System.Diagnostics.Stopwatch _occWatch = System.Diagnostics.Stopwatch.StartNew();
    private long _occLogLastMs = -1;

    private void LogOccupancy(TciState s)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GOKKO_SERVER"))) return;
        if (s.Speed > 0.05f || s.CarOccupancy is not { Length: > 0 } occ) { _occLogLast = ""; return; }
        var text = string.Join(" ", occ.Select(v => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)));
        if (text == _occLogLast) return;
        _occLogLast = text;
        var ms = _occWatch.ElapsedMilliseconds;
        var gap = _occLogLastMs < 0 ? "" : $"\t前から {ms - _occLogLastMs} ms";
        _occLogLastMs = ms;
        try
        {
            Directory.CreateDirectory(LinkMonitor.LogDir);
            File.AppendAllText(Path.Combine(LinkMonitor.LogDir, $"{DateTime.Now:yyyyMMdd}_乗車率記録.log"),
                $"{DateTime.Now:HH:mm:ss.fff}\t{(s.AllClose ? "閉" : "開")}\t{text}{gap}\t{_conductor.Note}\n");
        }
        catch
        {
            // 書けなければ残さない
        }
    }

    private void LogBuzzerEdge(bool on, string source = "キー")
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GOKKO_SERVER"))) return; // 本番では取らない（ローカルのサーバーで試すときだけ）
        var ms = _buzzerWatch.ElapsedMilliseconds;
        var gap = _buzzerLast.TryGetValue(source, out var last) ? $"\t前から {ms - last} ms" : "";
        _buzzerLast[source] = ms;
        try
        {
            Directory.CreateDirectory(LinkMonitor.LogDir);
            File.AppendAllText(Path.Combine(LinkMonitor.LogDir, $"{DateTime.Now:yyyyMMdd}_ブザー記録.log"), $"{DateTime.Now:HH:mm:ss.fff}\t{source}\t{(on ? "入" : "切")}{gap}\n");
        }
        catch
        {
            // 書けなければ残さない
        }
    }

    /// <summary>
    /// 運転士: キーかコントローラーのボタン（割り当ての文字列）を押した・離した。
    /// ブザーは押している間、ほかは同じボタンを車掌のゲームでも押す・離す。
    /// </summary>
    private void OnDriverInputDevice(string binding, bool down)
    {
        if (SplitBindings(_config.DriverBuzzerKey).Contains(binding))
        {
            if (down) _buzzerDown.Add(binding);
            else _buzzerDown.Remove(binding);
            var was = _keyBuzzer;
            _keyBuzzer = _buzzerDown.Count > 0;
            if (was != _keyBuzzer) LogBuzzerEdge(_keyBuzzer);
        }

        foreach (var (action, text) in _config.DriverKeys)
            if (DriverInput.Actions.ContainsKey(action) && SplitBindings(text).Contains(binding))
                _driverKeyEvents.Enqueue($"{action}:{(down ? 1 : 0)}");
    }

    /// <summary>運転士: ブザーの割り当て（"N|Joy0:5" のような文字列）。</summary>
    public string DriverBuzzerBindings => _config.DriverBuzzerKey;

    /// <summary>運転士: ボタンの割り当て（ボタン名 → 割り当ての文字列）。</summary>
    public IReadOnlyDictionary<string, string> DriverKeys => _config.DriverKeys;

    /// <summary>運転士: 割り当てを保存する（"Buzzer" はブザー。空は使わない）。</summary>
    public void SetDriverKeys(Dictionary<string, string> bindings)
    {
        _config.DriverBuzzerKey = bindings.GetValueOrDefault("Buzzer") ?? "";
        _config.DriverKeys = bindings.Where(kv => kv.Key != "Buzzer" && kv.Value.Length > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        _config.Save();
        _buzzerDown.Clear();
        _keyBuzzer = false;
    }

    /// <summary>乗る列番（毎周期）。</summary>
    public void SetTrain(string train)
    {
        // 駅係員: 映す列車が替わったら、前の列車の操作は使わない（ドアを前の列車に合わせ直さない）
        if (_role == CrewRole.StationStaff && train != _staffTrain)
        {
            _staffTrain = train;
            // 折り返して列番が変わっただけなら続きなので、次の列番の1通目が届くまで残す（AiTrainBrake）
            if (train.Length == 0) StopAiTrain();
            else _aiKeepUntilMs = Environment.TickCount64 + 2000;
            _latestInput = null;
            Interlocked.Exchange(ref _latestInputMs, 0);
            Interlocked.Exchange(ref _lastSeq, -1);
        }
        _crew.SetTrain(train, _role);
    }

    private string _staffTrain = "";

    /// <summary>自分のゲームのドアが全部閉まっているか（運転画面の外なら null）。放送の音をこもらせるのに使う。</summary>
    public bool? DoorsClosed { get; private set; }

    // ---- 車掌の乗務の許可（運転士が「車掌乗務を許可」を入れ、申し込みに「はい」と答えると乗れる） ----

    /// <summary>運転士へ: 車掌の乗務の申し込みが届いた（SignalR のスレッドから呼ばれる）。</summary>
    public event Action<ConductorRequest>? ConductorRequested
    {
        add => _crew.ConductorRequested += value;
        remove => _crew.ConductorRequested -= value;
    }

    /// <summary>運転士へ: 申し込みが取り消された（SignalR のスレッドから呼ばれる）。</summary>
    public event Action<string>? RequestCancelled
    {
        add => _crew.RequestCancelled += value;
        remove => _crew.RequestCancelled -= value;
    }

    /// <summary>車掌へ: 許可の状態が変わった（SignalR のスレッドから呼ばれる）。</summary>
    public event Action<CrewApproval>? ApprovalReceived
    {
        add => _crew.ApprovalReceived += value;
        remove => _crew.ApprovalReceived -= value;
    }

    public void SetAllowConductor(bool allow) => _crew.SetAllow(allow);

    public void AnswerConductor(string requestId, bool accept) => _crew.Answer(requestId, accept);

    /// <summary>車掌: ［確定］を押し直した（断られていたら、また申し込む）。</summary>
    public void Reconfirm() => _crew.Rejoin();

    public void Shutdown()
    {
        ReleaseAllHeld();
        _timer.Stop();
        StopAiTrain();
        _keyHook?.Dispose();
        _keyHook = null;
        if (_role != _baseRole) SwitchRole(_baseRole);
        ReleaseControl();
        ClosePanel();
        CloseLog();
        _tci.Dispose();
        _timer.Dispose(); // 窓を閉じるときだけ呼ばれる（このあと使わない）
    }

    // =====================================================================================
    // 車掌用操作盤
    // =====================================================================================

    /// <summary>
    /// 運転士: 運転台の車掌スイッチ（車掌用操作盤）を出す・閉じる。扱うのは自分のゲームだけ（車掌のゲームへは送らない）。
    /// キーは割り当てない（運転のキーとぶつからないように）。
    /// </summary>
    public void ToggleDriverPanel()
    {
        if (_role != CrewRole.Driver) return;
        if (_panel != null)
        {
            if (!_panel.Visible) _panel.Show(); // スマホの車掌盤のために窓を出さずに作ってあったもの: 出す
            else ClosePanel();
            return;
        }

        ShowPanel();
    }

    /// <param name="visible">false は窓を出さずに作るだけ（運転士がスマホの車掌の画面を使うとき。鍵などの状態を操作盤に持たせる）。</param>
    private void ShowPanel(bool visible = true)
    {
        if (_panel != null) return;
        ReleaseAllHeld(); // 押下の扱い先が操作盤に変わるので、先に離す
        var driver = _role == CrewRole.Driver;
        // 前の既定値（D で左の開など。WASD 移動とぶつかる）のままのキーは、1 度だけ今の既定値（数字 2〜0）に移す（自分で変えたキーは残す）
        if (!_config.ConductorKeysMoved)
        {
            foreach (var (name, old) in ConductorPanelForm.OldDefaultKeys)
                if (_config.ConductorKeys.TryGetValue(name, out var saved) && saved == old.ToString())
                    _config.ConductorKeys.Remove(name);
            _config.ConductorKeysMoved = true;
            _config.Save();
        }

        var keys = new Dictionary<string, Keys>();
        foreach (var (name, text) in _config.ConductorKeys)
            if (Enum.TryParse<Keys>(text, out var k)) keys[name] = k;
        if (driver) keys = ConductorPanelForm.DefaultKeys.Keys.ToDictionary(k => k, _ => Keys.None); // 運転士はキーで扱わない
        _panel = new ConductorPanelForm(keys);
        _panel.DoorAction += OnPanelDoor;
        _panel.SetCatchUpMode(CatchUpModeText(CatchUpMode));
        _panel.CatchUpModeClicked += CycleCatchUpMode;
        _panel.AutoClicked += ToggleAuto;
        _panel.SetAuto(_auto != null);
        _panel.NfbToggled += (action, on) =>
        {
            // 3/4閉・羽衣橋（ドアカット）: 自分のゲームで押し、運転士のゲームでも押す
            _ = _tci.PressAsync(action, 100);
            SendConductor(action);
        };
        _panel.EmergencyChanged += on =>
        {
            _emergency = on;
            _tci.SetAtoNotch(on ? -8 : 0); // 自分のゲームにも（ATO のブレーキは手動と強い方が効く）
            SendConductor("");
        };
        _panel.ReOpenChanged += on =>
        {
            _reOpen = on;
            _tci.SetButton("ReOpenSW", on);
            SendConductor("");
        };
        _panel.JoukouChanged += on =>
        {
            _joukou = on;
            _tci.SetButton("JoukouSokusin", on);
            SendConductor("");
        };
        _panel.BuzzerChanged += on =>
        {
            if (_buzzer != on && _role == CrewRole.Driver) LogBuzzerEdge(on);
            _buzzer = on;
            UpdateLocalBuzzer(); // 押している間だけ鳴る（自分のゲームにも）
            SendConductor("");
        };
        if (driver)
        {
            _panel.AllowClose = true; // 運転士は閉じるボタンで閉じられる
            var shown = _panel;
            _panel.FormClosed += (_, _) => { if (ReferenceEquals(_panel, shown)) ClosePanel(closed: true); };
            _panel.SetLink("運転台の車掌スイッチ", "自分のゲームのドア・ブザーを扱います", true);
        }
        else _panel.KeysChanged += keys =>
        {
            _config.ConductorKeys = keys.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
            _config.Save();
        };
        var b = _config.ConductorPanelBounds.Split(',');
        if (b.Length == 4 && b.All(x => int.TryParse(x, out _)))
            _panel.ApplySavedBounds(new Rectangle(int.Parse(b[0]), int.Parse(b[1]), int.Parse(b[2]), int.Parse(b[3])));
        if (visible) _panel.Show();
    }

    /// <summary>操作盤を閉じる。closed は、窓がもう閉じられた（運転士が閉じるボタンで閉じた）とき。</summary>
    private void ClosePanel(bool closed = false)
    {
        if (_panel == null) return;
        ReleaseAllHeld(); // 操作盤を閉じる前に離す
        if (_panel.Visible) // 次に出すときも同じ位置・大きさにする（窓を出さずに作ったものは覚えない）
        {
            var r = _panel.SavedBounds;
            _config.ConductorPanelBounds = $"{r.X},{r.Y},{r.Width},{r.Height}";
            _config.Save();
        }
        StopAuto("");
        if (_emergency) _tci.SetAtoNotch(0);
        if (_localBuzzerOn) _tci.SetButton("Buzzer", false);
        _emergency = _reOpen = _joukou = _buzzer = _gameBuzzer = _localBuzzerOn = false;
        // 運転士: 車掌スイッチで入れたままの非常ブレーキ・再開閉・乗降促進は、乗っている車掌・添乗のゲームでも切る
        if (_role == CrewRole.Driver) RelayDriverPanel("");
        var panel = _panel;
        _panel = null;
        if (closed) return;
        panel.AllowClose = true;
        panel.Close();
        panel.Dispose();
    }

    private void OnPanelDoor(string action)
    {
        if (_role == CrewRole.Driver)
        {
            NoteManualDoor();
            _openDoors.Note(action, Environment.TickCount64);
        }
        _lastPanelDoorMs = Environment.TickCount64;
        _ = _tci.PressAsync(action, 50);
        SendConductor(action);
    }

    // =====================================================================================

    // ---- 駅係員: 自動運転列車のブレーキと扉（AiTrainPlayer） ----

    private readonly ConcurrentQueue<AiTrainMotion> _aiMotions = new();
    private AiTrainPlayer? _aiPlayer;
    private string _aiTrain = "";   // _aiPlayer が扱っている列番
    private long _aiKeepUntilMs;    // 映す列車が替わったあと、前の列番の動きを残す期限

    private void OnAiTrainMotion(AiTrainMotion motion) => _aiMotions.Enqueue(motion); // SignalR のスレッドから呼ばれる

    /// <summary>映している列車が自動運転列車なら、そのブレーキの段（扉も扱う）。そうでなければ null。</summary>
    private int? AiTrainBrake(TciState s, long now)
    {
        // 交代待ちで一時的に駅係員になっている人には使わない
        if (_role != CrewRole.StationStaff || _baseRole != CrewRole.StationStaff)
        {
            StopAiTrain();
            return null;
        }

        while (_aiMotions.TryDequeue(out var m))
        {
            if (m.TrainNumber != _staffTrain) continue;
            if (_aiPlayer != null && m.TrainNumber != _aiTrain && m.Previous != _aiTrain)
            {
                _aiPlayer.Stop();
                _aiPlayer = null;
            }
            _aiTrain = m.TrainNumber;
            _aiPlayer ??= new AiTrainPlayer(a => RiderDoor(a, Environment.TickCount64), (name, on) => _tci.SetButton(name, on));
            _aiPlayer.Receive(m, now);
        }
        if (_aiPlayer != null && _aiTrain != _staffTrain && now > _aiKeepUntilMs) StopAiTrain();

        // 運転士の操作が届いていれば（ユーザーが引き継いだ）、そちらを映す
        if (_latestInput != null && now - Interlocked.Read(ref _latestInputMs) < StaleMs)
        {
            StopAiTrain();
            return null;
        }

        return _aiPlayer?.Step(true, s.AllClose, s.DoorSide, now);
    }

    private void StopAiTrain()
    {
        _aiPlayer?.Stop();
        _aiPlayer = null;
        _aiMotions.Clear();
    }

    private void OnDriverInput(DriverInput input)
    {
        // 送り元が替わった（運転士がつなぎ直した）ら、番号を数え直す
        var last = Interlocked.Read(ref _lastSeq);
        var now = Environment.TickCount64;
        if (input.Seq <= last && last - input.Seq < 100_000 && now - Interlocked.Read(ref _latestInputMs) < SenderGapMs) return;
        Interlocked.Exchange(ref _lastSeq, input.Seq);
        var prev = Interlocked.Exchange(ref _prevArrivalMs, now);
        if (prev > 0) Interlocked.Exchange(ref _arrivalGapMs, now - prev);
        Interlocked.Exchange(ref _latestInputMs, now);
        _latestInput = input;
        if (input.Action.Length > 0) _driverActions.Enqueue(input.Action); // 運転士がキーで扱ったボタン（毎周期の最新だけでは取りこぼすので、別に並べる）
    }

    /// <summary>乗っている列車の車両ごとの形式（ゲームの CarModel。CarStates の並びのまま。分からなければ空）。</summary>
    public IReadOnlyList<string> CarModels { get; private set; } = [];

    /// <summary>最後に読んだゲームの値そのもの（号車の表が、戸閉・電流・ブレーキ圧・ノッチを読む。読むだけ）。</summary>
    public TrainState? RawState => _tci.LastRaw;

    /// <summary>車両ごとの乗車率（ゲームの値のまま）。</summary>
    public IReadOnlyList<float> CarOccupancy { get; private set; } = [];

    /// <summary>全車の乗車率の単純平均（%）。どれか1両でも取得できなければ未取得。</summary>
    public decimal? AverageOccupancyPercent()
    {
        if (CarOccupancy.Count == 0 || CarOccupancy.Count != CarModels.Count) return null;
        decimal sum = 0;
        foreach (var rate in CarOccupancy)
        {
            if (!float.IsFinite(rate) || rate < 0 || rate > int.MaxValue) return null;
            sum += (decimal)rate;
        }
        var scale = _config.OccupancyRateIsRatio ? 100 : 1;
        return sum * scale / CarOccupancy.Count;
    }

    /// <summary>車両ごとの乗車率（%。CarModels と同じ並び）。1両でも取得できなければ空。</summary>
    public float[] CarLoadsPercent()
    {
        if (CarOccupancy.Count != CarModels.Count || CarOccupancy.Any(r => !float.IsFinite(r) || r < 0)) return [];
        var scale = _config.OccupancyRateIsRatio ? 100f : 1f;
        return CarOccupancy.Select(r => r * scale).ToArray();
    }

    private void Tick()
    {
        var s = _tci.Read();
        _lastState = s;
        if (s is { InGame: true })
        {
            CarModels = s.CarModels ?? [];
            CarOccupancy = s.CarOccupancy ?? [];
            DoorsClosed = s.AllClose;
        }
        else
        {
            CarModels = [];
            CarOccupancy = [];
            Platform = null;
            DoorsClosed = null;
        }
        if (_role == CrewRole.Driver) DriverTick(s);
        else ConductorTick(s);
        // 運転画面を出たら、PC のモニターと端末の押下は離す
        if (!MonitorDoorReady) _held.ReleaseWhere(source => source != HeldKeys.Phone);
        if (_role is CrewRole.Conductor or CrewRole.Driver) PhoneTick(s);
        _held.Expire(Environment.TickCount64);
        var now = Environment.TickCount64;
        if (now - _lastViewMs < 100) return;
        _lastViewMs = now;
        UpdateView(s);
    }

    // ---- スマホの車掌盤（車掌。PC の操作盤のリモコン。サーバーは中継だけで、表示の値はここで計算して送る） ----

    private readonly ConcurrentQueue<PhoneInput> _fromPhone = new();
    private readonly HeldKeys _held; // 押している間だけのもの（操作元ごと。スマホは 0.3 秒ごとに送り直す）
    private bool _phoneWasLinked;
    private long _lastPhoneStateMs;
    private string _lastPhoneSig = "";
    private StopDistanceResult _lastAutoStop = StopDistanceResult.Nothing;
    private StopDistanceResult _lastConductorStop = StopDistanceResult.Nothing; // 自動運転でない車掌
    private bool _driverLeftOpen, _driverRightOpen; // 運転士: 最後に開けた側（スマホの画面のドアの表示用。全閉で戻す）

    private bool _driverPhoneBuzzer; // 運転士: スマホのブザーを押している（車掌のゲームへは運転士のブザーとして届く）
    private StopDistanceResult _lastDriverStop = StopDistanceResult.Nothing;

    /// <summary>
    /// スマホの車掌盤。画面（車掌・運転士）はスマホで自由に選べ、どちらの役で乗っていても両方の画面のボタンを受ける。
    /// ・車掌: 車掌用操作盤をキーで扱ったのと同じ（鍵・走行中の開ロック・自分と運転士のゲームへの送り出しは操作盤のまま）。
    ///   運転士の画面の閉・開（DoorClsLeft など）は、鍵なしで操作盤から扱う
    /// ・運転士: 運転台の車掌スイッチと同じに、自分のゲームと乗っている車掌・添乗のゲームを扱う。
    ///   車掌の画面の鍵・開閉・非常・NFB は運転台の車掌スイッチで扱う（閉じていれば出す）。
    ///   運転士の画面の閉・開・再開閉・乗降促進・ブザーは、運転台の車掌スイッチが閉じていればここで直接扱う
    /// 走っている間の開は効かせない。押している間だけのものは、送り直しが途絶えたら離したことにする。
    /// </summary>
    private void PhoneTick(TciState? s)
    {
        var now = Environment.TickCount64;
        var driver = _role == CrewRole.Driver;
        var linked = _crew.PhoneLinked && (driver || _panel != null);
        var moving = s is { InGame: true } && s.Speed >= 0.5f;

        while (_fromPhone.TryDequeue(out var p))
        {
            if (!PhoneInput.Names.Contains(p.Name)) continue;
            if (p.Name == "AutoTwoman")
            {
                if (driver && p.Down) SetAutoTwoman(!_config.AutoTwoman); // 運転士の画面の自動ツーマンの入・切
                continue;
            }
            var momentary = PhoneInput.Momentary.Contains(p.Name);
            if (driver && _panel == null && p.Down && !momentary && !PhoneInput.DriverDoors.Contains(p.Name)) ShowPanel(visible: false);
            if (momentary)
            {
                if (p.Down) _held.Press(HeldKeys.Phone, p.Name, now);
                else _held.Release(HeldKeys.Phone, p.Name);
            }
            else if (p.Down) PhonePress(p.Name, s, moving);
        }

        // スマホが外れたら離す。送り直しが途絶えたときは Tick の期限切れで離す。鍵・ドア・非常はそのまま
        if (!linked) _held.ReleaseWhere(source => source == HeldKeys.Phone);

        if (linked != _phoneWasLinked)
        {
            _phoneWasLinked = linked;
            _lastPhoneSig = "";
            Message?.Invoke(linked ? "スマホの車掌盤がつながりました" : "スマホの車掌盤が外れました");
        }

        if (!driver)
        {
            _tci.WantStations = true; // 停目までの残りに、停車駅の一覧が要る（運転士もいつも読む）
            if (_auto == null) UpdateConductorStop(s, now);
        }
        if (!linked) return;

        var stop = StopDistanceResult.Nothing;
        var cars = 0;
        bool[] carOpen = [];
        if (s is { InGame: true } && _tci.LastRaw is { } raw)
        {
            cars = raw.CarStates?.Count ?? 0;
            carOpen = raw.CarStates?.Select(c => !c.DoorClose).ToArray() ?? [];
            if (s.IsDriver) stop = driver ? _lastDriverStop : _auto != null ? _lastAutoStop : _lastConductorStop;
        }

        if (s is { InGame: true, AllClose: true }) _driverLeftOpen = _driverRightOpen = false;
        var st = _panel?.Snapshot() ?? new ConductorPanelState
        {
            LeftOpen = _driverLeftOpen, RightOpen = _driverRightOpen, OpenLocked = moving,
            ReOpen = _reOpen, Joukou = _joukou, Buzzer = _buzzer, Emergency = _emergency
        };
        if (driver)
        {
            st.Role = "Driver";
            st.Link = _crew.Status is { Conductors: > 0 } ? "車掌が乗っています" : "車掌は乗っていません";
            st.LinkOk = true;
            st.HasDriver = true;
        }
        else
        {
            st.HasDriver = _crew.Status is { Drivers: > 0 };
            st.DriverAgeMs = PeerInputAgeMs;
        }
        st.Train = _crew.Status?.TrainNumber ?? "";
        st.Auto = _auto != null;
        st.AutoTwoman = driver && _config.AutoTwoman;
        st.AutoTwomanNote = driver ? AutoTwomanNote : "";
        st.InGame = s is { InGame: true };
        st.AllClose = s is { InGame: true } ? s.AllClose : null;
        st.Speed = s is { InGame: true } ? MathF.Round(s.Speed, 1) : 0;
        st.Cars = cars;
        st.CarOpen = carOpen;
        if (stop.Kind != StopDistanceKind.None)
        {
            st.StopStation = stop.Station;
            st.StopTrack = stop.Track;
            st.StopOffset = _stopDistance.OffsetFor(stop, cars);
            st.StopRemaining = Math.Round(stop.Remaining, 1);
            st.ZeroRemaining = Math.Round(stop.Remaining + st.StopOffset, 1);
            st.StopConfirmed = stop.Kind == StopDistanceKind.Confirmed;
        }
        st.RttMs = _crew.RttMs;

        // 変わったらすぐ（0.1秒あけて）、走っている間は 0.25 秒ごと、止まっていれば 1 秒ごと
        var sig = $"{st.Role}|{st.Train}|{st.Link}|{st.Message}|{st.Emergency}{st.LeftKey}{st.RightKey}{st.LeftOpen}{st.RightOpen}{st.OpenLocked}" +
                  $"{st.ReOpen}{st.Joukou}{st.Buzzer}{st.Door34}{st.DoorCut}{st.Auto}{st.AutoTwoman}{st.InGame}|{st.AutoTwomanNote}|{st.AllClose}|{st.StopStation}|{st.StopTrack}|" +
                  string.Concat(carOpen.Select(o => o ? '1' : '0'));
        var interval = sig != _lastPhoneSig ? 100 : st.Speed > 0.5f ? 250 : 1000;
        if (now - _lastPhoneStateMs < interval) return;
        _lastPhoneStateMs = now;
        _lastPhoneSig = sig;
        _crew.SendPanelState(st);
    }

    /// <summary>スマホの押したとき（押している間だけのもの以外）。</summary>
    private void PhonePress(string name, TciState? s, bool moving)
    {
        if (PhoneInput.DriverDoors.Contains(name))
        {
            if (name.StartsWith("DoorOpn") && moving)
            {
                Message?.Invoke("走行中なので、スマホのドアの開は効かせませんでした");
                return;
            }
            if (_panel != null)
            {
                _panel.RemoteInput(name, true); // 操作盤から（自分のゲームと、相手のゲームへ）
                return;
            }
            if (_role != CrewRole.Driver || s is not { InGame: true }) return;
            NoteManualDoor();
            DriverDoor(name);
            return;
        }
        _panel?.RemoteInput(name, true);
    }

    /// <summary>スマホの押している間だけのもの（再開閉・乗降促進・ブザー）の入・切。</summary>
    private void PhoneHold(string name, bool on)
    {
        if (_panel != null)
        {
            _panel.RemoteInput(name, on);
            return;
        }
        if (_role != CrewRole.Driver) return;
        // 運転士で、運転台の車掌スイッチを閉じているとき: 自分のゲームと、乗っている車掌・添乗のゲームで直接扱う
        switch (name)
        {
            case "LeftReOpen" or "RightReOpen":
                var reOpen = _held.IsHeld("LeftReOpen") || _held.IsHeld("RightReOpen");
                if (reOpen == _reOpen) return;
                _reOpen = reOpen;
                _tci.SetButton("ReOpenSW", reOpen);
                RelayDriverPanel("");
                return;
            case "Joukou":
                NoteManualDoor();
                DriverJoukou(on);
                return;
            case "Buzzer":
                if (_driverPhoneBuzzer != on) LogBuzzerEdge(on);
                _driverPhoneBuzzer = on;
                _tci.SetButton("Buzzer", on);
                return;
        }
    }

    // ---- 車両モニター（PC の画面と端末）のドア操作。扱い方はスマホの車掌盤と同じで、サーバーは通さない ----

    private TciState? _lastState;

    /// <summary>モニターのドア操作の画面に出す値。</summary>
    internal readonly record struct MonitorDoor(bool Ready, bool Locked, bool AllClose, bool LeftOpen, bool RightOpen, bool Door34);

    /// <summary>運転士として乗っていて、ゲームの運転画面にいるときだけ操作できる。</summary>
    internal bool MonitorDoorReady => _role == CrewRole.Driver && _timer.Enabled && _lastState is { InGame: true };

    internal bool MonitorMoving => _lastState is { InGame: true, Speed: >= 0.5f };

    internal MonitorDoor MonitorDoorState()
    {
        var allClose = _lastState is { InGame: true, AllClose: true };
        if (allClose) _driverLeftOpen = _driverRightOpen = false;
        var panel = _panel?.Snapshot();
        var (left, right) = _role == CrewRole.Driver ? (_openDoors.Left, _openDoors.Right) : (panel?.LeftOpen ?? false, panel?.RightOpen ?? false);
        return new(MonitorDoorReady, panel?.OpenLocked == true || MonitorMoving, allClose, left, right, panel?.Door34 == true);
    }

    private readonly OpenDoorSides _openDoors = new(); // 運転士: モニターに出す、ドアが開いている側

    /// <summary>
    /// モニターと端末の閉・開（「設定」を押したあと）。名前は DoorOpnLeft などの左右のある名前だけ。走行中の開は効かせない。
    /// 断ったときは理由、受けたときは空。
    /// </summary>
    internal string MonitorDoorPress(string name)
    {
        if (!PhoneInput.DriverDoors.Contains(name) || !MonitorDoorReady) return "いまは操作できません";
        var open = name.StartsWith("DoorOpn", StringComparison.Ordinal);
        if (open && MonitorMoving) return "走行中は、ドアを開けられません";
        if (_panel?.DoorRefusal(open) is { } why) return why;
        PhonePress(name, _lastState, MonitorMoving);
        return "";
    }

    /// <summary>
    /// PC のモニターの再開閉・乗降促進・ブザーの入・切。押している間は 300ms ごとに repeat=true で届き、1000ms 届かなければ離したことにする。
    /// repeat は押している最中のものだけ受ける（こちらで離したあとに届いた送り直しで、押し直さないように）。
    /// </summary>
    internal void MonitorHold(string name, bool on, bool repeat)
    {
        if (!PhoneInput.Momentary.Contains(name)) return;
        if (!on) _held.Release(HeldKeys.Pc, name);
        else if (MonitorDoorReady) _held.Press(HeldKeys.Pc, name, Environment.TickCount64, repeat: repeat);
    }

    /// <summary>
    /// 端末の再開閉・乗降促進・ブザーの入と再送。
    /// 断ったときは理由。受けたとき、または「切」が先に届いていたときは null。
    /// </summary>
    internal string? DeviceHold(string deviceId, string session, string name, long press, bool repeat)
    {
        var source = HeldKeys.Device(deviceId);
        if (_held.WasReleased(source, name, session, press)) return null;
        if (!MonitorDoorReady) return "いまは操作できません";
        return _held.Press(source, name, Environment.TickCount64, session, press, repeat) ? null : "通信が途切れたので離しました。押し直してください";
    }

    internal void DeviceRelease(string deviceId, string session, string name, long press) =>
        _held.Release(HeldKeys.Device(deviceId), name, session, press);

    /// <summary>keep が false の端末の押下を離す（操作権の移動・停止・切断など）。</summary>
    internal void ReleaseDeviceHeld(Func<string, bool> keep) =>
        _held.ReleaseWhere(source => HeldKeys.DeviceOf(source) is { } id && !keep(id));

    /// <summary>PC のモニターで押しているものを、すべて離す（画面の切り替え・フォーカス喪失・ページの異常終了・終了のとき）。</summary>
    internal void ReleaseMonitorHeld() => _held.ReleaseWhere(source => source == HeldKeys.Pc);

    private void ReleaseAllHeld() => _held.ReleaseWhere(_ => true);

    /// <summary>運転士: 扱ったドアの側を覚える（自分・車掌のどちらが扱っても）。</summary>
    private void NoteDriverDoor(string action)
    {
        _openDoors.Note(action, Environment.TickCount64);
        switch (action)
        {
            case "DoorOpnLeft": _driverLeftOpen = true; break;
            case "DoorClsLeft": _driverLeftOpen = false; break;
            case "DoorOpnRight": _driverRightOpen = true; break;
            case "DoorClsRight": _driverRightOpen = false; break;
        }
    }

    // ---- 運転士のドア操作（ブラウザの車掌盤・運転台の車掌スイッチを閉じているとき・自動ツーマンで使い回す） ----

    /// <summary>運転士: 自分のゲームのドアを扱い、乗っている車掌・添乗のゲームへも送る。</summary>
    private void DriverDoor(string action)
    {
        _ = _tci.PressAsync(action, 50);
        RelayDriverPanel(action);
        NoteDriverDoor(action);
    }

    /// <summary>運転士: 乗降促進の入切（自分のゲームと、乗っている車掌・添乗のゲーム）。</summary>
    private void DriverJoukou(bool on)
    {
        _joukou = on;
        _tci.SetButton("JoukouSokusin", on);
        RelayDriverPanel("");
    }

    // ---- 自動ツーマン（運転士。車掌がいない列車で、ドアをクライアントが扱う） ----

    private readonly AutoConductor _conductor = new();
    private readonly DriverSignalReader _signalReader = new();
    private bool _conductorBuzzerOn; // 自動車掌がブザーを鳴らしている（運転士の合図として読まない）
    private bool _conductorResting;  // 人の車掌が乗っているので休んでいる
    private bool _conductorWired;

    /// <summary>自動ツーマンが入っているか（本体とブラウザの車掌盤に出す）。</summary>
    public bool AutoTwoman => _config.AutoTwoman;

    /// <summary>自動車掌の今の様子。</summary>
    public string AutoTwomanNote => !_config.AutoTwoman ? "切" : _conductorResting ? "車掌が乗っているので休んでいます" : _conductor.Note;

    private ConductorPersona _serverPersona = ConductorPersona.Basic; // サーバーが行路ごとに決めた性格（届くまでは基本）

    /// <summary>この列車に関係する速度規制（自動運転が従う）。なければ null。</summary>
    public void SetSpeedRestrictions(IReadOnlyList<SpeedRestrictionView>? list) => _speedRestrictions = list;

    private volatile IReadOnlyList<SpeedRestrictionView>? _speedRestrictions; // 自動運転が従う速度規制

    /// <summary>サーバーから届いた自動車掌の性格（行路ごとに固定・ロープレ時刻の再設定で決め直し）。null・知らない値なら今のまま。</summary>
    public void SetConductorPersona(string? persona)
    {
        if (Enum.TryParse<ConductorPersona>(persona, out var p)) _serverPersona = p;
    }

    /// <summary>自動ツーマンを入れる・切る（運転士の一任）。</summary>
    public void SetAutoTwoman(bool on)
    {
        if (_config.AutoTwoman == on) return;
        _config.AutoTwoman = on;
        _config.Save();
        if (!on) StopConductor();
        Message?.Invoke(on ? "自動ツーマンを入れました" : "自動ツーマンを切りました");
    }

    /// <summary>自動車掌のブザーを変える。</summary>
    public void SetAutoConductorStyle(string departBuzzer, string stopBuzzer)
    {
        _config.AutoConductorDepartBuzzer = departBuzzer;
        _config.AutoConductorStopBuzzer = stopBuzzer;
        _config.Save();
    }

    /// <summary>乗降促進ボタン動作を変える（次に鳴らすときから使う）。</summary>
    public void SetJoukou(bool commuterAlternate, bool limitedExpressAlternate)
    {
        _config.Joukou.CommuterAlternate = commuterAlternate;
        _config.Joukou.LimitedExpressAlternate = limitedExpressAlternate;
        _config.Save();
    }

    private void StopConductor()
    {
        _conductor.Stop();
        if (_joukou && _panel == null) DriverJoukou(false);
        if (_conductorBuzzerOn) { _tci.SetButton("Buzzer", false); _conductorBuzzerOn = false; }
    }

    /// <summary>運転士が手で扱った（ブラウザ・車掌スイッチ）。その駅は運転士に任せる。</summary>
    private void NoteManualDoor()
    {
        if (_config.AutoTwoman) _conductor.DriverTookOver();
    }

    private List<StationPlanView> _plan = new();
    private readonly StopPlan _stopPlan = new(); // 列番のダイヤで止まる駅（ダイヤ運転中）

    /// <summary>サーバーから届いた自列車の、この先の駅ごとの予定（臨時停車・発車時刻・出発抑止。変わったときだけ届く）。</summary>
    public void SetPlan(List<StationPlanView> plan, bool diaMode, Dictionary<string, string>? diaDeps, List<DiaStopView>? diaStops)
    {
        _plan = plan;
        _diaMode = diaMode;
        _diaDeps = diaDeps;
        _stopPlan.Set(plan, diaMode ? diaStops : null);
    }

    // ダイヤの全停車駅の発車時刻（予定は進路を扱う駅だけなので、こちらを先に見る）
    private Dictionary<string, string>? _diaDeps;

    // ダイヤ運転中だけ、サーバーの発車時刻を使う（ゲームの時計がロープレ時刻に合っている）。ほかはゲームのシナリオの時刻
    // （フリーで列番を打ち換えると、サーバーの時刻は新しい列番のダイヤになり、ゲームの時計と合わない）
    private bool _diaMode;

    /// <summary>サーバーの予定の発車時刻（時刻を変えたらその時刻）。なければ null。</summary>
    private TimeSpan? PlanDepTime(string station) =>
        (_plan.FirstOrDefault(p => p.Name == station)?.Dep ?? (_diaDeps != null && _diaDeps.TryGetValue(station, out var dd) ? dd : null)) is { } d && TimeSpan.TryParse(d, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : null;

    private const int DwellSeconds = 30; // 停車時間の見込み（秒）
    private Func<string, TimeSpan?>? _planArrival; // 自動運転に渡す PlanArrTime（毎周期デリゲートを作らない）
    private Func<string, TimeSpan?>? _planDeparture; // 自動運転に渡す PlanDepTime

    /// <summary>自動運転の着時刻。サーバーは着時刻を送っていないので、発車時刻から停車時間を引いて見込む。</summary>
    private TimeSpan? PlanArrTime(string station)
    {
        if (PlanDepTime(station) is not { } dep) return null;
        var arr = dep - TimeSpan.FromSeconds(DwellSeconds);
        return arr < TimeSpan.Zero ? arr + TimeSpan.FromHours(24) : arr;
    }

    /// <summary>その駅で出発抑止がかかっているか。</summary>
    private bool DepartureHeld(string station) => _plan.FirstOrDefault(p => p.Name == station)?.DepartHeld == true;

    /// <param name="position">自列車の位置から出した、停目までの残り。出せなければ null（信号機から出した残りで見る）。</param>
    private void AutoConductorTick(TciState s, TrainState raw, IReadOnlyList<SignalInfo> signals, StopDistanceResult stop, double? position, long now)
    {
        if (!_conductorWired)
        {
            _conductorWired = true;
            _conductor.Press = a => DriverDoor(a);
            _conductor.Hold = (name, on) =>
            {
                if (name == "Buzzer") { _conductorBuzzerOn = on; _tci.SetButton("Buzzer", on); }
                else DriverJoukou(on);
            };
            _conductor.Message = m => Message?.Invoke(m);
        }
        if (!_config.AutoTwoman) return;

        // 人の車掌が乗っていれば休む（降りたら戻る）
        var resting = _crew.Status is { Conductors: > 0 };
        if (resting != _conductorResting)
        {
            _conductorResting = resting;
            if (resting) StopConductor();
            Message?.Invoke(resting ? "車掌が乗ったので、自動車掌は休みます" : "車掌が降りたので、自動車掌が戻りました");
        }
        if (resting) return;

        // 性格: サーバーが行路ごとに決めたもの（ロープレ時刻を設定し直すまで変わらない）
        _conductor.Persona = _serverPersona;
        _conductor.DepartBuzzer = Enum.TryParse<ConductorBuzzer>(_config.AutoConductorDepartBuzzer, out var b) ? b : ConductorBuzzer.Long;
        _conductor.StopBuzzer = Enum.TryParse<ConductorBuzzer>(_config.AutoConductorStopBuzzer, out var sb) ? sb : ConductorBuzzer.ShortShort;

        // 運転士のブザーの合図（自動車掌が鳴らしているブザーは読まない）
        var driverBuzzer = _keyBuzzer || _driverPhoneBuzzer || (_panel != null && _buzzer);
        var signal = _signalReader.Step(driverBuzzer && !_conductorBuzzerOn, now);
        if (signal != DriverSignal.None) _conductor.Signal(signal, now);

        var list = raw.stationList;
        var index = StationIndex(raw, stop);
        var here = index >= 0 ? list![index] : null;
        var stops = _stopPlan.Apply(_gameStops);
        var terminal = index >= 0 && _stopPlan.IsTerminal(stop.Station, stops.FindLastIndex(x => x.Stops) == index);
        var kind = here == null ? "" : _stopPlan.Kind(stop.Station, here.stopType == StopType.StopForOperation ? "運転停車" : here.stopType == StopType.Passing ? "通過" : "停車",
            _crew.Status?.TrainNumber is { Length: > 0 } number ? number : s.DiaName, terminal);
        var depTime = here == null ? (TimeSpan?)null : _diaMode ? PlanDepTime(stop.Station) : here.DepTime > TimeSpan.Zero ? here.DepTime : null;

        string? side = null;
        bool? within = null;
        if (PlatformDoor(raw, stop, position != null) is { } door)
        {
            side = door.Side;
            // 自列車の位置から出した残りがあれば、それだけで見る。なければ、表の幅（駅ごと。今は前後 2m）の中に止まっていれば（信号機から出した値・ゲームの距離から出した値のどちらかが入れば）開ける。外なら運転士に任せ、表の幅の中へ戻って止まれば開け直す（AutoConductor）
            within = position is { } p ? StopDistance.WithinDoor(p, null, door.Before, door.After)
                : StopDistance.WithinDoor(stop.Remaining, stop.Game, door.Before, door.After);
        }

        var first = AutoDriver.OnRoute(signals).FirstOrDefault();
        var clear = first != null && !AutoDriver.IsStop(first.phase) && !DepartureHeld(stop.Station);
        _conductor.Step(new AutoConductorInput(s.InGame, s.Speed, s.AllClose, raw.NowTime, here == null ? "" : stop.Key, stop.Station, kind, depTime,
            terminal && !StopPlan.ShuntsNext(stops, index), side, within, clear, stop.Kind == StopDistanceKind.None ? null : position ?? stop.Remaining, s.CarOccupancy), now);
    }

    /// <summary>停目を出している駅の、ゲームの停車駅の一覧での番号（なければ -1）。</summary>
    private static int StationIndex(TrainState raw, StopDistanceResult stop) =>
        raw.stationList == null || stop.Kind == StopDistanceKind.None ? -1
            : raw.stationList.FindIndex(x => GameStop.KeyOf(x.Name, x.StopPosName) == stop.Key);

    /// <summary>開く側（ホームのある側）。入った番線が確定しているときだけ表から引く。自動車掌とモニターの表示で使う。</summary>
    private DoorSide? PlatformDoor(TrainState raw, StopDistanceResult stop, bool positioned = false) =>
        StationIndex(raw, stop) >= 0 ? StopDistance.DoorFor(_stopTable, stop, positioned) : null;

    // ---- 運転士 ----

    private void DriverTick(TciState? s)
    {
        var now = Environment.TickCount64;
        // 停目の表（開く側も）が読めていなければ読み直す（サーバーの再起動中に乗務を始めると、読めないままになる）
        if (_stopTable == null && !_stopTableLoading && now - _stopTableTriedMs > StopTableRetryMs) _ = LoadStopTableAsync();
        // 停止位置の表は、参加できてから読む（合い札は、参加するまで使えない）
        if (!_positionsLoaded && !_positionsLoading && now >= _positionsNextMs && _crewToken.Length > 0 && _crew.Status != null) _ = LoadPositionsAsync();
        // ゲームのキーで押したブザーも記録する（自動車掌が鳴らしているものは除く）
        var gameBuzzerNow = s is { InGame: true, Buzzer: true } && !_conductorBuzzerOn;
        if (gameBuzzerNow != _driverGameBuzzer) { _driverGameBuzzer = gameBuzzerNow; LogBuzzerEdge(gameBuzzerNow, "ゲーム"); }
        if (s is { InGame: true }) LogOccupancy(s);
        if (s is { InGame: true }) _panel?.SetOpenLocked(s.Speed > 0.05f); // 走っている間は開をロック（戸閉保安装置の表示灯も）
        string? platform = null;
        var scenarioSide = ""; // シナリオの開く側（シナリオと同じ番線に入ったと確かめたときだけ）
        if (s is { InGame: true, IsDriver: true } && _tci.LastRaw is { } raw)
        {
            var signals = _tci.Signals();
            _lastDriverStop = UpdateStop(s, raw, signals); // スマホの車掌盤の停目にも使う
            platform = PlatformDoor(raw, _lastDriverStop)?.Side;
            if (_lastDriverStop.TrackSeen && _lastDriverStop.Track == _lastDriverStop.ScenarioTrack) scenarioSide = s.DoorSide;
            if (_trainChanged is { } why)
            {
                // 列車が替わった: 自動車掌も初めから（前の列車の終着のまま止まらないように）
                _trainChanged = null;
                if (_config.AutoTwoman && !_conductorResting)
                {
                    StopConductor();
                    Message?.Invoke($"自動車掌: {why}ので、停車駅を読み直して初めから扱います");
                }
            }
            var cars = raw.CarStates?.Count ?? 0;
            var kilometer = _game.Latest?.Position;
            var position = _positionMeter.Update(_lastDriverStop, _stopDistance.MarkerOffset(_lastDriverStop, cars), cars, raw.TotalLength, s.Speed, kilometer, now);
            AutoConductorTick(s, raw, signals, _lastDriverStop, position, now);
            Record("manual", s, raw, _lastDriverStop, signals, 0, 0, now, kilometer?.Kilometer, position);
        }
        if (s is { InGame: true })
        {
            _openDoors.Update(s.AllClose, platform, now);
            _panel?.SyncDoors(s.AllClose, scenarioSide, _openDoors.Shown(scenarioSide)); // 運転台の車掌スイッチの絵をゲームのドアに合わせる
        }

        foreach (var (binding, down) in _joystick.Poll()) OnDriverInputDevice(binding, down); // コントローラーのボタン
        while (_fromConductor.TryDequeue(out var c))
        {
            _conductorAllClose = c.AllClose;
            _conductorMs = now;
            if (c.AllClose != null) _conductorDistance = c.TraveledDistance;
            ApplyConductorState(c.Emergency, c.ReOpen, c.Joukou, c.Buzzer);
            switch (c.Action)
            {
                case { Length: > 0 } when c.Action.StartsWith("DoorOpn") && s != null && s.Speed > 0.05f:
                    // 走っている間は、車掌のドアの開を効かせない（車掌がゲームの車掌スイッチを直接触ったときなど、操作盤のロックを通らない開もあるため）
                    Message?.Invoke("走行中なので、車掌のドアの開は効かせませんでした");
                    break;
                case { Length: > 0 }:
                    _ = _tci.PressAsync(c.Action, 50);
                    if (c.Action.StartsWith("DoorOpn")) _lastOpenAction = c.Action;
                    NoteDriverDoor(c.Action);
                    _lastDoorFixMs = now; // 押したばかりなので、しばらく合わせ直さない
                    _doorMismatchSinceMs = 0;
                    break;
            }
        }

        // 車掌の知らせが途絶えたら、押しっぱなしの操作（非常・再開閉・乗降促進・ブザー）を戻す
        if (now - _conductorMs > StaleMs && (_appliedEmergency || _appliedReOpen || _appliedJoukou || _appliedBuzzer))
        {
            ApplyConductorState(false, false, false, false);
            Message?.Invoke("車掌の操作が届かなくなったので、車掌の非常ブレーキ・再開閉・乗降促進・ブザーを戻しました");
        }

        if (s == null || !s.InGame)
        {
            _openDoors.Clear();
            CloseLog(); // 運転画面を出たら、次のシナリオは別のファイルにする
            DropKeyEventsOutsideGame();
            StopConductor();
            return;
        }

        // 押した操作が効かなかったとき（1回目の戸閉が効かないことがある）に備えて、
        // 止まっている間に車掌のゲームとドアが食い違ったままなら合わせ直す（閉は左右とも、開は車掌が最後に開けた側。
        // DoorOpn・DoorCls は体のある側だけを扱うので使わない）
        if (_conductorAllClose is { } want && now - _conductorMs < StaleMs && s.Speed < 0.5f && want != s.AllClose
            && (want || _lastOpenAction.Length > 0))
        {
            if (_doorMismatchSinceMs == 0) _doorMismatchSinceMs = now;
            if (now - _doorMismatchSinceMs > DoorMismatchMs && now - _lastDoorFixMs > DoorMismatchMs)
            {
                if (want)
                {
                    _ = _tci.PressAsync("DoorClsLeft", 50);
                    _ = _tci.PressAsync("DoorClsRight", 50);
                }
                else
                {
                    _ = _tci.PressAsync(_lastOpenAction, 50);
                    _openDoors.Note(_lastOpenAction, now);
                }
                _lastDoorFixMs = now;
                _doorMismatchSinceMs = 0;
                Message?.Invoke("ドアを車掌に合わせました");
            }
        }
        else
        {
            _doorMismatchSinceMs = 0;
        }

        // 運転士が押したブザー: ブザーのキーを押している間（キーはゲームにもそのまま届く）。
        // ゲームのブザーの状態（trainSwitch）は今のゲームでは値が入らないが、入るようになったときのために見ておく
        // （車掌のブザーを自分のゲームで鳴らしている間と、止めた直後は除く）
        var ownBuzzer = _keyBuzzer || _driverPhoneBuzzer || (_panel != null && _buzzer) || (s.Buzzer && !_appliedBuzzer && now - _appliedBuzzerOffMs > 400);

        var game = _game.Latest;
        var input = new DriverInput
        {
            Power = s.Power, Brake = s.Brake, Reverser = s.Reverser, Speed = s.Speed, AllClose = s.AllClose, Buzzer = ownBuzzer,
            TraveledDistance = game?.TraveledDistance ?? 0, NextStationDistance = s.NextStationDistance, NextStation = s.NextStation,
            ClientMs = Environment.TickCount64
        };
        // 運転士がキーで扱ったボタン（勾配起動など）は、1つずつすぐ送る（押した・離した）
        while (_driverKeyEvents.TryDequeue(out var ev))
        {
            if (!HasFollowers) continue;
            _crew.SendDriverInput(new DriverInput
            {
                Seq = ++_seq, Power = input.Power, Brake = input.Brake, Reverser = input.Reverser, Speed = input.Speed, AllClose = input.AllClose,
                Buzzer = input.Buzzer, TraveledDistance = input.TraveledDistance, NextStationDistance = input.NextStationDistance,
                NextStation = input.NextStation, ClientMs = input.ClientMs, Action = ev
            });
        }

        var changed = _lastSent == null || _lastSent.Power != input.Power || _lastSent.Brake != input.Brake
                      || _lastSent.Reverser != input.Reverser || _lastSent.AllClose != input.AllClose || _lastSent.Buzzer != input.Buzzer;
        if (!changed && input.ClientMs - _lastSentMs < (s.Speed > 0.1f ? MovingHeartbeatMs : StoppedHeartbeatMs)) return;
        input.Seq = ++_seq;
        if (HasFollowers) _crew.SendDriverInput(input); // 車掌か添乗が乗っているときだけ送る
        WriteDriverLog(input, s);
        _lastSent = input;
        _lastSentMs = input.ClientMs;
    }

    /// <summary>
    /// 運転士: 運転画面の外で扱ったキー・ボタンは、あとで（運転画面に入ったときに）まとめて送らない。
    /// 車掌スイッチの入・切（非常ブレーキ・再開閉・乗降促進）だけは、車掌・添乗のゲームと食い違わないように残す（ドア・NFB の押しは捨てる）。
    /// </summary>
    private void DropKeyEventsOutsideGame()
    {
        if (_driverKeyEvents.IsEmpty) return;
        var keep = new List<string>();
        while (_driverKeyEvents.TryDequeue(out var ev))
        {
            if (!ev.StartsWith(DriverInput.PanelPrefix, StringComparison.Ordinal)) continue;
            var name = ev[DriverInput.PanelPrefix.Length..ev.LastIndexOf(':')];
            if (name is DriverInput.PanelEmergency or "ReOpenSW" or "JoukouSokusin") keep.Add(ev);
        }

        foreach (var ev in keep) _driverKeyEvents.Enqueue(ev);
    }

    /// <summary>運転士のゲームに、車掌の非常ブレーキ・再開閉・乗降促進・ブザーの状態を合わせる（変わったときだけ送る）。</summary>
    private void ApplyConductorState(bool emergency, bool reOpen, bool joukou, bool buzzer)
    {
        if (buzzer != _appliedBuzzer)
        {
            _tci.SetButton("Buzzer", buzzer);
            _appliedBuzzer = buzzer;
            if (!buzzer) _appliedBuzzerOffMs = Environment.TickCount64;
        }

        if (emergency != _appliedEmergency)
        {
            _tci.SetAtoNotch(emergency ? -8 : 0);
            _appliedEmergency = emergency;
            Message?.Invoke(emergency ? "車掌が非常ブレーキを入れました" : "車掌の非常ブレーキが切れました");
        }

        if (reOpen != _appliedReOpen)
        {
            _tci.SetButton("ReOpenSW", reOpen);
            _appliedReOpen = reOpen;
        }

        if (joukou != _appliedJoukou)
        {
            _tci.SetButton("JoukouSokusin", joukou);
            _appliedJoukou = joukou;
        }
    }

    // ---- 車掌 ----

    private bool _speedCheckTold; // 頭打ち照査の案内を出した（運転画面に入り直すまで、もう出さない）

    /// <summary>
    /// 車掌・添乗のゲームで頭打ち照査が効いていたら（110km/h の区間で、ATS の速度が 110 のまま。効いていなければ 3000 など）、ゲームの設定を無効にするよう知らせる。
    /// ゲームの設定が有効だと、こちらから外せず、110km/h を超えて運転士との距離を詰められない。
    /// </summary>
    private void WarnSpeedCheck(TciState s)
    {
        if (_speedCheckTold || AutoDriving || s.Speed < 5 || s.SpeedLimit < 110 || s.AtsSpeed is not (>= 110 and <= 112)) return;
        _speedCheckTold = true;
        Message?.Invoke("ゲームの設定「フリーモードの頭打ち照査」を無効にしてください（有効だと、運転士の列車に追いつけないことがあります）");
    }

    private void ConductorTick(TciState? s)
    {
        if (s != null && s.InGame) WarnSpeedCheck(s);
        if (s == null || !s.InGame)
        {
            _speedCheckTold = false;
            _ownAllClose = null;
            StopAiTrain();
            if (!Following) ForgetDriverShift(); // 追従中は、一瞬読めなかっただけで基準を失うと急に加減速するので残す
            CloseLog();
            _fromConductor.Clear(); // 運転画面の外で届いた車掌のドアの操作は、あとで押さない
            return;
        }

        var now = Environment.TickCount64;
        var rider = _role is CrewRole.Rider or CrewRole.StationStaff; // 添乗・駅係員: 運転士の操作を映すだけ（ドア・ブザーは送らない）

        // 車掌がゲームの中で（キーや車掌スイッチを直接触って）ドアを扱ったら、すぐ運転士のゲームでも同じにする。
        // 読めるのは「全部閉まった」「開いた」だけなので、閉は閉まりきったとき（左右とも）、開は開いたときに駅の開く側で送る。
        // 操作盤で扱った直後は、操作盤の操作として送ってあるので送らない
        if (!rider && _ownAllClose is { } wasClosed && wasClosed != s.AllClose && now - _lastPanelDoorMs > 6000)
        {
            if (s.AllClose)
            {
                SendConductor("DoorClsLeft", s.AllClose);
                SendConductor("DoorClsRight", s.AllClose);
            }
            else if (s.DoorSide.Length > 0)
            {
                SendConductor("DoorOpn" + s.DoorSide, s.AllClose);
            }
        }

        _ownAllClose = s.AllClose;
        _panel?.SyncDoors(s.AllClose, s.DoorSide); // ドアの絵をゲームのドアに合わせる（シナリオの初めから開いているときも）

        // 車掌がゲームのキー・スイッチで押したブザー（自分のゲームのブザーを入れている間と、止めた直後は除く）
        var gameBuzzer = s.Buzzer && !_localBuzzerOn && now - _localBuzzerOffMs > 400;
        if (!rider && gameBuzzer != _gameBuzzer)
        {
            _gameBuzzer = gameBuzzer;
            SendConductor("");
        }

        if (!rider && now - _lastStatusMs > StatusMs) SendConductor(""); // 状態だけ（運転士のゲームが食い違ったら合わせ直す）

        var input = _latestInput;
        var age = now - Interlocked.Read(ref _latestInputMs);
        if (rider)
        {
            // 車掌の操作盤のドアの開・閉は、押した瞬間に自分のゲームでも押す（運転士のゲームと同時に動く）
            while (_fromConductor.TryDequeue(out var c))
                if (c.Action is { Length: > 0 } a && (a.StartsWith("DoorOpn") || a.StartsWith("DoorCls")) && s.Speed < 0.5f)
                    RiderDoor(a, now);
            FollowDriverDoors(input, age, s, now);
        }

        // 運転士がキーで扱ったボタン（勾配起動など）を、自分のゲームでも押す・離す
        while (_driverActions.TryDequeue(out var ev))
        {
            var colon = ev.LastIndexOf(':');
            if (colon <= 0) continue;
            var name = ev[..colon];
            var down = ev[(colon + 1)..] == "1";
            if (name.StartsWith(DriverInput.PanelPrefix, StringComparison.Ordinal))
            {
                ApplyDriverPanel(name[DriverInput.PanelPrefix.Length..], down, s, now);
                continue;
            }
            if (!DriverInput.Actions.ContainsKey(name)) continue;
            if (name is DriverInput.DoorClose or DriverInput.DoorOpen)
            {
                // 運転士がゲームのドアのキーを押した: 添乗は、運転士のドアが閉まりきるのを待たずに、同時に動かす（車掌は自分で扱うので使わない）
                if (rider && down && s.Speed < 0.5f)
                {
                    if (name == DriverInput.DoorClose)
                    {
                        RiderDoor("DoorClsLeft", now);
                        RiderDoor("DoorClsRight", now);
                    }
                    else if (s.DoorSide.Length > 0) RiderDoor("DoorOpn" + s.DoorSide, now);
                }
                continue;
            }

            _tci.SetButton(name, down);
            if (down) _heldDriverActions.Add(name);
            else _heldDriverActions.Remove(name);
        }

        if (age >= StaleMs && _heldDriverActions.Count > 0)
        {
            foreach (var name in _heldDriverActions) _tci.SetButton(name, false);
            _heldDriverActions.Clear();
        }

        // 運転士の操作が途絶えたら、運転士の車掌スイッチで入れたままの非常ブレーキ・再開閉・乗降促進も戻す（自分の操作盤で入れているものは触らない）
        if (age >= StaleMs && (_driverPanelEmergency || _heldPanelButtons.Count > 0))
        {
            if (_driverPanelEmergency && !_emergency) _tci.SetAtoNotch(0);
            _driverPanelEmergency = false;
            foreach (var name in _heldPanelButtons)
                if (!(name == "ReOpenSW" && _reOpen) && !(name == "JoukouSokusin" && _joukou)) _tci.SetButton(name, false);
            _heldPanelButtons.Clear();
        }

        // 運転士のブザーは、押している間だけ自分のゲームでも鳴らす
        var driverBuzzer = input != null && age < StaleMs && input.Buzzer;
        if (driverBuzzer != _driverBuzzer)
        {
            _driverBuzzer = driverBuzzer;
            UpdateLocalBuzzer();
        }

        // 運転士の列車が走っている間は、操作盤のドアの開をロックする（車掌のゲームが先に止まっても、運転士のゲームで走行中にドアが開かないように）。
        // 速度はサーバー経由で届く運転士の値で決める。届かなくなっても運転士が乗っていれば、最後に届いた値のまま。
        // 運転士がいない（［自動運転］など）ときだけ、自分のゲームの速度で決める
        var driverKnown = _auto == null && input != null && (age < StaleMs || _crew.Status is { Drivers: > 0 });
        _panel?.SetOpenLocked(driverKnown ? input!.Speed > 0.05f : s.Speed > 0.05f);

        // 自動運転: 運転士がいない間だけ。運転士が乗ってきたら切って、運転士の操作に従う
        if (_auto != null && !rider)
        {
            if ((input != null && age < StaleMs) || _crew.Status is { Drivers: > 0 }) StopAuto("運転士が乗ったので、自動運転を切りました");
            else
            {
                AutoTick(s, gameBuzzer, now);
                return;
            }
        }

        if (_role == CrewRole.StationStaff)
        {
            if (AiTrainBrake(s, now) is { } aiBrake) StaffNotch(new DriverInput { Brake = aiBrake }, 0, s, now);
            else StaffNotch(input, age, s, now);
            return;
        }

        if (input != null && age < StaleMs)
        {
            if (_linkBrake) _tci.ForgetSent();
            _linkBrake = false;
            _haveDriver = true;
            _tci.SetReverser(input.Reverser);
            _ownDecel = Decel(_ownSpeeds, now, s.Speed);
            LearnAccel(s, now);
            CalibrateGap(input, s, age);
            if (!ReferenceEquals(input, _appliedInput)) _driverDecel = Decel(_driverSpeeds, input.ClientMs, input.Speed);
            var (power, brake) = CatchUp(input, s, age, now);
            _tci.SetNotch(power, brake);

            // ゲームの中でキーやマスコンに触れると、ゲームのノッチが送った値から変わり、運転士がノッチを変えるまでそのままになる。
            // 0.3秒以上違っていたら送り直す（車掌の非常ブレーキ中は除く）
            if (!_emergency && (s.Power != power || s.Brake != brake))
            {
                if (_notchMismatchMs == 0) _notchMismatchMs = now;
                else if (now - _notchMismatchMs > NotchResendMs)
                {
                    // 距離優先で、運転士が使ったことのない強い力行を送ってゲームが受け付けなかったら、ゲームの一番強い段に合わせる
                    if (power > _maxPowerSeen && s.Power > 0 && s.Power < power && s.Brake == 0)
                        _gameMaxPower = Math.Max(_maxPowerSeen, s.Power);

                    _tci.SetNotch(power, brake, force: true);
                    _notchMismatchMs = 0;
                }
            }
            else
            {
                _notchMismatchMs = 0;
            }

            if (!ReferenceEquals(input, _appliedInput))
            {
                _appliedInput = input;
                WriteLog(input, s);
            }
        }
        else if (_haveDriver && !_linkBrake)
        {
            _catchUp = 0;
            // 運転士の操作が届かない: 走り続けないように常用最大ブレーキ（直通非常の B8 は使わない）
            _tci.SetNotch(0, ServiceMaxBrake, force: true);
            _linkBrake = true;
            Message?.Invoke($"運転士の操作が届かないので、ブレーキ（B{ServiceMaxBrake}）をかけました");
        }
    }

    /// <summary>
    /// 駅係員: 自分のゲームの列車は動かさない（力行はいつも 0）。ブレーキは運転士の段をそのまま映す（緩解音・動作音を聞くため）。
    /// 自分の列車が動き出したら（勾配など）常用最大で止める。映す列車がいない・運転士の操作が届かない間も常用最大。
    /// </summary>
    private void StaffNotch(DriverInput? input, long age, TciState s, long now)
    {
        var brake = input != null && age < StaleMs ? Math.Clamp(input.Brake, 0, 8) : ServiceMaxBrake;
        if (s.Speed > 0.5f) brake = Math.Max(brake, ServiceMaxBrake);
        _tci.SetReverser(0);
        _tci.SetNotch(0, brake);
        // ゲームの中でキーやマスコンに触れて、ゲームのノッチが送った値から変わったら送り直す
        if (s.Power != 0 || s.Brake != brake)
        {
            if (_notchMismatchMs == 0) _notchMismatchMs = now;
            else if (now - _notchMismatchMs > NotchResendMs)
            {
                _tci.SetNotch(0, brake, force: true);
                _notchMismatchMs = 0;
            }
        }
        else
        {
            _notchMismatchMs = 0;
        }
    }

    /// <summary>添乗: 自分のゲームのドアを押す（押したばかりの間は、運転士のドアに合わせ直さない）。</summary>
    private void RiderDoor(string action, long now)
    {
        _ = _tci.PressAsync(action, 50);
        _lastDoorFixMs = now; // 押したばかりなので、しばらく（ドアが動き終わるまで）運転士のドアに合わせ直さない
        _doorMismatchSinceMs = 0;
    }

    // ---- 自動運転（車掌モード。運転士がいない列車で、自分のゲームのノッチを自動運転が決める） ----

    private AutoDriver? _auto;
    private StopDistance _stopDistance = new(null); // 停目までの残り（運転士の記録・自動運転で使う）

    /// <summary>
    /// ホームの位置（駅係員の放送の範囲）: 通過する駅も数え、止まった駅は最後尾が範囲を抜けるまで（6両停目の 20m 先＋最大の編成長＋余裕）その駅のまま。
    /// </summary>
    private const double PlatformPassedBeyond = 260;

    private StopDistance _platformDistance = new(null, true, PlatformPassedBeyond);

    /// <summary>
    /// 近づいている（止まっている・過ぎたばかりの）駅と、先頭から6両停目までの残り（m。StopRemaining はこの列車の両数の停目まで）。運転士と車掌が出す（サーバーへの報告に載せる）。
    /// 分からなければ null。
    /// </summary>
    public (string Station, string Dir, string Track, double Remaining, double StopRemaining)? Platform { get; private set; }
    private StopTargetTable? _stopTable; // 停目の表（乗務を始めたときにサーバーから読む。読めなければ null。読めるまで読み直す）
    private bool _stopTableLoading;
    private long _stopTableTriedMs;

    /// <summary>停目の表が読めていないとき、読み直す間（ms）。表には開く側も入っていて、ないと自動車掌がどの駅でもドアを扱えない。</summary>
    private const int StopTableRetryMs = 30_000;

    // 停止位置の表と、自列車の位置から出す残り（運転士の自動車掌と記録だけで使う。読めなければ信号機から出した残りで動く）
    private readonly StopPositionMeter _positionMeter = new();
    private static readonly HttpClient PositionsHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private string _crewToken = "";
    private bool _positionsLoaded, _positionsLoading;
    private long _positionsNextMs;

    /// <summary>停止位置の表が読めなかったとき、読み直すまで（ms）。サーバーに表がなければ長く空ける。</summary>
    private const int PositionsRetryMs = 30_000, PositionsMissingRetryMs = 5 * 60_000;

    private BrakeProfileTable? _brakeProfiles; // 自動運転の見込みの値（乗務を始めたときにサーバーから1回だけ読む。読めなければ null）
    private readonly RunRecorder _recorder = new(); // ランカーブ（運転士の人の運転・車掌の自動運転）
    private bool _autoBuzzer; // 発車の合図（ブザー）が鳴っていたか（鳴り始めを見る）
    private int _autoPower = int.MinValue, _autoBrake = int.MinValue; // 前の周期に送ったノッチ
    private long _autoMismatchMs; // ゲームのノッチが、送ったノッチと違い始めた時刻（0 なら同じ）

    /// <summary>自動運転が入っているか（サーバーへの報告に載せる。その間はサーバーが運転士と同じに数える）。</summary>
    public bool AutoDriving => _auto != null;

    /// <summary>［自動運転］: 入・切。入れられるのは運転士がいないときだけ。</summary>
    private void ToggleAuto()
    {
        if (_auto != null)
        {
            StopAuto("自動運転を切りました（ノッチを中立・常用最大ブレーキに戻しました）");
            return;
        }

        var age = Environment.TickCount64 - Interlocked.Read(ref _latestInputMs);
        if (_role != CrewRole.Conductor) return;
        if ((_latestInput != null && age < StaleMs) || _crew.Status is { Drivers: > 0 })
        {
            Message?.Invoke("運転士が乗っているので、自動運転は使えません");
            return;
        }

        _auto = new AutoDriver { Profiles = _brakeProfiles };
        _stopDistance = new StopDistance(_stopTable);
        _platformDistance = new StopDistance(_stopTable, true, PlatformPassedBeyond);
        _recorder.Reset();
        _autoBuzzer = true; // 入れた瞬間に鳴っていたブザーでは発車しない
        _autoPower = _autoBrake = int.MinValue;
        _autoMismatchMs = 0;
        _tci.WantStations = true;
        _panel?.SetAuto(true);
        Message?.Invoke("自動運転: ドアは操作盤で扱い、閉めたらブザーで合図してください");
    }

    /// <summary>自動運転の見込みの値（ランカーブから集計した表）を読む。読めなければ目安で走る。自動運転が入っていれば差し替える。</summary>
    private async Task LoadBrakeProfilesAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var table = await System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<BrakeProfileTable>(http,
                ServerAddress.Current.TrimEnd('/') + "/api/brake-profiles", new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            if (table == null) return;
            _brakeProfiles = table;
            if (_auto != null) _auto.Profiles = table;
        }
        catch (Exception)
        {
            // 読めなければ目安で走る
        }
    }

    /// <summary>停目の表を読む（読めなければゲームの距離だけで動く）。読めたら、停目までの残りを出し直す（記録は次の駅間から）。</summary>
    private async Task LoadStopTableAsync()
    {
        if (_stopTableLoading) return;
        _stopTableLoading = true;
        _stopTableTriedMs = Environment.TickCount64;
        StopTargetTable? table;
        try { table = await StopDistance.LoadTableAsync(); }
        finally { _stopTableLoading = false; }
        if (table == null) return;
        _stopTable = table;
        _stopDistance = new StopDistance(table);
        _platformDistance = new StopDistance(table, true, PlatformPassedBeyond);
        _recorder.Reset();
    }

    /// <summary>停止位置の表を読む。読めなければ間を空けて読み直す（前に読めた表があれば、それを使い続ける）。</summary>
    private async Task LoadPositionsAsync()
    {
        _positionsLoading = true;
        try
        {
            var token = _crewToken;
            var (table, missing) = await StopPositionTable.LoadAsync(PositionsHttp, ServerAddress.Current, token);
            if (token != _crewToken) return;
            if (table != null)
            {
                _positionMeter.Table = table;
                _positionsLoaded = true;
            }
            else _positionsNextMs = Environment.TickCount64 + (missing ? PositionsMissingRetryMs : PositionsRetryMs);
        }
        finally
        {
            _positionsLoading = false;
        }
    }

    /// <summary>自動運転でない車掌: 停目までの残りとホームの位置（スマホの車掌盤と、サーバーへの報告に使う）。</summary>
    private void UpdateConductorStop(TciState? s, long now)
    {
        if (_stopTable == null && !_stopTableLoading && now - _stopTableTriedMs > StopTableRetryMs) _ = LoadStopTableAsync();
        if (s is { InGame: true, IsDriver: true } && _tci.LastRaw is { } raw)
        {
            _lastConductorStop = UpdateStop(s, raw, _tci.Signals());
            return;
        }
        _lastConductorStop = StopDistanceResult.Nothing;
        Platform = null;
    }

    /// <summary>停目までの残り（走った距離・両数・停車駅・信号機・軌道回路から）。</summary>
    private StopDistanceResult UpdateStop(TciState s, TrainState raw, IReadOnlyList<SignalInfo> signals)
    {
        var stops = GameStops(raw, out var stopsChanged);
        WatchTrainChange(s, raw, stopsChanged);
        if (_auto == null) stops = _stopPlan.Apply(stops); // 自動運転はゲームの停車駅だけに止まる
        var cars = raw.CarStates?.Count ?? 0;
        var input = new StopDistanceInput(
            raw.TotalLength, s.Speed, cars,
            stops,
            signals.Select(x => new GameSignal(x.name ?? "", x.phase ?? "", x.distance)).ToList(),
            _game.Latest?.TrackCircuits ?? [], Manual: _auto == null);
        // ホームの位置（駅係員の放送の範囲）: 6両停目までの残り
        var p = _platformDistance.Update(input);
        Platform = p.Kind == StopDistanceKind.None || p.Station.Length == 0 ? null : (p.Station, p.Dir, p.Track, _platformDistance.SixCarRemaining(p, cars), p.Remaining);
        return _stopDistance.Update(input);
    }

    // 列車が替わったかを見るための、前に見た値
    private string _seenDia = "", _seenNumber = "";
    private double _seenTraveled;
    private long _seenMs;
    private string? _trainChanged; // 列車が替わった訳（運転士の周期で自動車掌を初めからにする）

    /// <summary>
    /// 列車が替わった（シナリオを読み直した・列番を変えた・ゲームの画面から戻った）ら、停目までの残りの起点を捨て、停車駅の一覧を頼み直す。
    /// 捨てないと、終着まで止まり終えたままになり、次の列車で止まる駅が「なし」になる（停目が出ず、自動車掌も動かない）。
    /// ゲームの停車駅の一覧は頼んだ返事でしか入れ替わらないので、前の列車の一覧が残っていることもある。
    /// </summary>
    private void WatchTrainChange(TciState s, TrainState raw, bool stopsChanged)
    {
        var now = Environment.TickCount64;
        var number = _crew.Status?.TrainNumber ?? "";
        string? why = null;
        if (_seenMs > 0)
        {
            if (now - _seenMs > 3000) why = "ゲームの画面に戻った";
            else if (s.DiaName.Length > 0 && _seenDia.Length > 0 && s.DiaName != _seenDia) why = "ゲームの列番が変わった";
            else if (number.Length > 0 && _seenNumber.Length > 0 && number != _seenNumber) why = "列番が変わった";
            else if (raw.TotalLength < _seenTraveled - 100) why = "シナリオを読み直した";
        }
        _seenMs = now;
        if (s.DiaName.Length > 0) _seenDia = s.DiaName;
        if (number.Length > 0) _seenNumber = number;
        _seenTraveled = raw.TotalLength;

        if (why != null)
        {
            _stopDistance.Reset();
            _platformDistance.Reset();
            _positionMeter.Reset();
            _recorder.Reset();
            _tci.RequestStations();
            _trainChanged = why;
        }
        else if (stopsChanged)
        {
            _positionMeter.Reset();
            _stopDistance.Reset(); // 新しい一覧が届いた（頼み直した返事）。前の一覧の起点は使えない
            _platformDistance.Reset();
        }
    }

    private List<GameStop> _gameStops = new();

    /// <summary>
    /// 停車駅の並び（ゲームの stationList から）。20ms ごとに呼ばれるが、並びはシナリオの間ほとんど変わらないので、
    /// 前回と同じなら前回作ったものを返す（StopDistance は読むだけで、持ち続けない）。
    /// </summary>
    private List<GameStop> GameStops(TrainState raw, out bool changed)
    {
        changed = false;
        var list = raw.stationList;
        var n = list?.Count ?? 0;
        var same = n == _gameStops.Count;
        for (var i = 0; same && i < n; i++)
        {
            var x = list![i];
            var g = _gameStops[i];
            same = g.Name == (x.Name ?? "") && g.StopPosName == (x.StopPosName ?? "") && g.Stops == (x.stopType != StopType.Passing) && g.Operation == (x.stopType == StopType.StopForOperation) && g.TotalLength == x.TotalLength;
        }

        if (!same)
        {
            changed = n > 0; // 新しい一覧が届いた（頼み直すと、いったん空になってから届く）
            _gameStops = (list ?? []).Select(x => new GameStop(x.Name ?? "", x.StopPosName ?? "", x.stopType != StopType.Passing, x.TotalLength, x.stopType == StopType.StopForOperation)).ToList();
        }
        return _gameStops;
    }

    /// <summary>ランカーブを1つ記録する（運転士は人の運転、車掌は自動運転の間だけ）。</summary>
    private void Record(string mode, TciState s, TrainState raw, StopDistanceResult stop, IReadOnlyList<SignalInfo> signals, double gain, double stopOffset, long now,
        double? kilometer = null, double? position = null, (double? Speed, string Reason)? auto = null) =>
        _recorder.Step(mode, s, raw, stop, signals, _game.Latest?.TrackCircuits ?? [], _crew.Status?.TrainNumber is { Length: > 0 } t ? t : s.DiaName, gain, stopOffset, now, kilometer, position, auto);

    /// <summary>自動運転を切る（入っていなければ何もしない）。ノッチは中立・常用最大ブレーキに戻す。</summary>
    private void StopAuto(string message)
    {
        if (_auto == null) return;
        _auto = null;
        _tci.WantStations = false;
        _recorder.Reset();
        _tci.SetNotch(0, ServiceMaxBrake, force: true);
        _panel?.SetAuto(false);
        if (message.Length > 0) Message?.Invoke(message);
    }

    private void AutoTick(TciState s, bool gameBuzzer, long now)
    {
        var buzzer = _buzzer || gameBuzzer;
        var departSignal = buzzer && !_autoBuzzer;
        _autoBuzzer = buzzer;
        if (_auto == null || !s.IsDriver || _tci.LastRaw is not { } raw) return;

        // ゲームのキーやマスコンに触れてゲームのノッチが変わっても、自動運転を優先する（0.3秒違っていたら送り直す）
        var mismatch = _autoPower != int.MinValue && (s.Power != _autoPower || s.Brake != _autoBrake) && !_emergency;
        if (!mismatch) _autoMismatchMs = 0;
        else if (_autoMismatchMs == 0) _autoMismatchMs = now;
        var resend = mismatch && now - _autoMismatchMs > NotchResendMs;
        if (resend) _autoMismatchMs = 0;

        var signals = _tci.Signals();
        var stop = UpdateStop(s, raw, signals);
        _lastAutoStop = stop; // スマホの車掌盤にも出す（同じ周期に2回数えない）
        _auto.Restrictions = _speedRestrictions;
        var (power, brake) = _auto.Step(s, raw, signals, stop, departSignal, _emergency, now, _stopDistance.RouteLimits(stop, raw.CarStates?.Count ?? 0),
            _diaMode ? _planArrival ??= PlanArrTime : null, _diaMode ? _planDeparture ??= PlanDepTime : null);
        Record("auto", s, raw, stop, signals, _auto.Gain, _auto.StopOffset, now, auto: (_auto.TargetSpeed, _auto.TargetReason));
        _tci.SetReverser(1, resend);
        _tci.SetNotch(power, brake, resend);
        _autoPower = power;
        _autoBrake = brake;
    }

    /// <summary>
    /// 運転士の操作（ノッチ・ドアの開閉など）を受け取る人がいるか（車掌か添乗）。
    /// 添乗は、車掌がいない列車（運転士だけ）でも、運転士のゲームのドアに合わせて自分のゲームのドアを開け閉めする。
    /// </summary>
    private bool HasFollowers => _crew.Status is { } st && (st.Conductors > 0 || st.Riders > 0);

    /// <summary>
    /// 添乗: 自分のゲームのドアを、運転士のゲームのドアに合わせる（運転士のゲームのドアは、車掌がいれば車掌の操作で動いている）。
    /// 読めるのは「全部閉まった」「開いた」だけなので、開いたら駅の開く側を開け、閉まりきったら左右とも閉める。
    /// </summary>
    private void FollowDriverDoors(DriverInput? input, long age, TciState s, long now)
    {
        if (input == null || age >= StaleMs || s.Speed >= 0.5f || input.AllClose == s.AllClose)
        {
            _doorMismatchSinceMs = 0;
            return;
        }

        if (_doorMismatchSinceMs == 0) _doorMismatchSinceMs = now;
        if (now - _doorMismatchSinceMs < RiderDoorMs || now - _lastDoorFixMs < DoorMismatchMs) return;
        if (input.AllClose)
        {
            _ = _tci.PressAsync("DoorClsLeft", 50);
            _ = _tci.PressAsync("DoorClsRight", 50);
        }
        else if (s.DoorSide.Length > 0)
        {
            _ = _tci.PressAsync("DoorOpn" + s.DoorSide, 50);
        }

        _lastDoorFixMs = now;
        _doorMismatchSinceMs = 0;
    }

    private bool _sentPanelEmergency, _sentPanelReOpen, _sentPanelJoukou; // 運転台の車掌スイッチで送った状態

    /// <summary>
    /// 運転士: 運転台の車掌スイッチの操作を、車掌から届くのと同じように、乗っている車掌・添乗のゲームへ送る
    /// （ドア・NFB は押した瞬間、再開閉・乗降促進・非常ブレーキは入・切が変わったとき。ブザーは自分のゲームのブザーとして届く）。
    /// </summary>
    private void RelayDriverPanel(string action)
    {
        void Send(string name, bool on) => _driverKeyEvents.Enqueue($"{DriverInput.PanelPrefix}{name}:{(on ? 1 : 0)}");
        if (action.Length > 0) Send(action, true);
        if (_emergency != _sentPanelEmergency) Send(DriverInput.PanelEmergency, _sentPanelEmergency = _emergency);
        if (_reOpen != _sentPanelReOpen) Send("ReOpenSW", _sentPanelReOpen = _reOpen);
        if (_joukou != _sentPanelJoukou) Send("JoukouSokusin", _sentPanelJoukou = _joukou);
    }

    /// <summary>車掌・添乗: 運転士の運転台の車掌スイッチの操作を、自分のゲームで同じに扱う（車掌の操作盤から扱ったときと同じ）。</summary>
    private void ApplyDriverPanel(string name, bool down, TciState s, long now)
    {
        switch (name)
        {
            case "DoorOpnLeft" or "DoorClsLeft" or "DoorOpnRight" or "DoorClsRight":
                if (!down || s.Speed >= 0.5f) return;
                _lastPanelDoorMs = now; // 自分の操作として運転士へ送り返さない
                _lastDoorFixMs = now;
                _ = _tci.PressAsync(name, 50);
                return;
            case "door34sw" or "doorCutSw":
                if (down) _ = _tci.PressAsync(name, 100);
                return;
            case "ReOpenSW" or "JoukouSokusin":
                _tci.SetButton(name, down);
                if (down) _heldPanelButtons.Add(name);
                else _heldPanelButtons.Remove(name);
                return;
            case DriverInput.PanelEmergency:
                _driverPanelEmergency = down;
                if (!_emergency) _tci.SetAtoNotch(down ? -8 : 0); // 自分の操作盤で非常をかけているときは触らない
                return;
        }
    }

    private void SendConductor(string action, bool? allClose = null)
    {
        if (_role == CrewRole.Driver)
        {
            RelayDriverPanel(action); // 運転台の車掌スイッチ: 乗っている車掌・添乗のゲームでも同じに扱う
            return;
        }
        if (_role != CrewRole.Conductor) return;
        _crew.SendConductorInput(new ConductorInput
        {
            Action = action, AllClose = allClose ?? _ownAllClose ?? true, Emergency = _emergency, ReOpen = _reOpen, Joukou = _joukou,
            Buzzer = _buzzer || _gameBuzzer, TraveledDistance = _game.Latest?.TraveledDistance ?? 0
        });
        _lastStatusMs = Environment.TickCount64;
    }

    private bool _driverBuzzer; // 運転士のブザーが届いている
    private readonly ConcurrentQueue<string> _driverActions = new();
    private readonly HashSet<string> _heldDriverActions = new(); // 運転士のキーで押したままのボタン（運転士の操作が途絶えたら離す）
    private readonly HashSet<string> _heldPanelButtons = new(); // 運転士の車掌スイッチで入れたままの再開閉・乗降促進（運転士の操作が途絶えたら戻す）
    private bool _driverPanelEmergency; // 運転士の車掌スイッチの非常ブレーキが入っている

    /// <summary>自分（車掌）のゲームのブザー: 操作盤で押しているか、運転士のブザーが届いている間だけ入れる。</summary>
    private void UpdateLocalBuzzer()
    {
        var on = _buzzer || _driverBuzzer;
        if (on == _localBuzzerOn) return;
        _tci.SetButton("Buzzer", on);
        _localBuzzerOn = on;
        if (!on) _localBuzzerOffMs = Environment.TickCount64;
    }

    /// <summary>車掌をやめるとき: 送ったノッチを中立・ブレーキに戻しておく（自分のマスコンで動かせるように）。</summary>
    private void ReleaseControl()
    {
        if (_role == CrewRole.Driver)
        {
            ApplyConductorState(false, false, false, false);
            return;
        }

        if (!_haveDriver) return;
        _tci.SetNotch(0, ServiceMaxBrake, force: true);
        _haveDriver = false;
        _latestInput = null;
    }

    // =====================================================================================
    // 表示
    // =====================================================================================

    private static string Notch(int power, int brake, int reverser)
    {
        var r = reverser switch { 1 => "前", -1 => "後", _ => "切" };
        var n = brake >= 8 ? "非常" : brake > 0 ? $"B{brake}" : power > 0 ? $"P{power}" : "N";
        return $"{n}（{r}）";
    }

    private void UpdateView(TciState? s)
    {
        var st = _crew.Status;
        var joined = _crew.IsJoined && st != null && st.TrainNumber.Length > 0;
        LastGap = double.NaN;
        if (_role == CrewRole.Driver)
        {
            if (_conductorDistance is { } cd && _game.Latest is { InGame: true } g && Environment.TickCount64 - _conductorMs < StaleMs && st is { Conductors: > 0 })
                LastGap = cd - g.TraveledDistance;
            Summary = _crew.Message.Length > 0 ? $"　乗務: {_crew.Message}"
                : !joined ? ""
                : (st!.Conductors > 0 ? "　車掌 乗車中" : "") + (st.Riders > st.StationStaff ? $"　添乗 {st.Riders - st.StationStaff}人" : "");
            return;
        }

        if (_role == CrewRole.StationStaff && _baseRole != CrewRole.StationStaff)
        {
            Summary = "　交代待ち（到着する列車のブレーキとドアに合わせています）";
            return;
        }

        if (_panel == null && _role != CrewRole.Rider) return;
        string link;
        var ok = false;
        if (!_tci.Ready) link = $"TrainCrewInput が使えません（{_tci.Error}）";
        else if (_crew.Message.Length > 0) link = _crew.Message;
        else if (!_crew.IsJoined) link = "中継につないでいます…";
        else if (!joined) link = "列車番号を確定すると乗務に入ります";
        else if (_crew.Approval is { State: not ApprovalState.Approved } approval) link = approval.Message; // 運転士の許可を待っている・断られた
        else if (st!.Drivers == 0) link = "運転士がまだいません";
        else
        {
            var input = _latestInput;
            var age = Environment.TickCount64 - Interlocked.Read(ref _latestInputMs);
            if (_linkBrake) link = $"運転士の操作が届きません（B{ServiceMaxBrake}）";
            else if (input == null || age >= StaleMs) link = "運転士の操作を待っています";
            else
            {
                ok = true;
                LastGap = Gap(input, s, age);
                link = string.Create(CultureInfo.InvariantCulture,
                    $"運転士 {Notch(input.Power, input.Brake, input.Reverser)}　ずれ {LastGap:+0.0;-0.0}m{(_catchUpNote.Length > 0 ? "　" + _catchUpNote : "")}");
            }
        }

        if (_auto != null) { link = $"自動運転: {_auto.Note}"; ok = true; }
        if (s is { IsDriver: false }) { link = "ゲームを運転士モードにしてください"; ok = false; }
        if (_role == CrewRole.Rider)
        {
            Summary = $"　{(Following ? "追従" : "添乗")}: {link}";
            return;
        }

        _panel?.SetLink(joined ? $"列番 {st!.TrainNumber}" : "列番 ―", link, ok);
    }

    // ---- 位置のずれを縮める（車掌） ----

    private const double CatchUpGain = 0.15;    // ずれ 1m あたりに目指す速度の差（km/h。20m 後ろなら 3km/h 速く）
    private const double CatchUpMaxDv = 6;      // 目指す速度の差の上限（km/h）
    private const double CatchUpGainLow = 0.5;  // 低速（20km/h 以下）での、ずれ 1m あたりに目指す速度の差（km/h）
    private const double CatchUpDeadband = 1.5; // これより小さいずれは縮めない（m）
    private const double CatchUpMinSpeed = 3;   // 運転士・車掌のどちらかがこれより遅いときは足し引きしない（km/h。発車の間際）
    private const double BrakeMinSpeed = 1;     // ブレーキ中の寄せは、これより遅くなるまで続ける（km/h）
    private const double BrakeMinDecel = 0.5;   // 運転士の減速度がこれより弱い間（ブレーキの効き始め）は、速度の差で寄せる（km/h/s）
    private const int BrakeStepMs = 350;        // ブレーキ中に段を変えたら、これだけ待つ（ブレーキが効くまでの遅れ）
    private const double BrakeDecelTolerance = 0.15; // 要る減速度との差がこれより小さければ、段を変えない（km/h/s）
    private const int BrakeMaxOff = 2;          // ブレーキ中に足し引きする段数の上限
    private const double BrakeGapGain = 0.4;      // ブレーキ中、ずれ 1m あたりに目指す速度の差（km/h）
    private const double BrakeGapFadeStart = 20;  // ブレーキ中、運転士がこの速度を下回ったら、ずれを縮める分を小さくしていく（km/h）
    private const double BrakeGapFadeEnd = 5;     // 同じく、この速度で 0 にする（ここからは速度の下がり方を運転士にそろえるだけ）
    private const double BrakeSpeedTau = 1.5;     // 目指す速度との差を、何秒で戻すつもりで減速度を決めるか
    private const int NotchResendMs = 300;      // ゲームのノッチが送った値とこれだけ違っていたら、送り直す
    private const int CatchUpHoldMs = 800;      // 足し引きを変えたら、これだけは続ける（加速の側だけ。減速の側はすぐ）
    private const double PlanDecel = 2.0;       // 先の制限まで減速しきれるかを見るときの減速度（km/h/s。ゆるめに見る）
    private const double PlanMargin = 20;       // 同じく、減速しきるのに要る距離に足す余裕（m）
    private const double PatternMaxDv = 3;      // ATS のパターン（P・停P・終端P）が出ている間、運転士より速くしてよい分（km/h）
    private const double DistGain = 2.0;        // 距離優先: ずれ 1m あたりに目指す速度の差（km/h）
    private const double DistMaxDv = 30;        // 距離優先: 目指す速度の差の上限（km/h。出してよい速度はこれとは別に守る）
    private const double DistStopDecel = 2.5;   // 距離優先: 止まる位置をめがけるときに使うつもりの減速度（km/h/s。B7 はおよそ 3.6）
    private const int GuessMaxPower = 5;        // 距離優先: 力行の一番強い段の見込み（ゲームがこれより低い段までしかなければ、ゲームの値に合わせる）
    private const double DistStopTolerance = 0.5; // 距離優先: これより小さいずれは縮めない（m）
    private const double DistCreepSpeed = 25;   // 距離優先: 運転士が止まっているときに、後ろから詰める速度の上限（km/h）
    private const double DistTau = 1.5;         // 距離優先: 目指す速度との差を、何秒で戻すつもりで加速度を決めるか
    private const double DistCreepTau = 1.0;    // 距離優先: 止まっている運転士へ詰めるときの同じ値（短いほどきびきび）
    private const double DistKeepTolerance = 0.2; // 距離優先: 今の段の加速度が、欲しい加速度とこれより近ければ段を変えない（km/h/s）
    private const int DistStepMs = 200;         // 距離優先: 段を変えたら、これだけは続ける

    /// <summary>
    /// 車掌のゲームへ送るノッチ。寄せ方は操作盤で切り替える（<see cref="CatchUpMode"/>）。
    /// 【タイミング優先】ふだんは運転士のノッチのまま。位置がずれていたら、ずれに応じた速度の差を目指して1〜2段足し引きする
    /// （後ろにいれば力行を足すかブレーキをゆるめ、前にいれば力行を減らすかブレーキを足す）。
    /// ・ブレーキ中は、速度の下がり方を運転士にそろえて同じ時刻に止まる（ずれは 5km/h までに縮め、縮めきれなければ位置のずれを残す）
    /// ・低速ほど、同じずれでも大きな速度の差を目指す
    /// ・運転士がブレーキを使っている間は、ゆるめても N まで（力行にはしない）。常用最大・非常のときは触らない
    /// 【距離優先】運転士のノッチにしばられず、力行の一番強い段から B7 までを使って、ずれが 0 になる速度を目指す（<see cref="DistanceNotch"/>）。
    /// 【両方に共通】
    /// ・加速の側は、制限速度・ATS の速度より少し下まで、先の制限までに減速しきれる間だけ。ATS の「接近」・ATS のブレーキのときは加速しない
    ///   （ATS のブレーキが動くと、ゲームが勝手に止めてずれがかえって広がるため）。ATS のパターン（P・停P・終端P）が出ている間は、
    ///   運転士より 3km/h 速いところまで
    /// ・守る速度（<see cref="CrewSpeedCap"/>）を超えそうなら、運転士のノッチにかかわらず N、超えたら B1、ATS の「接近」なら B2 以上にする
    /// </summary>
    private (int Power, int Brake) CatchUp(DriverInput input, TciState s, long ageMs, long now)
    {
        if (input.Power > _maxPowerSeen) _maxPowerSeen = input.Power;
        var mode = CatchUpMode;
        var scale = input.Power > 0 ? input.Power : -input.Brake; // 運転士のノッチ（力行はプラス、ブレーキはマイナスの1本の目盛り）
        var doorsShut = input.AllClose && s.AllClose && !_emergency;

        // 寄せない: 切・レバーサーが中立・（タイミング優先で）運転士が常用最大か非常・（距離優先で）運転士が非常で走っている・ドアが開いている
        // （距離優先では、運転士が常用最大で止まるときも、止まった運転士の位置をめがけて止まる）
        var driverHardBrake = mode == "distance" ? input.Brake > ServiceMaxBrake && input.Speed > 0.5f : input.Brake >= ServiceMaxBrake;
        if (mode == "off" || input.Reverser == 0 || driverHardBrake || (mode == "distance" && !doorsShut))
        {
            ResetCatchUp();
            return (input.Power, input.Brake);
        }

        var atsWarning = s.AtsBrake || s.AtsState.Contains("接近");
        var atsPattern = !atsWarning && s.AtsState.Length > 0 && s.AtsState != "無表示"; // P・停P・終端P（パターンがあるだけ）

        // 守る速度（距離優先で ATS の表示がなければ、速い運転士に合わせて ATS の速度の手前まで）
        var cap = CrewSpeedCap.For(s.AtsSpeed, s.SpeedLimit, input.Speed, mode == "distance" && !atsWarning && !atsPattern);

        // 制限速度と先の制限から、今出してよい速度（先の制限まで、ゆるめの減速度で減速しきれる速度）。
        // 先の制限は ATS が見張るか分からないので見張るとみなすが、後ろにいる自分が運転士と同じ速度なら大丈夫なので、運転士の速度までは出してよい
        var vAllow = cap.Max;
        if (s.NextSpeedLimit >= 0 && s.NextSpeedLimitDistance >= 0)
        {
            var vn = Math.Max(0, s.NextSpeedLimit + 5 - CrewSpeedCap.AtsBelow - CrewSpeedCap.LimitMargin);
            var d = Math.Max(0, s.NextSpeedLimitDistance - PlanMargin);
            var vPlan = Math.Sqrt(vn * vn + 7.2 * PlanDecel * d);
            if (vPlan < vAllow) vAllow = Math.Max(vPlan, Math.Min(input.Speed, vAllow));
        }

        var canSpeedUp = !atsWarning && s.Speed < vAllow;
        var gap = Gap(input, s, ageMs);
        int adj;

        if (mode == "distance")
        {
            _brakeMode = false;
            _brakeOff = 0;
            adj = DistanceNotch(input, s, ageMs, now, gap, vAllow, atsWarning, atsPattern);
            _catchUp = adj - scale;
        }
        else if (doorsShut && input.Brake > 0 && input.Power == 0 && input.Speed > BrakeMinSpeed && s.Speed > BrakeMinSpeed && _driverDecel > BrakeMinDecel)
        {
            _distMode = false;
            // ブレーキ中（止まる時刻をそろえる）: 「運転士の今の速度＋ずれを縮める分」を目指す速度にし、
            // 運転士の減速度に、目指す速度との差を戻す分を足した減速度を目指す。自分の減速度がそれより弱ければブレーキを1段足し、
            // 強ければ1段ゆるめる。ずれを縮める分は運転士が遅くなるほど小さくし、止まる間際は 0 にする（速度の下がり方を運転士にそろえて、
            // 同じ時刻に止まる。縮めきれなかったずれは、そのまま残す）。
            // ブレーキは効くまで遅れがあるので、段を変えたら少し待つ。運転士がブレーキを変えれば、足した段ごと一緒に動く
            if (!_brakeMode)
            {
                _brakeMode = true;
                _brakeOff = Math.Clamp(-_catchUp, -1, 1);
                _brakeOffMs = now;
            }

            var vd = Math.Max(0, input.Speed - _driverDecel * Math.Min(ageMs, 1000) / 1000.0);
            var fade = Math.Clamp((vd - BrakeGapFadeEnd) / (BrakeGapFadeStart - BrakeGapFadeEnd), 0, 1);
            var dvGap = Math.Abs(gap) < CatchUpDeadband ? 0 : Math.Clamp(-gap * BrakeGapGain, -CatchUpMaxDv, CatchUpMaxDv) * fade;
            if (atsPattern) dvGap = Math.Min(dvGap, PatternMaxDv);
            var need = _driverDecel + (s.Speed - (vd + dvGap)) / BrakeSpeedTau;
            var err = (double.IsNaN(_ownDecel) ? need : _ownDecel) - need; // プラスなら効きすぎ
            if (now - _brakeOffMs >= BrakeStepMs)
            {
                var before = _brakeOff;
                if (err < -BrakeDecelTolerance) _brakeOff++;
                else if (err > BrakeDecelTolerance) _brakeOff--;
                if (_brakeOff != before) _brakeOffMs = now;
            }

            _brakeOff = Math.Clamp(_brakeOff, -Math.Min(input.Brake, BrakeMaxOff), BrakeMaxOff);
            if (!canSpeedUp) _brakeOff = Math.Max(_brakeOff, 0); // ATS・制限速度の近くでは、運転士よりゆるめない
            _catchUp = -_brakeOff;
            adj = -Math.Clamp(input.Brake + _brakeOff, 0, ServiceMaxBrake);
        }
        else
        {
            _distMode = false;
            _brakeMode = false;
            _brakeOff = 0;

            // 力行・惰行中（とブレーキのかけ始め）: ずれに応じた速度の差を目指して、足し引きする段数を決める。
            // 遅いほど、同じずれでも大きな速度の差を目指す（低速のまま止まると、ずれが縮まらずに残るため）
            var want = 0;
            if (doorsShut && input.Speed > CatchUpMinSpeed && s.Speed > CatchUpMinSpeed)
            {
                var low = Math.Clamp((60 - Math.Min(input.Speed, s.Speed)) / 40, 0, 1); // 60km/h 以上で 0、20km/h 以下で 1
                var gain = CatchUpGain + (CatchUpGainLow - CatchUpGain) * low;
                var tolerance = 1.5 - 0.8 * low;
                var dvTarget = Math.Abs(gap) < CatchUpDeadband ? 0 : Math.Clamp(-gap * gain, -CatchUpMaxDv, CatchUpMaxDv);
                if (atsPattern) dvTarget = Math.Min(dvTarget, PatternMaxDv);
                var err = s.Speed - input.Speed - dvTarget; // マイナスなら遅すぎる
                want = err < -4 ? 2 : err < -tolerance ? 1 : err > 4 ? -2 : err > tolerance ? -1 : 0;
            }

            if (!canSpeedUp) want = Math.Min(want, 0);
            if (want < _catchUp || !canSpeedUp || now - _catchUpMs >= CatchUpHoldMs)
            {
                if (want != _catchUp) _catchUpMs = now;
                _catchUp = want;
            }

            adj = Math.Clamp(scale + _catchUp, -ServiceMaxBrake, Math.Max(scale, _maxPowerSeen));
            if (input.Brake > 0) adj = Math.Min(adj, 0);
        }

        // 制限速度・ATS の守り（運転士のノッチにかかわらず）
        var guard = "";
        if (atsWarning) { adj = Math.Min(adj, -2); guard = "ATS"; }
        else if (s.Speed > cap.BrakeAbove) { adj = Math.Min(adj, -1); guard = "制限速度"; }
        else if (s.Speed > cap.CoastAbove) { adj = Math.Min(adj, 0); guard = "制限速度"; }

        var diff = adj - scale;
        _catchUpNote = guard.Length > 0 && diff < 0 ? $"{guard}で減速" : diff > 0 ? "寄せ 加速" : diff < 0 ? "寄せ 減速" : "";
        return adj > 0 ? (adj, 0) : (0, -adj);
    }

    /// <summary>寄せ方（"time" タイミング優先・"distance" 距離優先・"off" 切）。
    /// 添乗（乗客モード）は距離優先に固定する（選べない。車掌のときに操作盤で選んだ寄せ方は使わない）。</summary>
    private string CatchUpMode => _role == CrewRole.Rider ? "distance"
        : !_config.CrewCatchUp ? "off" : _config.CrewCatchUpMode == "distance" ? "distance" : "time";

    private static string CatchUpModeText(string mode) => mode switch { "distance" => "距離優先", "off" => "切", _ => "タイミング優先" };

    /// <summary>操作盤の寄せの切り替え: タイミング優先 → 距離優先 → 切 → タイミング優先。</summary>
    private void CycleCatchUpMode()
    {
        var next = CatchUpMode switch { "time" => "distance", "distance" => "off", _ => "time" };
        _config.CrewCatchUp = next != "off";
        if (next != "off") _config.CrewCatchUpMode = next;
        _config.Save();
        ResetCatchUp();
        _panel?.SetCatchUpMode(CatchUpModeText(next));
    }

    private void ResetCatchUp()
    {
        _catchUp = 0;
        _brakeMode = false;
        _brakeOff = 0;
        _distMode = false;
        _catchUpNote = "";
    }

    /// <summary>
    /// 距離優先のノッチ（力行はプラス、ブレーキはマイナス）。とにかく運転士のいる位置（±5m）を目指して走る。
    /// ・運転士のノッチにしばられない。運転士が N や定速で走っていても、後ろにいれば力行して追いつく。
    ///   力行は一番強い段（見込み P5。ゲームが受け付けなければその段まで）、ブレーキは B7 まで使う
    /// ・目指す速度は「運転士の速度＋ずれ 1m あたり 2km/h（上限 30km/h）」。今出してよい速度（制限速度・先の制限・ATS。<see cref="CrewSpeedCap"/>）は超えない。
    ///   ATS のパターンが出ていれば、運転士より 3km/h 速いところまで
    /// ・運転士がブレーキで止まろうとしている間と、止まったあとは、運転士が止まる位置（今の減速度から予測）をめがけて止まる。
    ///   その位置で止まるのに要る減速度を、そのまま出す（2.5km/h/s で止まれる速度までは、目指す速度で寄っていく）
    /// ・運転士が止まっている所の手前で止まったら、25km/h までで詰めてまた止まる
    /// ・運転士が止まった状態から力行で出るときは、運転士のノッチで一緒に出る
    /// 段は、1段ずつ動かして様子を見るのではなく、段ごとの加速度（走りながら覚える）から、欲しい加速度にいちばん近い段を選ぶ
    /// （少しずつ動かすと、加速しすぎ・減速しすぎを繰り返して離されるため）。
    /// </summary>
    private int DistanceNotch(DriverInput input, TciState s, long ageMs, long now, double gap, double vAllow, bool atsWarning, bool atsPattern)
    {
        var scale = input.Power > 0 ? input.Power : -input.Brake;
        var maxPower = Math.Max(_maxPowerSeen, _gameMaxPower);
        if (!_distMode)
        {
            _distMode = true;
            _distNotch = scale;
            _distNotchMs = now;
        }

        // 一緒に発車する
        if (input.Power > 0 && input.Speed < CatchUpMinSpeed && s.Speed < CatchUpMinSpeed && Math.Abs(gap) < 2)
        {
            _distNotch = scale;
            _distNotchMs = now;
            return scale;
        }

        var driverDecel = double.IsNaN(_driverDecel) ? 0 : _driverDecel;
        var driverStopped = input.Speed < 0.5f && input.Power == 0;
        var driverStopping = !driverStopped && input.Power == 0 && input.Brake > 0 && driverDecel > BrakeMinDecel;
        var vd = Math.Max(0, input.Speed - Math.Max(0, driverDecel) * Math.Min(ageMs, 1000) / 1000.0);
        double v = s.Speed;

        // 運転士の位置に追いつく速度
        var vTarget = Math.Max(0, vd + (Math.Abs(gap) < DistStopTolerance ? 0 : Math.Clamp(-gap * DistGain, -DistMaxDv, DistMaxDv)));
        if (atsPattern) vTarget = Math.Min(vTarget, vd + PatternMaxDv);
        vTarget = Math.Min(vTarget, vAllow);

        var driverAccel = driverStopped ? 0 : -driverDecel;
        if (vTarget < vd) driverAccel = Math.Min(driverAccel, 0); // 運転士より遅くするときは、運転士の加速に合わせない
        var wantAccel = driverAccel + (vTarget - v) / DistTau; // km/h/s

        // 運転士が止まろうとしている・止まっている: 運転士が止まる位置をめがけて止まる
        if (driverStopped || driverStopping)
        {
            var driverStop = driverStopping ? vd * vd / (7.2 * driverDecel) : 0; // 運転士があと何 m で止まるか
            var toStop = driverStop - gap; // 自分が止まる位置まで（m）

            // 止まっていてよいときは、止まったままにする（運転士と同じか、B3 以上のブレーキ）
            if (v < 0.5 && toStop < DistStopTolerance)
            {
                _distNotch = -Math.Max(Math.Min(input.Brake, ServiceMaxBrake), 3);
                _distNotchMs = now;
                return _distNotch;
            }

            var vStop = Math.Sqrt(7.2 * DistStopDecel * Math.Max(0, toStop)); // 止まる位置まで、使うつもりの減速度で止まれる速度
            if (toStop <= 0.1) wantAccel = -9; // 行き過ぎ: いちばん強く
            else if (v >= vStop - 1) wantAccel = -v * v / (7.2 * toStop); // 止まるのに要る減速度をそのまま出す
            else
            {
                var vT = Math.Min(vStop, driverStopped ? Math.Min(vAllow, DistCreepSpeed) : vTarget);
                wantAccel = Math.Min(wantAccel, (vT - v) / (driverStopped ? DistCreepTau : DistTau));
            }
        }

        if (atsWarning) wantAccel = Math.Min(wantAccel, -1);

        // 欲しい加速度にいちばん近い段（今の段で足りていれば変えない。変えたら少しは続ける）
        var band = SpeedBand(v);
        var current = Math.Clamp(_distNotch, -ServiceMaxBrake, maxPower);
        if (now - _distNotchMs >= DistStepMs && Math.Abs(ModelAccel(current, band) - wantAccel) > DistKeepTolerance)
        {
            var best = current;
            var bestErr = Math.Abs(ModelAccel(current, band) - wantAccel);
            for (var n = -ServiceMaxBrake; n <= maxPower; n++)
            {
                var err = Math.Abs(ModelAccel(n, band) - wantAccel);
                if (err < bestErr - 0.05) { best = n; bestErr = err; }
            }

            if (best != _distNotch)
            {
                _distNotch = best;
                _distNotchMs = now;
            }
        }

        if (v >= vAllow || atsWarning) _distNotch = Math.Min(_distNotch, 0); // 出してよい速度に届いたら、力行はしない
        return _distNotch;
    }

    private static int SpeedBand(double speed) => Math.Clamp((int)(speed / 20), 0, 6);

    /// <summary>段 n（力行はプラス、ブレーキはマイナス）での加速度（km/h/s）。覚えた値がなければ、前の記録から測った見込み。</summary>
    private double ModelAccel(int n, int band) => _accelModel.TryGetValue((n, band), out var a) ? a : DefaultAccel(n, band);

    private static double DefaultAccel(int n, int band)
    {
        if (n < 0) return -(0.55 + 0.43 * -n); // B1 1.0 … B7 3.6
        if (n == 0) return -0.15;
        double[] p5 = { 2.4, 2.6, 2.5, 2.0, 1.6, 1.15, 0.8 }; // P5 の加速度（0・20・40…120km/h〜）
        double[] share = { 0, 0.02, 0.23, 0.6, 0.8, 1.0 };    // P1〜P5 の、P5 に対する割合
        return p5[band] * (n < share.Length ? share[n] : 1.0);
    }

    /// <summary>ゲームのノッチが 1 秒以上同じ間、そのときの加速度を段ごと・速度ごとに覚える（坂や車種の違いも、走りながら合っていく）。</summary>
    private void LearnAccel(TciState s, long now)
    {
        var n = s.Power > 0 ? s.Power : -s.Brake;
        if (n != _modelNotch)
        {
            _modelNotch = n;
            _modelNotchSinceMs = now;
            return;
        }

        if (now - _modelNotchSinceMs < 1000 || s.Brake > ServiceMaxBrake || s.Speed < 3 || s.AtsBrake || _emergency || double.IsNaN(_ownDecel)) return;
        var key = (n, SpeedBand(s.Speed));
        var a = ModelAccel(n, key.Item2);
        _accelModel[key] = a + 0.03 * (-_ownDecel - a);
    }

    /// <summary>
    /// 運転士の列車に対する、自分（車掌）の列車の位置のずれ（m。前にいればプラス）。
    /// 同じ駅に向かっている間は、毎フレーム更新される「次の駅までの残り距離」どうしで比べる
    /// （運転士の値は、届いてからの経過時間ぶん速度で進めておく）。比べられなければ、0.5秒ごとの「走った距離」で比べる。
    /// </summary>
    private double Gap(DriverInput input, TciState? s, long ageMs)
    {
        if (s != null && input.NextStation.Length > 0 && input.NextStation == s.NextStation && !_biasPending)
            return StationGap(input, s, ageMs) - _gapBias;

        return (_game.Latest?.TraveledDistance ?? 0) - input.TraveledDistance - _driverShift;
    }

    /// <summary>運転士の操作が届いてから、運転士の列車が進んだはずの距離（m）。ブレーキ中は減速しながら進んだとして見る。</summary>
    private double MovedSince(DriverInput input, long ageMs)
    {
        var t = Math.Min(ageMs, 1000) / 1000.0;
        var decel = double.IsNaN(_driverDecel) || _driverDecel < 0 || input.Brake == 0 ? 0 : _driverDecel;
        var stopT = decel > 0 ? input.Speed / decel : double.MaxValue;
        t = Math.Min(t, stopT);
        return (input.Speed * t - decel * t * t / 2) / 3.6;
    }

    /// <summary>速度の記録に今の速度を足し、0.6秒ほど前からの減速度（km/h/s。減速でプラス）を返す。記録が短すぎれば NaN。</summary>
    private static double Decel(Queue<(long Ms, float Speed)> q, long nowMs, float speed)
    {
        q.Enqueue((nowMs, speed));
        while (q.Count > 2 && nowMs - q.Peek().Ms > 600) q.Dequeue();
        var (ms, v) = q.Peek();
        var dt = (nowMs - ms) / 1000.0;
        return dt < 0.25 ? double.NaN : (v - speed) / dt;
    }

    // ---- 運転の記録（CSV。この exe のフォルダの crew-logs にだけ残す） ----

    /// <summary>記録の置き場（exe のフォルダの crew-logs）。</summary>
    private static string LogDir => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "crew-logs");

    /// <summary>まだ開いていなければ、新しいファイルを開いて見出しを書く。</summary>
    private StreamWriter OpenLog(string kind, string dia, string header)
    {
        if (_log != null) return _log;
        Directory.CreateDirectory(LogDir);
        _log = new StreamWriter(Path.Combine(LogDir, $"{DateTime.Now:yyyyMMdd-HHmmss}_{kind}_{SafeName(dia)}.csv"), false, new UTF8Encoding(true)) { AutoFlush = true };
        _log.WriteLine(header);
        return _log;
    }

    /// <summary>運転士: 自分の操作と位置（走行中0.1秒ごと・止まっている間0.5秒ごと・操作が変わったとき）。</summary>
    private void WriteDriverLog(DriverInput input, TciState s)
    {
        try
        {
            OpenLog("運転士", s.DiaName, "時刻,列番,P,B,R,速度,走った距離,次の駅,次の駅までの残り,戸閉").WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:HH:mm:ss.fff},{s.DiaName},{input.Power},{input.Brake},{input.Reverser},{input.Speed:0.00},{input.TraveledDistance:0.00},{input.NextStation},{input.NextStationDistance:0.00},{(input.AllClose ? 1 : 0)}"));
        }
        catch
        {
            CloseLog();
        }
    }

    /// <summary>車掌: 届いた運転士の操作と、自分の列車の状態・ずれ。</summary>
    private void WriteLog(DriverInput input, TciState s)
    {
        try
        {
            var log = OpenLog("車掌", s.DiaName, "時刻,届いた番号,運転士P,運転士B,運転士R,運転士速度,運転士距離,運転士残り,運転士戸閉,車掌P,車掌B,車掌速度,車掌距離,車掌残り,車掌戸閉,ずれ,寄せ,制限,先の制限,先の制限まで,ATS速度,ATS表示,ATSブレーキ,運転士減速度,車掌減速度,寄せ方");
            var game = _game.Latest;
            log.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:HH:mm:ss.fff},{input.Seq},{input.Power},{input.Brake},{input.Reverser},{input.Speed:0.00},{input.TraveledDistance:0.00},{input.NextStationDistance:0.00},{(input.AllClose ? 1 : 0)}," +
                $"{s.Power},{s.Brake},{s.Speed:0.00},{game?.TraveledDistance ?? 0:0.00},{s.NextStationDistance:0.00},{(s.AllClose ? 1 : 0)},{Gap(input, s, 0):0.00},{_catchUp},{s.SpeedLimit:0},{s.NextSpeedLimit:0},{s.NextSpeedLimitDistance:0},{s.AtsSpeed:0},{s.AtsState},{(s.AtsBrake ? 1 : 0)},{_driverDecel:0.00},{_ownDecel:0.00},{CatchUpModeText(CatchUpMode)}"));
        }
        catch
        {
            CloseLog();
        }
    }

    private void CloseLog()
    {
        try { _log?.Dispose(); } catch { }
        _log = null;
    }

    private static string SafeName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        return new string(s.Select(ch => bad.Contains(ch) ? '_' : ch).ToArray());
    }
}
