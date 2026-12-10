namespace Gokko.Common;

/// <summary>
/// 列車無線の聞き取りの、よくある聞き違いを直す表。言い回し・駅・復唱を読む前に、聞き取った文へ当てる
/// （<see cref="RadioPhrases.Normalize"/>・<see cref="RadioStations.Normalize"/> の中で。記録に残す文はそのまま）。
/// 本番の交信記録（2026-11-29〜12-07）を PC の聞き取り（Vosk の日本語の小さいモデル）にかけ、人の声で何度も出た崩れから選んだ（2026-12-09）。
/// ・ふつうの言葉と取り違えやすいもの（「富士」「藤井」など）は入れていない
/// ・ひらがなだけの言い方は入れない（読み（かな）を比べるときの文にも当たってしまうため）
/// ・上から順に当てる（長い言い方を先に）
/// 「館浜司令」の崩れ（館山市・館もしれなど）は入れていない。司令の名乗りは読まなくてよい（ユーザー 2026-12-09）。
/// </summary>
public static class RadioFixes
{
    public static readonly IReadOnlyList<(string Wrong, string Right)> All =
    [
        // 駅
        ("篠崎", "新野崎"),
        ("館は駅", "館浜駅"),
        ("立て浜", "館浜"),
        ("たて浜", "館浜"),
        ("建浜", "館浜"),
        ("醍醐駅", "大道寺駅"),
        ("フジまで", "藤江まで"),
        ("野原", "江ノ原"),      // 「えー野原」「野原十五番」。上野原 → 上江ノ原 になっても江ノ原として読める

        // 言葉
        ("業界", "了解"),        // 「ああいう業界」「場合業界で」
        ("妖怪", "了解"),
        ("入れ替え", "入換"),
        ("番宣", "番線"),
        ("四万", "四番"),        // 「篠崎四万温泉」「〜者四万塗り替え」（4番入換）
        ("無線が発行", "無線が発報"),
        ("無線を発行", "無線を発報"),
        ("発泡", "発報"),
        ("発砲", "発報"),
        ("八方信号", "発報信号"),
        ("一生なし", "異常なし"),
        ("市場なし", "異常なし"),
        ("神乳", "進入"),
        ("福井し", "復旧し"),
            ("とうぞう", "どうぞ")
    ];

    /// <summary>文に表を当てる（空白を除いたあとの文に）。</summary>
    public static string Apply(string text)
    {
        foreach (var (wrong, right) in All)
            if (text.Contains(wrong, StringComparison.Ordinal)) text = text.Replace(wrong, right, StringComparison.Ordinal);
        return text;
    }
}
