using System.Net.Http.Json;
using System.Text.Json;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 駅係員として参加したときの元の画面。ホームを選んで立ち、そのホームにいる列車の運転士・車掌の放送を聞き、自分の放送を流す。
/// ・ゲーム（TRAIN CREW の運転士モード。そのホームに止まるシナリオ）には、入ってきた列車の扉とブレーキだけを送る（加速はさせない。<see cref="CrewController"/>）
/// ・放送の音は、自分のゲームのドアが閉まっている間はこもらせる（車内から外の音を聞く）
/// ・在線として数えない
/// </summary>
public sealed class StationStaffForm : Form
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
    private readonly TextBox _passwordBox = new() { UseSystemPasswordChar = true, Width = 200 };
    private readonly Button _connectButton = new() { AutoSize = true, FlatStyle = FlatStyle.Flat, Padding = new Padding(14, 4, 14, 4) };
    private readonly Label _status = new() { AutoSize = true, Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold) };
    private readonly Label _detail = new() { AutoSize = true, ForeColor = Muted, MaximumSize = new Size(470, 0) };
    private readonly ComboBox _platformBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly Label _mirror = new() { AutoSize = true, Font = new Font("Yu Gothic UI", 10.5f, FontStyle.Bold), MaximumSize = new Size(470, 0) };
    private readonly Label _trains = new() { AutoSize = true, MaximumSize = new Size(470, 0), ForeColor = Color.FromArgb(55, 65, 81) };
    private readonly Label _gameLabel = new() { AutoSize = true, ForeColor = Muted, MaximumSize = new Size(470, 0) };
    private readonly Button _broadcastButton = new() { Width = 220, Height = 44, FlatStyle = FlatStyle.Flat, Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold) };
    private readonly ProgressBar _micBar = new() { Width = 220, Height = 8, Maximum = 100, Margin = new Padding(0, 4, 0, 0) };
    private readonly TrackBar _volume = new() { Minimum = 0, Maximum = 200, TickFrequency = 25, Width = 220, AutoSize = false, Height = 32 };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private List<StationPlatformInfo> _platforms = new();
    private bool _platformsLoading;
    private long _platformsTriedMs;
    private long _platformSentMs;
    private bool _closing;
    private bool _broadcastPending;
    private bool _gameModeApplied;
    private string _lastScreen = "";
    private long _lastViewMs;
    private string _lastMessage = "";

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
        ClientSize = new Size(520, 640);
        MinimumSize = new Size(480, 520);
        StartPosition = FormStartPosition.CenterScreen;
        _passwordBox.Text = config.Password;
        if (Environment.GetEnvironmentVariable("GOKKO_PASSWORD") is { } pw) _passwordBox.Text = pw; // 開発用

        _crewPanel = new CrewController(CrewRole.StationStaff, _game, config);
        _crewPanel.Message += m => _lastMessage = m;
        _audio = new OnboardAudio(_server, config.Radio);

        var page = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(20, 16, 20, 16) };
        Controls.Add(page);
        page.Controls.Add(new Label { Text = "駅係員", AutoSize = true, Font = new Font("Yu Gothic UI", 14f, FontStyle.Bold) });
        page.Controls.Add(new Label
        {
            Text = "ホームを選んで立つと、そのホームにいる列車の運転士・車掌の放送が聞こえ、自分の放送がその列車に流れます。" +
                   "TRAIN CREW は運転士モードで、そのホームに止まるシナリオを始めてください。入ってきた列車の扉とブレーキに合わせて動きます（加速はしません）。",
            AutoSize = true, MaximumSize = new Size(470, 0), ForeColor = Muted, Margin = new Padding(0, 4, 0, 10)
        });

        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 6) };
        row.Controls.Add(new Label { Text = "合言葉", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
        row.Controls.Add(_passwordBox);
        row.Controls.Add(_connectButton);
        page.Controls.Add(row);
        page.Controls.Add(_status);
        page.Controls.Add(_detail);

        var platformRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14, 0, 4) };
        platformRow.Controls.Add(new Label { Text = "立つホーム", AutoSize = true, Margin = new Padding(0, 6, 8, 0), Font = new Font("Yu Gothic UI", 10f, FontStyle.Bold) });
        platformRow.Controls.Add(_platformBox);
        page.Controls.Add(platformRow);
        page.Controls.Add(_mirror);
        page.Controls.Add(_trains);

        _broadcastButton.Margin = new Padding(0, 14, 0, 0);
        _broadcastButton.FlatAppearance.BorderColor = Accent;
        _broadcastButton.Click += async (_, _) => await ToggleBroadcastAsync();
        page.Controls.Add(_broadcastButton);
        page.Controls.Add(_micBar);

        page.Controls.Add(new Label { Text = "放送を聞く音量", AutoSize = true, Margin = new Padding(0, 12, 0, 0) });
        _volume.Value = (int)Math.Clamp(config.Radio.BroadcastVolume * 100, 0, 200);
        _volume.ValueChanged += (_, _) => config.Radio.BroadcastVolume = _volume.Value / 100f;
        page.Controls.Add(_volume);
        page.Controls.Add(_gameLabel);

        // モードを選ぶ画面に戻る（クライアントを起動し直さずに、運転士・車掌などを選び直す）
        var back = new Button { Text = "モード選択へ", AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Muted, Padding = new Padding(16, 4, 16, 4), Margin = new Padding(0, 14, 0, 0) };
        back.FlatAppearance.BorderColor = Muted;
        back.Click += (_, _) =>
        {
            if (_closing) return;
            if (_server.Status is ServerStatus.Connecting or ServerStatus.Connected
                && MessageBox.Show(this, "サーバーとの接続を切って、モードを選ぶ画面に戻りますか？\n（ログインはそのままです）",
                    "モード選択へ", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            ReturnToStart = true;
            Close();
        };
        page.Controls.Add(back);

        _platformBox.SelectedIndexChanged += (_, _) =>
        {
            if (_platformBox.SelectedItem is not PlatformItem item) return;
            _config.StationPlatform = item.Id;
            _config.Save();
            _platformSentMs = 0; // すぐ送る
        };

        _connectButton.FlatAppearance.BorderColor = Accent;
        _connectButton.ForeColor = Accent;
        _connectButton.Click += async (_, _) => await ToggleConnectionAsync();
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        if (!NoGame) _game.Start();
        Shown += async (_, _) => await ToggleConnectionAsync(); // 起動したらすぐ接続する
        UpdateView();
    }

    private sealed record PlatformItem(string Id, string Name)
    {
        public override string ToString() => Name;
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
                _audio.Suspend();
                if (!NoGame) await _crewPanel.StopAsync();
                await _server.StopAsync();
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

        // 放送の音: 自分のゲームのドアが閉まっていればこもらせる
        _audio.DoorsClosed = _crewPanel.DoorsClosed == true;
        _audio.CarModel = _crewPanel.CarModels.FirstOrDefault() ?? "";
        _audio.Synchronize(online ? _server.Onboard : null, online);

        var now = Environment.TickCount64;
        if (online && _platforms.Count == 0 && !_platformsLoading && now - _platformsTriedMs > 5000) _ = LoadPlatformsAsync();

        // 選んだホームをサーバーに知らせる（つなぎ直したときは、サーバーが忘れているので送り直す）
        if (online && staff != null && _platformBox.SelectedItem is PlatformItem want && staff.PlatformId != want.Id && now - _platformSentMs > 2000)
        {
            _platformSentMs = now;
            _ = SendPlatformAsync(want.Id);
        }

        ApplyGameModes();
        if (now - _lastViewMs < 300) return;
        _lastViewMs = now;
        UpdateView();
    }

    /// <summary>
    /// ゲームの設定: ワンマン（扉を自分のクライアントから扱えるように）と、他列車の非表示（ゲームの列車がホームに入ってこないように）。
    /// ゲームにつながったとき・シナリオを読み込んだときに送る。
    /// </summary>
    private async void ApplyGameModes()
    {
        if (NoGame) return;
        var connected = _game.IsConnected;
        var screen = connected ? _game.Latest?.Screen ?? "" : "";
        var changed = screen != _lastScreen && (screen is "Menu" or "MainGame_Loading" || screen == "MainGame" && _lastScreen is not ("MainGame_Pause" or ""));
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
        }
        catch
        {
            _gameModeApplied = false; // 次の周期で送り直す
        }
    }

    private async Task LoadPlatformsAsync()
    {
        _platformsLoading = true;
        _platformsTriedMs = Environment.TickCount64;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var list = await http.GetFromJsonAsync<List<StationPlatformInfo>>(ServerAddress.Current.TrimEnd('/') + "/api/station-platforms",
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (list is not { Count: > 0 } || _closing) return;
            _platforms = list;
            _platformBox.Items.Clear();
            foreach (var p in list) _platformBox.Items.Add(new PlatformItem(p.Id, p.Name));
            var saved = _platformBox.Items.Cast<PlatformItem>().FirstOrDefault(p => p.Id == _config.StationPlatform);
            if (saved != null) _platformBox.SelectedItem = saved;
        }
        catch
        {
            // 次の周期で読み直す
        }
        finally
        {
            _platformsLoading = false;
        }
    }

    private async Task SendPlatformAsync(string id)
    {
        var result = await _server.OnboardCommandAsync(Protocol.SetStationPlatform, id);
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
            _lastMessage = result.Message;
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
            ServerStatus.Connected => ("● 接続中（駅係員）", Color.FromArgb(22, 163, 74)),
            ServerStatus.Connecting => ("○ 接続しています…", Color.DarkGoldenrod),
            ServerStatus.Rejected => ("× 断られました", Color.Firebrick),
            _ => ("未接続", Muted)
        };
        _detail.Text = _server.Status switch
        {
            ServerStatus.Connected => (_server.State?.GameTime is { } t ? $"ロープレ時刻 {t}　" : "") + (_lastMessage.Length > 0 ? _lastMessage : ""),
            _ => _server.Message
        };

        if (staff == null || staff.PlatformId.Length == 0)
        {
            _mirror.Text = _server.IsJoined ? "ホームを選んでください" : "";
            _trains.Text = "";
        }
        else
        {
            var mirror = staff.Trains.FirstOrDefault(t => t.Mirrored);
            _mirror.Text = mirror != null
                ? $"扉・ブレーキを合わせている列車: {mirror.TrainNumber}" + (mirror.Track.Length > 0 ? $"（{mirror.Track}番線）" : "")
                : $"{staff.PlatformName}: いま、範囲に列車はいません";
            _trains.Text = staff.Trains.Count == 0 ? "" : string.Join("\n", staff.Trains.Select(t =>
                $"{(t.Mirrored ? "▶" : "　")} {t.TrainNumber}{(t.Track.Length > 0 ? $"  {t.Track}番線" : "")}  先頭 {Meters(t.Head)}・最後尾 {Meters(t.Tail)}"
                + $"  運転士{(t.HeadInside ? "○" : "×")} 車掌{(t.TailInside ? "○" : "×")}"))
                + (staff.OtherStaff > 0 ? $"\n同じホームの駅係員 {staff.OtherStaff}人" : "");
        }

        var on = staff?.Broadcasting == true;
        _broadcastButton.Enabled = staff is { PlatformId.Length: > 0 } && !_broadcastPending;
        _broadcastButton.Text = on ? "● 放送中（押して終える）" : "放送する";
        _broadcastButton.BackColor = on ? OnAir : Color.White;
        _broadcastButton.ForeColor = on ? Color.White : Accent;
        _micBar.Value = (int)Math.Clamp(_audio.MicLevel * 100, 0, 100);

        var doors = _crewPanel.DoorsClosed;
        _gameLabel.Text = NoGame ? "TRAIN CREW: 扱わない（開発用の GOKKO_STAFF_NO_GAME）" : !_game.IsConnected ? "TRAIN CREW: 未接続（起動すると、つながります）"
            : doors == null ? "TRAIN CREW: 運転画面に入ると、扉とブレーキを合わせ始めます"
            : $"TRAIN CREW: 運転画面（ドア {(doors == true ? "閉（放送はこもって聞こえます）" : "開")}）";
    }

    private static string Meters(float m) => m >= 0 ? $"手前 {m:0}m" : $"{-m:0}m 先";

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closing)
        {
            e.Cancel = true;
            _closing = true;
            _timer.Stop();
            _config.Save();
            _audio.Suspend();
            try
            {
                if (_server.IsJoined) await _server.OnboardCommandAsync(Protocol.SetStationBroadcast, false);
            }
            catch
            {
                // 切れていてもかまわない
            }
            if (!NoGame) await _crewPanel.StopAsync();
            try
            {
                if (!NoGame && _game.IsConnected)
                {
                    await _game.SendCommandAsync("mode_req", ["forceoneman_off"]);
                    await _game.SendCommandAsync("mode_request", ["forceoneman_off"]);
                    await _game.SendCommandAsync("mode_req", ["show_other"]);
                }
            }
            catch
            {
                // ゲームが閉じていてもかまわない
            }
            _game.Stop();
            await _server.StopAsync();
            _audio.Dispose();
            _timer.Dispose();
            Close();
            return;
        }

        base.OnFormClosing(e);
    }
}
