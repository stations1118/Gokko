using Gokko.Common;
using TrainCrew;

namespace Gokko.Client;

/// <summary>
/// 号車の表の画面（運転士・車掌・空調設定・状態監視）。
/// ゲームの値（TciLink の LastRaw の CarStates）は読むだけ。号車ごとの空調はサーバーの配信（ClientState.Monitor）の値で描く。
/// サーバーの Cars は 1号車から。ゲームの CarStates は、Monitor.Reversed が true のとき逆の並びなので、1号車からに直して使う。
/// </summary>
public sealed partial class MainForm
{
    private const string DriverScreenHelp =
        "各車両の戸閉・モータ電流・空制・乗車率を出します。\n\n" +
        "戸閉: ドアが閉まっていれば「閉」、開いている車両は橙「開」。\n" +
        "モータ電流: モータのある車両で、電流の大きさをマスの中の棒の高さで出します（力行は水色、回生は緑）。\n" +
        "空制: ブレーキシリンダの圧を、マスの中の橙の棒の高さで出します。";

    private const string ConductorScreenHelp =
        "各車両の戸閉・乗車率・空調・ラインデリア・室温・設定温度を出します。\n\n" +
        "空調: 冷房自動・強制冷房・暖房自動・送風・切。\n\n" +
        "設定: 冷房自動・暖房自動のときだけ設定温度を出します。";

    private const string AcScreenHelp =
        "号車ごとの空調を操作します。はじめは全車が対象で、キーを押すとすぐ変わります。\n\n" +
        "個別設定: 入れると、号車を押して対象を選べます（選んでいる号車は点滅します）。何も選ばずにキーを押しても変わりません。\n\n" +
        "温度補正: 入れると、設定温度を0.5度ずつ－・＋で変えたり、標準（冷房26度・暖房20度）に戻したりできます。新しい形式（4321形・5300形・5320形・4000R形・50000形）だけで、連結のときはその形式の車両だけ変わります。\n\n" +
        "ラインデリア: 対象に切の車両が1両でもあれば全部入、なければ全部切にします。\n\n" +
        "添乗は見るだけです。";

    private readonly CarGrid _driverGrid = new();
    private readonly CarGrid _conductorGrid = new();
    private readonly CarGrid _acGrid = new();
    private readonly CarGrid _stateGrid = new();
    private readonly System.Windows.Forms.Timer _monitorTimer = new() { Interval = 200 };
    private bool _inMonitor;
    private string _monitorError = "";

    // 空調設定の操作の状態
    private readonly HashSet<int> _acSelected = new();   // 個別設定で選んでいる号車（0 が 1号車）
    private MonitorToggle _acIndividualKey = null!, _acCorrectKey = null!;
    private readonly List<MonitorKey> _acModeKeys = new();
    private readonly List<MonitorKey> _acCorrectKeys = new();

    // 状態監視
    private enum StateView { Run, Brake, Power }
    private StateView _stateView = StateView.Run;
    private readonly Dictionary<StateView, MonitorKey> _stateKeys = new();

    // ---- ゲームの値と、サーバーの号車ごとの値を、1号車からの並びにそろえたもの ----

    private readonly record struct CarGame(bool DoorOpen, bool HasMotor, bool HasPantograph, float Amp, float Bc, int? Load, string Model = "");

    private sealed class Snapshot
    {
        public int Cars = 6;
        public CarGame?[] Game = [];
        public CarMonitor?[] Server = [];
        public bool HasRun;
        public int Power, Brake;
        public bool Emergency, Regen;
    }

    private Snapshot? _previewSnapshot; // 見本の画像だけ、見本の値を入れる

    private void StartMonitor()
    {
        _monitorTimer.Tick += (_, _) =>
        {
            if (_previewMode) return;
            RefreshMonitor();
        };
        _monitorTimer.Start();
    }

