using NAudio.Wave;

namespace Gokko.Client;

/// <summary>
/// モニターのキーを押したときの「ピッ」（短い電子音）。音はその場で作る（ファイルは使わない）。
/// 防護無線の警報音（SoundPlayer）を止めないよう、NAudio で鳴らす。鳴らせなければ黙って何もしない。
/// </summary>
internal static class KeyBeep
{
    private const int Rate = 44100;
    private static readonly WaveFormat Format = new(Rate, 16, 1);
    private static readonly byte[] Tone = MakeTone(2000, 0.06, 0.25);
    private static readonly Dictionary<byte[], DateTime> LastPlayed = new(ReferenceEqualityComparer.Instance);

    /// <summary>周波数・長さ（秒）・大きさ（0〜1）の短い音。はじめと終わりを少し丸めて、プツッという音を消す。</summary>
    private static byte[] MakeTone(double hz, double seconds, double volume)
    {
        var n = (int)(Rate * seconds);
        var fade = (int)(Rate * 0.004);
        var bytes = new byte[n * 2];
        for (var i = 0; i < n; i++)
        {
            var env = Math.Min(1.0, Math.Min(i, n - 1 - i) / (double)fade);
            var v = (short)(Math.Sin(2 * Math.PI * hz * i / Rate) * volume * env * short.MaxValue);
            bytes[2 * i] = (byte)v;
            bytes[2 * i + 1] = (byte)(v >> 8);
        }

        return bytes;
    }

    // お知らせの音（Windows のシステムの音の代わり）。SystemSounds（MessageBeep）は SoundPlayer と同じ PlaySound の系統で鳴るため、
    // 防護無線の警報音（SoundPlayer のループ）を止めることがある。キーの「ピッ」と同じく NAudio で鳴らす
    private static readonly byte[] NoticeTone = Join(MakeTone(1320, 0.08, 0.25), Silence(0.05), MakeTone(1320, 0.08, 0.25));
    private static readonly byte[] WarnTone = Join(MakeTone(880, 0.12, 0.3), Silence(0.04), MakeTone(660, 0.16, 0.3));
    private static readonly byte[] ErrorTone = MakeTone(440, 0.25, 0.3);

    private static byte[] Silence(double seconds) => new byte[(int)(Rate * seconds) * 2];

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>キーの「ピッ」。</summary>
    public static void Play() => Play(Tone, 40);

    /// <summary>届いた知らせ（SystemSounds.Asterisk の代わり）。</summary>
    public static void Notice() => Play(NoticeTone, 300);

    /// <summary>注意（SystemSounds.Exclamation の代わり）。</summary>
    public static void Warn() => Play(WarnTone, 300);

    /// <summary>できなかった（SystemSounds.Beep の代わり）。</summary>
    public static void Error() => Play(ErrorTone, 300);

    private static void Play(byte[] tone, int minGapMs)
    {
        var now = DateTime.UtcNow;
        lock (LastPlayed)
        {
            // 続けて鳴らしても、同じ音が重なりすぎないように
            if (LastPlayed.TryGetValue(tone, out var last) && (now - last).TotalMilliseconds < minGapMs) return;
            LastPlayed[tone] = now;
        }

        WaveOutEvent? output = null;
        try
        {
            output = new WaveOutEvent();
            output.Init(new RawSourceWaveStream(new MemoryStream(tone, false), Format));
            var playing = output;
            output.PlaybackStopped += (_, _) => playing.Dispose();
            output.Play();
        }
        catch
        {
            output?.Dispose();
            // 音の出口がないなど。キーの動きには関係ないので、何もしない
        }
    }
}
