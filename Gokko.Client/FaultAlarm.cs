using NAudio.Wave;

namespace Gokko.Client;

/// <summary>
/// 故障の警報音。キーの「ピッ」（KeyBeep）と同じく、波形をその場で作って NAudio で繰り返し鳴らす（音のファイルは使わない）。
/// 防護無線の警報音（SoundPlayer）を止めないよう別に鳴らす。長くても 60 秒で止まる。鳴らせなければ黙って何もしない。
/// </summary>
internal sealed class FaultAlarm : IDisposable
{
    private const int Rate = 44100;
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);
    private static readonly byte[] Pattern = MakePattern();

    private WaveOutEvent? _output;
    private DateTime _startedAt;

    public bool Playing => _output != null;

    /// <summary>鳴らし始める（もう鳴っていれば何もしない）。</summary>
    public void Start()
    {
        if (_output != null) return;
        try
        {
            var output = new WaveOutEvent();
            output.Init(new LoopProvider(Pattern, new WaveFormat(Rate, 16, 1)));
            output.Play();
            _output = output;
            _startedAt = DateTime.UtcNow;
        }
        catch
        {
            // 音の出口がないなど。画面には関係ないので、何もしない
        }
    }

    public void Stop()
    {
        var output = _output;
        _output = null;
        if (output == null) return;
        try { output.Stop(); }
        catch { /* 止まっていれば何もしない */ }
        output.Dispose();
    }

    /// <summary>長く鳴らしすぎていたら止める（毎周期に呼ぶ）。</summary>
    public void Tick()
    {
        if (_output != null && DateTime.UtcNow - _startedAt > Longest) Stop();
    }

    public void Dispose() => Stop();

    /// <summary>ピッ・ピッ・ピッ（高め）と間をあける、1.2秒の繰り返し。</summary>
    private static byte[] MakePattern()
    {
        static byte[] Tone(double hz, double seconds, double volume)
        {
            var n = (int)(Rate * seconds);
            var fade = (int)(Rate * 0.006);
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

        static byte[] Silence(double seconds) => new byte[(int)(Rate * seconds) * 2];
        return new[] { Tone(1500, 0.16, 0.3), Silence(0.07), Tone(1500, 0.16, 0.3), Silence(0.07), Tone(1500, 0.16, 0.3), Silence(0.58) }.SelectMany(p => p).ToArray();
    }

    /// <summary>1周分の音を、止めるまで繰り返す。</summary>
    private sealed class LoopProvider(byte[] data, WaveFormat format) : IWaveProvider
    {
        private int _pos;

        public WaveFormat WaveFormat { get; } = format;

        public int Read(byte[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                buffer[offset + i] = data[_pos];
                if (++_pos >= data.Length) _pos = 0;
            }

            return count;
        }
    }
}
