using NMeCab.Specialized;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>
/// 聞き取った文（漢字まじり）を読み（カタカナ）に直す。駅名を、表の言い方に書いていない崩れ（「は マゾ の」「篠崎」など）からも、読みの近さで拾うため。
/// 辞書は NMeCab と IPADIC（LGPL-2.1。DLL のまま使う）。初めて使うときに読み込む（手元で 37 ms・メモリ 4 MB ほど。1 文 10 µs もかからない）。
/// 読み込めなければ、文をそのまま返す（読みでは比べないのと同じ）。
/// </summary>
public sealed class RadioKana(ILogger<RadioKana> logger)
{
    private readonly object _lock = new();
    private MeCabIpaDicTagger? _tagger;
    private bool _failed;

    /// <summary>文を読みに直す。辞書にない言葉は、書いてあるまま残す。</summary>
    public string ToKana(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        lock (_lock)
        {
            if (_tagger == null && !_failed)
            {
                try
                {
                    _tagger = MeCabIpaDicTagger.Create();
                }
                catch (Exception ex)
                {
                    _failed = true;
                    logger.LogWarning(ex, "列車無線の聞き取り: 読みに直す辞書を読み込めませんでした。駅名は表の言い方だけで拾います");
                }
            }
            if (_tagger == null) return text;
            return string.Concat(_tagger.Parse(text).Select(n => n.Reading is { Length: > 0 } r && r != "*" ? r : n.Surface));
        }
    }
}
