using System.Text.RegularExpressions;

namespace Gokko.Common;

/// <summary>司令員（人）が自動運転列車に言ったことの種類（<see cref="RadioDispatcherReading"/>）。</summary>
public enum RadioDispatcherSays
{
    /// <summary>読めない。</summary>
    None,

    /// <summary>指示（運転再開・待機・抑止・防護無線の解除・発報。<see cref="RadioDispatcherReading.Orders"/> に 1 つか 2 つ）。</summary>
    Orders,

    /// <summary>列車の復唱を確かめた（その通り。復唱のあとなら「以上」「よろしくお願いします」「了解」「はい」も）。</summary>
    Confirm,

    /// <summary>もう一度。</summary>
    Again,

    /// <summary>おわり（以上）。復唱を待っていなければ通話を終えるだけ。</summary>
    End,

    /// <summary>了解（復唱を待っていないとき）。</summary>
    Ack,

    /// <summary>呼びかけ（「〇〇列車運転士、こちらは館浜司令です、応答願います」）。列車は名乗り直す。</summary>
    Call,

    /// <summary>何があったかを聞いた（「内容どうぞ」「状況をどうぞ」）。列車は止まったわけ・いまの様子を言う。</summary>
    AskContent
}

/// <summary>読んだ結果。Orders は指示の言い回しの ID（<see cref="RadioPhrases"/>）を、行う順に。</summary>
public sealed record RadioDispatcherReading(RadioDispatcherSays Kind, IReadOnlyList<string> Orders)
{
    private static readonly string[] OrderIds = [RadioPhrases.ProtectOff, RadioPhrases.ProtectOn, RadioPhrases.Hold, RadioPhrases.Wait, RadioPhrases.Resume];

    // 復唱のあとに司令員が言う締め（本番の交信 2026-12-10: 「はい、よろしくお願いします、以上です」がほとんどで、「その通り」はまれ）
    private static readonly string[] ConfirmAfterReadback = ["その通り", "そのとおり", "以上", "おわり", "終わり", "了解", "よろしく", "お願いします", "お願いいたします", "結構です", "合ってます", "あってます", "はいそうです", "それで"];
    private static readonly string[] CallWords = ["応答願", "応答ねが", "応答して", "こちらは館浜司令", "こちら館浜司令", "館浜司令です"];
    // 何があったかを聞く言葉（呼びかけの言葉と一緒でも、こちらを取る）
    private static readonly string[] AskWords = ["内容どうぞ", "内容をどうぞ", "内容を続けて", "内容お願い", "内容を教えて", "用件どうぞ", "用件をどうぞ", "状況どうぞ", "状況をどうぞ",
                                                 "状況を教えて", "状況を知らせ", "状況を報告", "状況を申告", "現在の状況", "状況はどう", "何がありました", "何かありました", "どうしました", "どうされました"];
    private static readonly string[] Yes = ["はい", "はーい", "ええ", "うん"];

    /// <summary>
    /// 聞き取った文（いちばん確からしい文と候補）から読む。afterReadback は、列車が指示を復唱して、確かめを待っているとき。
    /// ・指示が入っていれば指示（「防護無線を解除し、運転を再開してください」は解除と運転再開の 2 つ）
    /// ・「もう一度」→ 言い直し。復唱のあとの「以上」「よろしくお願いします」「了解」「はい」→ 確かめた（本番の司令員の言い方）
    /// ・指示がなく呼びかけの言葉（応答願います・こちら館浜司令です）→ 呼びかけ
    /// </summary>
    public static RadioDispatcherReading Read(RadioHeard heard, bool afterReadback, bool holdAwaiting = false) =>
        Read(new[] { heard.Text }.Concat(heard.Alternatives), afterReadback, heard.Phrase, holdAwaiting);

    /// <summary>
    /// 端末の選んだ言い回し（phrase）が抑止で、文にも「抑止」があるか。
    /// このときは文の読みに従い、指示でないと読んだもの（「抑止しないで」など）を言い回しで抑止に戻さない。
    /// </summary>
    public static bool HoldJudged(RadioHeard heard, string? phrase) =>
        HoldJudged(new[] { heard.Text }.Concat(heard.Alternatives).Select(RadioPhrases.Normalize), phrase);

    private static bool HoldJudged(IEnumerable<string> normalized, string? phrase) =>
        phrase == RadioPhrases.Hold && normalized.Any(t => t.Contains("抑止", StringComparison.Ordinal));

