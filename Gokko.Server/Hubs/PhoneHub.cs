using Gokko.Common;
using Gokko.Server.Services;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Hubs;

/// <summary>
/// スマホの列車無線の接続口（/phone。radio.html からブラウザの SignalR・JSON で）。
/// 社員番号とパスワードでログインした合い札で参加し、同じ社員番号で PC から参加している本人の受話器になる。
/// 呼出・取消・終了・音声は、結んでいる PC の接続が行ったものとして扱う。
/// </summary>
public sealed class PhoneHub(RadioPhones phones, TrainRadio trainRadio, RadioPublisher publisher, RadioRecorder recorder, Services.RadioVoice.RadioHeardInbox heardInbox, CrewRoster crew, ILogger<PhoneHub> logger) : Hub
{
    private static readonly TrainRadioResult NotLinked = new() { Message = "PC のクライアントで参加していません" };

    [HubMethodName(Protocol.PhoneJoin)]
    public async Task<PhoneJoinResult> Join(string? token)
    {
        if (crew.InfoOf(crew.UserOfToken(token)) is not { } me)
            return new PhoneJoinResult { Message = "ログインが切れました。社員番号とパスワードでログインし直してください" };
        var old = phones.Add(Context.ConnectionId, me.Id);
        logger.LogInformation("スマホの受話器 {ConnectionId} ID:{CrewId}{Old}", Context.ConnectionId, me.Id, old != null ? "（前のスマホと入れ替え）" : "");
        await publisher.PublishAsync(); // PC の無線機に「スマホ」と出す。スマホにも今の状態を送る
        return new PhoneJoinResult { Ok = true, CrewId = me.Id, Name = me.Name };
    }

    private async Task<TrainRadioResult> AsPcAsync(Func<string, TrainRadioResult> action)
    {
        if (phones.PcOf(Context.ConnectionId) is not { } pc) return NotLinked;
        var result = action(pc);
        await publisher.PublishAsync();
        return result;
    }

    [HubMethodName(Protocol.PhoneRequestCall)]
    public Task<TrainRadioResult> RequestCall() => AsPcAsync(trainRadio.RequestCall);

    [HubMethodName(Protocol.PhoneCancelCall)]
    public Task<TrainRadioResult> CancelCall() => AsPcAsync(trainRadio.CancelRequest);

    [HubMethodName(Protocol.PhoneEndCall)]
    public Task<TrainRadioResult> EndCall(long callId) => AsPcAsync(pc => trainRadio.End(pc, callId));

    [HubMethodName(Protocol.PhoneRespondBroadcast)]
    public Task<TrainRadioResult> RespondBroadcast(long callId) => AsPcAsync(pc => trainRadio.RespondBroadcast(pc, callId));

    /// <summary>聞き取りの結果（スマホのブラウザの Web Speech API・報告ボタン）。話した人は PC の接続。</summary>
    [HubMethodName(Protocol.PhoneSendHeard)]
    public TrainRadioResult SendHeard(RadioHeard heard, [Microsoft.AspNetCore.Mvc.FromServices] Services.RadioVoice.RadioHeardInbox inbox) =>
        phones.PcOf(Context.ConnectionId) is { } pc ? inbox.Accept(pc, heard) : NotLinked;

    /// <summary>文字の列車無線（スマホから。送った人は PC の接続）。</summary>
    [HubMethodName(Protocol.PhoneSendText)]
    public async Task<TrainRadioResult> SendText(RadioTextSend send, [Microsoft.AspNetCore.Mvc.FromServices] Services.RadioVoice.RadioTextService text)
    {
        if (phones.PcOf(Context.ConnectionId) is not { } pc) return NotLinked;
        var r = text.Send(pc, send);
        await publisher.PublishAsync();
        return r;
    }

    /// <summary>スマホの聞き専の設定（スマホを受話器にしているあいだは、スマホの設定を使う）。</summary>
    [HubMethodName(Protocol.PhoneSetTextPrefs)]
    public async Task<TrainRadioResult> SetTextPrefs(RadioTextPrefs prefs, [Microsoft.AspNetCore.Mvc.FromServices] TrainRadio radio)
    {
        if (phones.PcOf(Context.ConnectionId) is not { } pc || prefs == null) return NotLinked;
        radio.SetTextPrefs(pc, prefs);
        await publisher.PublishAsync();
        return new TrainRadioResult { Ok = true };
    }

    [HubMethodName(Protocol.PhoneSendAudio)]
    public async Task SendAudio(TrainRadioPacket packet)
    {
        if (packet == null || phones.PcOf(Context.ConnectionId) is not { } pc) return;
        var recipients = trainRadio.Route(pc, packet, out var toMonitors); // 話した人は PC の接続（Route が SenderId を上書きする）
        heardInbox.NoteVoice(pc); // しゃべっている最中に自動の司令が割り込まないように
        recorder.Add(toMonitors, packet.SessionId, packet.SenderId, packet.Opus);
        await publisher.SendAudioAsync(recipients, packet, toMonitors);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (phones.IsPhone(Context.ConnectionId))
        {
            phones.Remove(Context.ConnectionId);
            logger.LogInformation("スマホの受話器を閉じました {ConnectionId}", Context.ConnectionId);
            _ = publisher.PublishAsync(); // PC の無線機を元に戻す
        }

        await base.OnDisconnectedAsync(exception);
    }
}
