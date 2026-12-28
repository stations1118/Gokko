using Gokko.Common;
using Gokko.Server.Services;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Hubs;

/// <summary>
/// ブラウザのトランシーバー（/transceiver。station.html。駅係員のスマホと、信号制御盤の小窓）。
/// ログインの合い札で電源を入れ、同じチャンネルの駅係員・ほかのブラウザと話す。声の中継は <see cref="OnboardAudio"/>。
/// </summary>
public sealed class TransceiverHub(StationTransceiver transceiver, OnboardAudio onboard, CrewRoster crew, StateBroadcaster broadcaster, ILogger<TransceiverHub> logger) : Hub
{
    public const string Path = "/transceiver";
    private const string TokenKey = "token";

    public TrainRadioResult Join(string? token)
    {
        if (crew.UserOfToken(token) is not { } id) return new TrainRadioResult { Message = "ログインが切れました。ログインし直してください" };
        Context.Items[TokenKey] = token;
        transceiver.JoinWeb(Context.ConnectionId, id);
        logger.LogInformation("ブラウザのトランシーバー ID:{CrewId} 入", id);
        return new TrainRadioResult { Ok = true, Message = "" };
    }

    public TrainRadioResult SetChannel(int channel)
    {
        var result = transceiver.SetChannel(Context.ConnectionId, channel);
        broadcaster.Trigger();
        return result;
    }

    public TrainRadioResult Key(bool down)
    {
        // ログアウトしたあとは送れない
        if (down && crew.UserOfToken(Context.Items.TryGetValue(TokenKey, out var t) ? t as string : null) == null)
            return new TrainRadioResult { Message = "ログインが切れました。ログインし直してください" };
        var result = transceiver.Key(Context.ConnectionId, down);
        broadcaster.Trigger(); // PC の駅係員の「使用中」
        return result;
    }

    /// <summary>ほかの人が送信中か。</summary>
    public bool Busy() => transceiver.StateOf(Context.ConnectionId).Busy;

    /// <summary>音声 40ms 分。</summary>
    public async Task SendAudio(OnboardPacket packet)
    {
        if (packet == null || !transceiver.IsWeb(Context.ConnectionId)) return;
        packet.Channel = OnboardChannel.Transceiver;
        await onboard.SendAudioAsync(onboard.Route(Context.ConnectionId, packet), packet);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        transceiver.Remove(Context.ConnectionId);
        broadcaster.Trigger();
        await base.OnDisconnectedAsync(exception);
    }
}
