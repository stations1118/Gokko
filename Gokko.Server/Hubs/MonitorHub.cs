using System.Collections.Concurrent;
using Gokko.Common;
using Gokko.Server.Services;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Hubs;

/// <summary>
/// 車両モニターの端末の接続口（/monitor）。PC のクライアントと端末のブラウザの両方がつなぐ。
/// 中継だけ: PC が作った画面の状態（JSON の文字列）を、中身を見ずに、その PC の端末へ渡す。端末の表示する画面の指定と操作は、
/// その端末の PC へだけ渡し、操作の結果はその端末へだけ返す。操作の内容はログに出さない。
/// どのメソッドも、呼んだ接続が PC か端末かを <see cref="MonitorDevices"/> で確かめる。コードと合い札はログに出さない。
/// </summary>
public sealed class MonitorHub(MonitorDevices devices, CrewRoster crew, MonitorConnections connections, IHubContext<MonitorHub> hub,
    ILogger<MonitorHub> logger) : Hub
{
    // ---- PC ----

    [HubMethodName(MonitorProtocol.Host)]
    public async Task<MonitorHostResult> Host(string? token, string? instance, bool byUser)
    {
        if (crew.UserOfToken(token) is not { } id || crew.InfoOf(id) == null)
            return new MonitorHostResult { Message = "ログインが切れました。ログインし直してください" };
        if (instance is not { Length: > 0 and <= 64 }) return new MonitorHostResult { Message = "接続し直してください" };
        if (!devices.AddHost(Context.ConnectionId, id, instance, byUser, out var old))
            return new MonitorHostResult { InUse = true, Message = "ほかの PC で端末接続を使っています" };
        if (old != null) await Clients.Client(old).SendAsync(MonitorProtocol.ReceiveReplaced);
        logger.LogInformation("車両モニターの PC ID:{CrewId}{Old}", id, old != null ? "（前の PC と入れ替え）" : "");
        var list = devices.Devices(id);
        await TellDevicesAsync(id, MonitorProtocol.ReceiveHost, true);
        return new MonitorHostResult { Ok = true, Devices = list };
    }

    [HubMethodName(MonitorProtocol.CreateCode)]
    public MonitorCodeResult CreateCode() =>
        devices.CreateCode(Context.ConnectionId) is { } code
            ? new MonitorCodeResult { Ok = true, Code = code, ExpiresSeconds = (int)MonitorDevices.CodeLifetime.TotalSeconds }
            : new MonitorCodeResult { Message = "接続し直してください" };

    [HubMethodName(MonitorProtocol.CancelCode)]
    public void CancelCode() => devices.CancelCode(Context.ConnectionId);

    [HubMethodName(MonitorProtocol.Answer)]
    public async Task<MonitorResult> Answer(string? requestId, bool accept)
    {
        var outcome = devices.Answer(Context.ConnectionId, requestId, accept);
        if (outcome.DeviceConnection is { } device)
        {
            if (outcome.Token is { } token) await Clients.Client(device).SendAsync(MonitorProtocol.ReceiveApproved, token);
            else await Clients.Client(device).SendAsync(MonitorProtocol.ReceiveRejected,
                accept ? outcome.Result.Message : "PC で断られました");
        }

        if (outcome.Token != null) await TellPcAsync(devices.CrewOfHost(Context.ConnectionId));
        return outcome.Result;
    }

    [HubMethodName(MonitorProtocol.RemoveDevice)]
    public async Task<bool> RemoveDevice(string? deviceId)
    {
        var (removed, device) = devices.Remove(Context.ConnectionId, deviceId);
        if (!removed) return false;
        if (device != null) await connections.KickAsync(Clients.Client(device), device, "PC でこの端末を外しました", discard: true);
        await TellPcAsync(devices.CrewOfHost(Context.ConnectionId));
        return true;
    }

    [HubMethodName(MonitorProtocol.SendState)]
    public async Task SendState(string? deviceId, string? json)
    {
        if (json is not { Length: > 0 and <= MonitorProtocol.MaxStateLength }) return;
        if (devices.Route(Context.ConnectionId, deviceId) is { } device)
            await Clients.Client(device).SendAsync(MonitorProtocol.ReceiveState, json);
    }

    [HubMethodName(MonitorProtocol.ServerTime)]
    public long ServerTime() => devices.Ticks;

    [HubMethodName(MonitorProtocol.SendResult)]
    public async Task SendResult(string? deviceId, MonitorCommandResult? result)
    {
        if (result is not { Session.Length: <= 64, Message.Length: <= 512 }) return;
        if (devices.Route(Context.ConnectionId, deviceId) is { } device)
            await Clients.Client(device).SendAsync(MonitorProtocol.ReceiveResult, result);
    }

    // ---- 端末 ----

    [HubMethodName(MonitorProtocol.Apply)]
    public async Task<MonitorApplyResult> Apply(string? code, string? name)
    {
        connections.Add(Context);
        var outcome = devices.Apply(Context.ConnectionId, code, name);
        if (outcome is { HostConnection: { } host, Request: { } request })
            await Clients.Client(host).SendAsync(MonitorProtocol.ReceiveRequest, request);
        return outcome.Result;
    }

    [HubMethodName(MonitorProtocol.Join)]
    public async Task<MonitorJoinResult> Join(string? token)
    {
        connections.Add(Context);
        var outcome = devices.Join(Context.ConnectionId, token);
        if (outcome.OldConnection is { } old)
            await connections.KickAsync(Clients.Client(old), old, "ほかの画面で開いたので、この画面は切りました", discard: false);
        if (outcome.Result.Ok) await TellPcAsync(outcome.CrewId);
        return outcome.Result;
    }

    [HubMethodName(MonitorProtocol.SetView)]
    public async Task<bool> SetView(MonitorView? view)
    {
        if (view?.Screen is not { Length: > 0 and <= 16 } || view.StateView is not { Length: <= 16 } || view.DestPage is < -1 or > 99) return false;
        var outcome = devices.View(Context.ConnectionId, view);
        if (outcome is { Host: { } host, DeviceId: { } deviceId })
            await Clients.Client(host).SendAsync(MonitorProtocol.ReceiveView, deviceId, view);
        else if (outcome is { DelayMs: > 0, DeviceId: { } waiting })
            _ = SendViewLaterAsync(devices, hub, logger, waiting, outcome.DelayMs); // 待つあいだも、この端末の操作は受ける
        return outcome.Ok;
    }

    private static async Task SendViewLaterAsync(MonitorDevices devices, IHubContext<MonitorHub> hub, ILogger logger, string deviceId, int delayMs)
    {
        try
        {
            await Task.Delay(delayMs);
            if (devices.TakeView(deviceId) is { } next)
                await hub.Clients.Client(next.Host).SendAsync(MonitorProtocol.ReceiveView, deviceId, next.View);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "車両モニターの画面の指定の中継");
        }
    }

    [HubMethodName(MonitorProtocol.Command)]
    public async Task<MonitorResult> Command(MonitorCommand? command)
    {
        var outcome = devices.Command(Context.ConnectionId, command);
        if (outcome is { HostConnection: { } host, DeviceId: { } deviceId })
            await Clients.Client(host).SendAsync(MonitorProtocol.ReceiveCommand, deviceId, command);
        return outcome.Result;
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Remove(Context.ConnectionId);
        var dropped = devices.Disconnect(Context.ConnectionId);
        foreach (var d in dropped.HostLost) await Clients.Client(d).SendAsync(MonitorProtocol.ReceiveHost, false);
        foreach (var d in dropped.Rejected) await Clients.Client(d).SendAsync(MonitorProtocol.ReceiveRejected, "PC とつながっていません");
        if (dropped is { HostConnection: { } host, CancelledRequest: { } requestId })
            await Clients.Client(host).SendAsync(MonitorProtocol.ReceiveRequestCancelled, requestId);
        if (dropped.DeviceCrew is { } crewId) await TellPcAsync(crewId);
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>端末の一覧を、その社員番号の PC へ。</summary>
    private async Task TellPcAsync(string? crewId)
    {
        if (crewId != null && devices.HostOf(crewId) is { } host)
            await Clients.Client(host).SendAsync(MonitorProtocol.ReceiveDevices, devices.Devices(crewId));
    }

    private async Task TellDevicesAsync(string crewId, string method, object arg)
    {
        if (devices.HostOf(crewId) is not { } host) return;
        foreach (var d in devices.Devices(crewId))
            if (devices.Route(host, d.Id) is { } connection)
                await Clients.Client(connection).SendAsync(method, arg);
    }
}

