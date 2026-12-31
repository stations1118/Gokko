using Gokko.Common;

namespace Gokko.Client;

/// <summary>駅係員の画面の、非常停止ボタンとトランシーバー。</summary>
public sealed partial class StationStaffForm
{
    private readonly StationEmergencyButton _emergencyButton = new();
    private readonly TransceiverPanel _radio = new();
    private readonly FlowLayoutPanel _emergencyList = new() { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, MaximumSize = new Size(233, 160), AutoScroll = true, Margin = new Padding(0, 6, 0, 0) };
    private readonly Button _keyButton = new() { Text = "キー設定", AutoSize = true, Height = 32, FlatStyle = FlatStyle.Flat, ForeColor = Muted };
    private readonly Button _emergencyOpenButton = new() { Text = "非常停止ボタン", Width = 140, Height = 32, FlatStyle = FlatStyle.Flat, ForeColor = OnAir };
    private readonly Button _radioOpenButton = new() { Text = "トランシーバー", Width = 140, Height = 32, FlatStyle = FlatStyle.Flat, ForeColor = Accent };
    private readonly CheckBox _pinBox = new() { Text = "最前面に固定", AutoSize = true, Margin = new Padding(14, 5, 0, 0) };
    private StationDeviceForm? _emergencyForm, _radioForm;
    private HashSet<string> _emergencyLabels = new();
    private ProtectionRadioAudio? _alarm;
    private bool _alarmFailed;
    private string _emergencyKey = "";
    private string _channelStation = "";
    private long _channelSentMs;

    private GlobalKeyboardHook? _keyHook;
    private readonly JoystickPoller _joystick = new();
    private readonly HashSet<string> _heldKeys = new();
    private bool _talkHeld;

    /// <summary>駅番号を配るサーバーだけで使える（古いサーバーでは灰色）。</summary>
    private bool DevicesSupported => _stations.Any(s => s.Number > 0);

