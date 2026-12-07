namespace Gokko.Client;

/// <summary>
/// 列車無線の声（自動運転列車・自動の司令。VOICEVOX）のクレジット。サーバーに声の部品があるときだけ、
/// クライアントの画面に「自動音声（VOICEVOX）」のキーを出し、押すと全員分の「VOICEVOX:名前」を出す。
/// キーの名前で VOICEVOX を使っていることがいつも見える。
/// </summary>
internal static class VoiceCredits
{
    public const string KeyText = "自動音声（VOICEVOX）";

    /// <summary>列車無線の状態の VoiceCredit（「、」区切り）を、1人ずつに分ける。部品がないサーバーでは空。</summary>
    public static string[] Parse(string? credit) =>
        (credit ?? "").Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>全員分のクレジットを出す。</summary>
    public static void Show(IWin32Window owner, string? credit)
    {
        var list = Parse(credit);
        if (list.Length == 0) return;
        MessageBox.Show(owner, "自動運転列車・自動の司令の声は、VOICEVOX で作りました。\n\n" + string.Join("\n", list), KeyText);
    }
}