/// <summary>端末の接続を覚え、外した端末の接続を切る。</summary>
public sealed class MonitorConnections
{
    private readonly ConcurrentDictionary<string, HubCallerContext> _contexts = new();

    public void Add(HubCallerContext context) => _contexts[context.ConnectionId] = context;

    public void Remove(string connectionId) => _contexts.TryRemove(connectionId, out _);

    /// <summary>理由を知らせて、少し待って切る（知らせが届く前に切ると、端末がつなぎ直してしまうため）。</summary>
    public async Task KickAsync(IClientProxy client, string connectionId, string message, bool discard)
    {
        await client.SendAsync(MonitorProtocol.ReceiveRemoved, message, discard);
        _ = Task.Delay(2000).ContinueWith(_ =>
        {
            if (_contexts.TryGetValue(connectionId, out var context)) context.Abort();
        });
    }
}

/// <summary>参加中の端末へ時刻を送り、期限の切れた端末と申請を1秒ごとに外す。</summary>
public sealed class MonitorExpiry(MonitorDevices devices, MonitorConnections connections, IHubContext<MonitorHub> hub,
    ILogger<MonitorExpiry> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(MonitorProtocol.BeatMs));
        var ticks = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var beat = devices.BeatTargets();
                    if (beat.Count > 0) await hub.Clients.Clients(beat).SendAsync(MonitorProtocol.ReceiveBeat, devices.Ticks, stoppingToken);
                    if (++ticks % (1000 / MonitorProtocol.BeatMs) != 0) continue;
                    var expired = devices.Sweep();
                    foreach (var (host, id, applicant) in expired.Requests)
                    {
                        await hub.Clients.Client(applicant).SendAsync(MonitorProtocol.ReceiveRejected, "申請の期限が切れました", stoppingToken);
                        if (host != null) await hub.Clients.Client(host).SendAsync(MonitorProtocol.ReceiveRequestCancelled, id, stoppingToken);
                    }

                    foreach (var (crewId, connection) in expired.Devices)
                    {
                        if (connection != null)
                            await connections.KickAsync(hub.Clients.Client(connection), connection, "登録の期限が切れました。PC の QR コードを読み直してください", discard: true);
                        if (devices.HostOf(crewId) is { } host)
                            await hub.Clients.Client(host).SendAsync(MonitorProtocol.ReceiveDevices, devices.Devices(crewId), stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "車両モニターの端末の期限の確認");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 終了
        }
    }
}