    /// <summary>
    /// 文の候補から読む。phrase は端末が選んだ言い回し（ボタン）。文から読めなければこれを使う。
    /// holdAwaiting は、列車が駅での抑止を復唱して、確かめを待っているとき。
    /// </summary>
    public static RadioDispatcherReading Read(IEnumerable<string?> texts, bool afterReadback, string? phrase = null, bool holdAwaiting = false)
    {
        var list = texts.Select(RadioPhrases.Normalize).Where(t => t.Length > 0).ToList();
        // 駅での抑止の復唱に「はい、抑止でお願いします」と答えたのは確かめ。その場での待機に変えない
        if (holdAwaiting && list.Count > 0 && ConfirmsHold(list[0])) return new(RadioDispatcherSays.Confirm, []);
        // いちばん確からしい文から順に、指示 → もう一度 → 確かめ → 呼びかけ の順で探す（候補のどれかで指示が取れれば指示を取る）
        foreach (var t in list)
            if (OrdersIn(t) is { Count: > 0 } orders) return new(RadioDispatcherSays.Orders, orders);
        if (list.Any(t => t.Contains("もう一度", StringComparison.Ordinal) || t.Contains("もう一回", StringComparison.Ordinal)))
            return new(RadioDispatcherSays.Again, []);
        if (afterReadback && list.Count > 0 && (list.Any(t => ConfirmAfterReadback.Any(w => t.Contains(w, StringComparison.Ordinal))) || list.Any(IsBareYes)))
            return new(RadioDispatcherSays.Confirm, []);
        if (list.Any(t => t.Contains("その通り", StringComparison.Ordinal) || t.Contains("そのとおり", StringComparison.Ordinal)))
            return new(afterReadback ? RadioDispatcherSays.Confirm : RadioDispatcherSays.None, []);
        // 「以上こちらは館浜司令、おわり」は呼びかけではなく終わり
        if (list.Any(t => t.Contains("以上", StringComparison.Ordinal) || t.Contains("おわり", StringComparison.Ordinal))) return new(RadioDispatcherSays.End, []);
        // 何があったかを聞いた: 「内容どうぞ」（「内容」と「どうぞ」が離れていても）・「状況をどうぞ」
        if (list.Any(t => AskWords.Any(w => t.Contains(w, StringComparison.Ordinal)) || (t.Contains("内容", StringComparison.Ordinal) && t.Contains("どうぞ", StringComparison.Ordinal))))
            return new(RadioDispatcherSays.AskContent, []);
        // 呼びかけ: 「応答願います」、館浜の崩れた「こちら〇〇司令です」
        if (list.Any(t => CallWords.Any(w => t.Contains(w, StringComparison.Ordinal))
                          || (t.Contains("こちら", StringComparison.Ordinal) && t.Contains("司令", StringComparison.Ordinal))))
            return new(RadioDispatcherSays.Call, []);
        if (list.Any(t => t.Contains("了解", StringComparison.Ordinal))) return new(RadioDispatcherSays.Ack, []);

        if (HoldJudged(list, phrase)) return new(RadioDispatcherSays.None, []);
        return phrase switch
        {
            null => new(RadioDispatcherSays.None, []),
            RadioPhrases.Confirm => new(RadioDispatcherSays.Confirm, []),
            RadioPhrases.Again => new(RadioDispatcherSays.Again, []),
            RadioPhrases.End => new(afterReadback ? RadioDispatcherSays.Confirm : RadioDispatcherSays.End, []),
            RadioPhrases.Ack => new(afterReadback ? RadioDispatcherSays.Confirm : RadioDispatcherSays.Ack, []),
            _ when OrderIds.Contains(phrase) => new(RadioDispatcherSays.Orders, [phrase]),
            _ => new(RadioDispatcherSays.None, [])
        };
    }

    /// <summary>「はい」だけ（言いよどみを除く）。</summary>
    private static bool IsBareYes(string t) => Yes.Contains(t.Trim('、', '。', 'ー'));

    // ---- 抑止の読み方 ----

    /// <summary>抑止・待機の解除を言う言葉（「抑止を解除」「抑止は一旦解除」「抑止と防護無線を解除」）。</summary>
    private static readonly Regex Release = new(
        "(?:抑止|待機)(?!し|願)、?(?:と防護無線?.{0,1}|(?:(?!防護|[、。]).){0,6}?)(?:解除|解いて|解きます|取り?消|取りやめ|やめて|終了|終わり)", RegexOptions.CultureInvariant);

    /// <summary>解除の言葉のあとにあれば、まだ解除していない（「解除しないで」「解除まで待機」「解除は追って連絡します」「解除したら連絡します」）。</summary>
    private static readonly Regex NotReleased = new("まだ|まで|しない|しません|していない|していません|せず|でき|され|待って|お待ち|待機|追って|連絡|したら|次第|予定", RegexOptions.CultureInvariant);

    /// <summary>再開の打ち消し（「運転を再開しないでください」「運転再開できません」）。</summary>
    private static readonly Regex NotResume = new("再開(?:は|を)?(?:しない|しません|せず|でき|まだ|待)", RegexOptions.CultureInvariant);

