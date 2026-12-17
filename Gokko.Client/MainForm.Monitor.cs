using Gokko.Common;
using TrainCrew;

namespace Gokko.Client;

/// <summary>
/// 号車の表の画面（運転士・車掌・空調設定・状態監視・故障情報）。
/// ゲームの値（TciLink の LastRaw の CarStates）は読むだけ。号車ごとの空調・故障はサーバーの配信（ClientState.Monitor）の値で描く。
/// サーバーの Cars は 1号車から。ゲームの CarStates は、Monitor.Reversed が true のとき逆の並びなので、1号車からに直して使う。
/// </summary>
public sealed partial class MainForm
{
    private const string DriverScreenHelp =
        "各車両の戸閉・モータ電流・空制・乗車率・故障を出します。\n\n" +
        "戸閉: ドアが開いている車両が橙「開」。\n" +
        "モータ電流: モータのある車両で、電流が流れていれば橙。\n" +
        "空制: ブレーキシリンダに圧がこもっていれば橙。\n" +
        "故障: 故障した車両が赤「空調」。";

    private const string ConductorScreenHelp =
        "各車両の戸閉・乗車率・ラインデリア・室温・設定温度・故障を出します。\n\n" +
        "設定: 冷房自動・暖房自動のときだけ設定温度を出します。";

    private const string AcScreenHelp =
        "号車ごとの空調を操作します。はじめは全車が対象で、キーを押すとすぐ変わります。\n\n" +
        "個別設定: 入れると、号車を押して対象を選べます（選んでいる号車は点滅します）。何も選ばずにキーを押しても変わりません。\n\n" +
        "温度補正: 入れると、設定温度を0.5度ずつ－・＋で変えたり、標準（冷房26度・暖房20度）に戻したりできます。\n\n" +
        "ラインデリア: 対象に切の車両が1両でもあれば全部入、なければ全部切にします。\n\n" +
        "添乗は見るだけです。";

    private readonly CarGrid _driverGrid = new();
    private readonly CarGrid _conductorGrid = new();
    private readonly CarGrid _acGrid = new();
    private readonly CarGrid _stateGrid = new();
    private readonly CarGrid _faultGrid = new() { Dock = DockStyle.Top, Height = 44 };
    private readonly System.Windows.Forms.Timer _monitorTimer = new() { Interval = 200 };
    private readonly FaultAlarm _faultAlarm = new();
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

    // 故障情報
    private readonly HashSet<long> _faultSeen = new();   // もう知らせた故障
    private int _faultPrev = -1;                         // 故障情報を開く前の画面
    private readonly Label _faultWhat = new(), _faultWhen = new(), _faultAction = new();
    private MonitorKey _faultAckKey = null!, _faultResetKey = null!;
    private bool _faultResetting;

    // ---- ゲームの値と、サーバーの号車ごとの値を、1号車からの並びにそろえたもの ----

    private readonly record struct CarGame(bool DoorOpen, bool HasMotor, bool HasPantograph, float Amp, float Bc, int? Load);

    private sealed class Snapshot
    {
        public int Cars = 6;
        public CarGame?[] Game = [];
        public CarMonitor?[] Server = [];
        public bool HasRun;
        public int Power, Brake;
        public bool Emergency, Regen;
        public List<TrainFaultView> Faults = [];
    }

    private Snapshot? _previewSnapshot; // 見本の画像だけ、見本の値を入れる

