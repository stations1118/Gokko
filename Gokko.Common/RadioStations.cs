using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Gokko.Common;

/// <summary>駅1つの聞き取り方。</summary>
/// <param name="Name">駅名（路線データの表記）。</param>
/// <param name="Kana">読み（ひらがな）。</param>
/// <param name="Spellings">駅名だけに絞った聞き取り（PC の Vosk）で使う、モデルが知っている言葉の並び（空白で区切る）。</param>
/// <param name="Misheard">ふつうの聞き取りで駅名がこう聞こえる、という言い方（スマホ・PC のどちらでも使う）。</param>
public sealed record RadioStation(string Name, string Kana, string[] Spellings, string[] Misheard);

/// <summary>
/// 列車無線で、司令員が声で言った抑止の駅を拾うための表。
/// 聞き取りの部品（Vosk の日本語の小さいモデル・スマホの Web Speech API）は館浜電鉄の駅名を知らず、言葉を足すこともできない。そこで2通りで拾う。
/// ・PC: 駅名をモデルが知っている言葉の並び（<see cref="RadioStation.Spellings"/>）で教え、駅名だけに絞った聞き取りを並べてかける。
///   出てきた言葉を読み（かな）に直し、駅の読みと1字違いまでなら、その駅とする（<see cref="FromGrammar"/>）
/// ・どちらも: ふつうの聞き取りの文に、駅名か、こう聞こえるという言い方（<see cref="RadioStation.Misheard"/>）が入っていれば、その駅とする（<see cref="FromText"/>）
/// 言い方は、VOICEVOX の 12 人の声で「〇〇で停車して待機してください」などを話させ、Vosk で聞き取った結果から選んだ（2026-12-08）。
/// ふつうの言葉と取り違えやすいもの（「富士」「建物」など）は入れていない。
/// </summary>
public static class RadioStations
{
    public static readonly IReadOnlyList<RadioStation> All =
    [
        new("三郷", "さんごう", ["三郷", "三 号", "産後"], ["三郷", "産後", "山号", "さんごう"]),
        new("赤山町", "あかやまちょう", ["赤山 町"], ["赤山町", "和歌山町", "赤城山町", "赤山中", "赤い山町", "赤山長", "若山町", "あかやまちょう"]),
        new("西赤山", "にしあかやま", ["西 赤山"], ["西赤山", "西やかや", "西やか山", "西赤や", "西和歌山", "にし和歌山", "日和歌山", "西家や", "西や家や", "日誌やかや", "にしあかやま"]),
        new("奥峯口", "おくみねぐち", ["奥 峯 口", "奥 峰 口"], ["奥峯口", "奥峰口", "を組みね口", "組ね口", "組みね口", "奥宮口", "を汲みね口", "をこみね口", "小峰口", "奥三女口", "女将女口", "おくみねぐち"]),
        new("日野森", "ひのもり", ["日野 森", "日 の 森"], ["日野森", "日の森", "火の森", "昨日森", "生の森", "日の杜", "雛森", "日のも利益", "木の森", "ひのもり"]),
        new("高見沢", "たかみざわ", ["高見沢"], ["高見沢", "高み沢", "たかみざわ"]),
        new("水越", "みずこし", ["水越"], ["水越", "三越", "水子市", "瑞穂市", "みずこし"]),
        new("藤江", "ふじえ", ["藤江"], ["藤江", "不二家", "藤枝", "ふじえ"]),
        new("大道寺", "だいどうじ", ["大道 寺"], ["大道寺", "台同時", "だいどうじ"]),
        new("江ノ原", "えのはら", ["江 ノ 原", "え 野原", "江 の 原"], ["江ノ原", "江の原", "上野原", "えー野原", "え野原", "井ノ原", "えーの原", "上の原", "への原", "へ野原", "えのはら"]),
        new("江ノ原信号場", "えのはらしんごうじょう", ["江 ノ 原 信号場", "え 野原 信号場"],
            ["江ノ原信号場", "上野原信号場", "えー野原信号場", "野原信号場", "え野原信号場", "井ノ原信号場", "上野原信号所", "上野原信号上", "えー野原信号上", "原信号場", "原信号所", "原信号上", "えのはらしんごうじょう"]),
        new("新野崎", "しんのざき", ["新 野崎", "新野 崎"], ["新野崎", "篠崎", "心の先", "心の咲き", "心の崎", "親の先", "親の崎", "親の咲き", "線の滝", "しんのざき"]),
        new("新井川", "あらいがわ", ["新井 川"], ["新井川", "新井側", "荒井側", "洗い釜", "新居川", "新居側", "荒井川", "洗い川", "洗い側", "ライン川", "あらいがわ"]),
        new("羽衣橋", "はごろもばし", ["羽衣 橋"], ["羽衣橋", "羽衣", "羽幌も", "はごろも"]),
        new("浜園", "はまぞの", ["浜 園"], ["浜園", "花園", "はま園", "濱園", "浜ぞの", "花ぞの", "浜その", "華園", "幅その", "はまぞの"]),
        new("津崎", "つざき", ["津崎"], ["津崎", "洲崎", "十崎", "つざき"]),
        new("虹ケ浜", "にじがはま", ["虹 ケ 浜", "虹 が 浜"], ["虹ケ浜", "虹ヶ浜", "虹が浜", "虹がは", "二次が浜", "日が浜", "二次がは", "二次側", "にじがはま"]),
        new("海岸公園", "かいがんこうえん", ["海岸 公園"], ["海岸公園", "かいがんこうえん"]),
        new("河原崎", "かわらざき", ["河原 崎"], ["河原崎", "川原崎", "瓦崎", "瓦咲き", "瓦先", "河崎", "川崎", "かわさき", "川原咲き", "河原咲き", "変わらずは", "かわらざき"]),
        new("駒野", "こまの", ["駒野"], ["駒野", "こまの", "駒の"]),
        new("館浜", "たてはま", ["館 浜", "たて はま", "たて 浜"], ["館浜", "館はま", "館山", "たてはま"])
    ];

