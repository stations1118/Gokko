using Gokko.Common;
using Gokko.Server.Services.RadioVoice;

namespace Gokko.Tests;

/// <summary>
/// 列車無線で、司令員が自動運転列車に言った「抑止」の読み方。サーバーは起動しない。
/// ・駅を示さない「抑止」は、その場で待機と同じ。駅を示せば、その駅での抑止
/// ・「抑止を解除」は運転再開。いまの様子・いきさつの「抑止」は指示にしない
/// ・声（言い回しは端末が文から選ぶ）と文字で、同じ結果になる
/// </summary>
public static class RadioOrderCheck
{
    public static int Run()
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }

        void Orders(string text, params string[] want)
        {
            var got = RadioDispatcherReading.OrdersIn(RadioPhrases.Normalize(text));
            Need(got.SequenceEqual(want), $"「{text}」は {Name(want)} と読む（{Name(got)}）");
            // 端末（声）が付ける言い回しも、同じ読みから選ぶ
            var phrase = RadioPhrases.Match(text, RadioPhraseTo.Train)?.Id;
            if (text.Contains("抑止")) Need(phrase == want.LastOrDefault(), $"「{text}」の言い回しは {Name(want.TakeLast(1))}（{phrase ?? "なし"}）");
            // 前の版の端末は、文に「抑止」があれば抑止を付けて送ってくる。それでも文の読みに従う
            foreach (var from in new[] { phrase, text.Contains("抑止") ? RadioPhrases.Hold : phrase })
            {
                var read = RadioDispatcherReading.Read(new RadioHeard { Text = text, Phrase = from }, false);
                Need(read.Orders.SequenceEqual(want), $"「{text}」（言い回し {from ?? "なし"}）の指示は {Name(want)}（{Name(read.Orders)}）");
            }
        }

        // ---- 駅を示さない: その場で待機 ----
        foreach (var t in new[]
                 {
                     "抑止", "抑止してください", "抑止願います", "抑止 し て ください どうぞ", "抑止です", "抑止をお願いします", "その場で抑止", "その場で抑止してください、どうぞ", "この場で抑止してください",
                     "そのまま抑止してください", "現在地で抑止", "直ちに抑止してください", "指示があるまで抑止してください", "次の指示まで抑止願います", "支障があるので抑止してください", "先行列車が遅れている影響で抑止してください",
                     "1284C列車運転士、抑止してください、どうぞ", "1284C列車運転士、こちら館浜司令です、抑止願います", "浜園停車中の1284C列車、抑止してください", "館浜駅停車中の1284C運転士、抑止願います",
                     "浜園で支障が発生したため抑止してください", "違います、その場で抑止です", "その場で待機してください", "待機してください", "抑止解除まで待機してください", "先行列車が浜園で抑止中です、その場で待機してください",
                     "先行列車が浜園で抑止中のため、抑止してください", "抑止してください、運転を再開しないでください", "抑止を解除するのは待ってください", "まもなく抑止解除します、そのまま待ってください", "急いで抑止してください", "非常ブレーキで抑止してください", "地震で抑止",
                     "浜園の踏切で特発、抑止してください", "浜園で火災、直ちに抑止", "浜園で人が立ち入り、抑止してください", "千二百八十四 強い 列車 運転 し 抑止 し て ください どうぞ"
                 }) Orders(t, RadioPhrases.Wait);

        // ---- 駅を示した: その駅（次に止まる駅）での抑止 ----
        foreach (var t in new[]
                 {
                     "浜園駅で抑止してください。", "浜園で抑止", "浜園駅抑止", "浜園、抑止願います", "館浜駅で抑止してください", "江ノ原信号場駅で抑止してください。", "浜園駅1番線で抑止してください", "次の駅で抑止してください", "次の停車駅で抑止",
                     "次の駅に着いたら抑止してください", "浜園駅に到着しましたら抑止してください", "抑止してください、浜園駅で", "花園で抑止してください", "幅その で 抑止", "はなまるで抑止してください", "駅で抑止してください",
                     "1284C列車運転士、こちら館浜司令です、浜園駅で抑止してください", "浜園で停車してください", "次の駅で止まって待ってください"
                 }) Orders(t, RadioPhrases.Hold);

        // ---- 解除: 運転再開。待機・抑止と取り違えない ----
        foreach (var t in new[]
                 {
                     "抑止を解除", "抑止解除", "抑止を解除してください", "抑止の解除をお願いします", "抑止を解除します、運転を再開してください", "抑止は解除です", "抑止を取り消します", "待機を解除してください", "その場での待機を解除します",
                     "浜園駅の抑止を解除してください", "抑止解除、運転再開", "抑止は一旦解除します", "抑止を一時解除します", "抑止の件は解除です", "お待たせしました、抑止を解除します", "抑止が解除されましたので、運転を再開してください", "抑止会場、運転を再開してください。どうぞ", "抑止 日 以上 運転 を 再開 し て ください", "運転を再開してください", "そのまま運転を再開してください", "抑止していましたが、運転を再開してください", "先ほどまで浜園で抑止しておりましたが、運転を再開してください"
                 }) Orders(t, RadioPhrases.Resume);

        // ---- 指示ではない ----
        foreach (var t in new[] { "抑止しないでください", "抑止を解除しないでください", "先行列車が抑止中です", "先行列車を抑止しています", "抑止の解除はまだです", "抑止は解除していません", "抑止解除は追って連絡します",
                     "抑止を解除したら連絡します", "抑止を解除するまで運転を再開しないでください", "抑止中のため運転再開できません", "抑止しないでそのまま運転してください", "抑止はありません", "抑止の予定はありません", "抑止ではありません", "抑止はしません" }) Orders(t);

        // ---- 防護無線と一緒 ----
        Orders("防護無線を解除し、抑止してください", RadioPhrases.ProtectOff, RadioPhrases.Wait);
        Orders("抑止し、防護無線を解除してください", RadioPhrases.ProtectOff, RadioPhrases.Wait);
        Orders("抑止と防護無線を解除してください", RadioPhrases.ProtectOff, RadioPhrases.Resume);
        Orders("防護無線を解除し、運転を再開してください", RadioPhrases.ProtectOff, RadioPhrases.Resume);

        // ---- 復唱のあと ----
        RadioDispatcherReading After(string text, bool hold) => RadioDispatcherReading.Read(new RadioHeard { Text = text }, true, hold);
        foreach (var t in new[] { "はい、抑止でお願いします、以上", "その通り、抑止願います", "抑止でよろしくお願いします", "抑止、よろしくお願いします、以上です", "抑止お願いします", "抑止です", "はい、今の抑止でお願いします" })
            Need(After(t, true).Kind == RadioDispatcherSays.Confirm, $"駅での抑止の復唱に「{t}」は、確かめと読む");
        foreach (var t in new[] { "違います、抑止してください", "いいえ、その場で抑止です", "今すぐ抑止してください", "はい、その場で抑止してください" })
            Need(After(t, true).Orders.SequenceEqual([RadioPhrases.Wait]), $"駅での抑止の復唱に「{t}」は、その場で待機と読む");
        Need(After("はい、抑止してください", false).Orders.SequenceEqual([RadioPhrases.Wait]), "運転再開の復唱に「はい、抑止してください」は、その場で待機と読む");
        Need(After("浜園駅で抑止です", true).Orders.SequenceEqual([RadioPhrases.Hold]), "駅を言い直したら、駅での抑止と読む");

        // ---- 画面の返事のボタン（文なし）は、押したとおり ----
        foreach (var id in new[] { RadioPhrases.Wait, RadioPhrases.Hold, RadioPhrases.Resume })
            Need(RadioDispatcherReading.Read([], false, id).Orders.SequenceEqual([id]), $"ボタンの {id} は、そのまま読む");

        // ---- 人の運転士の復唱（駅での抑止）は変わらない ----
        Need(RadioReadback.Check(RadioOrderKind.Hold, "浜園", ["浜園駅で抑止、了解しました"]) == RadioReadbackResult.Match, "人の復唱「浜園駅で抑止」は合っている");
        Need(RadioReadback.Check(RadioOrderKind.Hold, "浜園", ["抑止、了解しました"]) == RadioReadbackResult.Unknown, "人の復唱で駅がなければ、復唱を聞き直す");
        Need(RadioPhrases.Match("抑止で停車しています", RadioPhraseTo.Dispatcher)?.Id == RadioPhrases.ReportStop, "運転士の報告の読み方は変わらない");

        // ---- 文例と声の部品の文 ----
        Need(VoiceText.Of("D_TEXT_REPLY") == RadioTextService.TextReplyPlease, "「テキスト応答願います、どうぞ」の声の部品と文例の文が同じ");

        Console.WriteLine($"列車無線の「抑止」の読み方: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static string Name(IEnumerable<string> ids) => string.Join("・", ids) is { Length: > 0 } s ? s : "指示なし";
}
