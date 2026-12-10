using Concentus;
using Concentus.Enums;
using Gokko.Common;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>
/// 声の文（<see cref="VoiceSentence"/>）を、部品をつないだ音にして、列車無線の Opus のパケット（40ms ずつ）にする。
/// ・部品は PCM に戻してから、決めた間（0.02 秒など）を正確に入れてつなぎ、もう一度 Opus にする
///   （Opus のままつなぐと、間が 40ms 刻みになってしまうため）
/// ・頭と終わりに少し無音を入れる（受けた側の再生の出だし・終わりで声が切れないように）
/// </summary>
public sealed class VoiceComposer(VoiceLibrary library)
{
    private const int Rate = TrainRadioFormat.SampleRate;
    private const double Lead = 0.15, Tail = 0.2;

    /// <summary>文をつないだ音（16kHz・PCM16）。作れない部品があれば null。</summary>
    public short[]? Compose(VoiceInfo voice, VoiceSentence sentence)
    {
        if (!sentence.Ok || sentence.Pieces.Count == 0) return null;
        var clips = new List<(short[] Pcm, double Gap)>();
        foreach (var (key, gap) in sentence.Pieces)
        {
            var clip = library.Clip(voice, key);
            if (clip == null) return null;
            clips.Add((clip, gap));
        }

        var total = Samples(Lead) + Samples(Tail);
        for (var i = 0; i < clips.Count; i++)
            total += clips[i].Pcm.Length + (i < clips.Count - 1 ? Samples(clips[i].Gap) : 0);

        var pcm = new short[total];
        var pos = Samples(Lead);
        for (var i = 0; i < clips.Count; i++)
        {
            clips[i].Pcm.CopyTo(pcm, pos);
            pos += clips[i].Pcm.Length;
            if (i < clips.Count - 1) pos += Samples(clips[i].Gap);
        }
        return pcm;
    }

    private static int Samples(double seconds) => (int)Math.Round(seconds * Rate);

    /// <summary>音を列車無線の Opus のパケット（40ms ずつ。クライアントと同じ設定）にする。</summary>
    public static List<byte[]> Encode(short[] pcm)
    {
        var encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        encoder.Bitrate = TrainRadioFormat.Bitrate;
        encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
        var frame = TrainRadioFormat.FrameSamples;
        var frames = (pcm.Length + frame - 1) / frame;
        var padded = new short[frames * frame];
        pcm.CopyTo(padded, 0);
        var buffer = new byte[TrainRadioFormat.MaxPacketBytes];
        var packets = new List<byte[]>(frames);
        for (var i = 0; i < frames; i++)
        {
            var n = encoder.Encode(padded.AsSpan(i * frame, frame), frame, buffer, buffer.Length);
            packets.Add(buffer.AsSpan(0, n).ToArray());
        }
        return packets;
    }
}