    private void StartMonitor()
    {
        _monitorTimer.Tick += (_, _) =>
        {
            if (_previewMode) return;
            _faultAlarm.Tick();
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
                float.IsFinite(load) && load >= 0 ? (int)Math.Round(load) : null);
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

        if (mon != null && _role != CrewRole.Rider) snap.Faults = mon.Faults;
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
            UpdateFaults(snap);
            var page = _pageIndex;
            if (page == _driverPage) _driverGrid.SetRows(DriverRows(snap), snap.Cars);
            else if (page == _conductorPage) _conductorGrid.SetRows(ConductorRows(snap), snap.Cars);
            else if (page == _acPage) UpdateAcPage(snap);
            else if (page == _statePage) UpdateStatePage(snap);
            else if (page == _faultPage) UpdateFaultPage(snap);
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

    private static bool IsFault(Snapshot s, int i) => s.Server[i]?.Fault == true || s.Faults.Any(f => f.Car == i + 1);

    /// <summary>号車の番号の行。故障した車両だけ赤。</summary>
    private static GridRow NumberRow(Snapshot s) =>
        new("", Enumerable.Range(0, s.Cars).Select(i => new GridCell((i + 1).ToString(), IsFault(s, i) ? Mon.Red : default, Mon.Text)).ToArray());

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

    private static GridCell DoorCell(Snapshot s, int i) => s.Game[i] is { DoorOpen: true } ? GridCell.Orange("開") : GridCell.Empty;

    private static GridCell FaultCell(Snapshot s, int i) => IsFault(s, i) ? GridCell.Red("空調") : GridCell.Empty;

    private List<GridRow> DriverRows(Snapshot s) =>
    [
        NumberRow(s),
        CellRow(s, "戸閉", i => DoorCell(s, i)),
        CellRow(s, "モータ電流", i => s.Game[i] is { HasMotor: true } g && Math.Abs(g.Amp) >= 1 ? GridCell.Orange() : GridCell.Empty),
        CellRow(s, "空制", i => s.Game[i] is { } g && g.Bc >= 10 ? GridCell.Orange() : GridCell.Empty),
        CellRow(s, "乗車率", i => LoadCell(s, i)),
        CellRow(s, "故障", i => FaultCell(s, i))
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
        CellRow(s, "ラインデリア", i => FanCell(s, i)),
        CellRow(s, "室温", i => TempCell(s, i)),
        CellRow(s, "設定", i => SetCell(s, i)),
        CellRow(s, "故障", i => FaultCell(s, i))
    ];

    private static GridCell ModeCell(Snapshot s, int i)
    {
        if (s.Server[i] is not { } c) return GridCell.Empty;
        if (IsFault(s, i)) return GridCell.Red("故障");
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
            : new GridCell((i + 1).ToString(), IsFault(s, i) ? Mon.Red : Mon.Key, Mon.Text)).ToArray(), clickable: true);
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

