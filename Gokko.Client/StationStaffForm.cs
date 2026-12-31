using System.Net.Http.Json;
using System.Text.Json;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 駅係員として参加したときの元の画面。勤務駅・担当ホーム（立つ場所）・放送範囲（切り替えスイッチ）を別々に選ぶ。
/// ・担当ホームにいる列車の運転士・車掌の放送が聞こえる（同じ駅のほかのホームの列車は小さめに）
/// ・自分の放送は、放送範囲のホームにいる列車と、そのホームの駅係員に流れる（コンコースは自分にだけ、一斉は駅の全部のホーム）
/// ・ゲーム（TRAIN CREW の運転士モード。そのホームに止まるシナリオ）には、映す列車の扉とブレーキを送る（加速はさせない。<see cref="CrewController"/>）。
///   映す列車は自動（サーバーが決める）か、在線の一覧で選ぶ
/// ・ゲームの進路は手動にし、サーバーの特発と、勤務駅のまわりの進路・信号（映す列車がいなくても）を入れる
/// ・ダイヤ運転中は、ゲームの時計をロープレ時刻に合わせる
/// ・在線として数えない
/// </summary>
public sealed partial class StationStaffForm : Form
{
    private static readonly Color Back = Color.FromArgb(246, 247, 249);
    private static readonly Color Muted = Color.FromArgb(110, 117, 128);
    private static readonly Color Accent = Color.FromArgb(13, 148, 136);
    private static readonly Color OnAir = Color.FromArgb(220, 38, 38);