    /// <summary>「そのまま運転」など、走り続ける言い方。「そのまま」を待機と読まないようにする。</summary>
    private static readonly Regex KeepRunning = new("そのまま.{0,4}?(?:運転|走行|進行|発車)", RegexOptions.CultureInvariant);

    /// <summary>「抑止解除、運転を再開してください」の解除が崩れたもの（「抑止日以上運転を再開」）。「抑止してください」のような指示の形なら当てない。</summary>
    private static readonly Regex ReleaseMisheard = new("抑止(?!し|願|を?お願|で|と|の|後|あと|中|さ).{0,5}(?=運転を?再開(?!は?(?:せ|しな|しませ|でき|まだ|待)))", RegexOptions.CultureInvariant);

    /// <summary>指示ではない抑止（いまの様子・いきさつ・打ち消し・「抑止解除まで」）。</summary>
    private static readonly Regex NotOrder = new(
        "抑止(?:して(?:い|おり|お)?(?:る|た|ます|まし[たて])|した|しまし[たて]|中|され|[とに]なって|でした|(?:の予定|の必要|の指示|で)?[はを]?(?:せず|しない|しません|しなく|不要|なし|無し|ない|ありません)|[のをが]?解除)", RegexOptions.CultureInvariant);

    /// <summary>抑止の駅を、駅名を言わずに示す言い方。</summary>
    private static readonly Regex NextStation = new("(?:次|つぎ|停車)(?:の停車|に停車する|に止まる|の)?駅", RegexOptions.CultureInvariant);

    /// <summary>駅名と抑止の言葉の間にあれば、その駅は列車の位置か支障の場所で、抑止の駅ではない（「浜園停車中の1284C、抑止してください」「浜園で支障のため抑止」）。</summary>
    private static readonly Regex NotHoldStation = new(
        "中|付近|在線|手前|列車|運転士|こちら|[0-9]{3}|ため|ので|から|影響|関係|事故|異常|支障|発生|発報|動作|遅れ|故障|特発|踏切|火災|地震|停電|倒木|立ち?入|人が|線路", RegexOptions.CultureInvariant);

    /// <summary>駅名と抑止の言葉が、何字離れていてもよいか（「浜園駅に到着しましたら抑止」）。</summary>
    private const int StationReach = 12;

    private static readonly Regex StationThenDe = new("^駅?(?:[0-9]番線?)?(?:で|まで|にて)", RegexOptions.CultureInvariant);
    private static readonly Regex NextStationAfter = new("^.{0,12}(?:次|つぎ)の(?:停車)?駅(?:で|まで|にて)", RegexOptions.CultureInvariant);

    /// <summary>「で」で終わっていても駅ではない言い方。ここにない「〇〇で抑止」は、駅名の聞き違いとみて駅での抑止にする（列車の復唱で確かめられる）。</summary>
    private static readonly string[] NotStationDe =
    [
        "この場で", "ここで", "そこで", "こちらで", "現在地で", "現在位置で", "場所で", "位置で", "地点で", "線路上で", "駅間で", "まで", "ので", "ままで",
        "影響で", "関係で", "都合で", "遅れで", "遅延で", "支障で", "発報で", "動作で", "状態で", "状況で", "理由で", "事情で", "調整で", "確認で", "指示で", "至急で", "急いで", "ぶれーきで", "特発で", "踏切で", "事故で", "故障で", "異常で", "発生で", "火災で", "地震で", "停電で", "強風で", "大雨で", "それで", "司令で", "指令で"
    ];

    /// <summary>文（<see cref="RadioStations.Normalize"/> したもの）の at にある「抑止」が、駅での抑止か。駅を示していなければ false（その場で待機）。</summary>
    private static bool AtStation(string t, int at)
    {
        var before = t[..at];
        var after = at + "抑止".Length;
        if (NextStation.Matches(before).Any(m => !NotHoldStation.IsMatch(before[(m.Index + m.Length)..])) || NextStationAfter.IsMatch(t[after..])) return true;
        foreach (var (_, start, end) in RadioStations.Find(t))
        {
            if (end <= at && at - end <= StationReach && !NotHoldStation.IsMatch(t[end..at])) return true;
            if (start >= after && start - after <= StationReach && StationThenDe.IsMatch(t[end..])) return true; // 「抑止してください、浜園駅で」
        }
        var tail = before.TrimEnd('、', '。', 'ー');
        return tail.EndsWith('駅') || (tail.EndsWith('で') && !NotStationDe.Any(w => tail.EndsWith(w, StringComparison.Ordinal)));
    }

