using Gokko.Common;

namespace Gokko.Client;

/// <summary>駅係員の画面の、非常停止ボタンとトランシーバー。</summary>
public sealed partial class StationStaffForm
{
    private readonly StationEmergencyButton _emergencyButton = new();
    private readonly TransceiverPanel _radio = new();
    private readonly FlowLayoutPanel _emergencyList = new() { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Width = 170, Margin = new Padding(0, 6, 0, 0) };
    private readonly Button _keyButton = new() { Text = "キー設定", AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Muted, Margin = new Padding(0, 6, 0, 0) };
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

    private const int DeviceColumnWidth = 170 + 200 + 20;

    private Control BuildDevices()
    {
        var emergency = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 0, 10, 0) };
        emergency.Controls.Add(_emergencyButton);
        emergency.Controls.Add(_emergencyList);
        var radio = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0) };
        radio.Controls.Add(_radio);
        _keyButton.FlatAppearance.BorderColor = Muted;
        _keyButton.Click += (_, _) => EditStationKeys();
        radio.Controls.Add(_keyButton);
        var panel = new FlowLayoutPanel { Dock = DockStyle.Right, Width = DeviceColumnWidth, WrapContents = false, AutoScroll = true, Padding = new Padding(0, 14, 0, 0) };
        panel.Controls.Add(emergency);
        panel.Controls.Add(radio);

        _emergencyButton.Enabled = _radio.Enabled = false;
        _emergencyButton.Pressed += async () => await SendDeviceAsync(Protocol.PressStationEmergency);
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
        return panel;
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
        else if (down)
        {
            if (action == "Up") _radio.Step(1);
            else if (action == "Down") _radio.Step(-1);
            else if (action == "Channel") _radio.PressBook();
            else if (action == "Emergency") _emergencyButton.Operate();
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

    private void UpdateLamps(StationStaffState? staff) =>
        _radio.SetLamps(_audio.TransceiverTalk, _audio.Speaking.Any(s => s.Channel == OnboardChannel.Transceiver), staff?.TransceiverBusy == true);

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
        UpdateLamps(staff);
        UpdateEmergencyList(emergencies);
    }

    private void UpdateEmergencyList(List<StationEmergencyView> emergencies)
    {
        var key = string.Join("|", emergencies.Select(e => e.Label));
        if (key == _emergencyKey) return;
        _emergencyKey = key;
        _emergencyList.SuspendLayout();
        foreach (var old in _emergencyList.Controls.Cast<Control>().ToList()) old.Dispose();
        _emergencyList.Controls.Clear();
        foreach (var emergency in emergencies)
        {
            _emergencyList.Controls.Add(new Label { Text = emergency.Label.Replace(" 非常停止ボタン", ""), AutoSize = true, MaximumSize = new Size(160, 0), ForeColor = OnAir });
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
    }
}