    /// <summary>
    /// 司令の名乗り（「こちら館浜司令」「以上、館浜司令、おわり」）。駅の館浜と取り違えないよう、拾う前に除く。
    /// 館浜の聞こえ方 ＋ 司令の聞こえ方（指令・司・市など）か、こちら・以上 ＋ 館浜の聞こえ方。
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex DispatcherName = new(
        "(?:こちら|以上)?(?:館浜|館はま|館は|館山|たてはま|たて)(?:司令|指令|司|指|市|し)|(?:こちら|以上)(?:館浜|館はま|館は|館山|たてはま|たて)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>絞った聞き取りに足す司令の名乗りの言葉。司令・指令の直前と、こちら・以上の直後の言葉（「館浜」）は駅として拾わない。</summary>
    private static readonly string[] DispatcherWords = ["司令", "指令", "こちら", "以上", "駅", "で"]; // 駅・で は駅名のあとに続く言葉（駅名の音を食われないように）

    /// <summary>絞った聞き取りで使う言葉の読み。</summary>
    private static readonly Dictionary<string, string> WordKana = new()
    {
        ["三郷"] = "さんごう", ["三"] = "さん", ["号"] = "ごう", ["産後"] = "さんご", ["赤山"] = "あかやま", ["町"] = "ちょう", ["西"] = "にし",
        ["奥"] = "おく", ["峯"] = "みね", ["峰"] = "みね", ["口"] = "ぐち", ["日野"] = "ひの", ["日"] = "ひ", ["の"] = "の", ["森"] = "もり",
        ["高見沢"] = "たかみざわ", ["水越"] = "みずこし", ["藤江"] = "ふじえ", ["大道"] = "だいどう", ["寺"] = "じ", ["江"] = "え", ["ノ"] = "の",
        ["原"] = "はら", ["え"] = "え", ["野原"] = "のはら", ["信号場"] = "しんごうじょう", ["新"] = "しん", ["野崎"] = "のざき", ["新野"] = "しんの",
        ["崎"] = "ざき", ["新井"] = "あらい", ["川"] = "がわ", ["羽衣"] = "はごろも", ["橋"] = "ばし", ["浜"] = "はま", ["園"] = "ぞの",
        ["津崎"] = "つざき", ["虹"] = "にじ", ["ケ"] = "が", ["が"] = "が", ["海岸"] = "かいがん", ["公園"] = "こうえん", ["河原"] = "かわら",
        ["駒野"] = "こまの", ["館"] = "たて", ["たて"] = "たて", ["はま"] = "はま"
    };

    /// <summary>駅名だけに絞った聞き取り（Vosk の grammar）に渡す JSON。文字は UTF-8 のまま（\u で書かない。Vosk は \u を読まない）。</summary>
    public static string Grammar() =>
        JsonSerializer.Serialize(All.SelectMany(s => s.Spellings).Distinct().Concat(DispatcherWords).Append("[unk]").ToArray(),
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>
    /// 駅名だけに絞った聞き取りの結果（空白で区切った言葉。分からない所は [unk]）から駅を拾う。拾えなければ null。
    /// つながった言葉を読みに直し、駅の読みと比べる（4字以上の駅は1字違いまで）。いちばん近い駅、同じなら長い駅。
    /// </summary>
    public static string? FromGrammar(string? text)
    {
        var runs = new List<string>();
        var run = new StringBuilder();
        var lastRunAt = -9;    // 最後に足した言葉のつながりが終わった位置
        var skipUntil = -1;    // こちら・以上のすぐあと（この位置まで）のつながりは捨てる
        var words = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Append("[unk]").ToArray();
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];
            if (word is "司令" or "指令")
            {
                // 「館浜司令」の館浜は駅ではない（間に分からない言葉が1つ入っても）
                run.Clear();
                if (lastRunAt >= i - 2 && runs.Count > 0) runs.RemoveAt(runs.Count - 1);
                continue;
            }
            if (word is "こちら" or "以上") { run.Clear(); skipUntil = i + 3; continue; }
            if (WordKana.TryGetValue(word, out var kana)) { run.Append(kana); continue; }
            if (run.Length > 0 && i - 1 > skipUntil) { runs.Add(Sound(run.ToString())); lastRunAt = i; }
            else if (run.Length > 0) lastRunAt = -9; // 名乗りの館浜として捨てた
            run.Clear();
        }

        var found = All.Select(s => (Station: s, Distance: runs.Count == 0 ? int.MaxValue : runs.Min(r => Near(Sound(s.Kana), r))))
            .Where(x => x.Distance <= (x.Station.Kana.Length >= 4 ? 1 : 0))
            .OrderBy(x => x.Distance).ThenByDescending(x => x.Station.Kana.Length).Select(x => x.Station.Name).ToList();
        return Pick(found);
    }

