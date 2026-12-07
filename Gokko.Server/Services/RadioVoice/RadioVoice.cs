using System.Collections.Concurrent;
using System.Diagnostics;
using Gokko.Common;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>
/// 列車無線に声を流す土台。自動運転列車（と、あとで自動の司令）が、前もって作った声の部品をつないで話す。
/// ・話す人は <see cref="TrainRadio"/> の参加者（自動運転列車は <see cref="TrainRadio.AddVoiceTrain"/> で入れた仮の列車）
/// ・音は人の声と同じ道を通る: 宛先は <see cref="TrainRadio.Route(string, TrainRadioPacket, out bool)"/> が決め、
///   共通通話・一斉通告なら <see cref="RadioRecorder"/> が録り、<see cref="RadioPublisher"/> が届ける
/// ・40ms ごとに1パケットずつ、時間どおりに送る（まとめて送ると、話す人ごとの送りすぎの上限で捨てられる）
/// ・同じ人の声は重ねない（前の文が終わってから次の文）
/// ・声の部品がなければ何もしない（<see cref="Available"/> が false。呼ぶ側は声なしで進める）
/// </summary>
public sealed class RadioVoice(VoiceLibrary library, VoiceComposer composer, TrainRadio radio, RadioRecorder recorder, RadioPublisher publisher,
    ILogger<RadioVoice> logger)
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(TrainRadioFormat.FrameMilliseconds);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _speaking = new();

    public bool Available => library.Available;

    public VoiceLibrary Library => library;

    /// <summary>自動運転列車の運転士の声（列番で決まる）。</summary>
    public VoiceInfo? DriverVoice(string train) => library.DriverFor(train);

    /// <summary>司令の声。</summary>
    public VoiceInfo? DispatcherVoice => library.Dispatcher;

    /// <summary>
    /// 参加者に文を話させる（今入っている通話に流す）。話し終わったら true。
    /// 声にできない文・部品がない・通話に入っていない・途中で通話が終わったときは false（その時点で止める）。
    /// </summary>
    /// <param name="callOf">通話を決める参加者（自動の司令は同時にいくつもの通話にいるので、相手の仮の列車を渡す）。省くと memberId。</param>
    public async Task<bool> SpeakAsync(string memberId, VoiceInfo voice, VoiceSentence sentence, CancellationToken ct = default, string? callOf = null)
    {
        var pcm = composer.Compose(voice, sentence);
        if (pcm == null)
        {
            logger.LogWarning("列車無線の声を作れませんでした（{Voice}: {Keys}）", voice.Name, string.Join(" ", sentence.Pieces.Select(p => p.Key)));
            return false;
        }

        var packets = VoiceComposer.Encode(pcm);
        var gate = _speaking.GetOrAdd(memberId + "|" + (callOf ?? ""), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < packets.Count; i++)
            {
                var due = Frame * i - watch.Elapsed;
                if (due > TimeSpan.Zero) await Task.Delay(due, ct);
                if (radio.CallIdOf(callOf ?? memberId) is not { } callId) return false; // 通話が終わった・切り替わって入っていない
                var packet = new TrainRadioPacket { SessionId = callId, Opus = packets[i] };
                var recipients = radio.Route(memberId, packet, out var toMonitors);
                recorder.Add(toMonitors, packet.SessionId, packet.SenderId, packet.Opus); // 共通通話・一斉通告だけ録る
                await publisher.SendAudioAsync(recipients, packet, toMonitors);
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 参加者が通話に入るのを待つ（呼出に司令が応答するまで）。入ったら通話の番号、時間切れ・呼出が消えたら null。
    /// 呼出は 2 分で消える（<see cref="TrainRadio"/>）。消えたら呼び直すかは呼ぶ側で決める。
    /// </summary>
    public async Task<long?> WaitForCallAsync(string memberId, TimeSpan timeout, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            while (watch.Elapsed < timeout)
            {
                if (radio.CallIdOf(memberId) is { } callId) return callId;
                if (!radio.IsRequesting(memberId)) return null;
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        return null;
    }

    /// <summary>通話が終わるのを待つ（司令員が終話を押すまで）。終わったら true、時間切れなら false。</summary>
    public async Task<bool> WaitForEndAsync(string memberId, TimeSpan timeout, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            while (watch.Elapsed < timeout)
            {
                if (radio.CallIdOf(memberId) == null) return true;
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        return false;
    }
}
