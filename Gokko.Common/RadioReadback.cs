namespace Gokko.Common;

/// <summary>自動の司令が人の運転士・車掌に出す指示の種類（復唱を確かめる）。</summary>
public enum RadioOrderKind
{
    /// <summary>運転を再開してください。</summary>
    Resume,

    /// <summary>〇〇駅で抑止してください（駅つき）。</summary>
    Hold,

    /// <summary>踏切の支障がなくなったら知らせてください。</summary>
    WaitClear,

    /// <summary>支障がなければ復帰扱いをし、報告してください（支障なしの報告のあと。ユーザーが決めた。2026-12-10）。</summary>
    Restore,

    /// <summary>支障をなくして、復帰扱いをしてください（「運転に支障があります」のあと。ユーザーが決めた。2026-12-10）。</summary>
    ClearRestore,

    /// <summary>復帰次第、運転を再開してください（「綱領4項を履行します」のあと。ユーザーが決めた。2026-12-10）。</summary>
    ResumeOnReturn,

    /// <summary>防護無線の発報事由をどうぞ（復唱ではなく事由を待つ。踏切か、それ以外か。ユーザーが決めた。2026-12-10）。</summary>
    ProtectReason,

    /// <summary>安全を確認してください（踏切以外の事由のとき。了解だけでもよい）。</summary>
    CheckSafety,

    /// <summary>防護無線を復位してください（安全を確認できたあと。了解だけでもよく、「復位完了しました」と答えてもよい）。</summary>
    ProtectReset,

    /// <summary>運転を再開してください（防護無線の復位のあと。「了解しました」だけでもよい。ユーザーが決めた。2026-12-10）。</summary>
    ResumeAck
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
/// ・「踏切の支障がなくなったら知らせてください」「支障がなければ復帰扱いをし、報告してください」は、「了解」だけでも合っているとする（列車を動かす指示ではないため）
/// ・駅名が表の言い方で取れなければ、抑止の言葉の前を読み（かな）に直して、出した指示の駅と近いかを見る（<see cref="RadioStations.NearByKana"/>）。
///   近ければ合っているとする。読みで近いだけでは「違う」とは言わない（言い直すのは、表で別の駅がはっきり取れたときだけ）
/// </summary>
public static class RadioReadback
{
    /// <summary>種類ごとの、復唱に入っていればその種類とする言い方（ひらがな・漢字のまま。空白は無視）。</summary>
    private static readonly (RadioOrderKind Kind, string[] Sayings)[] Kinds =
    [
        (RadioOrderKind.Resume, ["運転再開", "再開します", "再開の件", "運転を再開", "再開"]),
        (RadioOrderKind.Hold, ["抑止", "停車して待機", "で停車", "で止ま"]),
        (RadioOrderKind.WaitClear, ["知らせ", "連絡します", "なくなったら", "支障がなくなり"]),
        (RadioOrderKind.Restore, ["復帰扱い", "復帰", "報告します"]),
        (RadioOrderKind.ClearRestore, ["支障をなくし", "なくして"]),
        (RadioOrderKind.ResumeOnReturn, ["復帰次第"]),
        (RadioOrderKind.CheckSafety, ["安全を確認", "安全確認"]),
        (RadioOrderKind.ProtectReset, ["復位します", "復位"])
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
    /// <param name="toKana">漢字まじりの文を読み（かな）に直す（サーバーの辞書）。null なら読みでは比べない。</param>
    public static RadioReadbackResult Check(RadioOrderKind order, string? station, IEnumerable<string> texts, string? heardStation = null, Func<string, string>? toKana = null)
    {
        var ts = texts.Select(RadioStations.Normalize).Where(t => t.Length > 0).ToList();
        if (ts.Count == 0) return RadioReadbackResult.Unknown;
        var noStation = new List<string>(); // 抑止とは読めたが、駅名が表の言い方で取れなかった候補

        // 候補（いちばん確からしい文 → ほかの候補）のうち、何か読めた最初のものを使う
        foreach (var t in ts)
        {
            var found = KindsIn(t);
            if (found.Count == 0)
            {
                if (order is RadioOrderKind.WaitClear or RadioOrderKind.Restore or RadioOrderKind.ClearRestore or RadioOrderKind.ResumeOnReturn or RadioOrderKind.CheckSafety
                    or RadioOrderKind.ProtectReset or RadioOrderKind.ResumeAck
                    && AckWords.Any(a => t.Contains(a, StringComparison.Ordinal))) return RadioReadbackResult.Match;
                continue;
            }
            // 「支障をなくして復帰扱い」は復帰扱い・「復帰次第運転再開」は運転再開の言葉も入る。その指示の言葉があれば合っているとする
            if (order == RadioOrderKind.ClearRestore && found.All(k => k is RadioOrderKind.ClearRestore or RadioOrderKind.Restore)) return RadioReadbackResult.Match;
            if (order == RadioOrderKind.ResumeAck && found.All(k => k == RadioOrderKind.Resume)) return RadioReadbackResult.Match;
            if (order == RadioOrderKind.ResumeOnReturn && found.All(k => k is RadioOrderKind.ResumeOnReturn or RadioOrderKind.Resume or RadioOrderKind.Restore)) return RadioReadbackResult.Match;
            if (found.Count > 1) return RadioReadbackResult.Unknown;
            if (found[0] != order) return RadioReadbackResult.Wrong;
            if (order != RadioOrderKind.Hold) return RadioReadbackResult.Match;

            if (HoldStation(t) is { } said) return said == station ? RadioReadbackResult.Match : RadioReadbackResult.Wrong;
            noStation.Add(t);
        }
        if (noStation.Count == 0) return RadioReadbackResult.Unknown;

        if (heardStation != null && !noStation[0].Contains("こちら", StringComparison.Ordinal))
            return heardStation == station ? RadioReadbackResult.Match : RadioReadbackResult.Wrong;
        if (station != null && toKana != null && noStation.Any(t => KanaHoldStation(t, toKana, station) == station)) return RadioReadbackResult.Match;
        return RadioReadbackResult.Unknown;
    }

    /// <summary>
    /// 抑止の言葉のすぐ前を読み（かな）に直して、いちばん近い駅（expected があれば、その駅を少しゆるく見る）。なければ null。
    /// </summary>
    public static string? KanaHoldStation(string normalized, Func<string, string> toKana, string? expected = null)
    {
        foreach (var w in HoldWords)
            foreach (var at in Positions(normalized, w))
                if (at > 0 && RadioStations.NearByKana(toKana(normalized[..at]), expected) is { } name) return name;
        return null;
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