    /// <summary>ふつうの聞き取りの文から駅を拾う（駅名か、こう聞こえるという言い方が入っていれば。長い言い方を先に）。拾えなければ null。</summary>
    public static string? FromText(string? text)
    {
        var t = Normalize(text);
        t = DispatcherName.Replace(t, "");
        if (t.Length == 0) return null;
        var found = All.SelectMany(s => s.Misheard.Append(s.Name).Select(m => (Station: s.Name, Saying: Normalize(m))))
            .Where(x => x.Saying.Length > 0 && (x.Station == "館浜" ? HasBeforeDe(t, x.Saying) : t.Contains(x.Saying, StringComparison.Ordinal)))
            .OrderByDescending(x => x.Saying.Length).Select(x => x.Station).Distinct().ToList();
        return Pick(found);
    }

    /// <summary>
    /// 文（<see cref="Normalize"/> したもの）にある駅名・こう聞こえるという言い方を、場所つきで全部挙げる（復唱の抑止の駅を、抑止の言葉の近くから取るため）。
    /// 司令の名乗り（館浜司令）に重なるものは除く。館浜は <see cref="FromText"/> と同じく、すぐあとに「で」「駅」「ま」が続くときだけ。
    /// </summary>
    public static IEnumerable<(string Name, int Start, int End)> Find(string normalized)
    {
        var t = normalized ?? "";
        var names = DispatcherName.Matches(t).Select(m => (m.Index, End: m.Index + m.Length)).ToList();
        foreach (var s in All)
            foreach (var saying in s.Misheard.Append(s.Name).Select(Normalize).Where(x => x.Length > 0).Distinct())
                for (var at = t.IndexOf(saying, StringComparison.Ordinal); at >= 0; at = t.IndexOf(saying, at + 1, StringComparison.Ordinal))
                {
                    var end = at + saying.Length;
                    if (names.Any(n => at < n.End && end > n.Index)) continue;
                    if (s.Name == "館浜" && !(end < t.Length && t[end] is 'で' or '駅' or 'ま')) continue;
                    yield return (s.Name, at, end);
                }
    }

