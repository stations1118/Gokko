using System.Text;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>
/// 声の文（<see cref="VoiceSentence"/>）を文字にする（文字の列車無線で、声と同じ中身を通話に出すため。ユーザーが決めた。2026-12-10）。
/// 部品ごとの表記は台本（声の部品の表）と同じ。列番は部品から組み直し、駅は駅名にする。表にない部品は飛ばす。
/// </summary>
public static class VoiceText
{
    private static readonly Dictionary<string, string> Texts = new(StringComparer.Ordinal)
    {
        ["POS_RUN"] = "走行中、", ["POS_STOP"] = "停車中、", ["RESSHA"] = "列車",
        ["D_UNTEN"] = "運転士です。", ["D_UNTEN_OVER"] = "運転士です、どうぞ", ["D_UNTEN_ACK"] = "運転士、",
        ["D_SHASHO"] = "車掌です。", ["D_SHASHO_ACK"] = "車掌、", ["S_UNTEN_ACK"] = "運転士、", ["S_SHASHO_ACK"] = "車掌、",
        ["直前横断があった"] = "直前横断がありました。", ["障害物検知装置が動作した"] = "障害物検知装置が動作しました。",
        ["踏切支障報知装置（非常ボタン）が扱われた"] = "踏切支障報知装置が扱われました。", ["踏切内で自動車が立ち往生している"] = "踏切内で自動車が立ち往生しています。",
        ["遮断かんが折損している"] = "遮断かんが折損しています。", ["踏切内に自転車が転倒している"] = "踏切内に自転車が転倒しています。",
        ["踏切内に歩行者が取り残されている"] = "踏切内に歩行者が取り残されています。",
        ["D_STOP"] = "の手前で停止しました。", ["D_EMERGENCY"] = "で非常停止しました。踏切の手前で止まりきれませんでした。",
        ["D_PROTECT"] = "防護無線を発報しました。", ["D_CLEAR"] = "、支障なしを確認しました。", ["D_RESUME"] = "運転を再開します。",
        ["D_PROTECT_CLEARED"] = "防護無線の解除、運転を再開します。", ["D_ACK"] = "了解しました。", ["D_ACK_WAIT"] = "その場で待機、了解しました。",
        ["D_ACK_RESUME"] = "運転再開、了解しました。", ["D_ACK_HOLD"] = "で停車して待機、了解しました。",
        ["D_ACK_PROTECT_OFF"] = "防護無線の解除、了解しました。", ["D_ACK_PROTECT_ON"] = "防護無線の発報、了解しました。",
        ["D_AGAIN"] = "よく聞き取れませんでした、もう一度どうぞ", ["D_PHONE"] = "業務用携帯電話で連絡します。", ["D_OVER"] = "どうぞ",
        ["D_TEXT_REPLY"] = "テキスト応答願います、どうぞ",
        ["D_TOKUHATSU"] = "で特発動作のため非常停車しました。", ["D_PROTECTING"] = "防護無線を発報しています。",
        ["D_TROUBLE"] = "運転に支障があります。", ["D_NO_TROUBLE"] = "運転に支障はありません。", ["D_KOURYOU4"] = "綱領4項を履行します。",
        ["D_RESTORED"] = "復帰扱いしました。", ["D_PROTECT_RECEIVED"] = "防護無線を受報し、停車しました。", ["D_WAITING"] = "指示により、その場で待機しています。",
        ["D_REASON_DOOR"] = "ホームの無い側のドアを開けました。", ["D_REASON_POSITION"] = "停止位置を誤り、ホームの無い場所でドアを開けました。",
        ["D_REASON_ANIMAL"] = "線路内に動物がいて、運転に支障があります。", ["D_REASON_OTHER"] = "踏切以外の事由です。",
        ["D_SAFE"] = "安全を確認できました。", ["D_RESET_DONE"] = "復位完了しました。", ["S_PROTECT_RESET"] = "防護無線を復位してください。",
        ["S_PROTECT_REASON"] = "防護無線の発報事由をどうぞ", ["S_CHECK_SAFETY"] = "安全を確認してください。",
        ["S_ANSWER"] = "こちら館浜司令です、お呼びの列車、位置、列番、内容をどうぞ", ["S_ACK"] = "了解しました。",
        ["S_WAIT_CLEAR"] = "踏切の支障がなくなったら知らせてください。", ["S_RESTORE"] = "支障がなければ復帰扱いをし、報告してください。",
        ["S_KOURYOU_RESUME"] = "復帰次第、運転を再開してください。", ["S_CLEAR_RESTORE"] = "支障をなくして、復帰扱いをしてください。",
        ["S_PROTECT_OFF_RESUME"] = "防護無線を解除し、運転を再開してください。", ["S_RESUME"] = "運転を再開してください。",
        ["S_AGAIN"] = "こちら館浜司令です、感明不明瞭でした。もう一度どうぞ", ["S_PHONE"] = "業務用携帯電話で連絡します。", ["S_OVER"] = "どうぞ",
        ["S_NAIYOU"] = "内容どうぞ", ["S_HOLD"] = "駅で抑止してください。", ["S_CORRECT"] = "内容その通り。", ["S_NO"] = "いいえ、",
        ["S_IS_RESUME"] = "運転再開です。", ["S_IS_HOLD"] = "駅で抑止です。", ["S_READBACK"] = "復唱どうぞ", ["S_END"] = "以上こちらは館浜司令、おわり"
    };

    /// <summary>駅の ID（TH62 など）を駅名にする。サーバーが起動するときに入れる。</summary>
    public static Func<string, string?> StationName { get; set; } = _ => null;

    /// <summary>その部品の表記。表にない部品・列番の部品は null。</summary>
    public static string? Of(string key)
    {
        if (Texts.TryGetValue(key, out var t)) return t;
        if (key.EndsWith("踏切", StringComparison.Ordinal)) return key;
        if (key.EndsWith("_KAN", StringComparison.Ordinal) && StationName(key[..^4]) is { } kan) return kan + "間";
        return StationName(key) is { } st ? st + " " : null;
    }

    /// <summary>文を文字にする。</summary>
    public static string Render(VoiceSentence sentence)
    {
        var sb = new StringBuilder();
        var number = new StringBuilder(); // 列番の部品を組み直している途中
        var value = 0;
        void Flush()
        {
            if (value > 0) number.Append(value);
            if (number.Length > 0) sb.Append(number);
            number.Clear();
            value = 0;
        }
        foreach (var (key, _) in sentence.Pieces)
        {
            if (key is "N_KAI" or "N_SHI") { Flush(); number.Append(key == "N_KAI" ? "回" : "試"); continue; }
            if (key.StartsWith("NL_", StringComparison.Ordinal)) { if (value > 0) { number.Append(value); value = 0; } number.Append(key[3..]); continue; }
            if (key.StartsWith('N') && key.IndexOf('_') is var u and > 1 && int.TryParse(key[1..u], out var place) && key.Length > u + 1 && char.IsAsciiDigit(key[u + 1]))
            {
                value += place * (key[u + 1] - '0');
                if (key.Length > u + 2) { number.Append(value); value = 0; number.Append(key[(u + 2)..]); }
                continue;
            }
            Flush();
            if (Of(key) is { } text) sb.Append(text);
        }
        Flush();
        return sb.ToString().Replace(" 停車中", "停車中").Replace(" 走行中", "走行中").Replace("  ", " ").Trim();
    }
}
