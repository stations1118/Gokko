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
    private static DateTime _last = DateTime.MinValue;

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

    public static void Play()
    {
        var now = DateTime.UtcNow;
        if ((now - _last).TotalMilliseconds < 40) return; // 続けて押しても、音が重なりすぎないように
        _last = now;
        try
        {
            var output = new WaveOutEvent();
            output.Init(new RawSourceWaveStream(new MemoryStream(Tone, false), Format));
            output.PlaybackStopped += (_, _) => output.Dispose();
            output.Play();
        }
        catch
        {
            // 音の出口がないなど。キーの動きには関係ないので、何もしない
        }
    }
}