    private Snapshot BuildSnapshot()
    {
        if (_previewSnapshot != null) return _previewSnapshot;
        var mon = _server.IsJoined && _server.MonitorSupported ? _server.State?.Monitor : null;
        var raw = _crewPanel?.RawState;
        var inGame = raw != null && _crewPanel!.CarModels.Count > 0; // 運転画面の中のあいだだけ、ゲームの値を使う
        var rawCars = inGame ? raw!.CarStates : null;
        var rawCount = rawCars?.Count ?? 0;
        var serverCount = mon?.Cars.Count ?? 0;
        var snap = new Snapshot { Cars = Math.Clamp(serverCount > 0 ? serverCount : rawCount > 0 ? rawCount : 6, 1, 12) };
        snap.Game = new CarGame?[snap.Cars];
        snap.Server = new CarMonitor?[snap.Cars];
        var shorter = Math.Min(snap.Cars, rawCount); // 両数が違ったら、短いほうまで
        var reversed = mon?.Reversed == true;
        var scale = _config.OccupancyRateIsRatio ? 100f : 1f;
        for (var i = 0; i < shorter; i++)
        {
            var c = rawCars![reversed ? shorter - 1 - i : i];
            var load = c.occupancyRate * scale;
            snap.Game[i] = new CarGame(!c.DoorClose, c.HasMotor, c.HasPantograph, c.Ampare, c.BC_Press,
                float.IsFinite(load) && load >= 0 ? (int)Math.Round(load) : null, c.CarModel ?? "");
        }

        for (var i = 0; i < Math.Min(snap.Cars, serverCount); i++) snap.Server[i] = mon!.Cars[i];
        if (inGame)
        {
            snap.HasRun = true;
            snap.Power = raw!.Pnotch;
            snap.Brake = raw.Bnotch;
            var lamps = raw.Lamps;
            snap.Emergency = snap.Brake >= 8 || lamps != null && lamps.TryGetValue(PanelLamp.EmagencyBrake, out var eb) && eb;
            snap.Regen = lamps != null && lamps.TryGetValue(PanelLamp.RegenerativeBrake, out var rg) && rg;
        }

        return snap;
    }

    /// <summary>号車の表を、いま出している画面のぶん描き直す（0.2秒ごと・画面を替えたとき）。</summary>
    private void RefreshMonitor()
    {
        if (_closing || _inMonitor) return;
        _inMonitor = true;
        try
        {
            var snap = BuildSnapshot();
            var page = _pageIndex;
            if (page == _driverPage) _driverGrid.SetRows(DriverRows(snap), snap.Cars);
            else if (page == _conductorPage) _conductorGrid.SetRows(ConductorRows(snap), snap.Cars);
            else if (page == _acPage) UpdateAcPage(snap);
            else if (page == _dispPage || page == _trainPage) UpdateDispPages();
            else if (page == _statePage) UpdateStatePage(snap);
            UpdateWebMonitor(snap);
        }
        catch (Exception ex)
        {
            if (ex.Message != _monitorError)
            {
                _monitorError = ex.Message;
                Program.LogError("号車の表", ex);
            }
        }
        finally
        {
            _inMonitor = false;
        }
    }

    // ---- 行の作り方 ----

    /// <summary>号車の番号の行。</summary>
    private static GridRow NumberRow(Snapshot s) =>
        new("", Enumerable.Range(0, s.Cars).Select(i => new GridCell((i + 1).ToString(), default, Mon.Text)).ToArray());

    private static GridRow CellRow(Snapshot s, string name, Func<int, GridCell> cell, GridRowKind kind = GridRowKind.Normal) =>
        new(name, Enumerable.Range(0, s.Cars).Select(cell).ToArray(), kind);

    /// <summary>乗車率（整数）。運転士は自分のゲームの値、車掌・添乗はサーバーの値（なければ自分のゲームの値）。</summary>
    private GridCell LoadCell(Snapshot s, int i)
    {
        var game = s.Game[i]?.Load;
        var server = s.Server[i]?.Load;
        var v = _role == CrewRole.Driver ? game ?? server : server ?? game;
        return v is { } n ? GridCell.Plain(n.ToString()) : GridCell.Empty;
    }

    private static GridCell DoorCell(Snapshot s, int i) => s.Game[i] is { } g ? g.DoorOpen ? GridCell.Orange("開") : GridCell.Plain("閉") : GridCell.Empty;

    private const float AmpMax = 800f; // 電流の棒の上限（A）
    private const float BcMax = 450f;  // ブレーキシリンダ圧の棒の上限（kPa）
    private static readonly Color RegenGreen = Color.FromArgb(31, 208, 90);

    /// <summary>電流の棒の色: 力行は水色、回生は緑。</summary>
    private static Color AmpColor(float amp) => amp < 0 ? RegenGreen : Mon.Cyan;

