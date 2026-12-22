namespace Gokko.Common;

/// <summary>
/// 車両モニターをタブレット・スマホのブラウザに表示するための接続口（/monitor。JSON）。
/// PC のクライアントがログインの合い札で Host し、端末は PC が出した1回限りのコードで登録する（PC で許可すると、端末専用の合い札を渡す）。
/// サーバーは中継だけ: PC が作った画面の状態を、その PC の端末へ中身を見ずに渡す。端末の操作も、その端末の PC へ渡すだけで、
/// 実行してよいかは PC が判定する（サーバーは大きさ・頻度・経過時間だけを見る）。
/// </summary>
public static class MonitorProtocol
{
    public const string HubPath = "/monitor";

    /// <summary>状態の JSON の長さの上限。送るときに記号が置き換わって大きくなるので、ハブの受信の上限（64KB）より小さくする。</summary>
    public const int MaxStateLength = 24 * 1024;
    public const int MaxNameLength = 30;
    public const int MaxCodeLength = 64;

    /// <summary>端末の操作1件（名前・識別子・引数）の長さの上限。</summary>
    public const int MaxCommandLength = 2048;
    /// <summary>端末1台あたり、1秒に受ける操作の数。</summary>
    public const int MaxCommandsPerSecond = 20;
    /// <summary>端末の画面の指定（SetView）を PC へ渡す最短の間隔。早すぎる分は捨て、最後の指定だけを間隔のあとに渡す。</summary>
    public const int ViewIntervalMs = 100;
    /// <summary>押している間のキーを離す操作の名前。離すのが遅れたり落ちたりしないように、サーバーは経過時間と <see cref="MaxCommandsPerSecond"/> を見ない。</summary>
    public const string ReleaseCommand = "release";
    /// <summary>端末1台あたり、1秒に受ける <see cref="ReleaseCommand"/> の数（通常の操作では達しない値）。</summary>
    public const int MaxReleasesPerSecond = 100;
    /// <summary>サーバーが端末へ時刻（<see cref="ReceiveBeat"/>）を送る間隔。</summary>
    public const int BeatMs = 500;
    /// <summary>端末が最後に受け取ったサーバーの時刻から、この時間を超えた操作は実行しない。</summary>
    public const int MaxCommandAgeMs = 2000;

    // ---- PC → サーバー ----

    /// <summary>
    /// 引数はログインの合い札、起動ごとの識別子、利用者が［端末接続］を開いたことによる要求か。戻り値 <see cref="MonitorHostResult"/>。
    /// 利用者の要求なら、同じ社員番号の前の PC と入れ替える。自動のつなぎ直しは、前の PC がいないか、同じ識別子のときだけ受け付ける。
    /// </summary>
    public const string Host = "Host";
    public const string CreateCode = "CreateCode";
    public const string CancelCode = "CancelCode";
    /// <summary>申請への返事（申請の番号、許可するか）。戻り値 <see cref="MonitorResult"/>。</summary>
    public const string Answer = "Answer";
    public const string RemoveDevice = "RemoveDevice";
    /// <summary>画面の状態（端末の番号、JSON の文字列）。</summary>
    public const string SendState = "SendState";
    /// <summary>戻り値はサーバーの時刻（ミリ秒。<see cref="ReceiveBeat"/> と同じ基準）。PC は接続の直後と30秒ごとに問い合わせて差を持ち、操作の経過時間を判定する。</summary>
    public const string ServerTime = "ServerTime";
    /// <summary>操作の結果（端末の番号、<see cref="MonitorCommandResult"/>）。</summary>
    public const string SendResult = "SendResult";

    // ---- 端末 → サーバー ----

    /// <summary>引数はコードと端末の名前、戻り値 <see cref="MonitorApplyResult"/>。</summary>
    public const string Apply = "Apply";
    /// <summary>引数は端末の合い札、戻り値 <see cref="MonitorJoinResult"/>。</summary>
    public const string Join = "Join";
    /// <summary>表示する画面の指定 <see cref="MonitorView"/>。</summary>
    public const string SetView = "SetView";
    /// <summary>操作（<see cref="MonitorCommand"/>）。戻り値 <see cref="MonitorResult"/>（Ok は PC へ渡したという意味）。</summary>
    public const string Command = "Command";

    // ---- サーバー → PC ----

    public const string ReceiveRequest = "ReceiveRequest";
    public const string ReceiveRequestCancelled = "ReceiveRequestCancelled";
    public const string ReceiveDevices = "ReceiveDevices";
    public const string ReceiveView = "ReceiveView";
    /// <summary>端末の番号、<see cref="MonitorCommand"/>。</summary>
    public const string ReceiveCommand = "ReceiveCommand";
    public const string ReceiveReplaced = "ReceiveReplaced";

    // ---- サーバー → 端末 ----

    public const string ReceiveApproved = "ReceiveApproved";
    public const string ReceiveRejected = "ReceiveRejected";
    public const string ReceiveState = "ReceiveState";
    public const string ReceiveHost = "ReceiveHost";
    public const string ReceiveRemoved = "ReceiveRemoved";
    public const string ReceiveResult = "ReceiveResult";
    /// <summary>サーバーの時刻（ミリ秒）。端末は操作に付けて返す。</summary>
    public const string ReceiveBeat = "ReceiveBeat";
}

/// <summary>端末が表示している画面（端末ごと。PC の画面は変えない）。</summary>
public sealed class MonitorView
{
    public string Screen { get; set; } = "driver";
    /// <summary>状態監視の面（Run・Brake・Power）。</summary>
    public string StateView { get; set; } = "Run";
    /// <summary>行先・種別設定: 行先の一覧を出すか。</summary>
    public bool DestMode { get; set; }
    /// <summary>行先の一覧のページ（-1 なら、いまの行先があるページ）。</summary>
    public int DestPage { get; set; } = -1;
    /// <summary>説明を重ねて出すか。</summary>
    public bool Help { get; set; }
}

/// <summary>端末の操作。端末は自動で送り直さない。</summary>
public sealed class MonitorCommand
{
    /// <summary>参加ごとの識別子。</summary>
    public string Session { get; set; } = "";
    /// <summary>参加の中の連番。PC は処理済みの番号を捨てる。</summary>
    public long Seq { get; set; }
    /// <summary>端末が最後に受け取ったサーバーの時刻。</summary>
    public long Beat { get; set; }
    public string Name { get; set; } = "";
    /// <summary>引数の JSON。</summary>
    public string Args { get; set; } = "{}";
}

public sealed class MonitorCommandResult
{
    public string Session { get; set; } = "";
    public long Seq { get; set; }
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}

public sealed class MonitorDeviceInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Connected { get; set; }
    public DateTime ExpiresUtc { get; set; }
}

public sealed class MonitorRequest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>確認番号（4桁。端末にも同じ番号を出す）。</summary>
    public string Number { get; set; } = "";
}

public class MonitorResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}

public sealed class MonitorHostResult : MonitorResult
{
    public List<MonitorDeviceInfo> Devices { get; set; } = [];
    /// <summary>ほかの PC が使っているので、自動のつなぎ直しを断った。</summary>
    public bool InUse { get; set; }
}

public sealed class MonitorCodeResult : MonitorResult
{
    public string Code { get; set; } = "";
    public int ExpiresSeconds { get; set; }
}

public sealed class MonitorApplyResult : MonitorResult
{
    public string Number { get; set; } = "";
}

public sealed class MonitorJoinResult : MonitorResult
{
    /// <summary>合い札がもう使えない（端末は捨てる）。</summary>
    public bool Discard { get; set; }
    public bool HostOnline { get; set; }
}
