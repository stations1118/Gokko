using Gokko.Common;
using Gokko.Server.Services;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Hubs;

/// <summary>
/// スマホの列車無線の接続口（/phone。radio.html からブラウザの SignalR・JSON で）。
/// 社員番号とパスワードでログインした合い札で参加し、同じ社員番号で PC から参加している本人の受話器になる。
/// 呼出・取消・終了・音声は、結んでいる PC の接続が行ったものとして扱う（操作の中身は PC と共通の RadioActions）。
/// </summary>
public sealed class PhoneHub(RadioPhones phones, RadioActions actions, RadioPublisher publisher, CrewRoster crew, ILogger<PhoneHub> logger) : Hub
{
    private static readonly TrainRadioResult NotLinked = new() { Message = "PC のクライアントで参加していません" };

    [HubMethodName(Protocol.PhoneJoin)]
    public Task<PhoneJoinResult> Join(string? token) => JoinAsync(token, textOnly: false);

    /// <summary>文字だけで参加する（マイク・音は使わない。PC のマイクと音はそのまま。受話器とは入れ替わらない）。</summary>
    [HubMethodName(Protocol.PhoneJoinText)]
    public Task<PhoneJoinResult> JoinText(string? token) => JoinAsync(token, textOnly: true);

    private async Task<PhoneJoinResult> JoinAsync(string? token, bool textOnly)
    {
        if (crew.InfoOf(crew.UserOfToken(token)) is not { } me)
            return new PhoneJoinResult { Message = "ログインが切れました。社員番号とパスワードでログインし直してください" };
        var old = phones.Add(Context.ConnectionId, me.Id, textOnly);
        logger.LogInformation("スマホの{Kind} {ConnectionId} ID:{CrewId}{Old}", textOnly ? "文字の列車無線" : "受話器", Context.ConnectionId, me.Id, old != null ? "（前のスマホと入れ替え）" : "");
        await publisher.PublishAsync(); // PC の無線機に「スマホ」と出す。スマホにも今の状態を送る
        return new PhoneJoinResult { Ok = true, CrewId = me.Id, Name = me.Name };
    }

    // 操作は RadioActions（PC の GameHub と共通）。ここは結んでいる PC の参加の接続ID を探して渡すだけ
    private Task<TrainRadioResult> AsPcAsync(Func<string, Task<TrainRadioResult>> action) =>
        phones.PcOf(Context.ConnectionId) is { } pc ? action(pc) : Task.FromResult(NotLinked);

    private bool TextOnly => phones.IsTextOnly(Context.ConnectionId);

    [HubMethodName(Protocol.PhoneRequestCall)]
    public Task<TrainRadioResult> RequestCall() => AsPcAsync(actions.RequestCall);

    [HubMethodName(Protocol.PhoneCancelCall)]
    public Task<TrainRadioResult> CancelCall() => AsPcAsync(actions.CancelCall);

    [HubMethodName(Protocol.PhoneEndCall)]
    public Task<TrainRadioResult> EndCall(long callId) => AsPcAsync(pc => actions.End(pc, callId));

    [HubMethodName(Protocol.PhoneRespondBroadcast)]
    public Task<TrainRadioResult> RespondBroadcast(long callId) => AsPcAsync(pc => actions.RespondBroadcast(pc, callId));

    /// <summary>聞き取りの結果（スマホのブラウザの Web Speech API・報告ボタン）。話した人は PC の接続。
    /// 文字だけのスマホは報告ボタンだけ（声の聞き取りは PC がする）。</summary>
    [HubMethodName(Protocol.PhoneSendHeard)]
    public TrainRadioResult SendHeard(RadioHeard heard)
    {
        if (phones.PcOf(Context.ConnectionId) is not { } pc) return NotLinked;
        if (TextOnly && heard?.Source != RadioHeard.SourceButton) return new TrainRadioResult { Message = "文字だけのときは、報告ボタンだけ送れます" };
        return actions.Heard(pc, heard!);
    }

    /// <summary>文字の列車無線（スマホから。送った人は PC の接続）。</summary>
    [HubMethodName(Protocol.PhoneSendText)]
    public Task<TrainRadioResult> SendText(RadioTextSend send) => AsPcAsync(pc => actions.SendText(pc, send));

    /// <summary>スマホの聞き専の設定（スマホを受話器にしているあいだは、スマホの設定を使う。文字だけのときは PC の設定のまま）。</summary>
    [HubMethodName(Protocol.PhoneSetTextPrefs)]
    public Task<TrainRadioResult> SetTextPrefs(RadioTextPrefs prefs) =>
        TextOnly ? Task.FromResult(new TrainRadioResult { Message = "文字だけのときは、PC の設定を使います" }) : AsPcAsync(pc => actions.SetTextPrefs(pc, prefs));

    [HubMethodName(Protocol.PhoneSendAudio)]
    public async Task SendAudio(TrainRadioPacket packet)
    {
        if (packet == null || TextOnly || phones.PcOf(Context.ConnectionId) is not { } pc) return;
        await actions.SendAudio(pc, packet); // 話した人は PC の接続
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
