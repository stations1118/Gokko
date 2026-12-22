using Gokko.Common;
using QRCoder;

namespace Gokko.Client;

/// <summary>
/// 車両モニターをタブレット・スマホに表示する（［端末接続］の画面と、端末へ状態を送る処理）。
/// ・サーバーの /monitor には、［端末接続］を開いたときと、登録した端末があるあいだだけつなぐ
/// ・端末ごとに、その端末が選んでいる画面の状態を、変わったときだけ送る（走行中 0.5 秒・停車中 1 秒より短くは送らない）
/// ・端末からの操作は MainForm.WebMonitor.Remote.cs で受ける（操作できる端末は1台）。許可する・外す・操作を止めるは、この PC の画面だけ
/// </summary>
public sealed partial class MainForm
{
    private sealed class RemoteDevice
    {
        public MonitorView View = new();
        public string Sent = "";
        public long SentMs;             // 前に送った時刻（0 にすると、次の確認で送り直す）
        public long LastMs;             // 実際に送った最後の時刻（送り直しの間隔の下限に使う）

        // 入力途中・選択途中の値は端末ごとに持つ（PC の画面の値は変えない）
        public string? TrainDraft;              // 列番の入力途中（null は確定中の列番）
        public string? PendType, PendDest;       // 行先・種別の選んで未確定のもの
        public bool Individual;                 // 空調の個別設定
        public readonly HashSet<int> Cars = new(); // 個別設定で選んでいる号車（0 が 1号車）
    }

    private readonly MonitorControl _control = new();

    private readonly System.Windows.Forms.Timer _devicesTimer = new() { Interval = 100 };
    private readonly Dictionary<string, RemoteDevice> _remoteDevices = new();
    private readonly List<MonitorRequest> _pairRequests = [];
    private List<MonitorDeviceInfo> _devices = [];
    private MonitorLink? _monitorLink;
    private int _pairPage = -1;
    private bool _wasOnPair, _wantCode, _codeRequested, _monitorReplaced, _monitorByUser;
    private readonly StateLimit _stateLimit = new();
    private string[]? _qr;          // QR コードのマス（1行ずつ、1 が黒）
    private DateTime _codeUntil;
    private string _pairMessage = "";

    private void SetupMonitorDevices()
    {
        _devicesTimer.Tick += (_, _) =>
        {
            if (_closing || _previewMode) return;
            try
            {
                UpdateMonitorLink();
                if (_control.Tick(Environment.TickCount64)) ResendDeviceStates();
                SyncDeviceHolds();
                SendDeviceStates();
            }
            catch (Exception ex)
            {
                if (ex.Message != _monitorError)
                {
                    _monitorError = ex.Message;
                    Program.LogError("端末接続", ex);
                }
            }
        };
        _devicesTimer.Start();
    }

    /// <summary>接続する・やめるを決めて、［端末接続］を開いているときはコードを出す。</summary>
    private void UpdateMonitorLink()
    {
        var onPair = _pairPage >= 0 && _pageIndex == _pairPage;
        if (onPair != _wasOnPair)
        {
            _wasOnPair = onPair;
            _pairMessage = "";
            if (onPair)
            {
                _wantCode = true;
                _monitorReplaced = false; // 開き直したら、こちらの PC で使う
                _monitorByUser = true;    // 利用者の要求なので、ほかの PC と入れ替えてよい
                if (_monitorLink is { IsHosted: false }) StopMonitorLink(); // 次の行で、利用者の要求としてつなぎ直す
            }
            else
            {
                _monitorByUser = false;
                if (_monitorLink != null) _monitorLink.ByUser = false;
                if (_qr != null) _ = _monitorLink?.CancelCodeAsync();
                _qr = null;
                _wantCode = false;
            }
        }

        var expected = _config.MonitorDevicesCrew == _crew.Id && _config.MonitorDevicesUntil > DateTime.UtcNow;
        var online = _monitorLink == null ? _server.IsJoined : _server.Status is not (ServerStatus.Stopped or ServerStatus.Rejected);
        var wanted = MonitorControl.LinkWanted(online, UseWebMonitor, _monitorReplaced, onPair, _pairRequests.Count > 0, expected);
        if (wanted && _monitorLink == null) StartMonitorLink();
        else if (!wanted && _monitorLink != null) StopMonitorLink();

        if (_qr != null && DateTime.UtcNow >= _codeUntil)
        {
            _qr = null;
            _pairMessage = "QR コードの期限が切れました";
        }

        if (onPair && _wantCode && _monitorLink is { IsHosted: true } && _devices.Count < 3) _ = CreatePairCodeAsync();
    }

