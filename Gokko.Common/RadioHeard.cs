namespace Gokko.Common;

/// <summary>
/// 列車無線の聞き取りの結果（端末 → サーバー）。相手が声（自動運転列車・自動の司令）の通話で、自分が話したひとこと分。
/// PC のクライアントは Vosk、スマホのブラウザは Web Speech API で聞き取り、聞き取った文字だけを送る（声は送らない）。
/// 報告ボタンを押したときも同じ形で、Source を button、Phrase をボタンの ID にして送る。
/// </summary>
public sealed class RadioHeard
{
    /// <summary>その声を話した通話の番号。いまの自分の通話でなければ、サーバーは捨てる。</summary>
    public long CallId { get; set; }

    /// <summary>聞き取った文のいちばん確からしいもの（<see cref="MaxText"/> 字まで）。報告ボタンのときは空。</summary>
    public string Text { get; set; } = "";

    /// <summary>ほかの候補（あれば。<see cref="MaxAlternatives"/> 個まで）。</summary>
    public List<string> Alternatives { get; set; } = new();

    /// <summary>端末が言い回しの一覧（<see cref="RadioPhrases"/>）から選べたときの ID。選べないとき（Web Speech API）は null で、サーバーが Text から読む。</summary>
    public string? Phrase { get; set; }

    /// <summary>
    /// 端末が駅名だけに絞った聞き取りで拾った駅名（<see cref="RadioStations"/> の表記。拾えなければ null）。
    /// PC のクライアントだけが送る。サーバーは抑止の駅に、これを文より先に使う。
    /// </summary>
    public string? Station { get; set; }

    /// <summary>確からしさ 0〜1。分からなければ -1。</summary>
    public double Confidence { get; set; } = -1;

    /// <summary>聞き取った道具: <see cref="SourceVosk"/>・<see cref="SourceWebSpeech"/>・<see cref="SourceButton"/>。</summary>
    public string Source { get; set; } = "";

    public const string SourceVosk = "vosk";
    /// <summary>PC のクライアントの Kanaria（サーバーから取ってきたモデル。取り終えるまでは Vosk）。</summary>
    public const string SourceKanaria = "kanaria";
    public const string SourceWebSpeech = "webspeech";
    public const string SourceButton = "button";
    /// <summary>文字の列車無線（ボタンで組んだ文・手打ちの文。<see cref="RadioTextSend"/>）。Text に組んだ文、Phrase に言い回し。</summary>
    public const string SourceText = "text";

    public const int MaxText = 200;
    public const int MaxAlternatives = 5;
}

/// <summary>報告ボタン1つ（端末に出す）。</summary>
public sealed class RadioPhraseButton
{
    /// <summary>言い回しの ID（<see cref="RadioPhrases"/>）。押したら <see cref="RadioHeard.Phrase"/> に入れて送る。</summary>
    public string Id { get; set; } = "";

    /// <summary>ボタンの字。</summary>
    public string Label { get; set; } = "";
}

/// <summary>言い回しを言う向き。</summary>
public enum RadioPhraseTo
{
    /// <summary>司令員（人）→ 自動運転列車。</summary>
    Train,

    /// <summary>運転士・車掌（人）→ 自動の司令。</summary>
    Dispatcher
}

/// <summary>言い回し1つ。Sayings のどれかが聞き取った文に入っていれば、その言い回しとして読む。</summary>
/// <param name="Id">ID（端末とサーバーで同じ）。</param>
/// <param name="Label">表示名（報告ボタン・記録）。</param>
/// <param name="To">言う向き。</param>
/// <param name="Sayings">当たりとする言い方（Vosk に渡す言葉の一覧にもする）。ひらがな・漢字のまま。</param>
public sealed record RadioPhrase(string Id, string Label, RadioPhraseTo To, string[] Sayings);

/// <summary>
/// 聞き取る言い回しの一覧（ユーザーが決めた。2026-12-07）。PC のクライアント（Vosk に渡す）とサーバー（文字を読む）で同じ表を使う。
/// 言い方はあとから足せる。駅名・踏切名・列番は、この表とは別に聞き取りの一覧へ入れる（抑止の駅・呼ばれた列番を読むため）。
/// </summary>
public static class RadioPhrases
{
    // 司令員（人）→ 自動運転列車
    public const string Wait = "wait";
    public const string Resume = "resume";
    public const string Hold = "hold";
    public const string ProtectOff = "protect-off";
    public const string ProtectOn = "protect-on";
    public const string Confirm = "confirm";
    public const string End = "end";

