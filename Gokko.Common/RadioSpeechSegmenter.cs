namespace Gokko.Common;

/// <summary>
/// 列車無線の声を、ひとことずつに区切る（聞き取りの Kanaria は区切った声を1回ずつ読む。Vosk のように自分で息つぎを見つけない）。
/// ・音の大きさ（40ms ごとの RMS）を、直近 3 秒でいちばん静かだった所（＝雑音の高さ）と比べ、それより十分大きければ声とみる。
///   雑音の高さに合わせるので、送話が開きっぱなし（ノイズゲートが閉じない）でも、息つぎで区切れる（本番 2026-12-10）
/// ・声のあと <see cref="PauseMs"/> 黙ったら、そこまでを1回分とする。声が短すぎるもの（咳・物音）は捨てる
/// ・長く続いたら <see cref="MaxMs"/> で切る（読む時間とメモリを抑える）
/// ・声の始まりを落とさないよう、声とみる前の音も少し付けて渡す
/// </summary>
public sealed class RadioSpeechSegmenter
{
    public const int Rate = 16000;
    public const int PauseMs = 700;
    public const int MaxMs = 20_000;
    private const int MinSpeechMs = 300;
    private const int PreRollMs = 600;
    private const int TailMs = 300;
    private const int WindowFrames = 75;    // 40ms × 75 = 3 秒
    private const double Ratio = 3.0;       // 雑音の高さの何倍から声とみるか
    private const double AbsoluteMin = 150; // これより小さい音は声とみない（16bit の値。約 -47dBFS）

    private readonly List<short> _buffer = new();
    private readonly Queue<double> _levels = new();
    private bool _inSpeech;
    private int _speech;  // 声とみた長さ（サンプル）
    private int _silence; // 声のあと黙っている長さ（サンプル）

    /// <summary>40ms ほどの声を足す。区切れたら、その声を返す（なければ空）。</summary>
    public IReadOnlyList<short[]> Push(short[] frame)
    {
        if (frame.Length == 0) return [];
        double sum = 0;
        foreach (var s in frame) sum += (double)s * s;
        var rms = Math.Sqrt(sum / frame.Length);
        _levels.Enqueue(rms);
        while (_levels.Count > WindowFrames) _levels.Dequeue();
        var floor = _levels.Min();
        var voiced = rms > Math.Max(floor * Ratio, AbsoluteMin);

        _buffer.AddRange(frame);
        var done = new List<short[]>();
        if (voiced)
        {
            _inSpeech = true;
            _speech += frame.Length;
            _silence = 0;
        }
        else if (_inSpeech)
        {
            _silence += frame.Length;
            if (_silence >= Samples(PauseMs))
            {
                if (_speech >= Samples(MinSpeechMs)) done.Add(Take(_buffer.Count - _silence + Samples(TailMs)));
                Reset();
            }
        }
        else
        {
            // まだ声がない: 前の少しだけ残す（雑音の高さがまだ分からない初めの 1 秒は、声の始まりかもしれないので全部残す）
            var over = _levels.Count < WindowFrames / 3 ? 0 : _buffer.Count - Samples(PreRollMs);
            if (over > 0) _buffer.RemoveRange(0, over);
        }

        if (_buffer.Count >= Samples(MaxMs))
        {
            if (_speech >= Samples(MinSpeechMs)) done.Add(Take(_buffer.Count));
            Reset();
        }
        return done;
    }

    /// <summary>ひとことが終わった（ゲートが閉じた・通話が終わった）。残りに声があれば返す。</summary>
    public short[]? Flush()
    {
        var result = _inSpeech && _speech >= Samples(MinSpeechMs) / 2 ? Take(_buffer.Count - Math.Max(0, _silence - Samples(TailMs))) : null;
        Reset();
        return result;
    }

    /// <summary>声とみたものがまだない（区切りの途中ではない）。</summary>
    public bool Idle => !_inSpeech;

    private short[] Take(int count)
    {
        count = Math.Clamp(count, 0, _buffer.Count);
        var result = _buffer.GetRange(0, count).ToArray();
        return result;
    }

    private void Reset()
    {
        _buffer.Clear();
        _inSpeech = false;
        _speech = 0;
        _silence = 0;
    }

    private static int Samples(int ms) => Rate / 1000 * ms;
}