    private List<GridRow> DriverRows(Snapshot s) =>
    [
        NumberRow(s),
        CellRow(s, "戸閉", i => DoorCell(s, i)),
        // モータ電流・空制は、マスの中で上下する棒（点くだけでなく、量に合わせて高さが変わる）
        CellRow(s, "モータ電流", i => s.Game[i] is { HasMotor: true } g ? BarCell(g.Amp, AmpMax, AmpColor(g.Amp), wide: true) : GridCell.Empty),
        CellRow(s, "空制", i => s.Game[i] is { } g ? BarCell(g.Bc, BcMax, Mon.Orange, wide: true) : GridCell.Empty),
        CellRow(s, "乗車率", i => LoadCell(s, i))
    ];

    private static GridCell FanCell(Snapshot s, int i) =>
        s.Server[i] is { } c ? c.Fan ? GridCell.Cyan("入") : GridCell.Plain("切") : GridCell.Empty;

    private static GridCell TempCell(Snapshot s, int i) => s.Server[i] is { } c ? GridCell.Plain(c.Temp.ToString("0.0")) : GridCell.Empty;

    private static GridCell SetCell(Snapshot s, int i) =>
        s.Server[i] is { } c ? GridCell.Plain(c.Mode is AcMode.CoolAuto or AcMode.HeatAuto ? c.Target.ToString("0.0") : "--") : GridCell.Empty;

    private List<GridRow> ConductorRows(Snapshot s) =>
    [
        NumberRow(s),
        CellRow(s, "戸閉", i => DoorCell(s, i)),
        CellRow(s, "乗車率", i => LoadCell(s, i)),
        CellRow(s, "空調", i => ModeCell(s, i)),
        CellRow(s, "ラインデリア", i => FanCell(s, i)),
        CellRow(s, "室温", i => TempCell(s, i)),
        CellRow(s, "設定", i => SetCell(s, i))
    ];

    private static GridCell ModeCell(Snapshot s, int i)
    {
        if (s.Server[i] is not { } c) return GridCell.Empty;
        return c.Mode switch
        {
            AcMode.CoolAuto => GridCell.Cyan("冷房自動"),
            AcMode.CoolForce => GridCell.Navy("強制冷房"),
            AcMode.HeatAuto => GridCell.Orange("暖房自動"),
            AcMode.Vent => GridCell.Black("送風"),
            _ => GridCell.Black("切")
        };
    }

    private bool? _previewBlink;
    private bool Blink => _previewBlink ?? Environment.TickCount64 / 500 % 2 == 0; // 0.5秒ごと

    private List<GridRow> AcRows(Snapshot s)
    {
        var blink = Blink;
        // 号車のマスは押せる。個別設定で選んでいる号車は、白と青で点滅
        var numbers = new GridRow("", Enumerable.Range(0, s.Cars).Select(i =>
            _acSelected.Contains(i) && blink ? new GridCell((i + 1).ToString(), Color.White, Color.Black)
            : new GridCell((i + 1).ToString(), Mon.Key, Mon.Text)).ToArray(), clickable: true);
        return
        [
            numbers,
            CellRow(s, "空調", i => ModeCell(s, i)),
            CellRow(s, "ラインデリア", i => FanCell(s, i)),
            CellRow(s, "室温", i => TempCell(s, i)),
            CellRow(s, "設定", i => SetCell(s, i)),
            CellRow(s, "乗車率", i => LoadCell(s, i))
        ];
    }

    // ---- 空調設定 ----

    private bool AcCanOperate => !_previewMode && _server.IsJoined && _server.MonitorSupported && _role != CrewRole.Rider;

    /// <summary>個別設定で、号車を選ぶ・外す。</summary>
    private void ToggleAcCar(int i)
    {
        if (!_acIndividualKey.Checked || !AcCanOperate) return;
        if (!_acSelected.Remove(i)) _acSelected.Add(i);
        RefreshMonitor();
    }

    /// <summary>画面のキーを押せる見た目にするか（見本の画像では、添乗でなければ押せる）。</summary>
    private bool AcKeysEnabled => AcCanOperate || _previewMode && _role != CrewRole.Rider;

    /// <summary>温度補正ができる形式の車両が1両でもあるか。</summary>
    private bool AcStepEnabled(Snapshot s) => AcKeysEnabled && Enumerable.Range(0, s.Cars).Any(i => s.Server[i] is { NoTempStep: false });