    /// <summary>
    /// 駅での抑止の復唱を確かめたか（「はい、抑止でお願いします」「抑止、よろしくお願いします」）。
    /// 言い直し・その場での指示と、返事の言葉のない「抑止してください」「抑止願います」は含まない。
    /// </summary>
    private static bool ConfirmsHold(string t) =>
        t.Contains("抑止", StringComparison.Ordinal) && OrdersIn(t) is [RadioPhrases.Wait]
        && !new[] { "その場", "待機", "違", "いいえ", "いや", "ではなく", "じゃなく", "すぐ", "直ち", "ただち", "急いで", "至急", "緊急", "ここで", "現在", "訂正", "変更" }.Any(w => t.Contains(w, StringComparison.Ordinal))
        && (t.StartsWith("はい", StringComparison.Ordinal)
            || new[] { "その通り", "そのとおり", "それで", "合ってます", "あってます", "結構です" }.Any(w => t.Contains(w, StringComparison.Ordinal))
            || !(t.Contains("抑止し", StringComparison.Ordinal) || t.Contains("抑止願", StringComparison.Ordinal)));

    private static IEnumerable<int> Positions(string t, string w)
    {
        for (var at = t.IndexOf(w, StringComparison.Ordinal); at >= 0; at = t.IndexOf(w, at + 1, StringComparison.Ordinal))
            yield return at;
    }

    /// <summary>
    /// 文にある指示（行う順）。なければ空。
    /// 「抑止」は、駅を示していれば駅での抑止、示していなければその場で待機（ユーザーが決めた。2026-12-26）。「抑止を解除」は運転再開。
    /// </summary>
    public static List<string> OrdersIn(string t)
    {
        var said = t; // 防護無線の言葉は、抑止の言葉を除く前の文から読む
        var released = Release.Matches(t).Any(m => !NotReleased.IsMatch(t[(m.Index + m.Length)..])) || ReleaseMisheard.IsMatch(t);
        t = NotOrder.Replace(ReleaseMisheard.Replace(Release.Replace(t, "中"), "中"), "中"); // 「中」を残して、前の駅名を次の「抑止」の駅と読まないようにする
        bool Has(string id) => RadioPhrases.For(RadioPhraseTo.Train).First(p => p.Id == id).Sayings.Any(s => t.Contains(RadioPhrases.Normalize(s), StringComparison.Ordinal));
        var protect = said.Contains("防護", StringComparison.Ordinal);
        // 解除・復位（「復位」は崩れやすい: 福井・副調・復帰 など。本番 2026-12-10「防護音声副調してください」）
        var off = Has(RadioPhrases.ProtectOff) || (protect && new[] { "解除", "復位", "止め", "復帰", "復旧", "福", "副", "戻" }.Any(w => said.Contains(w, StringComparison.Ordinal)));
        var resume = released || (Has(RadioPhrases.Resume) && !NotResume.IsMatch(t));
        // 「発報」は聞き取りの語彙になく崩れる。防護（無線）があって、解除・復位・止めるがなければ発報（RadioPhrases.Misheard と同じ）。
        // ただし運転再開と一緒なら、いきさつの説明（「先ほどまで防護無線が発報されていましたが…運転を再開してください」）とみる
        var on = !off && (Has(RadioPhrases.ProtectOn) || (protect && !resume));
        // 「その場で抑止」は、その場で止めておく（待機）。駅での抑止ではない（本番 2026-12-10: 次の駅での抑止を復唱され「違う、その場で抑止」）。
        // 駅を示さない「抑止」も同じ。「で停車」「で止まって」は駅での抑止
        var n = RadioStations.Normalize(t);
        var yokushi = Positions(n, "抑止").ToList();
        var hold = Has(RadioPhrases.Hold) && !t.Contains("その場", StringComparison.Ordinal)
                   && (yokushi.Count == 0 || t.Contains("で停車", StringComparison.Ordinal) || t.Contains("で止まって", StringComparison.Ordinal) || yokushi.Any(at => AtStation(n, at)));
        // 「そのまま」「その場で」は、運転再開・抑止と一緒なら待機ではない（「そのまま運転を再開してください」）
        var stay = Has(RadioPhrases.Wait) && !(KeepRunning.IsMatch(t) && !new[] { "待", "その場" }.Any(w => t.Contains(w, StringComparison.Ordinal)));
        var wait = (stay || yokushi.Count > 0)
                   && !(resume && !t.Contains("待機", StringComparison.Ordinal) && !t.Contains("抑止", StringComparison.Ordinal)) && !hold;

        var list = new List<string>();
        if (off) list.Add(RadioPhrases.ProtectOff);
        if (on) list.Add(RadioPhrases.ProtectOn);
        if (hold) list.Add(RadioPhrases.Hold);
        else if (wait) list.Add(RadioPhrases.Wait);
        if (resume && !hold && !wait && !on) list.Add(RadioPhrases.Resume);
        return list;
    }
}
