namespace Gokko.Server.Services;

/// <summary>指示を入れたのはだれか。</summary>
public enum InstructionSourceKind
{
    /// <summary>司令員（司令用管理画面・ダイヤグラムの操作。その操作から出た番線なども含む）。</summary>
    Dispatcher,

    /// <summary>駅扱い（駅扱いの強制進路で選んだ番線）。</summary>
    Station,

    /// <summary>サーバーの自動の処理（Name に処理の名前）。</summary>
    Auto
}

/// <summary>
/// 指示の出所。司令員・駅扱い・自動（処理の名前つき）。
/// 自動で書いた指示を、別の自動の処理が「司令員の指示」と取りちがえないように、指示1件ごとに持つ（CentralControl・ConnectionTable）。
/// </summary>
public readonly record struct InstructionSource(InstructionSourceKind Kind, string Name = "")
{
    public static readonly InstructionSource Dispatcher = new(InstructionSourceKind.Dispatcher);
    public static readonly InstructionSource Station = new(InstructionSourceKind.Station);

    /// <summary>自動の処理。name は記録に出す処理の名前（「赤山町の代わりの列車」など）。</summary>
    public static InstructionSource Auto(string name) => new(InstructionSourceKind.Auto, name);

    // 自動の処理の名前（記録・司令用管理画面に出る）
    public static readonly InstructionSource StandIn = Auto("赤山町の代わりの列車");
    public static readonly InstructionSource Tokuhatsu = Auto("特発臨");
    public static readonly InstructionSource ManualRouteCancel = Auto("手動進路の取消");
    public static readonly InstructionSource StuckTrackUndo = Auto("詰まりの番線の取消");
    public static readonly InstructionSource StuckConnectionCut = Auto("詰まりの接続の切り");

    /// <summary>人（司令員か駅扱い）が入れたか。</summary>
    public bool ByPerson => Kind is InstructionSourceKind.Dispatcher or InstructionSourceKind.Station;

    /// <summary>記録の頭に付ける言葉。司令員は今までどおり「集中扱い」。</summary>
    public string Label => Kind switch
    {
        InstructionSourceKind.Dispatcher => "集中扱い",
        InstructionSourceKind.Station => "駅扱い",
        _ => $"自動（{Name}）"
    };

    /// <summary>画面に返す種類（dispatcher / station / auto）。</summary>
    public string KindKey => Kind switch
    {
        InstructionSourceKind.Dispatcher => "dispatcher",
        InstructionSourceKind.Station => "station",
        _ => "auto"
    };
}

/// <summary>指示1件の出所と、入れた時刻（UTC）。</summary>
public sealed record InstructionMark(InstructionSource Source, DateTime Utc)
{
    /// <summary>司令用管理画面に返す形。</summary>
    public object View() => new { kind = Source.KindKey, name = Source.Name, label = Source.Label, at = Utc };
}