    // 運転士・車掌（人）→ 自動の司令
    public const string ReportStop = "report-stop";
    public const string ReportProtect = "report-protect";
    public const string ReportClear = "report-clear";
    public const string ReportRestored = "report-restored";
    public const string ReportTrouble = "report-trouble";
    public const string ReportKouryou = "report-kouryou";
    public const string ReportOther = "report-other";
    public const string ReportSafe = "report-safe";
    public const string ReportResetDone = "report-reset-done";

    // どちらの向きにもある
    public const string Again = "again";
    public const string Ack = "ack";

    public static readonly IReadOnlyList<RadioPhrase> All =
    [
        new(Wait, "待機", RadioPhraseTo.Train, ["待機", "待って", "そのまま", "その場で"]),
        new(Resume, "運転再開", RadioPhraseTo.Train, ["運転再開", "再開してください", "運転を再開", "再開して", "再開とし"]),
        new(Hold, "抑止", RadioPhraseTo.Train, ["抑止", "で停車", "で止まって"]),
        new(ProtectOff, "防護無線の解除", RadioPhraseTo.Train, ["防護無線を解除", "防護無線の解除", "防護無線解除", "防護解除", "発報を止め", "防護無線を復位", "防護無線の復位"]),
        new(ProtectOn, "防護無線の発報", RadioPhraseTo.Train, ["防護無線を発報", "防護発報"]),
        new(Confirm, "その通り", RadioPhraseTo.Train, ["その通り", "そのとおり", "はいそうです"]),
        new(Again, "もう一度", RadioPhraseTo.Train, ["もう一度", "もう一回"]),
        new(Ack, "了解", RadioPhraseTo.Train, ["了解"]),
        new(End, "おわり", RadioPhraseTo.Train, ["おわり", "終わり", "以上"]),

        new(ReportStop, "停止しました", RadioPhraseTo.Dispatcher, ["停止しました", "止まりました", "特発", "停車しております", "停車しています", "停車しました", "を認め", "で停車"]),
        new(ReportProtect, "防護無線を発報しました", RadioPhraseTo.Dispatcher, ["防護無線を発報"]),
        new(ReportClear, "支障なし", RadioPhraseTo.Dispatcher, ["支障なし", "異常なし", "支障はありません", "支障ありません", "支障がありません", "支障もありません", "支障はない", "支障がなくなりました", "支障なくなりました"]),
        // 復帰扱いの報告は「しました」の形だけ（復唱「復帰扱いをし、報告します」と取り違えないため）
        new(ReportRestored, "復帰扱いしました", RadioPhraseTo.Dispatcher, ["復帰しました", "復帰扱いしました", "復帰扱いをしました", "復帰扱い完了", "復帰扱いを完了", "復帰完了",
            "扱いしました", "扱いをしました"]), // 「復帰」はよく崩れる（キー扱い・ベッキー扱い・日扱い。試運転 2026-12-10）。扱いの過去形だけで受ける
        new(ReportTrouble, "運転に支障があります", RadioPhraseTo.Dispatcher, ["支障があります", "支障がある", "支障あります"]),
        // 綱領4項を履行します: 急用でしばらく離れるときの言い方（ユーザーが決めた。2026-12-10）
        // 踏切以外の発報事由（ホームの無い側のドアを開けた・停止位置を誤った・線路内に動物 など。ユーザーが決めた。2026-12-10）
        new(ReportOther, "踏切以外の事由です", RadioPhraseTo.Dispatcher, ["踏切以外", "その他の事由", "ドアを開け", "扉を開け", "動物", "停止位置を誤", "停止位置を間違"]),
        // 踏切以外の事由のあと: 安全を確認できました →（防護無線を復位してください）→ 復位完了しました（ユーザーが決めた。2026-12-10）
        new(ReportSafe, "安全を確認できました", RadioPhraseTo.Dispatcher, ["安全を確認できました", "安全確認できました", "安全を確認しました", "安全確認しました", "安全を確認できた"]),
        new(ReportResetDone, "復位完了しました", RadioPhraseTo.Dispatcher, ["復位完了", "復位しました", "復位を完了", "復位できました", "復旧しました"]),
        new(ReportKouryou, "綱領4項を履行します", RadioPhraseTo.Dispatcher, ["綱領4項", "綱領四項", "綱領よんこう", "こうりょうよんこう"]),
        new(Ack, "了解", RadioPhraseTo.Dispatcher, ["了解"]),
        new(Again, "もう一度", RadioPhraseTo.Dispatcher, ["もう一度"])
    ];

