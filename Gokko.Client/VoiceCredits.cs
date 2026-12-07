namespace Gokko.Client;

/// <summary>
/// 列車無線の声（自動運転列車・自動の司令。VOICEVOX）のクレジット。サーバーに声の部品があるときだけ、
/// 運転士・車掌の画面は、列車無線の画面の説明（ｉ）の終わりに添える。司令の画面は、説明の文の下の「▶ 自動音声（VOICEVOX）」を押すと開く。
/// </summary>
internal static class VoiceCredits
{
    public const string KeyText = "自動音声（VOICEVOX）";

    /// <summary>列車無線の状態の VoiceCredit（「、」区切り）を、1人ずつに分ける。部品がないサーバーでは空。</summary>
    public static string[] Parse(string? credit) =>
        (credit ?? "").Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>説明（ｉ）の終わりに添える文。</summary>
    public static string HelpLine(string[] credits) =>
        "自動音声（VOICEVOX）: 自動運転列車・自動の司令の声は VOICEVOX で作りました。" + string.Join("、", credits);
}