    private readonly ClientConfig _config;
    private readonly CrewSession _crew;
    private readonly ServerLink _server = new();
    private readonly GameLink _game = new();
    private readonly CrewController _crewPanel;
    private readonly OnboardAudio _audio;
    private readonly TextBox _passwordBox = new() { UseSystemPasswordChar = true, Width = 140 };
    private readonly Button _connectButton = new() { AutoSize = true, FlatStyle = FlatStyle.Flat, Padding = new Padding(10, 2, 10, 2) };
    private readonly Label _status = new() { AutoSize = true, Margin = new Padding(10, 7, 0, 0) };
    private readonly Label _clockLabel = new() { AutoSize = true, Font = new Font("Yu Gothic UI", 14f, FontStyle.Bold) };
    private readonly Button _clockButton = new() { Text = "デジタル時計", AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Muted, Margin = new Padding(14, 0, 0, 0), Padding = new Padding(8, 0, 8, 0) };
    private readonly Label _detail = new() { AutoSize = true, ForeColor = Muted };
    private readonly ComboBox _stationBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly ComboBox _platformBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly StationSwitchPanel _switch = new() { Margin = new Padding(0, 10, 0, 0) };
    private readonly Button _broadcastButton = new() { Width = 220, Height = 44, FlatStyle = FlatStyle.Flat, Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold) };
    private readonly CheckBox _monitorBox = new() { Text = "モニター", AutoSize = true, Margin = new Padding(12, 13, 0, 0) };
    private readonly Button _soundButton = new() { Text = "音の設定", AutoSize = true, Height = 44, FlatStyle = FlatStyle.Flat, Margin = new Padding(12, 0, 0, 0), Padding = new Padding(10, 0, 10, 0) };
    private readonly ProgressBar _micBar = new() { Height = 6, Maximum = 100, Margin = new Padding(0, 6, 0, 0) };
    private readonly TrackBar _volume = new() { Minimum = 0, Maximum = 200, TickFrequency = 25, Width = 220, AutoSize = false, Height = 30 };
    private readonly TableLayoutPanel _trainTable = new() { AutoSize = true, ColumnCount = 4, Margin = new Padding(0, 2, 0, 0) };
    private readonly Label _gameLabel = new() { AutoSize = true, ForeColor = Muted, Margin = new Padding(0, 8, 0, 0) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private List<StationInfo> _stations = new();
    private RadioSettingsForm? _settingsForm;
    private bool _stationsLoading;
    private long _stationsTriedMs;
    private long _platformSentMs, _targetSentMs;

    /// <summary>この画面でスイッチを動かして、まだサーバーに届いていない（届くまでは送り直す。届いたあとはサーバーの位置に合わせる＝乗務タブレットで動かした位置）。</summary>
    private bool _targetDirty;
    // この PC で選んだホームをまだサーバーが知らない（false のときにサーバーのホームが変わったら、乗務タブレットで変えたものとして合わせる）
    private bool _platformDirty = true;
    private bool _closing;
    private bool _broadcastPending;
    private bool _gameModeApplied;
    private bool _syncing;
    private long _lastSyncMs;

    // サーバーの特発・進路・信号を、自分のゲームに入れる（運転士・車掌の画面と同じもの。駅係員には自分の列車の進路がないので、進路は全部「ほかの列車の進路」で届く）
    private readonly EmergencyLightSync _lights = new();
    private readonly OtherRouteApplier _otherRoutes = new();
    private readonly SignalApplier _signals = new();
    private readonly GameClockSync _gameClock = new();
    private readonly GameWatch _gameWatch = new();
    private readonly RoleplayClockWindow _clock;
    private IReadOnlyList<string>? _syncedCrossings;
    private bool _filling;
    private string _lastScreen = "";
    private long _lastViewMs;
    private string _lastMessage = "";
    private string _tableKey = "";

    /// <summary>
    /// 開発用: ゲームを扱わない（GOKKO_STAFF_NO_GAME=1）。1台の PC で運転士と駅係員のクライアントを両方動かして放送を試すとき、
    /// 駅係員のクライアントが運転士のゲームの扉・ブレーキを扱わないようにする（扉とブレーキの再現は試せない）。
    /// </summary>
    private static readonly bool NoGame = Environment.GetEnvironmentVariable("GOKKO_STAFF_NO_GAME") == "1";

    /// <summary>［モード選択へ］で閉じたか（閉じたあと、ログインしたまま、モードを選ぶ画面に戻る）。</summary>
    public bool ReturnToStart { get; private set; }

    public StationStaffForm(ClientConfig config, CrewSession crew)
    {
        _config = config;
        _crew = crew;
        Text = $"特発共有クライアント（駅係員）  ID:{crew.Id}";
        Font = new Font("Yu Gothic UI", 10f);
        BackColor = Back;
        StartPosition = FormStartPosition.CenterScreen;
        _passwordBox.Text = config.Password;
        if (Environment.GetEnvironmentVariable("GOKKO_PASSWORD") is { } pw) _passwordBox.Text = pw; // 開発用

        _crewPanel = new CrewController(CrewRole.StationStaff, _game, config);
        _crewPanel.Message += m => _lastMessage = m;
        _audio = new OnboardAudio(_server, config.Radio);
        _clock = new RoleplayClockWindow(config, _server);

        var page = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(20, 14, 20, 14) };
        Controls.Add(page);

        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 2) };
        row.Controls.Add(new Label { Text = "合言葉", AutoSize = true, Margin = new Padding(0, 7, 8, 0) });
        row.Controls.Add(_passwordBox);
        row.Controls.Add(_connectButton);
        row.Controls.Add(_status);
        page.Controls.Add(row);
        page.Controls.Add(_detail);

        // ロープレ時刻と、別の小さいウィンドウの時計（運転士・車掌の画面と同じもの）
        var clockRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 6, 0, 0) };
        _clockButton.FlatAppearance.BorderColor = Muted;
        _clockButton.Click += (_, _) => _clock.Toggle();
        clockRow.Controls.Add(_clockLabel);
        clockRow.Controls.Add(_clockButton);
        clockRow.Controls.Add(_pinBox);
        page.Controls.Add(clockRow);
        page.Controls.Add(BuildDevices());

        page.Controls.Add(Field("勤務駅", _stationBox, 10));
        page.Controls.Add(Field("担当ホーム", _platformBox, 4));
        page.Controls.Add(_switch);

        var talk = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 12, 0, 0) };
        _broadcastButton.FlatAppearance.BorderColor = Accent;
        _broadcastButton.Click += async (_, _) => await ToggleBroadcastAsync();
        _soundButton.FlatAppearance.BorderColor = Muted;
        _soundButton.Click += (_, _) => OpenSoundSettings();
        _monitorBox.Checked = config.Radio.StationMonitor;
        _monitorBox.CheckedChanged += (_, _) =>
        {
            config.Radio.StationMonitor = _monitorBox.Checked;
            config.Save();
        };
        talk.Controls.Add(_broadcastButton);
        talk.Controls.Add(_monitorBox);
        talk.Controls.Add(_soundButton);
        // 幅は盤にそろえる（放送ボタンで合わせ、マイクの大きさのバーも盤と同じ幅）
        _broadcastButton.Width = _switch.Width - _monitorBox.PreferredSize.Width - _monitorBox.Margin.Horizontal
                                 - _soundButton.PreferredSize.Width - _soundButton.Margin.Horizontal - _broadcastButton.Margin.Horizontal;
        _micBar.Width = _switch.Width;
        _stationBox.Width = _platformBox.Width = _switch.Width - 90; // 欄の右端も盤にそろえる（ラベル 84 + 間 6）
        _trainTable.Width = _switch.Width;
        _detail.MaximumSize = _gameLabel.MaximumSize = new Size(_switch.Width, 0);

        // 窓の大きさ: 幅は盤（＋左右の余白とスクロールバー）まで縮められる。高さは足りなければスクロールする
        var width = _switch.Width + page.Padding.Horizontal + SystemInformation.VerticalScrollBarWidth;
        ClientSize = new Size(width, 800);
        MinimumSize = new Size(width + (Width - ClientSize.Width), 360);
        page.Controls.Add(talk);
        page.Controls.Add(_micBar);

        var volumeRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
        volumeRow.Controls.Add(new Label { Text = "受話音量", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
        _volume.Value = (int)Math.Clamp(config.Radio.BroadcastVolume * 100, 0, 200);
        _volume.ValueChanged += (_, _) => config.Radio.BroadcastVolume = _volume.Value / 100f;
        volumeRow.Controls.Add(_volume);
        page.Controls.Add(volumeRow);

        page.Controls.Add(new Label { Text = "ゲームに映す", AutoSize = true, ForeColor = Muted, Margin = new Padding(0, 10, 0, 0) });
        _trainTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 28));
        _trainTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        _trainTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        _trainTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        page.Controls.Add(_trainTable);
        page.Controls.Add(_gameLabel);

        // モードを選ぶ画面に戻る（クライアントを起動し直さずに、運転士・車掌などを選び直す）
        var back = new Button { Text = "モード選択へ", AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Muted, Padding = new Padding(16, 4, 16, 4), Margin = new Padding(0, 14, 0, 0) };
        back.FlatAppearance.BorderColor = Muted;
        back.Click += (_, _) =>
        {
            if (_closing) return;
            if (_server.Status is ServerStatus.Connecting or ServerStatus.Connected
                && MessageBox.Show(this, "サーバーとの接続を切って、モードを選ぶ画面に戻りますか？",
                    "モード選択へ", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            ReturnToStart = true;
            Close();
        };
        page.Controls.Add(back);

        _stationBox.SelectedIndexChanged += (_, _) =>
        {
            if (_filling || _stationBox.SelectedItem is not StationItem st) return;
            FillPlatforms(st.Info, "");
            _switch.Target = 0; // 駅を変えたら F1 から（サーバーも F1 に戻す）
            _targetDirty = false;
        };
        _platformBox.SelectedIndexChanged += (_, _) =>
        {
            if (_filling || _platformBox.SelectedItem is not PlatformItem item) return;
            _config.StationPlatform = item.Id;
            _config.Save();
            _platformSentMs = 0; // すぐ送る
            _platformDirty = true;
        };
        _switch.TargetChanged += _ =>
        {
            _targetDirty = true;
            _targetSentMs = 0; // すぐ送る
        };

        _connectButton.FlatAppearance.BorderColor = Accent;
        _connectButton.ForeColor = Accent;
        _connectButton.Click += async (_, _) => await ToggleConnectionAsync();
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        if (!NoGame) _game.Start();
        Shown += async (_, _) => await ToggleConnectionAsync(); // 起動したらすぐ接続する
        if (config.ClockOpen) Shown += (_, _) => _clock.Show(); // 前に開いていたら、時計も開く
        UpdateView();
    }

    private static FlowLayoutPanel Field(string label, Control box, int top)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, top, 0, 0) };
        row.Controls.Add(new Label { Text = label, AutoSize = false, Width = 84, Height = 26, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 2, 6, 0) });
        row.Controls.Add(box);
        return row;
    }

    private sealed record StationItem(StationInfo Info)
    {
        public override string ToString() => Info.Name;
    }

    private sealed record PlatformItem(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>担当ホームの欄を、その駅のホームで埋める（selectId のホームを選ぶ。なければ最初のホーム）。</summary>
    private void FillPlatforms(StationInfo station, string selectId)
    {
        _filling = true;
        try
        {
            _platformBox.Items.Clear();
            foreach (var p in station.Platforms) _platformBox.Items.Add(new PlatformItem(p.Id, p.Name));
            _platformBox.SelectedItem = _platformBox.Items.Cast<PlatformItem>().FirstOrDefault(p => p.Id == selectId)
                                        ?? _platformBox.Items.Cast<PlatformItem>().FirstOrDefault();
            _switch.Targets = station.Targets;
        }
        finally
        {
            _filling = false;
        }

        if (_platformBox.SelectedItem is PlatformItem item)
        {
            _config.StationPlatform = item.Id;
            _config.Save();
            _platformSentMs = 0;
            _platformDirty = true;
        }
    }

    /// <summary>乗務タブレットで変えた担当ホームに、勤務駅・担当ホームの欄を合わせる（見つからなければ false）。</summary>
    private bool AdoptPlatform(string platformId, int target)
    {
        var station = _stations.FirstOrDefault(s => s.Platforms.Any(p => p.Id == platformId));
        if (station == null) return false;
        _filling = true;
        try
        {
            _stationBox.SelectedItem = _stationBox.Items.Cast<StationItem>().FirstOrDefault(i => i.Info == station);
        }
        finally
        {
            _filling = false;
        }

        FillPlatforms(station, platformId);
        _platformDirty = false;
        _switch.Target = target;
        _targetDirty = false;
        return true;
    }

    private void OpenSoundSettings()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            if (!_settingsForm.Visible) _settingsForm.Show(this);
            _settingsForm.Activate();
            return;
        }

        _settingsForm = new RadioSettingsForm(_config.Radio, _audio, _config.Save);
        _settingsForm.Show(this);
    }

    private async Task ToggleConnectionAsync()
    {
        _connectButton.Enabled = false;
        try
        {
            if (_server.Status is ServerStatus.Stopped or ServerStatus.Rejected)
            {
                _config.Password = _passwordBox.Text;
                _config.Save();
                _server.Start(ServerAddress.Current, _config.Password, ShareMode.CrossingOnly, _crew.Token, CrewRole.StationStaff);
                if (!NoGame) _crewPanel.Start(ServerAddress.Current, _config.Password, _crew.Token);
            }
            else
            {
                StopTalk();
                _audio.Suspend();
                await ReturnMobileAsync();
                if (!NoGame) await _crewPanel.StopAsync();
                await _server.StopAsync();
                // 抜けたら、特発・進路・信号を戻す（他列車の非表示と進路の手動は、画面を閉じるまで続ける）
                await WaitSyncAsync();
                await ClearSharedStateAsync();
            }
        }
        finally
        {
            _connectButton.Enabled = true;
            UpdateView();
        }
    }

    private void OnTick()
    {
        if (_closing) return;
        var online = _server.IsJoined && _server.HasFreshState;
        var staff = online ? _server.State?.StationStaff : null;

        // 扉とブレーキを映す列車（サーバーが決める。いなければ ""）
        _crewPanel.SetTrain(staff?.MirrorTrain ?? "");

        // 放送の音（駅係員の側のこもりは、サーバーが列車の扉を見て印を付ける）
        _audio.CarModel = _crewPanel.CarModels.FirstOrDefault() ?? "";
        _audio.Synchronize(online ? _server.Onboard : null, online);

        UpdateDevices(staff);
        UpdateMobile();

        var now = Environment.TickCount64;
        if (online && _stations.Count == 0 && !_stationsLoading && now - _stationsTriedMs > 5000) _ = LoadStationsAsync();

        // 選んだホーム・スイッチの位置をサーバーに知らせる（つなぎ直したときは、サーバーが忘れているので送り直す）
        // 乗務タブレットでホームを変えたときは、こちらの欄をそれに合わせる
        // 一覧を開いている間は SelectedItem がカーソルの下の項目になる（変更イベントは出ない）ので、閉じるまで何もしない
        var choosing = _stationBox.DroppedDown || _platformBox.DroppedDown;
        if (choosing)
        {
            // 閉じてから合わせる
        }
        else if (online && staff != null && _platformBox.SelectedItem is PlatformItem cur && staff.PlatformId.Length > 0
            && staff.PlatformId != cur.Id && !_platformDirty && AdoptPlatform(staff.PlatformId, staff.Target))
        {
            // 合わせた（スイッチの位置もサーバーのものにした）
        }
        else if (online && staff != null && _platformBox.SelectedItem is PlatformItem want && staff.PlatformId != want.Id && now - _platformSentMs > 2000)
        {
            _platformSentMs = now;
            _targetSentMs = 0; // ホームを変えるとサーバーは F1 に戻すので、スイッチの位置も送り直す
            _targetDirty = true;
            _ = SendAsync(Protocol.SetStationPlatform, want.Id);
        }
        else if (online && staff is { PlatformId.Length: > 0 } && staff.PlatformId == (_platformBox.SelectedItem as PlatformItem)?.Id)
        {
            _platformDirty = false;
            if (staff.Target == _switch.Target) _targetDirty = false;
            else if (!_targetDirty) _switch.Target = staff.Target; // 乗務タブレットで動かした
            else if (now - _targetSentMs > 2000)
            {
                _targetSentMs = now;
                _ = SendAsync(Protocol.SetStationTarget, _switch.Target);
            }
        }

        if (!NoGame && !_syncing && now - _lastSyncMs >= SyncMs)
        {
            _lastSyncMs = now;
            _ = SyncGameAsync();
        }
        if (now - _lastViewMs < 300) return;
        _lastViewMs = now;
        UpdateView();
    }

    /// <summary>ゲームに設定・特発・進路・信号を送る間隔（ms。運転士・車掌の画面の周期と同じ）。</summary>
    private const int SyncMs = 500;

    /// <summary>毎周期: ゲームの設定を送り、サーバーの特発・進路・信号をゲームに入れる。前の回が終わるまで、次は始めない。</summary>
    private async Task SyncGameAsync()
    {
        _syncing = true;
        try
        {
            if (_gameWatch.Check(_game) is { } lost)
            {
                RestartGame();
                _lastMessage = lost;
                return;
            }

            await ApplyGameModesAsync();
            var state = _server.State;
            // サーバーが途切れている間は、今の合わせ方を続ける（届いた時刻が古いまま、合わせ直さない）
            if (_server.IsJoined && _server.HasFreshState) await _gameClock.TickAsync(_game, state?.DiaMode == true, state?.GameTime);
            if (!ReferenceEquals(_syncedCrossings, _server.Crossings))
            {
                _syncedCrossings = _server.Crossings;
                _lights.SetCrossings(_syncedCrossings);
            }

            // 特発は、ゲームが切れている間も呼ぶ（つなぎ直したあと、全部送り直すため）
            await _lights.TickAsync(_game, state == null ? null : new HashSet<string>(state.ActiveCrossings));
            if (!_server.IsJoined || !_gameModeApplied) return;
            await _signals.TickAsync(_game, state); // 先に信号を押さえてから進路を入れる（進路だけ先に入って、一瞬進行が出ないように）
            await _otherRoutes.TickAsync(_game, state);
        }
        catch (Exception ex)
        {
            Program.LogError("駅係員の毎周期の処理", ex); // 次の周期で送り直す
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>ゲームとの接続を、いちから張り直す。送った記録は捨てて、次の周期から設定・時刻・特発・進路・信号を全部送り直す。</summary>
    private void RestartGame()
    {
        _gameModeApplied = false; // 進路・信号の記録は、設定を送り直すときに捨てる（ApplyGameModesAsync）
        _syncedCrossings = null;
        _gameClock.Reset();
        _gameWatch.Restarted();
        _game.Restart();
    }

    /// <summary>ゲームへ送っている途中の回が終わるのを待つ（戻したあとに、前の回の続きが送られないように）。</summary>
    private async Task WaitSyncAsync()
    {
        while (_syncing) await Task.Delay(20);
    }

    /// <summary>自分のゲームに入れた特発・進路・信号・時計を戻す（サーバーから抜けたとき・画面を閉じるとき）。</summary>
    private async Task ClearSharedStateAsync()
    {
        if (NoGame) return;
        await _lights.ClearAllAsync(_game);
        await _otherRoutes.ClearAllAsync(_game);
        await _signals.ClearAllAsync(_game);
        await _gameClock.StopAsync(_game);
    }

    /// <summary>
    /// ゲームの設定: ワンマン（扉を自分のクライアントから扱えるように）と、他列車の非表示（ゲームの列車がホームに入ってこないように）、
    /// 進路の手動（ゲームが自分で進路を開けないように。進路はサーバーのものを入れる）、
    /// 頭打ち照査なし・館浜の過走を戻さない（運転士の列車に付いていくので、車掌と同じ）。
    /// ゲームにつながったとき・シナリオを読み込んだときに送る。一時停止からの再開では送らない（route_manual を送り直すと、ゲームは設定済みの進路を消すため）。
    /// </summary>
    private async Task ApplyGameModesAsync()
    {
        var connected = _game.IsConnected;
        var screen = connected ? _game.Latest?.Screen ?? "" : "";
        var changed = screen != _lastScreen && (screen is "Menu" or "MainGame_Loading" || screen == "MainGame" && _lastScreen is not ("MainGame_Pause" or ""));
        // シナリオを閉じた: ゲームとの接続を張り直し、送った進路・信号の記録を捨てる（次のシナリオを、まっさらな状態から始める。運転士・車掌の画面と同じ）
        var closedScenario = _lastScreen is "MainGame" or "MainGame_Pause" && screen is "Menu" or "Title" or "Result";
        if (closedScenario) _game.Reconnect();
        if (closedScenario || connected && !_gameModeApplied)
        {
            _otherRoutes.Reset();
            _signals.Reset();
        }
        _lastScreen = screen;
        if (!connected)
        {
            _gameModeApplied = false;
            return;
        }
        if (_gameModeApplied && !changed) return;
        _gameModeApplied = true;
        try
        {
            await _game.SendCommandAsync("mode_req", ["forceoneman_on"]);
            await _game.SendCommandAsync("mode_request", ["forceoneman_on"]);
            await _game.SendCommandAsync("mode_req", ["hide_other"]);
            await _game.SendCommandAsync("mode_req", ["route_manual"]);
            await _game.SetRunRulesAsync(driver: false);
        }
        catch
        {
            _gameModeApplied = false; // 次の周期で送り直す
        }
    }

    private async Task LoadStationsAsync()
    {
        _stationsLoading = true;
        _stationsTriedMs = Environment.TickCount64;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var list = await http.GetFromJsonAsync<List<StationInfo>>(ServerAddress.Current.TrimEnd('/') + "/api/station-platforms",
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (list is not { Count: > 0 } || _closing) return;
            _stations = list;
            _filling = true;
            try
            {
                _stationBox.Items.Clear();
                foreach (var s in list) _stationBox.Items.Add(new StationItem(s));
                var saved = list.FirstOrDefault(s => s.Platforms.Any(p => p.Id == _config.StationPlatform)) ?? list[0];
                _stationBox.SelectedItem = _stationBox.Items.Cast<StationItem>().First(i => i.Info == saved);
            }
            finally
            {
                _filling = false;
            }

            FillPlatforms(((StationItem)_stationBox.SelectedItem!).Info, _config.StationPlatform);
        }
        catch
        {
            // 次の周期で読み直す
        }
        finally
        {
            _stationsLoading = false;
        }
    }

    private async Task SendAsync(string method, object arg)
    {
        var result = await _server.OnboardCommandAsync(method, arg);
        if (result.Message.Length > 0) _lastMessage = result.Message;
    }

    private async Task ToggleBroadcastAsync()
    {
        if (_broadcastPending) return;
        _broadcastPending = true;
        try
        {
            var on = _server.State?.StationStaff?.Broadcasting != true;
            var result = await _server.OnboardCommandAsync(Protocol.SetStationBroadcast, on);
            if (result.Message.Length > 0) _lastMessage = result.Message;
        }
        finally
        {
            _broadcastPending = false;
            UpdateView();
        }
    }

    private void UpdateView()
    {
        var running = _server.Status is ServerStatus.Connecting or ServerStatus.Connected;
        _connectButton.Text = running ? "切断" : "接続";
        _passwordBox.Enabled = !running;
        var staff = _server.IsJoined ? _server.State?.StationStaff : null;
        (_status.Text, _status.ForeColor) = _server.Status switch
        {
            ServerStatus.Connected => ("● 接続中", Color.FromArgb(22, 163, 74)),
            ServerStatus.Connecting => ("○ 接続しています…", Color.DarkGoldenrod),
            ServerStatus.Rejected => ("× 断られました", Color.Firebrick),
            _ => ("未接続", Muted)
        };
        var detail = _server.Status != ServerStatus.Connected ? _server.Message
            : _server.Onboard?.PhoneMic == true ? "スマホのマイクで話しています（乗務タブレット）" // PC のマイクは閉じている
            : _lastMessage;
        if (_detail.Text != detail) _detail.Text = detail;
        _detail.Visible = detail.Length > 0;

        var time = $"時刻　{(_server.HasFreshState ? _server.State?.GameTime : null) ?? "--:--:--"}";
        if (_clockLabel.Text != time) _clockLabel.Text = time;

        var on = staff?.Broadcasting == true;
        _broadcastButton.Enabled = staff is { PlatformId.Length: > 0 } && !_broadcastPending;
        _broadcastButton.Text = on ? "放送中" : "放送";
        _broadcastButton.BackColor = on ? OnAir : Color.White;
        _broadcastButton.ForeColor = on ? Color.White : Accent;
        _micBar.Value = (int)Math.Clamp(_audio.MicLevel * 100, 0, 100);
        if (_monitorBox.Checked != _config.Radio.StationMonitor) _monitorBox.Checked = _config.Radio.StationMonitor;

        UpdateTrains(staff);

        _gameLabel.Text = NoGame ? "TRAIN CREW: 扱わない（開発用）" : !_game.IsConnected ? "TRAIN CREW: 未接続"
            : _game.SecondsSinceData > 3 ? $"TRAIN CREW: データが届いていません（{_game.SecondsSinceData:0}秒）"
            : _game.Latest?.InGame != true ? "TRAIN CREW: 運転画面ではありません"
            : _crewPanel.DoorsClosed == null ? "TRAIN CREW: 運転画面（扉・ブレーキを扱えません）" // 進路・信号とは別の接続（TrainCrewInput）が読めていない
            : "TRAIN CREW: 運転画面";
    }

    /// <summary>在線の一覧: 駅の番線を全部並べ、列車がいる番線に列番と状態を出す。担当ホームの列車は、映す列車に選べる。</summary>
    private void UpdateTrains(StationStaffState? staff)
    {
        var station = _stationBox.SelectedItem is StationItem si ? si.Info : null;
        var trains = staff != null && station != null && staff.Station == station.Name ? staff.Trains : new List<StationStaffTrain>();
        var auto = staff == null || staff.MirrorChoice.Length == 0;
        var rows = new List<(string Track, StationStaffTrain? Train)> { ("", null) };
        foreach (var track in station?.Tracks ?? [])
        {
            var on = trains.Where(t => t.Track == track).ToList();
            if (on.Count == 0) rows.Add((track, null));
            else rows.AddRange(on.Select(t => (track, (StationStaffTrain?)t)));
        }

        static string Status(StationStaffTrain t) => !t.Stopped ? "走行中" : t.DoorsOpen ? "停車中・扉 開" : "停車中・扉 閉";
        var key = string.Join("|", rows.Select(r => $"{r.Track}/{r.Train?.TrainNumber}/{(r.Train is { } t ? Status(t) + t.Standing + (staff?.MirrorChoice == t.TrainNumber) : "")}")) + auto + staff?.MirrorTrain;
        if (key == _tableKey) return;
        _tableKey = key;

        _trainTable.SuspendLayout();
        _trainTable.Controls.Clear();
        _trainTable.RowStyles.Clear();
        _trainTable.RowCount = rows.Count;
        for (var i = 0; i < rows.Count; i++)
        {
            var (track, train) = rows[i];
            _trainTable.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            if (i == 0)
            {
                var autoBox = new RadioButton { Text = "自動", AutoSize = true, Checked = auto, Margin = new Padding(4, 4, 0, 0) };
                autoBox.Click += async (_, _) => await SendAsync(Protocol.SetStationMirror, "");
                _trainTable.Controls.Add(autoBox, 0, i);
                _trainTable.SetColumnSpan(autoBox, 4);
                continue;
            }

            if (train is { Standing: true })
            {
                var pick = new RadioButton { AutoSize = true, Checked = !auto && staff?.MirrorChoice == train.TrainNumber, Margin = new Padding(4, 6, 0, 0) };
                var number = train.TrainNumber;
                pick.Click += async (_, _) => await SendAsync(Protocol.SetStationMirror, number);
                _trainTable.Controls.Add(pick, 0, i);
            }

            _trainTable.Controls.Add(Cell(track, Color.FromArgb(55, 65, 81)), 1, i);
            if (train == null) continue;
            var label = Cell(train.TrainNumber + (train.Mirrored ? "  ▶" : ""), Color.FromArgb(17, 24, 39));
            label.Font = new Font(Font, FontStyle.Bold);
            _trainTable.Controls.Add(label, 2, i);
            _trainTable.Controls.Add(Cell(Status(train), Muted), 3, i);
        }

        _trainTable.ResumeLayout();
    }

    private static Label Cell(string text, Color color) =>
        new() { Text = text, AutoSize = true, ForeColor = color, Margin = new Padding(0, 6, 6, 0) };

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closing)
        {
            e.Cancel = true;
            _closing = true;
            _timer.Stop();
            _clock.CloseWithOwner();
            CloseDevices();
            _config.Save();
            _audio.Suspend();
            await ReturnMobileAsync();
            _mobileMenu?.Dispose();
            try
            {
                if (_server.IsJoined) await _server.OnboardCommandAsync(Protocol.SetStationBroadcast, false);
            }
            catch
            {
                // 切れていてもかまわない
            }
            if (!NoGame) await _crewPanel.StopAsync();
            await WaitSyncAsync();
            try
            {
                await ClearSharedStateAsync();
                if (!NoGame && _game.IsConnected)
                {
                    await _game.SendCommandAsync("mode_req", ["forceoneman_off"]);
                    await _game.SendCommandAsync("mode_request", ["forceoneman_off"]);
                    await _game.SendCommandAsync("mode_req", ["route_auto"]);
                    await _game.SendCommandAsync("mode_req", ["show_other"]);
                    await _game.ClearRunRulesAsync();
                }
            }
            catch
            {
                // ゲームが閉じていてもかまわない
            }
            _game.Stop();
            _settingsForm?.Close();
            await _server.StopAsync();
            _audio.Dispose();
            _timer.Dispose();
            Close();
            return;
        }

        base.OnFormClosing(e);
    }
}