    /// <summary>その向きの言い回し。</summary>
    public static IEnumerable<RadioPhrase> For(RadioPhraseTo to) => All.Where(p => p.To == to);

    /// <summary>
    /// 聞き取った文から言い回しを読む（入っている言い方のうち、いちばん長いものの言い回し）。読めなければ null。
    /// 空白は無視する（Vosk は言葉の間に空白を入れる）。
    /// 運転士の報告は、ひとつの文に支障なしと復帰扱いしましたが両方あれば復帰扱いを取る。
    /// 運転士の報告は、ひとつの文に停止と支障なしが両方あれば支障なしを取る（「…特発動作を認め停車しております。運転に支障はありません。どうぞ」。
    /// ユーザーの言い方 2026-12-09）。防護無線の発報は停止より先に取る。
    /// </summary>
    public static RadioPhrase? Match(string? text, RadioPhraseTo to)
    {
        var t = Normalize(text);
        if (t.Length == 0) return null;
        // 司令員の「抑止」は、駅を示したか・解除かで指示が変わるので、列車が受ける指示と同じ決まりで読む
        if (to == RadioPhraseTo.Train && t.Contains("抑止", StringComparison.Ordinal))
        {
            var order = RadioDispatcherReading.OrdersIn(t).LastOrDefault();
            return order == null ? null : For(to).First(p => p.Id == order);
        }
        return For(to).SelectMany(p => p.Sayings.Select(s => (Phrase: p, Saying: Normalize(s))))
                   .Where(x => x.Saying.Length > 0 && t.Contains(x.Saying, StringComparison.Ordinal))
                   .OrderByDescending(x => Rank(x.Phrase.Id)).ThenByDescending(x => x.Saying.Length).Select(x => x.Phrase).FirstOrDefault()
               ?? Misheard(t, to);
    }

    private static int Rank(string id) => id switch { ReportResetDone => 9, ReportSafe => 8, ReportOther => 7, ReportKouryou => 6, ReportTrouble => 5, ReportRestored => 4, ReportClear => 3, ReportProtect => 2, ReportStop => 1, _ => 0 };

    /// <summary>
    /// 一覧の言い方が入っていなかったときの、聞き違いを拾う決まり（聞き取りの部品の語彙にない言葉があるため）。
    /// ・「発報」は PC の聞き取り（Vosk の日本語の小さいモデル）の語彙になく、「二十白」「初島」「知らせ」などになる。
    ///   「防護（無線）」があって「解除」がなければ、発報（司令員の指示）・発報しました（運転士の報告）として読む
    /// ・「支障なし」も聞き違えることがある。運転士の報告で「確認しました」があれば、支障なしとして読む
    /// 手元の試し（2026-12-08）で、読めなかったものはこれで拾えた。
    /// </summary>
    private static RadioPhrase? Misheard(string t, RadioPhraseTo to)
    {
        var protect = t.Contains("防護", StringComparison.Ordinal) && !t.Contains("解除", StringComparison.Ordinal);
        var id = to switch
        {
            RadioPhraseTo.Train when protect => ProtectOn,
            RadioPhraseTo.Dispatcher when protect => ReportProtect,
            RadioPhraseTo.Dispatcher when t.Contains("確認しました", StringComparison.Ordinal) => ReportClear,
            _ => null
        };
        return id == null ? null : For(to).FirstOrDefault(p => p.Id == id);
    }

    /// <summary>空白を除き、全角英数を半角にして、よくある聞き違いを直す（<see cref="RadioFixes"/>）。</summary>
    public static string Normalize(string? text) =>
        RadioFixes.Apply(new((text ?? "").Normalize(System.Text.NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)).ToArray()));
}
