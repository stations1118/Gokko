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

    /// <summary>高い音から低い音へ下がって間をあける、約1秒の繰り返し。防護無線の警報音（1500Hz の断続音）と紛れないよう、低めの2音にする。</summary>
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
                var a = 2 * Math.PI * hz * i / Rate;
                var v = (short)((Math.Sin(a) + 0.2 * Math.Sin(2 * a)) / 1.2 * volume * env * short.MaxValue);
                bytes[2 * i] = (byte)v;
                bytes[2 * i + 1] = (byte)(v >> 8);
            }

            return bytes;
        }

        static byte[] Silence(double seconds) => new byte[(int)(Rate * seconds) * 2];
        return new[] { Tone(1000, 0.18, 0.35), Tone(750, 0.30, 0.35), Silence(0.50) }.SelectMany(p => p).ToArray();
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
