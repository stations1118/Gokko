namespace Gokko.Common;

/// <summary>
/// 運転士・車掌の列車無線の「確認」。押した時点で受けている発報は、警報音を小さくする。
/// 別の発報を新しく受けたら、元の音量に戻る。
/// </summary>
public sealed class ProtectionAcknowledge
{
    /// <summary>確認したあとの警報音の音量（元の音に掛ける倍率）。</summary>
    public const double QuietGain = 0.2;

    private readonly HashSet<string> _confirmed = new();
    private HashSet<string> _current = new();

    /// <summary>受けている発報があって、全部確認ずみ。</summary>
    public bool Quiet => _current.Count > 0 && _current.IsSubsetOf(_confirmed);

    /// <summary>確認していない発報を受けている。</summary>
    public bool CanConfirm => _current.Count > 0 && !Quiet;

    /// <summary>配信の状態を反映する。keys を配らないサーバーでは、受報している間をまとめて1件として扱う。</summary>
    public void Update(bool receiving, IReadOnlyCollection<string>? keys)
    {
        _current = !receiving ? new() : keys is { Count: > 0 } ? keys.ToHashSet() : new() { "" };
        _confirmed.IntersectWith(_current);
    }

    public void Confirm() => _confirmed.UnionWith(_current);

    /// <summary>16bit PCM の WAV の音量を変えた写し。</summary>
    public static byte[] ScaleWav(byte[] wav, double gain)
    {
        var copy = (byte[])wav.Clone();
        for (var at = 12; at + 8 <= copy.Length;)
        {
            var size = BitConverter.ToInt32(copy, at + 4);
            if (size < 0) break;
            if (copy.AsSpan(at, 4).SequenceEqual("data"u8))
            {
                var end = Math.Min(copy.Length, at + 8 + (long)size);
                for (var i = at + 8; i + 1 < end; i += 2)
                    BitConverter.TryWriteBytes(copy.AsSpan(i, 2), (short)Math.Clamp(BitConverter.ToInt16(copy, i) * gain, short.MinValue, short.MaxValue));
                break;
            }

            at += 8 + size + (size & 1);
        }

        return copy;
    }
}