    private Control BuildAcPage()
    {
        _acGrid.CarClicked += i =>
        {
            if (!_acIndividualKey.Checked || !AcCanOperate) return;
            if (!_acSelected.Remove(i)) _acSelected.Add(i);
            RefreshMonitor();
        };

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
        var can = AcCanOperate || _previewMode && _role != CrewRole.Rider;
        foreach (var k in _acModeKeys.Concat(_acCorrectKeys)) if (k.Enabled != can) k.Enabled = can;
        if (_acIndividualKey.Enabled != can) _acIndividualKey.Enabled = can;
        if (_acCorrectKey.Enabled != can) _acCorrectKey.Enabled = can;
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

    private static GridCell BarCell(float value, float max, Color color) => new("", default, default, Math.Clamp(Math.Abs(value) / max, 0f, 1f), color);

    private string NotchText(Snapshot s) =>
        !s.HasRun ? "" : s.Emergency ? "非常" : s.Brake > 0 ? $"B{s.Brake}" : s.Power > 0 ? $"P{s.Power}" : "切";

    private List<GridRow> StateRows(Snapshot s)
    {
        var notch = NotchText(s);
        GridCell Notch(int i) => s.Game[i] != null && notch.Length > 0 ? GridCell.Plain(notch) : GridCell.Empty;
        switch (_stateView)
        {
            case StateView.Run:
            {
                var totalAmp = s.Game.Where(g => g is { HasMotor: true }).Sum(g => g!.Value.Amp);
                var volts = 1500 + (totalAmp > 1 ? -60 : totalAmp < -1 ? 50 : 0); // 1500 から、力行で下げ、回生で上げる
                return
                [
                    NumberRow(s),
                    CellRow(s, "電流", i => s.Game[i] is { HasMotor: true } g ? BarCell(g.Amp, 400, g.Amp < 0 ? Color.FromArgb(31, 208, 90) : Mon.Orange) : GridCell.Empty, GridRowKind.Bar),
                    CellRow(s, "モータ電流", i => s.Game[i] is { HasMotor: true } g ? GridCell.Plain(Math.Round(g.Amp).ToString("0")) : GridCell.Empty),
                    CellRow(s, "架線電圧", i => s.Game[i] is { HasPantograph: true } ? GridCell.Plain(volts.ToString()) : GridCell.Empty),
                    CellRow(s, "ノッチ", Notch)
                ];
            }
            case StateView.Brake:
                return
                [
                    NumberRow(s),
                    CellRow(s, "ＢＣ圧", i => s.Game[i] is { } g ? BarCell(g.Bc, 450, Mon.Orange) : GridCell.Empty, GridRowKind.Bar),
                    CellRow(s, "ＢＣ圧", i => s.Game[i] is { } g ? GridCell.Plain(Math.Round(g.Bc).ToString("0")) : GridCell.Empty),
                    CellRow(s, "回生", i => s.Game[i] is { HasMotor: true } g && (g.Amp < 0 || s.Regen) ? GridCell.Cyan("動作") : GridCell.Empty),
                    CellRow(s, "ノッチ", Notch)
                ];
            default:
            {
                // パンタグラフのある車両が、編成の空調などの負荷を分けて受け持つ（見本の式）
                var supply = Enumerable.Range(0, s.Cars).Where(i => s.Game[i] is { HasPantograph: true }).ToList();
                var known = s.Server.All(c => c != null) && supply.Count > 0;
                var output = known
                    ? (int)Math.Round(s.Server.Sum(c => 18 + (c!.Fan ? 3 : 0) + (c.Fault || c.Mode == AcMode.Off ? 0 : c.Mode == AcMode.Vent ? 4 : c.Mode == AcMode.CoolForce ? 30 : 22)) / (double)supply.Count)
                    : (int?)null;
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

    // ---- 故障情報 ----

    private Control BuildFaultPage()
    {
        var info = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(60, 14, 20, 0) };
        info.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        info.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Line(string caption, Label value)
        {
            info.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            info.Controls.Add(new Label { Text = caption, AutoSize = true, ForeColor = Mon.Caption, Font = new Font(Font.FontFamily, 11f), Margin = new Padding(0, 6, 18, 6) });
            value.AutoSize = true;
            value.ForeColor = Mon.Text;
            value.Font = new Font(Font.FontFamily, 11f);
            value.Margin = new Padding(0, 6, 0, 6);
            info.Controls.Add(value);
        }

        Line("故障内容", _faultWhat);
        Line("発生時刻", _faultWhen);
        Line("処　　置", _faultAction);

        _faultAckKey = MakeKey("確認", () => _faultAlarm.Stop());
        _faultResetKey = MakeKey("リセット", () => _ = ResetFaultsAsync());
        var main = new Panel();
        main.Controls.Add(info);
        main.Controls.Add(_faultGrid);
        return Compose(main, KeyStrip(Row(_faultAckKey, _faultResetKey, MakeKey("戻る", LeaveFaultPage))));
    }

    private async Task ResetFaultsAsync()
    {
        if (_faultResetting) return;
        _faultResetting = true;
        try
        {
            foreach (var f in BuildSnapshot().Faults.Where(f => f.Stage != FaultStage.Resetting).ToList())
            {
                var reason = await _server.ResetTrainFaultAsync(f.Id);
                if (reason.Length > 0)
                {
                    ShowMessage(reason);
                    KeyBeep.Error();
                }
            }
        }
        finally
        {
            _faultResetting = false;
        }
    }

    private void OpenFaultPage()
    {
        if (_faultPage < 0) return;
        if (_pageIndex != _faultPage) _faultPrev = _pageIndex;
        ShowPage(_faultPage);
    }

    private void LeaveFaultPage()
    {
        var back = _faultPrev >= 0 && _faultPrev != _faultPage ? _faultPrev : _role == CrewRole.Driver ? _driverPage : _conductorPage;
        ShowPage(back);
    }

    private void UpdateFaultPage(Snapshot s)
    {
        _faultGrid.SetRows([NumberRow(s)], s.Cars);
        var faults = s.Faults.OrderBy(f => f.Id).ToList();
        var first = faults.FirstOrDefault();
        SetText(_faultWhat, string.Join("\n", faults.Select(f => $"{f.Car}号車　{f.Kind}")));
        SetText(_faultWhen, first?.StartedGameTime ?? "");
        SetText(_faultAction, first == null ? "" : first.Stage switch
        {
            FaultStage.Resetting => "リセット中",
            FaultStage.Failed => "復帰せず　司令へ報告",
            _ => "リセット扱い　復帰しないとき司令へ報告"
        });
        var canReset = (AcCanOperate || _previewMode) && faults.Any(f => f.Stage != FaultStage.Resetting);
        if (_faultResetKey.Enabled != canReset) _faultResetKey.Enabled = canReset;
    }

    /// <summary>
    /// 故障の出入り: 新しい故障（Id が初めて）が来たら、運転士・車掌では故障情報をひとりでに開いて警報音を鳴らす
    /// （ウィンドウを前に出さない）。故障がなくなったら音を止め、故障情報なら前の画面に戻る。見出しの帯の［故障］キーも合わせる。
    /// </summary>
    private void UpdateFaults(Snapshot s)
    {
        if (_faultPage < 0) return; // 添乗など、故障を出さない
        var faults = s.Faults;
        foreach (var f in faults)
        {
            if (!_faultSeen.Add(f.Id)) continue;
            if (_pageIndex != _faultPage) OpenFaultPage();
            if (!_previewMode) _faultAlarm.Start();
        }

        var any = faults.Count > 0;
        if (!any)
        {
            _faultAlarm.Stop();
            if (_pageIndex == _faultPage) LeaveFaultPage(); // 直って故障がなくなった
        }

        if (_faultKey.Visible != any) _faultKey.Visible = any;
        var gap = any && _incidentKey.Visible;
        if (_faultGap.Visible != gap) _faultGap.Visible = gap;
    }
}