    /// <summary>
    /// 読み（かな。ふつうの聞き取りの文を辞書で読みに直したもの）の終わりのほうにある駅を、読みの近さで拾う。拾えなければ null。
    /// 表の言い方（<see cref="RadioStation.Misheard"/>）に書いていない崩れ（「は マゾ の」「篠崎」「幅 その」など）を拾うため。
    /// ・駅ごとに、終わりから（駅の読みの字数 ＋ 4）字の中を見る（「えきで」が続いても届き、前の名乗りの駅には届かないように）
    /// ・濁点・半濁点・小さい字は見ない（「ぞ」と「そ」は聞き分けにくい）。「は」と「わ」も同じにする
    /// ・許す字の違いは、駅の読みの 4 字ごとに 1 字（3 字の駅は違いなし・4〜7 字は 1 字）。expected（出した指示の駅を確かめるとき）は、その駅だけ 3 字ごとに 1 字
    /// ・許す違いに収まる駅のうち、いちばん近い駅。同じ近さの駅が2つあれば拾わない
    /// </summary>
    public static string? NearByKana(string kana, string? expected = null)
    {
        var k = Loose(kana);
        if (k.Length == 0) return null;
        var scored = All.Select(s =>
        {
            var sk = Loose(s.Kana);
            var tail = k.Length > sk.Length + 4 ? k[^(sk.Length + 4)..] : k;
            var allow = sk.Length / (s.Name == expected ? 3 : 4);
            return (s.Name, Distance: Near(sk, tail), Allow: allow);
        }).Where(x => x.Distance <= x.Allow).OrderBy(x => x.Distance).ToList();
        if (scored.Count == 0) return null;
        if (scored.Count > 1 && scored[1].Distance == scored[0].Distance) return null;
        return scored[0].Name;
    }

    /// <summary>読みを、ゆるく比べる形にする（ひらがな・濁点と半濁点を取る・小さい字を並の字に・「わ」を「は」に・「ー」を取る）。</summary>
    private static string Loose(string kana)
    {
        var sb = new StringBuilder();
        foreach (var c in Normalize(kana).Normalize(NormalizationForm.FormD))
        {
            if (c is '\u3099' or '\u309A' or 'ー') continue;
            if (c is < 'ぁ' or > 'ゖ') continue; // かなでない字（読めなかった漢字・数字）は落とす
            sb.Append(c switch { 'ぁ' => 'あ', 'ぃ' => 'い', 'ぅ' => 'う', 'ぇ' => 'え', 'ぉ' => 'お', 'っ' => 'つ', 'ゃ' => 'や', 'ゅ' => 'ゆ', 'ょ' => 'よ', 'ゎ' => 'わ', 'わ' => 'は', _ => c });
        }
        return sb.ToString();
    }

    /// <summary>
    /// 館浜は、すぐあとに「で」「駅」「ま（で）」が続くときだけ拾う（「館浜で抑止」「館浜駅」）。
    /// 司令の名乗り「館浜司令」は聞こえ方がばらばら（館浜司例・館浜指令・館山市など）で除ききれないため。
    /// </summary>
    private static bool HasBeforeDe(string t, string saying)
    {
        for (var at = t.IndexOf(saying, StringComparison.Ordinal); at >= 0; at = t.IndexOf(saying, at + 1, StringComparison.Ordinal))
        {
            var next = at + saying.Length < t.Length ? t[at + saying.Length] : ' ';
            if (next is 'で' or '駅' or 'ま') return true;
        }
        return false;
    }

    /// <summary>いくつか拾えたら最初のもの。ただし館浜は、ほかに駅があればそちら（「館浜司令」の聞き違いのことが多い）。</summary>
    private static string? Pick(List<string> found) =>
        found.Count > 1 ? found.FirstOrDefault(n => n != "館浜") : found.FirstOrDefault();

    /// <summary>空白を除き、全角英数を半角に、カタカナをひらがなにする。</summary>
    public static string Normalize(string? text)
    {
        var sb = new StringBuilder();
        foreach (var c in (text ?? "").Normalize(NormalizationForm.FormKC))
        {
            if (char.IsWhiteSpace(c)) continue;
            sb.Append(c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : c);
        }
        return sb.ToString().Replace("ゕ", "か").Replace("ゖ", "が");
    }

    /// <summary>読みを比べる形にする（「は」と「わ」は聞き分けにくいので同じにする）。</summary>
    private static string Sound(string kana) => kana.Replace('わ', 'は');

    /// <summary>a（駅の読み）が b のどこかに、何字違いで入っているか（あいまいな部分一致の編集距離）。</summary>
    private static int Near(string a, string b)
    {
        var prev = new int[b.Length + 1]; // 1行目は 0（b のどこから始めてもよい）
        var cur = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev.Min();
    }
}