    /// <summary>非常停止ボタンとトランシーバーのウィンドウを作り、それを開くボタンの行を返す。</summary>
    private Control BuildDevices()
    {
        var emergency = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0) };
        emergency.Controls.Add(_emergencyButton);
        emergency.Controls.Add(_emergencyList);
        _emergencyForm = DeviceForm("非常停止ボタン", emergency, _emergencyButton, _config.StationEmergencyZoom, v => _config.StationEmergencyZoom = v, _config.StationEmergencyTopMost, v => _config.StationEmergencyTopMost = v,
            v => _config.StationEmergencyOpen = v, v => _config.StationEmergencyLocation = v);
        _radio.Margin = new Padding(0);
        _radioForm = DeviceForm("トランシーバー", _radio, _radio, _config.StationRadioZoom, v => _config.StationRadioZoom = v, _config.StationRadioTopMost, v => _config.StationRadioTopMost = v,
            v => _config.StationRadioOpen = v, v => _config.StationRadioLocation = v);

        _emergencyOpenButton.FlatAppearance.BorderColor = OnAir;
        _emergencyOpenButton.Click += (_, _) => { _config.StationEmergencyOpen = true; _config.Save(); _emergencyForm.Open(activate: true); };
        _radioOpenButton.FlatAppearance.BorderColor = Accent;
        _radioOpenButton.Click += (_, _) => { _config.StationRadioOpen = true; _config.Save(); _radioForm.Open(activate: true); };
        _keyButton.FlatAppearance.BorderColor = Muted;
        _keyButton.Click += (_, _) => EditStationKeys();
        var row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
        row.Controls.AddRange([_emergencyOpenButton, _radioOpenButton, BuildMobile(), _keyButton]);
        row.SetFlowBreak(_radioOpenButton, true); // 盤の幅に入るように2段にする

        _pinBox.Checked = TopMost = _config.StationTopMost;
        _pinBox.CheckedChanged += (_, _) =>
        {
            TopMost = _config.StationTopMost = _pinBox.Checked;
            _config.Save();
        };
        Shown += (_, _) =>
        {
            var area = Screen.FromControl(this).WorkingArea;
            var x = Math.Min(Right, area.Right - 540); // 2つを横に並べる
            ShowAtStart(_emergencyForm, _config.StationEmergencyOpen, _config.StationEmergencyLocation, new Point(x, Top));
            ShowAtStart(_radioForm, _config.StationRadioOpen, _config.StationRadioLocation, new Point(x + 270, Top));
        };

        _emergencyButton.Enabled = _radio.Enabled = false;
        _emergencyButton.Pressed += async () => await SendDeviceAsync(Protocol.PressStationEmergency);
        _emergencyButton.ResetPressed += async () =>
        {
            // 下の端は、担当駅の発報の復帰
            if (_server.State?.StationStaff is { } staff && staff.Emergencies.Any(x => x.Station == staff.Station))
                await SendDeviceAsync(Protocol.ReleaseStationEmergency, staff.Station);
        };
        _radio.Volume = _config.Radio.TransceiverVolume / 2;
        _radio.VolumeChanged += v => { _config.Radio.TransceiverVolume = v * 2; _config.Save(); };
        _radio.ChannelChanged += _ => { StopTalk(); _channelSentMs = 0; };
        _radio.Talk += down => { if (down) _ = StartTalkAsync(); else StopTalkUnlessHeld(); };

        // キー: ゲームが前面ならフック、この画面が前面ならウィンドウのキー入力（押したほうは ProcessCmdKey）
        KeyPreview = true;
        KeyUp += (_, e) => OnStationBinding(e.KeyCode.ToString(), false);
        Deactivate += (_, _) => ReleaseKeys();
        _keyHook = new GlobalKeyboardHook();
        _keyHook.KeyDown += k => OnStationBinding(k.ToString(), true);
        _keyHook.KeyUp += k => OnStationBinding(k.ToString(), false);
        _keyHook.Start();
        _joystickTimer.Tick += (_, _) =>
        {
            if (!_config.StationKeys.Values.Any(v => v.Contains("Joy"))) return;
            foreach (var (binding, down) in _joystick.Poll()) OnStationBinding(binding, down);
        };
        _joystickTimer.Start();
        return row;
    }

    private StationDeviceForm DeviceForm(string title, Control content, Control picture, double zoom, Action<double> saveZoom, bool topMost, Action<bool> saveTopMost, Action<bool> saveOpen, Action<string> saveLocation)
    {
        var form = new StationDeviceForm(title, content, picture, zoom, topMost, v => { saveTopMost(v); _config.Save(); });
        form.HiddenByUser += () => { saveOpen(false); _config.Save(); };
        form.Moved += p => { saveLocation($"{p.X},{p.Y}"); _config.Save(); };
        form.ZoomChanged += z => { saveZoom(z); _config.Save(); };
        form.KeyInput = (key, down) => OnStationBinding(key.ToString(), down);
        form.Deactivate += (_, _) => ReleaseKeys();
        form.MenuOpening += ReleaseKeys;
        return form;
    }

    /// <summary>前の位置（なければ、または画面の外なら fallback）に置き、開いていたなら出す。</summary>
    private static void ShowAtStart(StationDeviceForm form, bool open, string saved, Point fallback)
    {
        var xy = saved.Split(',');
        var at = xy.Length == 2 && int.TryParse(xy[0], out var x) && int.TryParse(xy[1], out var y) ? new Point(x, y) : Point.Empty;
        if (at == Point.Empty || !Screen.AllScreens.Any(s => s.WorkingArea.Contains(at.X + 40, at.Y + 10)))
            at = fallback;
        form.Location = at;
        if (open) form.Open(activate: false);
    }

    private readonly System.Windows.Forms.Timer _joystickTimer = new() { Interval = 20 };

    // 矢印キー・Enter・Tab も割り当てられるように、ダイアログのキーより先に拾う
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        ActiveControl is not TextBox && OnStationBinding((keyData & Keys.KeyCode).ToString(), true) || base.ProcessCmdKey(ref msg, keyData);

    private bool OnStationBinding(string binding, bool down)
    {
        if (_closing || Form.ActiveForm is KeyCaptureDialog or StationKeyDialog) return false; // キーを決めている間は扱わない
        var action = _config.StationKeys.FirstOrDefault(kv => CrewController.SplitBindings(kv.Value).Contains(binding)).Key;
        if (action == null) return false;
        if (down ? !_heldKeys.Add(binding) : !_heldKeys.Remove(binding)) return true; // キーリピート
        if (action == "Talk")
        {
            if (down) _ = StartTalkAsync();
            else StopTalkUnlessHeld();
        }
        else if (action == "Emergency") _emergencyButton.Push(down);
        else if (down)
        {
            if (action == "Up") _radio.Step(1);
            else if (action == "Down") _radio.Step(-1);
            else if (action == "Channel") _radio.PressBook();
        }

        return true;
    }

    /// <summary>送信のキーかボタンをまだ押しているか、マウスで押している間は、送り続ける。</summary>
    private void StopTalkUnlessHeld()
    {
        var talk = CrewController.SplitBindings(_config.StationKeys.GetValueOrDefault("Talk"));
        if (!_radio.MouseTalking && !_heldKeys.Any(talk.Contains)) StopTalk();
    }

    private void ReleaseKeys()
    {
        if (_heldKeys.Count == 0) return;
        _heldKeys.Clear();
        _emergencyButton.Push(false);
        StopTalk();
    }

    private void EditStationKeys()
    {
        ReleaseKeys();
        using var dialog = new StationKeyDialog(_config.StationKeys);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _config.StationKeys = dialog.Result.Where(kv => kv.Value.Length > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        _config.Save();
    }

    /// <summary>送信を始める。チャンネルが空いていると、サーバーが答えてから声を送る。</summary>
    private async Task StartTalkAsync()
    {
        if (_talkHeld || !_radio.Enabled) return;
        _talkHeld = true;
        var result = await _server.OnboardCommandAsync(Protocol.KeyTransceiver, true);
        if (!_talkHeld) return; // 答える前に離した
        if (!result.Ok)
        {
            _lastMessage = result.Message;
            System.Media.SystemSounds.Beep.Play();
            return;
        }

        SetTalking(true);
    }

    private void StopTalk()
    {
        if (!_talkHeld) return;
        _talkHeld = false;
        SetTalking(false);
        _ = _server.OnboardCommandAsync(Protocol.KeyTransceiver, false);
    }

    private void SetTalking(bool on)
    {
        _audio.TransceiverTalk = on;
        // すぐマイクを合わせる。キーボードのフックから呼ばれたときに入力を待たせないように、あとで
        if (IsHandleCreated) BeginInvoke(() =>
        {
            if (_closing) return;
            var online = _server.IsJoined && _server.HasFreshState;
            _audio.Synchronize(online ? _server.Onboard : null, online);
        });
        UpdateLamps(_server.State?.StationStaff);
    }

    private void UpdateLamps(StationStaffState? staff)
    {
        var sending = _audio.TransceiverTalk;
        _radio.SetLamps(sending, _audio.Speaking.Any(s => s.Channel == OnboardChannel.Transceiver), staff?.TransceiverBusy == true);

        // トランシーバーのウィンドウを閉じていても、送信していることが分かるように
        var text = sending ? "送信中" : "トランシーバー";
        if (_radioOpenButton.Text == text) return;
        _radioOpenButton.Text = text;
        _radioOpenButton.BackColor = sending ? OnAir : Color.White;
        _radioOpenButton.ForeColor = sending ? Color.White : Accent;
    }

    private async Task SendDeviceAsync(string method, params object?[] args)
    {
        var result = await _server.OnboardCommandAsync(method, args);
        if (result.Message.Length > 0) _lastMessage = result.Message;
    }

    /// <summary>毎周期: チャンネル・警報・ランプ・発報中の一覧。</summary>
    private void UpdateDevices(StationStaffState? staff)
    {
        var usable = staff is { PlatformId.Length: > 0 } && DevicesSupported;
        _radio.Enabled = usable;
        _emergencyButton.Enabled = usable;
        if (!usable) StopTalk();

        // 勤務駅を変えたら、チャンネルはその駅の番号（手で変えたら、次に駅を変えるまでそのまま）
        if (_stationBox.SelectedItem is StationItem { Info: { Number: > 0 } info } && info.Name != _channelStation && !_stationBox.DroppedDown)
        {
            _channelStation = info.Name;
            StopTalk();
            _radio.Channel = info.Number;
            _channelSentMs = 0;
        }

        if (usable && staff!.TransceiverChannel != _radio.Channel && Environment.TickCount64 - _channelSentMs > 1000)
        {
            _channelSentMs = Environment.TickCount64;
            _ = SendDeviceAsync(Protocol.SetTransceiverChannel, _radio.Channel);
        }


        var emergencies = staff?.Emergencies ?? new();
        _emergencyButton.Active = staff != null && emergencies.Any(x => x.Station == staff.Station);

        var sound = emergencies.Count > 0;
        if (sound && _alarm == null && !_alarmFailed)
        {
            try { _alarm = new ProtectionRadioAudio(); }
            catch
            {
                _alarmFailed = true;
                _lastMessage = "非常停止ボタンの警報音を読み込めませんでした";
            }
        }

        _alarm?.Update(receiving: sound, station: true);

        // 新しい発報があれば、復帰できるように非常停止ボタンのウィンドウを出す（閉じた設定は変えない）
        var labels = emergencies.Select(e => e.Label).ToHashSet();
        if (labels.Except(_emergencyLabels).Any()) _emergencyForm?.Open(activate: false);
        if (staff != null) _emergencyLabels = labels; // 接続が一瞬切れても、同じ発報を新しいものとして扱わない
        UpdateLamps(staff);
        UpdateEmergencyList(emergencies);
    }

    private void UpdateEmergencyList(List<StationEmergencyView> emergencies)
    {
        var mine = _server.State?.StationStaff?.Station;
        var key = mine + "|" + string.Join("|", emergencies.Select(e => e.Label));
        if (key == _emergencyKey) return;
        _emergencyKey = key;
        _emergencyList.SuspendLayout();
        foreach (var old in _emergencyList.Controls.Cast<Control>().ToList()) old.Dispose();
        _emergencyList.Controls.Clear();
        foreach (var emergency in emergencies)
        {
            _emergencyList.Controls.Add(new Label { Text = emergency.Label.Replace(" 非常停止ボタン", ""), AutoSize = true, MaximumSize = new Size(215, 0), ForeColor = OnAir });
            if (emergency.Station == mine) continue; // 担当駅は、ボタンの下の端で復帰する
            var release = new Button { Text = "復帰", Width = 160, Height = 32, FlatStyle = FlatStyle.Flat, ForeColor = OnAir, Margin = new Padding(0, 2, 0, 8) };
            release.FlatAppearance.BorderColor = OnAir;
            var station = emergency.Station;
            release.Click += async (_, _) => await SendDeviceAsync(Protocol.ReleaseStationEmergency, station);
            _emergencyList.Controls.Add(release);
        }

        _emergencyList.ResumeLayout();
    }

    private void CloseDevices()
    {
        StopTalk();
        _keyHook?.Dispose();
        _joystickTimer.Dispose();
        _alarm?.Dispose();
        _alarm = null;
        _emergencyForm?.Dispose();
        _radioForm?.Dispose();
    }
}
