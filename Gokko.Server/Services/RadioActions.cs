using Gokko.Common;
using Gokko.Server.Services.RadioVoice;

namespace Gokko.Server.Services;

/// <summary>
/// 列車無線の操作の受け口（PC のクライアント・ブラウザで共通。ユーザーが決めた。2026-12-11）。
/// ・PC（/game の GameHub）とスマホ（/phone の PhoneHub）は、「誰の操作として扱うか」（接続ID）を決めて、ここを呼ぶだけにする
///   スマホは、結んでいる PC の参加の接続ID で呼ぶ（RadioPhones.PcOf）
/// ・操作のあとの状態の配信（<see cref="RadioPublisher.PublishAsync"/>）もここでする
/// ・どちらから来たかで変わるところ（受話器のスマホがあるあいだ PC のマイクを捨てる、など）は、呼ぶ側で決める
/// </summary>
public sealed class RadioActions(TrainRadio radio, RadioPublisher publisher, RadioRecorder recorder, RadioHeardInbox inbox, RadioTextService text)
{
    private async Task<TrainRadioResult> PublishAsync(TrainRadioResult result)
    {
        await publisher.PublishAsync();
        return result;
    }

    // ---- 運転士・車掌 ----
    public Task<TrainRadioResult> RequestCall(string id) => PublishAsync(radio.RequestCall(id));
    public Task<TrainRadioResult> CancelCall(string id) => PublishAsync(radio.CancelRequest(id));
    public Task<TrainRadioResult> RespondBroadcast(string id, long callId) => PublishAsync(radio.RespondBroadcast(id, callId));
    public Task<TrainRadioResult> AcceptOffer(string id, long offerId) => PublishAsync(radio.AcceptOffer(id, offerId));

    // ---- 司令員 ----
    public Task<TrainRadioResult> Answer(string id, long requestId, bool privateCall) => PublishAsync(radio.Answer(id, requestId, privateCall));
    public Task<TrainRadioResult> StartBroadcast(string id, bool dispatchNotice = false) => PublishAsync(radio.StartBroadcast(id, dispatchNotice));
    public Task<TrainRadioResult> CallTrain(string id, string targetId) => PublishAsync(radio.CallTrain(id, targetId));
    public Task<TrainRadioResult> CancelOffer(string id, long offerId) => PublishAsync(radio.CancelOffer(id, offerId));
    public Task<TrainRadioResult> SelectResponder(string id, long callId, string responder) => PublishAsync(radio.ChangeMode(id, callId, true, responder));
    public Task<TrainRadioResult> ChangeMode(string id, long callId, bool privateCall) => PublishAsync(radio.ChangeMode(id, callId, privateCall));

    // ---- どちらも ----
    public Task<TrainRadioResult> End(string id, long callId) => PublishAsync(radio.End(id, callId));

    /// <summary>聞き取りの結果（相手が声の通話で話したひとこと分・報告ボタン）。</summary>
    public TrainRadioResult Heard(string id, RadioHeard heard) => inbox.Accept(id, heard);

    /// <summary>文字の列車無線（ボタンで組んだ文・手打ちの文）。</summary>
    public Task<TrainRadioResult> SendText(string id, RadioTextSend send) => PublishAsync(text.Send(id, send));

    /// <summary>文字の列車無線の設定（聞き専・声）。</summary>
    public Task<TrainRadioResult> SetTextPrefs(string id, RadioTextPrefs? prefs)
    {
        if (prefs == null) return Task.FromResult(new TrainRadioResult { Message = "中身がありません" });
        radio.SetTextPrefs(id, prefs);
        return PublishAsync(new TrainRadioResult { Ok = true });
    }

    /// <summary>音声を中継する（話した人は <paramref name="id"/>。共通通話・一斉通告は録る）。</summary>
    public async Task SendAudio(string id, TrainRadioPacket packet)
    {
        var recipients = radio.Route(id, packet, out var toMonitors); // Route が SenderId を上書きする
        inbox.NoteVoice(id); // しゃべっている最中に自動の司令が割り込まないように
        recorder.Add(toMonitors, packet.SessionId, packet.SenderId, packet.Opus);
        await publisher.SendAudioAsync(recipients, packet, toMonitors);
    }
}
