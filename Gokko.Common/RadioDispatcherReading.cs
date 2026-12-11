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
    public static RadioDispatcherReading Read(RadioHeard heard, bool afterReadback) =>
        Read(new[] { heard.Text }.Concat(heard.Alternatives), afterReadback, heard.Phrase);

    /// <summary>文の候補から読む。phrase は端末が選んだ言い回し（ボタン）。文から読めなければこれを使う。</summary>
    public static RadioDispatcherReading Read(IEnumerable<string?> texts, bool afterReadback, string? phrase = null)
    {
        var list = texts.Select(RadioPhrases.Normalize).Where(t => t.Length > 0).ToList();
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

    /// <summary>文にある指示（行う順）。なければ空。</summary>
    public static List<string> OrdersIn(string t)
    {
        bool Has(string id) => RadioPhrases.For(RadioPhraseTo.Train).First(p => p.Id == id).Sayings.Any(s => t.Contains(RadioPhrases.Normalize(s), StringComparison.Ordinal));
        var protect = t.Contains("防護", StringComparison.Ordinal);
        // 解除・復位（「復位」は崩れやすい: 福井・副調・復帰 など。本番 2026-12-10「防護音声副調してください」）
        var off = Has(RadioPhrases.ProtectOff) || (protect && new[] { "解除", "復位", "止め", "復帰", "復旧", "福", "副", "戻" }.Any(w => t.Contains(w, StringComparison.Ordinal)));
        var resume = Has(RadioPhrases.Resume);
        // 「発報」は聞き取りの語彙になく崩れる。防護（無線）があって、解除・復位・止めるがなければ発報（RadioPhrases.Misheard と同じ）。
        // ただし運転再開と一緒なら、いきさつの説明（「先ほどまで防護無線が発報されていましたが…運転を再開してください」）とみる
        var on = !off && (Has(RadioPhrases.ProtectOn) || (protect && !resume));
        // 「その場で抑止」は、その場で止めておく（待機）。駅での抑止ではない（本番 2026-12-10: 次の駅での抑止を復唱され「違う、その場で抑止」）
        var hold = Has(RadioPhrases.Hold) && !t.Contains("その場", StringComparison.Ordinal);
        // 「そのまま」「その場で」は、運転再開・抑止と一緒なら待機ではない（「そのまま運転を再開してください」）
        var wait = (Has(RadioPhrases.Wait) || (t.Contains("その場", StringComparison.Ordinal) && t.Contains("抑止", StringComparison.Ordinal)))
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