    private Control BuildAcPage()
    {
        _acGrid.CarClicked += ToggleAcCar;

        MonitorKey Mode(string text, AcAction action, AcMode mode = AcMode.Off, bool correct = false)
        {
            var key = MakeKey(text, () => _ = SendAcAsync(action, mode));
            (correct ? _acCorrectKeys : _acModeKeys).Add(key);
            return key;
        }

        var row1 = Row(Mode("ラインデリア", AcAction.Fan), Mode("切", AcAction.Mode, AcMode.Off), Mode("送風", AcAction.Mode, AcMode.Vent),
            Mode("冷房自動", AcAction.Mode, AcMode.CoolAuto), Mode("強制冷房", AcAction.Mode, AcMode.CoolForce), Mode("暖房自動", AcAction.Mode, AcMode.HeatAuto),
            Mode("－", AcAction.Down, correct: true), Mode("標準", AcAction.Standard, correct: true), Mode("＋", AcAction.Up, correct: true));
        foreach (var k in _acCorrectKeys) k.Visible = false;

        _acIndividualKey = MakeLit("個別設定");
        _acCorrectKey = MakeLit("温度補正");
        _acIndividualKey.CheckedChanged += (_, _) =>
        {
            _acSelected.Clear(); // 切り替えるたびに、選びなおす
            RefreshMonitor();
        };
        _acCorrectKey.CheckedChanged += (_, _) =>
        {
            foreach (var k in _acModeKeys) k.Visible = !_acCorrectKey.Checked;
            foreach (var k in _acCorrectKeys) k.Visible = _acCorrectKey.Checked; // 上の段が、中央寄せの［－｜標準｜＋］に替わる
        };
        return Compose(_acGrid, KeyStrip(row1, Row(_acIndividualKey, _acCorrectKey)));
    }

    /// <summary>空調の操作を送る。個別設定が入っていれば、選んだ号車だけ（何も選んでいなければ何もしない）。断られた訳はお知らせに出す。</summary>
    private async Task SendAcAsync(AcAction action, AcMode mode)
    {
        if (!AcCanOperate) return;
        int[]? cars = null;
        if (_acIndividualKey.Checked)
        {
            if (_acSelected.Count == 0) return;
            cars = _acSelected.OrderBy(i => i).Select(i => i + 1).ToArray();
        }

        var reason = await _server.SetTrainAcAsync(new AcCommand { Cars = cars, Action = action, Mode = mode });
        if (reason.Length > 0)
        {
            ShowMessage(reason);
            KeyBeep.Error();
        }
    }

    private void UpdateAcPage(Snapshot s)
    {
        _acSelected.RemoveWhere(i => i >= s.Cars);
        _acGrid.SetRows(AcRows(s), s.Cars);
        var can = AcKeysEnabled;
        foreach (var k in _acModeKeys.Concat(_acCorrectKeys)) if (k.Enabled != can) k.Enabled = can;
        if (_acIndividualKey.Enabled != can) _acIndividualKey.Enabled = can;
        // 温度補正は、できる形式の車両が1両でもあるときだけ（ないときは、入っていれば切る）
        var step = AcStepEnabled(s);
        if (!step && _acCorrectKey.Checked) _acCorrectKey.Checked = false;
        if (_acCorrectKey.Enabled != step) _acCorrectKey.Enabled = step;
        if (_acGrid.Enabled != can) _acGrid.Enabled = can;
    }

    // ---- 状態監視 ----

    private Control BuildStatePage()
    {
        MonitorKey View(string text, StateView view)
        {
            var key = MakeKey(text, () =>
            {
                _stateView = view;
                RefreshMonitor();
            });
            _stateKeys[view] = key;
            return key;
        }

        return Compose(_stateGrid, KeyStrip(Row(View("走行", StateView.Run), View("ブレーキ", StateView.Brake), View("電源", StateView.Power),
            MakeKey("戻る", () => ShowPage(_menuPage)))));
    }

    private static GridCell BarCell(float value, float max, Color color, bool wide = false) =>
        new("", default, default, Math.Clamp(Math.Abs(value) / max, 0f, 1f), color, wide);

    private string NotchText(Snapshot s) =>
        !s.HasRun ? "" : s.Emergency ? "非常" : s.Brake > 0 ? $"B{s.Brake}" : s.Power > 0 ? $"P{s.Power}" : "切";