    private void StartMonitorLink()
    {
        var link = _monitorLink = new MonitorLink { ByUser = _monitorByUser };
        _monitorByUser = false;
        // 通知は SignalR のスレッドから来る。画面のスレッドで、今の接続のものだけを扱う
        void Post(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (_closing || _monitorLink != link) return;
                    action();
                    RefreshMonitor();
                });
            }
            catch (InvalidOperationException)
            {
                // 終了の途中
            }
        }

        link.Hosted += r => Post(() =>
        {
            _pairRequests.Clear();
            foreach (var d in _remoteDevices.Values) (d.Sent, d.SentMs) = ("", 0);
            OnMonitorDevices(r.Devices);
        });
        link.InUse += () => Post(() =>
        {
            _pairMessage = "ほかの PC で端末接続を使っています。この PC で使うには、［端末接続］を開き直してください";
            ShowMessage("ほかの PC で端末接続を使っています");
        });
        link.DevicesChanged += d => Post(() => OnMonitorDevices(d));
        link.Requested += r => Post(() =>
        {
            _pairRequests.Add(r);
            _qr = null; // コードは使われた
            _pairMessage = "";
            if (_pageIndex != _pairPage) ShowMessage($"{r.Name} が接続を申請しています。メニューの［端末接続］で確認してください");
        });
        link.RequestCancelled += id => Post(() => _pairRequests.RemoveAll(r => r.Id == id));
        link.ViewChanged += (id, view) => Post(() =>
        {
            if (!_remoteDevices.TryGetValue(id, out var d)) _remoteDevices[id] = d = new RemoteDevice();
            (d.View, d.Sent, d.SentMs) = (view, "", 0);
            foreach (var info in _devices.Where(x => x.Id == id))
            {
                info.Connected = true; // 一覧より指定が先に届くことがある
                _control.Connected(id);
            }

            SendDeviceStates(); // 画面を切り替えたときは、すぐ送る（直前に送っていれば、下限の間隔のあとにタイマーで送る）
        });
        link.CommandReceived += (id, command) => Post(() => _ = HandleDeviceCommandAsync(link, id, command));
        link.Replaced += () => Post(() =>
        {
            _monitorReplaced = true;
            StopMonitorLink();
            SaveDeviceExpiry(default);
            _pairMessage = "ほかの PC で端末接続を使い始めたので、こちらは切りました";
            ShowMessage(_pairMessage);
        });
        link.Start(ServerAddress.Current, _crew.Token);
    }

    private void StopMonitorLink()
    {
        var link = _monitorLink;
        _monitorLink = null;
        _devices = [];
        _remoteDevices.Clear();
        _control.Devices([], Environment.TickCount64);
        _pairRequests.Clear();
        _qr = null;
        SyncDeviceHolds();
        if (link != null) _ = link.StopAsync();
    }

    private void OnMonitorDevices(List<MonitorDeviceInfo> devices)
    {
        _devices = devices;
        foreach (var id in _remoteDevices.Keys.Where(id => devices.All(d => d.Id != id)).ToList()) _remoteDevices.Remove(id);
        foreach (var d in devices)
            if (!d.Connected && _remoteDevices.TryGetValue(d.Id, out var r)) (r.Sent, r.SentMs) = ("", 0);
        var operating = _control.Operator;
        _control.Devices(devices.Select(d => (d.Id, d.Connected)).ToList(), Environment.TickCount64);
        if (operating != _control.Operator) ResendDeviceStates();
        SyncDeviceHolds();
        SaveDeviceExpiry(devices.Count == 0 ? default : devices.Max(d => d.ExpiresUtc));
    }

    /// <summary>操作権のない端末・切れた端末の押下を離す。PC の接続が切れている間は、すべての端末の押下を離す。</summary>
    private void SyncDeviceHolds() =>
        _crewPanel?.ReleaseDeviceHeld(id => _monitorLink is { IsHosted: true } && _control.IsOperator(id)
                                             && _devices.Any(d => d.Id == id && d.Connected));

    /// <summary>操作権が変わったときは、間隔を待たずに送り直す。</summary>
    private void ResendDeviceStates()
    {
        foreach (var d in _remoteDevices.Values) d.SentMs = 0;
    }

    /// <summary>次に起動したときも接続するかを決めるために、登録した端末の期限を覚える。</summary>
    private void SaveDeviceExpiry(DateTime until)
    {
        var crew = until == default ? "" : _crew.Id;
        if (_config.MonitorDevicesUntil == until && _config.MonitorDevicesCrew == crew) return;
        (_config.MonitorDevicesUntil, _config.MonitorDevicesCrew) = (until, crew);
        _config.Save();
    }

    private void SendDeviceStates()
    {
        if (_monitorLink is not { IsHosted: true } link) return;
        var game = _game.Latest;
        var moving = _game.IsConnected && game?.InGame == true && Math.Abs(game.Speed) >= 0.5f;
        var interval = moving ? 500 : 1000;
        var now = Environment.TickCount64;
        Snapshot? snap = null;
        foreach (var info in _devices)
        {
            if (!info.Connected) continue;
            if (!_remoteDevices.TryGetValue(info.Id, out var d)) _remoteDevices[info.Id] = d = new RemoteDevice();
            if (!MonitorControl.StateDue(d.SentMs, d.LastMs, now, interval)) continue;
            var current = snap ??= BuildSnapshot();
            var operable = _control.IsOperator(info.Id);
            var json = _stateLimit.Fit(help => RemoteMonitorJson(current, d, operable, help), d.View.Help, () => TooBigJson(d),
                length => Program.LogError("端末接続", new InvalidOperationException($"端末に送る状態が大きすぎます（{length}文字）")));
            if (json == d.Sent) continue;
            (d.Sent, d.SentMs, d.LastMs) = (json, now, now);
            _ = link.SendStateAsync(info.Id, json);
        }
    }

    // ---- ［端末接続］の画面 ----

    private async Task CreatePairCodeAsync()
    {
        if (_codeRequested || _monitorLink is not { IsHosted: true } link) return;
        _codeRequested = true;
        _wantCode = false;
        try
        {
            var result = await link.CreateCodeAsync();
            if (_closing || _monitorLink != link || _pageIndex != _pairPage) return;
            if (result is not { Ok: true })
            {
                _pairMessage = "QR コードを作れませんでした。［作り直す］を押してください";
                return;
            }

            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(MonitorLink.PairUrl(ServerAddress.Current, result.Code), QRCodeGenerator.ECCLevel.M);
            _qr = data.ModuleMatrix.Select(row => string.Concat(Enumerable.Range(0, row.Length).Select(i => row[i] ? '1' : '0'))).ToArray();
            _codeUntil = DateTime.UtcNow.AddSeconds(result.ExpiresSeconds);
            _pairMessage = "";
        }
        finally
        {
            _codeRequested = false;
            if (!_closing && !IsDisposed) RefreshMonitor();
        }
    }

    private object PairState()
    {
        var request = _pairRequests.FirstOrDefault();
        var status = !_server.IsJoined && _monitorLink == null ? "接続設定でサーバーにつないでから使います"
            : _monitorLink is { Stopped: true, Refused: true } ? _pairMessage
            : _monitorLink is { Stopped: true } ? _monitorLink.Message
            : _monitorLink is not { IsHosted: true } ? "サーバーにつないでいます…"
            : _pairMessage;
        return new
        {
            status,
            qr = _qr,
            seconds = _qr == null ? 0 : Math.Max(0, (int)Math.Ceiling((_codeUntil - DateTime.UtcNow).TotalSeconds)),
            canCreate = _monitorLink is { IsHosted: true } && _devices.Count < 3 && request == null,
            request = request == null ? null : new { id = request.Id, name = request.Name, number = request.Number },
            stopped = _control.Stopped,
            devices = _devices.Select(d => new { id = d.Id, name = d.Name, connected = d.Connected, operating = _control.IsOperator(d.Id) }).ToArray()
        };
    }

    /// <summary>［端末接続］の操作。この PC の画面からだけ呼ばれる。</summary>
    private void RunPairCommand(string name, string? id, bool? accept)
    {
        if (name == "pairStop")
        {
            if (accept is not { } stop) return;
            _control.Stop(stop); // 接続していなくても切り替える
            SyncDeviceHolds();
            ResendDeviceStates();
            return;
        }

        if (_monitorLink is not { IsHosted: true } link) return;
        switch (name)
        {
            case "pairNew" when _pairRequests.Count == 0:
                _ = CreatePairCodeAsync();
                break;
            case "pairAnswer" when accept is { } yes && _pairRequests.FirstOrDefault(r => r.Id == id) is { } request:
                _pairRequests.Remove(request);
                _ = AnswerPairAsync(link, request, yes);
                break;
            case "pairRemove" when _devices.Any(d => d.Id == id):
                _ = link.RemoveAsync(id!);
                break;
        }
    }

    private async Task AnswerPairAsync(MonitorLink link, MonitorRequest request, bool accept)
    {
        var result = await link.AnswerAsync(request.Id, accept);
        if (_closing || _monitorLink != link) return;
        _pairMessage = result is { Ok: true }
            ? accept ? $"{request.Name} をつなぎました" : $"{request.Name} を断りました"
            : result?.Message ?? "返事を送れませんでした";
        RefreshMonitor();
    }
}
