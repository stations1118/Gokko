using Gokko.Common;
using Microsoft.AspNetCore.SignalR.Client;

namespace Gokko.Client;

/// <summary>
/// 車両モニターを端末に表示するための接続（/monitor）。使うときだけつなぐ。
/// 切れたらつなぎ直して、ログインの合い札で Host し直す。断られたら（合い札が使えないなど）つなぎ直さない。
/// 受け取ったものはイベントで知らせる（SignalR のスレッドから呼ばれる）。
/// </summary>
public sealed class MonitorLink
{
    private readonly CancellationTokenSource _cts = new();
    private volatile HubConnection? _conn;
    private volatile bool _hosted;
    private Task? _loop;

    public event Action<MonitorHostResult>? Hosted;
    public event Action<List<MonitorDeviceInfo>>? DevicesChanged;
    public event Action<MonitorRequest>? Requested;
    public event Action<string>? RequestCancelled;
    public event Action<string, MonitorView>? ViewChanged;
    public event Action? Replaced;
    public event Action<string, MonitorCommand>? CommandReceived;

    public bool IsHosted => _hosted && _conn?.State == HubConnectionState.Connected;

    /// <summary>断られて、つなぎ直すのをやめた。</summary>
    public bool Stopped { get; private set; }

    public string Message { get; private set; } = "";

    public void Start(string url, string crewToken)
    {
        var hub = ServerLink.NormalizeUrl(url);
        var hubUrl = hub[..^Protocol.HubPath.Length] + MonitorProtocol.HubPath;
        var ct = _cts.Token;
        _loop = Task.Run(() => RunAsync(hubUrl, crewToken, ct));
    }

    /// <summary>端末が開くページ（コードは # の後ろに付ける。# の後ろはサーバーに送られない）。</summary>
    public static string PairUrl(string url, string code)
    {
        var hub = ServerLink.NormalizeUrl(url);
        return hub[..^Protocol.HubPath.Length] + "/monitor.html#pair=" + code;
    }

    public async Task StopAsync()
    {
        _cts.Cancel();
        if (_loop != null)
            try { await _loop; } catch { }
    }

    public Task<MonitorCodeResult?> CreateCodeAsync() => InvokeAsync<MonitorCodeResult>(MonitorProtocol.CreateCode);

    public Task<MonitorResult?> AnswerAsync(string requestId, bool accept) => InvokeAsync<MonitorResult>(MonitorProtocol.Answer, requestId, accept);

    public Task<bool> RemoveAsync(string deviceId) => InvokeAsync<bool>(MonitorProtocol.RemoveDevice, deviceId);

    public Task CancelCodeAsync() => SendAsync(MonitorProtocol.CancelCode);

    public Task SendStateAsync(string deviceId, string json) => SendAsync(MonitorProtocol.SendState, deviceId, json);

    /// <summary>サーバーの時刻（分からなければ null）。</summary>
    public async Task<long?> ServerTimeAsync() => await InvokeAsync<long?>(MonitorProtocol.ServerTime);

    public Task SendResultAsync(string deviceId, MonitorCommandResult result) => SendAsync(MonitorProtocol.SendResult, deviceId, result);

    private async Task<T?> InvokeAsync<T>(string method, params object[] args)
    {
        var conn = _conn;
        if (conn == null || !IsHosted) return default;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await conn.InvokeCoreAsync<T>(method, args, timeout.Token);
        }
        catch
        {
            return default; // 切断は接続ループ側で扱う
        }
    }

    private async Task SendAsync(string method, params object[] args)
    {
        var conn = _conn;
        if (conn == null || !IsHosted) return;
        try { await conn.SendCoreAsync(method, args); }
        catch { /* 切断は接続ループ側で扱う */ }
    }

    private Task RunAsync(string url, string token, CancellationToken ct) =>
        HubReconnectLoop.RunAsync(url, ct,
            register: conn =>
            {
                conn.On<List<MonitorDeviceInfo>>(MonitorProtocol.ReceiveDevices, d => DevicesChanged?.Invoke(d));
                conn.On<MonitorRequest>(MonitorProtocol.ReceiveRequest, r => Requested?.Invoke(r));
                conn.On<string>(MonitorProtocol.ReceiveRequestCancelled, id => RequestCancelled?.Invoke(id));
                conn.On<string, MonitorView>(MonitorProtocol.ReceiveView, (id, view) => ViewChanged?.Invoke(id, view));
                conn.On<string, MonitorCommand>(MonitorProtocol.ReceiveCommand, (id, command) => CommandReceived?.Invoke(id, command));
                conn.On(MonitorProtocol.ReceiveReplaced, () =>
                {
                    _hosted = false;
                    Stopped = true;
                    _cts.Cancel();
                    Replaced?.Invoke();
                });
            },
            connected: async (conn, untilClosed) =>
            {
                var result = await conn.InvokeAsync<MonitorHostResult>(MonitorProtocol.Host, token, ct);
                Message = result.Message;
                if (!result.Ok)
                {
                    Stopped = true;
                    return false;
                }

                _conn = conn;
                _hosted = true;
                Hosted?.Invoke(result);
                await untilClosed;
                return true;
            },
            failed: () => Message = "サーバーにつながりません",
            ended: () =>
            {
                _hosted = false;
                _conn = null;
            });
}