    /// <summary>ノッチは、実際に効いている号車だけ: 力行・切はモータのある車両、ブレーキ・非常は全部の車両。</summary>
    private static bool HasNotch(Snapshot s, int i, string notch) =>
        s.Game[i] is { } g && notch.Length > 0 && (s.HasRun && (s.Emergency || s.Brake > 0) || g.HasMotor);

    /// <summary>架線電圧（見本の式）。1500 から、力行で下げ、回生で上げる。</summary>
    private static int LineVolts(Snapshot s)
    {
        var totalAmp = s.Game.Where(g => g is { HasMotor: true }).Sum(g => g!.Value.Amp);
        return 1500 + (totalAmp > 1 ? -60 : totalAmp < -1 ? 50 : 0);
    }

    /// <summary>パンタグラフのある車両が、編成の空調などの負荷を分けて受け持つ（見本の式）。分からなければ null。</summary>
    private static int? AuxOutput(Snapshot s)
    {
        var supply = s.Game.Count(g => g is { HasPantograph: true });
        if (supply == 0 || s.Server.Any(c => c == null)) return null;
        return (int)Math.Round(s.Server.Sum(c => 18 + (c!.Fan ? 3 : 0) + (c.Mode == AcMode.Off ? 0 : c.Mode == AcMode.Vent ? 4 : c.Mode == AcMode.CoolForce ? 30 : 22)) / (double)supply);
    }

    private List<GridRow> StateRows(Snapshot s)
    {
        var notch = NotchText(s);
        GridCell Notch(int i) => HasNotch(s, i, notch) ? GridCell.Plain(notch) : GridCell.Empty;
        switch (_stateView)
        {
            case StateView.Run:
            {
                var volts = LineVolts(s);
                return
                [
                    NumberRow(s),
                    CellRow(s, "電流", i => s.Game[i] is { HasMotor: true } g ? BarCell(g.Amp, AmpMax, AmpColor(g.Amp)) : GridCell.Empty, GridRowKind.Bar),
                    CellRow(s, "モータ電流", i => s.Game[i] is { HasMotor: true } g ? GridCell.Plain(Math.Round(g.Amp).ToString("0")) : GridCell.Empty),
                    CellRow(s, "架線電圧", i => s.Game[i] is { HasPantograph: true } ? GridCell.Plain(volts.ToString()) : GridCell.Empty),
                    CellRow(s, "ノッチ", Notch)
                ];
            }
            case StateView.Brake:
                return
                [
                    NumberRow(s),
                    CellRow(s, "ＢＣ圧", i => s.Game[i] is { } g ? BarCell(g.Bc, BcMax, Mon.Orange) : GridCell.Empty, GridRowKind.Bar),
                    CellRow(s, "ＢＣ圧", i => s.Game[i] is { } g ? GridCell.Plain(Math.Round(g.Bc).ToString("0")) : GridCell.Empty),
                    CellRow(s, "回生", i => s.Game[i] is { HasMotor: true } g && (g.Amp < 0 || s.Regen) ? GridCell.Cyan("動作") : GridCell.Empty),
                    CellRow(s, "ノッチ", Notch)
                ];
            default:
            {
                // パンタグラフのある車両が、編成の空調などの負荷を分けて受け持つ（見本の式）
                var output = AuxOutput(s);
                bool Has(int i) => s.Game[i] is { HasPantograph: true };
                return
                [
                    NumberRow(s),
                    CellRow(s, "出力", i => Has(i) && output is { } o ? BarCell(o, 200, Mon.Cyan) : GridCell.Empty, GridRowKind.Bar),
                    CellRow(s, "出力電流", i => Has(i) && output is { } o ? GridCell.Plain(o.ToString()) : GridCell.Empty),
                    CellRow(s, "出力電圧", i => Has(i) ? GridCell.Plain("440") : GridCell.Empty),
                    CellRow(s, "周波数", i => Has(i) ? GridCell.Plain("60.0") : GridCell.Empty)
                ];
            }
        }
    }

    private void UpdateStatePage(Snapshot s)
    {
        _stateGrid.SetRows(StateRows(s), s.Cars);
        foreach (var (view, key) in _stateKeys)
        {
            var lit = view == _stateView;
            var back = lit ? Mon.KeyLit : Mon.Key;
            var fore = lit ? Mon.KeyLitText : Mon.Text;
            if (key.BackColor != back) key.BackColor = back;
            if (key.ForeColor != fore) key.ForeColor = fore;
        }
    }
}
