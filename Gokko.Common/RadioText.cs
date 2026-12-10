namespace Gokko.Common;

/// <summary>
/// 文字の列車無線（ユーザーが決めた。2026-12-10。手順は共有ノートの要件定義）。
/// ・聞き専（設定で切り替える）の運転士・車掌と、聞き取りに失敗して報告ボタンになった人が、ボタンで文を組んで送る
/// ・ボタンで組んだ文は、選んだ運転士の声（自動運転列車の声の部品）で無線にも流す。手打ちの文は文字だけ
/// ・手打ちの文は、司令員（人）が相手のときだけ送れる（自動の司令が相手のときはボタンだけ）
/// ・送った文と、相手（自動の司令・司令員）の返事の文は、同じ通話が聞こえる人みんなに見せる
/// </summary>
public sealed class RadioTextSend
{
    /// <summary>その文を送る通話の番号。</summary>
    public long CallId { get; set; }

    /// <summary>押したボタンの ID（押した順。<see cref="RadioTextButton.Id"/>）。</summary>
    public List<string> Items { get; set; } = new();

    /// <summary>手打ちの文（<see cref="MaxFree"/> 字まで）。</summary>
    public string Free { get; set; } = "";

    public const int MaxItems = 8;
    public const int MaxFree = 120;
}

/// <summary>文を組むボタン1つ（サーバーがその人に合わせて出す。踏切・抑止の駅などは入れてある）。</summary>
public sealed class RadioTextButton
{
    public string Id { get; set; } = "";

    /// <summary>ボタンの字と、文に入る字（「浜園1号踏切で特発動作のため非常停車しました。」など）。</summary>
    public string Label { get; set; } = "";

    /// <summary>ボタンのまとまり（「報告」「復唱」など。画面で並べ分ける）。</summary>
    public string Group { get; set; } = "";
}

/// <summary>通話に出た文字の1行（送った文・相手の返事）。</summary>
public sealed class RadioTextLine
{
    public long Id { get; set; }

    /// <summary>送った時刻（UTC）。</summary>
    public DateTime Utc { get; set; }

    /// <summary>送った人（「1284C列車（運転士）」「館浜司令（自動）」など）。</summary>
    public string From { get; set; } = "";

    public string Text { get; set; } = "";

    /// <summary>司令の側（自動の司令・司令員）の文か。</summary>
    public bool FromDispatcher { get; set; }
}

/// <summary>文字の列車無線の設定（端末 → サーバー）。</summary>
public sealed class RadioTextPrefs
{
    /// <summary>聞き専（声を出さず、ボタンと文字でやりとりする）。</summary>
    public bool ListenOnly { get; set; }

    /// <summary>ボタンで組んだ文を流す声（運転士の声の名前。<see cref="TrainRadioState.TextVoices"/>）。空なら列番で決まる声。</summary>
    public string Voice { get; set; } = "";
}
