using Gokko.Common;
using Microsoft.AspNetCore.SignalR.Client;

namespace Gokko.Client;

public enum ServerStatus
{
    /// <summary>接続していない（切断ボタン、または起動直後）</summary>
    Stopped,

    /// <summary>接続を試している、または切れて再接続を待っている</summary>
    Connecting,

    /// <summary>参加できている</summary>
    Connected,

    /// <summary>合言葉違い・版違いで断られた（再試行しない）</summary>
    Rejected
}

/// <summary>
/// サーバー（SignalR）との接続。切れたら3秒おきに再接続し、そのたびに参加し直す。
/// サーバーから届いた最新の状態は <see cref="State"/> で読む（未接続の間は null）。
/// </summary>
public sealed partial class ServerLink
{
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile HubConnection? _conn;
    private volatile bool _joined;
    private volatile ClientState? _state;
    private int _reporting;
    private volatile TrainRadioState? _trainRadio;
    private readonly object _radioGate = new();

    public ServerStatus Status { get; private set; } = ServerStatus.Stopped;

    /// <summary>直近のエラーや拒否の理由。</summary>
    public string Message { get; private set; } = "";

    public ClientState? State => _state;

    /// <summary>参加時にサーバーから受け取った踏切名の一覧。参加し直すたびに新しいリストに置き換わる。</summary>
    public IReadOnlyList<string> Crossings { get; private set; } = Array.Empty<string>();

    public bool IsJoined => _joined && _conn?.State == HubConnectionState.Connected;

    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>接続中のモード。</summary>
    public ShareMode Mode { get; private set; }

    /// <summary>乗務の役割（車掌なら、在線として数えない）。</summary>
    public CrewRole Role { get; private set; }

    /// <summary>交代のあとに追従している列車の列番（サーバーが決めたもの）。つなぎ直したときに、追従の続きとして参加する。</summary>
    public string? FollowTrain { get; private set; }

    public void Start(string url, string password, ShareMode mode, string crewToken, CrewRole role = CrewRole.Driver)
    {
        Role = role;
        FollowTrain = null;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var hubUrl = NormalizeUrl(url);
        Mode = mode;
        ReconnectCount = 0;
        Status = ServerStatus.Connecting;
        Message = "";
        _loop = Task.Run(() => RunAsync(hubUrl, password, crewToken, ct));
    }

    // ---- 列車無線 ----

    /// <summary>列車無線の最新の状態（未接続の間は null）。</summary>
    public TrainRadioState? TrainRadio => _trainRadio;

    /// <summary>列車無線の音声が届いた（受信のスレッドから呼ばれる）。</summary>
    public event Action<TrainRadioPacket>? RadioAudioReceived;

    /// <summary>古い状態が後から届いても、新しいものを上書きしない。</summary>
    private void AcceptRadioState(TrainRadioState? state)
    {
        if (state == null) return;
        lock (_radioGate)
            if (_trainRadio == null || state.Revision >= _trainRadio.Revision) _trainRadio = state;
    }

