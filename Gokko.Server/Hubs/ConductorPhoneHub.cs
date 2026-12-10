using Gokko.Common;
using Gokko.Server.Services;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Hubs;

/// <summary>
/// スマホの車掌盤の接続口（/conductor-phone。conductor.html からブラウザの SignalR・JSON で）。
/// ログインの合い札で参加し、同じ社員番号で中継（/crew）に車掌として入っている PC のクライアントへ、押した・離したをそのまま渡す。
/// PC の操作盤の状態は、PC から CrewHub に届いたものをこのスマホへ渡す（CrewHub.SendPanelState）。サーバーは中継だけ。
/// </summary>
public sealed class ConductorPhoneHub(ConductorPhones phones, CrewRelay relay, CrewRoster crew, IHubContext<CrewHub> crewHub,
    ILogger<ConductorPhoneHub> logger) : Hub
{
    [HubMethodName(ConductorPhoneProtocol.Join)]
    public async Task<PhoneJoinResult> Join(string? token)
    {
        if (crew.InfoOf(crew.UserOfToken(token)) is not { } me)
            return new PhoneJoinResult { Message = "ログインが切れました。社員番号とパスワードでログインし直してください" };
        var old = phones.Add(Context.ConnectionId, me.Id);
        if (old != null) await Clients.Client(old).SendAsync(ConductorPhoneProtocol.ReceiveReplaced);
        logger.LogInformation("スマホの車掌盤 {ConnectionId} ID:{CrewId}{Old}", Context.ConnectionId, me.Id, old != null ? "（前のスマホと入れ替え）" : "");
        await TellPcAsync(me.Id, true); // PC が状態を送り始める
        return new PhoneJoinResult { Ok = true, CrewId = me.Id, Name = me.Name };
    }

    /// <summary>押した・離したを、車掌として入っている PC へ渡す。PC がいなければ false。</summary>
    [HubMethodName(ConductorPhoneProtocol.Press)]
    public async Task<bool> Press(PhoneInput input)
    {
        if (input == null || !PhoneInput.Names.Contains(input.Name ?? "") || phones.CrewOf(Context.ConnectionId) is not { } id) return false;
        if (relay.ConductorConnectionOf(id) is not { } pc) return false;
        await crewHub.Clients.Client(pc).SendAsync(CrewProtocol.ReceivePhoneInput, input);
        return true;
    }

    [HubMethodName(ConductorPhoneProtocol.Ping)]
    public bool Ping() => true;

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (phones.Remove(Context.ConnectionId) is { } id && phones.PhoneOf(id) == null) await TellPcAsync(id, false);
        await base.OnDisconnectedAsync(exception);
    }

    private async Task TellPcAsync(string crewId, bool linked)
    {
        if (relay.ConductorConnectionOf(crewId) is { } pc)
            await crewHub.Clients.Client(pc).SendAsync(CrewProtocol.ReceivePhoneLinked, linked);
    }
}
