namespace Gokko.Common;

/// <summary>自動の司令が人の運転士・車掌に出す指示の種類（復唱を確かめる）。</summary>
public enum RadioOrderKind
{
    /// <summary>運転を再開してください。</summary>
    Resume,

    /// <summary>〇〇駅で抑止してください（駅つき）。</summary>
    Hold,

    /// <summary>踏切の支障がなくなったら知らせてください。</summary>
    WaitClear
}

/// <summary>復唱を比べた結果。</summary>
public enum RadioReadbackResult
{
    /// <summary>合っている（「内容その通り」）。</summary>
    Match,

    /// <summary>別の種類・別の駅がはっきり取れた（「いいえ、〇〇駅で抑止です。どうぞ」）。</summary>
    Wrong,

    /// <summary>読めない（「復唱どうぞ」）。</summary>
    Unknown
}

/// <summary>
/// 人の運転士・車掌の復唱（「運転再開の件了解しました」「浜園駅で抑止、了解」など）を、自動の司令が出した指示と比べる（ユーザーが決めた。2026-12-09）。
/// ・「了解」「承知」「了解しました」「〜の件了解」などの言い方の違いは見ない。指示の種類と駅名だけを見る
/// ・違うとするのは、別の種類か別の駅がはっきり取れたときだけ。取れなければ読めないとする（Vosk の崩れで、正しい復唱を違うと言わないため）
/// ・種類が2つ取れたとき（運転再開と抑止の両方など）も読めないとする
/// ・抑止の駅は、抑止の言葉（抑止・で停車・で止ま）のすぐ前（なければすぐあと）にある駅名を取る。名乗り（「こちら浜園停車中…」）の駅と取り違えないため
/// ・「踏切の支障がなくなったら知らせてください」は、「了解」だけでも合っているとする（列車を動かす指示ではないため）
/// </summary>
public static class RadioReadback
{
    /// <summary>種類ごとの、復唱に入っていればその種類とする言い方（ひらがな・漢字のまま。空白は無視）。</summary>
    private static readonly (RadioOrderKind Kind, string[] Sayings)[] Kinds =
    [
        (RadioOrderKind.Resume, ["運転再開", "再開します", "再開の件", "運転を再開", "再開"]),
        (RadioOrderKind.Hold, ["抑止", "停車して待機", "で停車", "で止ま"]),
        (RadioOrderKind.WaitClear, ["知らせ", "連絡します", "なくなったら", "支障がなくなり"])
    ];

    private static readonly string[] HoldWords = ["抑止", "停車して待機", "で停車", "で止ま"];

    /// <summary>了解の言い方（中身のない復唱を見分けるのに使う）。「妖怪」は PC の聞き取りが「了解」をこう聞くことがあるため（手元の試し 2026-12-09）。</summary>
    private static readonly string[] AckWords = ["了解", "承知", "わかりました", "分かりました", "了承", "妖怪"];

    /// <summary>抑止の駅を、抑止の言葉の何字前（あと）まで探すか。</summary>
    private const int StationReach = 6;

    /// <summary>
    /// 復唱を指示と比べる。station は抑止の駅名（<see cref="RadioStations"/> の表記）。
    /// heardStation は PC の駅名だけに絞った聞き取りで拾った駅（文から駅が取れず、名乗りもないときだけ使う）。
    /// </summary>
    public static RadioReadbackResult Check(RadioOrderKind order, string? station, IEnumerable<string> texts, string? heardStation = null)
    {
        var ts = texts.Select(RadioStations.Normalize).Where(t => t.Length > 0).ToList();
        if (ts.Count == 0) return RadioReadbackResult.Unknown;

        // 候補（いちばん確からしい文 → ほかの候補）のうち、何か読めた最初のものを使う
        foreach (var t in ts)
        {
            var found = KindsIn(t);
            if (found.Count == 0)
            {
                if (order == RadioOrderKind.WaitClear && AckWords.Any(a => t.Contains(a, StringComparison.Ordinal))) return RadioReadbackResult.Match;
                continue;
            }
            if (found.Count > 1) return RadioReadbackResult.Unknown;
            if (found[0] != order) return RadioReadbackResult.Wrong;
            if (order != RadioOrderKind.Hold) return RadioReadbackResult.Match;

            var said = HoldStation(t) ?? (heardStation != null && !t.Contains("こちら", StringComparison.Ordinal) ? heardStation : null);
            if (said == null) return RadioReadbackResult.Unknown;
            return said == station ? RadioReadbackResult.Match : RadioReadbackResult.Wrong;
        }
        return RadioReadbackResult.Unknown;
    }

    /// <summary>文に入っている指示の種類（重ねずに）。</summary>
    public static List<RadioOrderKind> KindsIn(string normalized) =>
        Kinds.Where(k => k.Sayings.Any(s => normalized.Contains(s, StringComparison.Ordinal))).Select(k => k.Kind).ToList();

    /// <summary>抑止の言葉のすぐ前（なければすぐあと）にある駅名。なければ null。</summary>
    public static string? HoldStation(string normalized)
    {
        var holds = HoldWords.SelectMany(w => Positions(normalized, w).Select(at => (Start: at, End: at + w.Length))).ToList();
        if (holds.Count == 0) return null;
        var stations = RadioStations.Find(normalized).ToList();
        if (stations.Count == 0) return null;

        var before = stations
            .SelectMany(s => holds.Where(h => s.End <= h.Start && h.Start - s.End <= StationReach).Select(h => (s.Name, Gap: h.Start - s.End, Len: s.End - s.Start)))
            .OrderBy(x => x.Gap).ThenByDescending(x => x.Len).Select(x => x.Name).FirstOrDefault();
        if (before != null) return before;
        return stations
            .SelectMany(s => holds.Where(h => s.Start >= h.End && s.Start - h.End <= StationReach).Select(h => (s.Name, Gap: s.Start - h.End, Len: s.End - s.Start)))
            .OrderBy(x => x.Gap).ThenByDescending(x => x.Len).Select(x => x.Name).FirstOrDefault();
    }

    private static IEnumerable<int> Positions(string t, string w)
    {
        for (var at = t.IndexOf(w, StringComparison.Ordinal); at >= 0; at = t.IndexOf(w, at + 1, StringComparison.Ordinal))
            yield return at;
    }
}