    /// <summary>列車無線の操作（呼出・応答・終了など）。返事がなければ、失敗として返す。</summary>
    public async Task<TrainRadioResult> RadioCommandAsync(string method, params object?[] args)
    {
        var conn = _conn;
        if (conn == null || !IsJoined) return new TrainRadioResult { Message = "サーバーに接続していません" };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await conn.InvokeCoreAsync<TrainRadioResult>(method, args, timeout.Token);
        }
        catch
        {
            return new TrainRadioResult { Message = "操作を確かめられませんでした。接続を確かめてください" };
        }
    }

    /// <summary>音声 40ms 分を送る（返事は待たない）。</summary>
    public Task SendRadioAudioAsync(TrainRadioPacket packet, CancellationToken ct)
    {
        var conn = _conn;
        if (conn == null || !IsJoined) return Task.CompletedTask;
        return conn.SendAsync(Protocol.SendRadioAudio, packet, ct);
    }

    /// <summary>出発要求ボタン。</summary>
    private long _stateReceivedTick;

    /// <summary>サーバーからの配信が5秒以内に届いているか（届いていなければ、防護無線の警報は止める）。</summary>
    public bool HasFreshState => _state != null && Environment.TickCount64 - Interlocked.Read(ref _stateReceivedTick) < 5000;

    /// <summary>防護無線の発報・解除（トグル）。押した時点の位置を一緒に送る。受け付けられたら true。返事がなくても送り直さない（二重に切り替わるのを防ぐ）。</summary>
    public async Task<bool> ToggleProtectionRadioAsync(ClientReport report)
    {
        var conn = _conn;
        if (conn == null || !IsJoined) return false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await conn.InvokeAsync<bool>(Protocol.ToggleProtectionRadio, report, timeout.Token);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>入換で動かすボタン（X線入換・X線停車中）。</summary>
    public async Task<string> ShuntMoveAsync()
    {
        var conn = _conn;
        if (conn == null || !_joined) return "サーバーに接続していません";
        try
        {
            return await conn.InvokeAsync<string>(Protocol.ShuntMove);
        }
        catch (Exception)
        {
            return "入換のボタンを送れませんでした";
        }
    }

    /// <summary>
    /// ランカーブ（1駅間の走り方）を送る（駅に止まったときに1回だけ。gzip で縮めて送る）。つながっていなければ捨てる（手元には残さない）。
    /// </summary>
    public async Task UploadRunCurveAsync(RunCurve curve)
    {
        var conn = _conn;
        if (conn == null || !_joined) return;
        try
        {
            using var buffer = new MemoryStream();
            using (var gz = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                System.Text.Json.JsonSerializer.Serialize(gz, curve);
            await conn.InvokeAsync<bool>(Protocol.UploadRunCurve, buffer.ToArray());
        }
        catch (Exception)
        {
            // 送れなくても運転には関係ない
        }
    }

    /// <summary>在線の報告を受け付けていない理由（ワープの疑い・交代前）を無視して続ける。</summary>
    public async Task<string> IgnoreAppearCheckAsync()
    {
        var conn = _conn;
        if (conn == null || !_joined) return "サーバーに接続していません";
        try
        {
            return await conn.InvokeAsync<string>(Protocol.IgnoreAppearCheck);
        }
        catch (Exception)
        {
            return "送れませんでした";
        }
    }

    /// <summary>駅での交代ボタン（押す・取り消す）。</summary>
    public Task<string> PressHandoverAsync(bool on) => HandoverCommandAsync(Protocol.PressHandover, on);

    /// <summary>交代したあとの追従を終える。</summary>
    public Task<string> EndHandoverFollowAsync() => HandoverCommandAsync(Protocol.EndHandoverFollow);

    private async Task<string> HandoverCommandAsync(string method, params object?[] args)
    {
        var conn = _conn;
        if (conn == null || !_joined) return "サーバーに接続していません";
        try
        {
            return await conn.InvokeCoreAsync<string>(method, args);
        }
        catch (Exception)
        {
            return "交代の操作を送れませんでした";
        }
    }

    /// <summary>入換で動かすのを取り消す（取消ボタン）。</summary>
    public async Task<string> ShuntCancelAsync()
    {
        var conn = _conn;
        if (conn == null || !_joined) return "サーバーに接続していません";
        try
        {
            return await conn.InvokeAsync<string>(Protocol.ShuntCancel);
        }
        catch (Exception)
        {
            return "取消を送れませんでした";
        }
    }

    public async Task<string> RequestDepartureAsync()
    {
        var conn = _conn;
        if (conn == null || !_joined) return "サーバーに接続していません";
        try
        {
            return await conn.InvokeAsync<string>(Protocol.RequestDeparture);
        }
        catch (Exception)
        {
            return "出発要求を送れませんでした";
        }
    }

    /// <summary>列車番号の確定。ダイヤにある列車か、サーバーに調べてもらう。接続していなければ null。</summary>
    public async Task<TrainCheckResult?> CheckTrainAsync(string train)
    {
        var conn = _conn;
        if (conn == null || !_joined) return null;
        try
        {
            return await conn.InvokeAsync<TrainCheckResult>(Protocol.CheckTrain, train);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>ゲームの SetRoute の結果をサーバーへ知らせる（応答は待たない）。</summary>
    public void SendRouteResult(string message)
    {
        var conn = _conn;
        if (conn == null || !_joined) return;
        _ = conn.SendAsync(Protocol.RouteResult, message);
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_loop != null)
        {
            try
            {
                await _loop;
            }
            catch
            {
                // 終了処理中のエラーは無視する
            }
        }

        Status = ServerStatus.Stopped;
        _state = null;
        lock (_radioGate) _trainRadio = null;
    }

    // ---- 通信状況 ----
    private long _reportStartedMs;

    /// <summary>報告の往復の時間（ミリ秒。つながっていなければ -1）。</summary>
    public int RttMs { get; private set; } = -1;

    /// <summary>最後に配信が届いてからの時間（ミリ秒。まだ届いていなければ -1）。</summary>
    public long StateAgeMs => _state == null ? -1 : Environment.TickCount64 - Interlocked.Read(ref _stateReceivedTick);

    /// <summary>返事を待っている報告があれば、送ってからの時間（ミリ秒。なければ 0）。</summary>
    public long ReportPendingMs => Volatile.Read(ref _reporting) == 1 ? Environment.TickCount64 - Interlocked.Read(ref _reportStartedMs) : 0;

    /// <summary>この接続を始めてから、切れてつなぎ直した回数。</summary>
    public int ReconnectCount { get; private set; }

    /// <summary>自分の状態を送る。前回の送信が終わっていなければ送らない。</summary>
    public async Task ReportAsync(ClientReport report)
    {
        var conn = _conn;
        if (conn == null || !_joined) return;
        if (Interlocked.Exchange(ref _reporting, 1) == 1) return;
        var started = Environment.TickCount64;
        Interlocked.Exchange(ref _reportStartedMs, started);
        try
        {
            var ok = await conn.InvokeAsync<bool>(Protocol.Report, report);
            RttMs = (int)(Environment.TickCount64 - started);
            if (!ok)
            {
                // サーバーが参加者として扱っていない（サーバー側で消えた）。切断して参加し直す
                await conn.StopAsync();
            }
        }
        catch
        {
            // 切断は接続ループ側で扱う
        }
        finally
        {
            Interlocked.Exchange(ref _reporting, 0);
        }
    }

    public async Task<RestoreResult> RestoreAsync()
    {
        var conn = _conn;
        if (conn == null || !_joined) return new RestoreResult { Message = "サーバーに接続していません" };
        try
        {
            return await conn.InvokeAsync<RestoreResult>(Protocol.Restore);
        }
        catch (Exception)
        {
            return new RestoreResult { Message = "復帰を送れませんでした" };
        }
    }

    private Task RunAsync(string url, string password, string crewToken, CancellationToken ct) =>
        HubReconnectLoop.RunAsync(url, ct,
            register: conn =>
            {
                conn.On<ClientState>(Protocol.ReceiveState, s =>
                {
                    Interlocked.Exchange(ref _stateReceivedTick, Environment.TickCount64);
                    _state = s;
                    FollowTrain = s.Handover?.FollowTrain;
                    _onboard = s.Onboard;
                    AcceptRadioState(s.TrainRadio);
                });
                conn.On<TrainRadioState>(Protocol.ReceiveRadioState, AcceptRadioState);
                conn.On<TrainRadioPacket>(Protocol.ReceiveRadioAudio, packet =>
                {
                    if (_joined) RadioAudioReceived?.Invoke(packet);
                });
                RegisterExtension(conn); // 内線電話（ServerLink.Extension.cs）
                RegisterOnboard(conn); // 列車ごとの放送装置（ServerLink.Onboard.cs）
            },
            connected: async (conn, untilClosed) =>
            {
                var result = await conn.InvokeAsync<JoinResult>(
                    Protocol.Join, new JoinRequest { ProtocolVersion = Protocol.Version, Password = password, Mode = Mode, Role = Role, CrewToken = crewToken, Passenger = Passenger, FollowTrain = FollowTrain, ClientBuild = SandboxClient.Build }, ct);
                if (result.Ok && Role == CrewRole.Rider && !result.Onboard)
                    result = new JoinResult { Message = "このサーバーは添乗を扱えません（サーバーが古い版です）" }; // 古いサーバーは、添乗を運転士として数えてしまう
                if (result.Ok && Role == CrewRole.StationStaff && !result.StationStaff)
                    result = new JoinResult { Message = "このサーバーは駅係員を扱えません（サーバーが古い版です）" }; // 古いサーバーは、駅係員を運転士として数えてしまう
                if (!result.Ok)
                {
                    Status = ServerStatus.Rejected;
                    Message = result.Message;
                    return false; // つなぎ直さない（接続の破棄は輪の側で行う）
                }

                Crossings = result.Crossings;
                OnboardSupported = result.Onboard;
                MonitorSupported = result.Monitor;
                _conn = conn;
                _joined = true;
                Status = ServerStatus.Connected;
                Message = "";

                await untilClosed;
                return true;
            },
            // 例外の文面には接続先のアドレスが入ることがあるので、画面には出さない
            failed: () => Message = "サーバーに接続できません",
            ended: () =>
            {
                if (_joined && !ct.IsCancellationRequested) ReconnectCount++; // 参加できていたのに切れた
                RttMs = -1;
                _joined = false;
                _conn = null;
                _state = null;
                _onboard = null;
                MonitorSupported = false;
                lock (_radioGate) _trainRadio = null;
            },
            attempting: () => Status = ServerStatus.Connecting,
            waiting: () => Status = ServerStatus.Connecting);

    /// <summary>「https://example.duckdns.org」のように入力されたら、末尾に /hub を付ける。</summary>
    public static string NormalizeUrl(string url)
    {
        var u = (url ?? "").Trim().TrimEnd('/');
        if (!u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            u = "https://" + u;
        if (!u.EndsWith(Protocol.HubPath, StringComparison.OrdinalIgnoreCase)) u += Protocol.HubPath;
        return u;
    }
}
