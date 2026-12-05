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

    /// <summary>
    /// 片づけ: 列車が駅・区間を抜けたので、その列車を順序から外す・その駅の指示を消す（CentralControl.RemoveFromOrder・ForgetAt）。
    /// 指示を入れることはなく、記録の頭に使うだけ（AutoInstructionRule の決まりの外）。
    /// </summary>
    public static readonly InstructionSource PassedCleanup = Auto("抜けた列車の片づけ");

    /// <summary>
    /// 司令員の操作のうち、折り返しの変更（直接折返・途中折返し）から入れた番線・打ち切り。種類は司令員（記録は「集中扱い（折り返しの変更）」）。
    /// 取消のとき、これが入れたものだけを戻す（司令員があとから番線の欄で入れ直したものは InstructionSource.Dispatcher なので戻さない）。
    /// </summary>
    public static readonly InstructionSource TurnChange = new(InstructionSourceKind.Dispatcher, "折り返しの変更");

    /// <summary>
    /// 運転課（untenka.html）で組んだ臨時列車のグループを、司令用管理画面で適用・取消したときの運休・差し替え（運転整理の記録 DiaChangeLog.OnCancel）。
    /// 種類は司令員（記録は「集中扱い（運転課の臨時列車）」）。あらかじめ決めたダイヤなので、運転整理の通告にはしない（DiaNotices）。
    /// </summary>
    public static readonly InstructionSource Untenka = new(InstructionSourceKind.Dispatcher, "運転課の臨時列車");

    /// <summary>人（司令員か駅扱い）が入れたか。</summary>
    public bool ByPerson => Kind is InstructionSourceKind.Dispatcher or InstructionSourceKind.Station;

    /// <summary>記録の頭に付ける言葉。司令員は今までどおり「集中扱い」（折り返しの変更から入れたものは「集中扱い（折り返しの変更）」）。</summary>
    public string Label => Kind switch
    {
        InstructionSourceKind.Dispatcher => Name == "" ? "集中扱い" : $"集中扱い（{Name}）",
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

/// <summary>
/// 自動の処理が指示（番線・抑止・開通指示・臨時停車など・発車時刻・出発順序・走行順・接続の切り）を変えるときの決まり。どの自動の処理もここを通す。
/// ・自動の処理が消す・書きかえてよいのは、自分（同じ InstructionSource）が入れた指示だけ。ほかの自動の処理が入れたものにも触らない
/// ・人（司令員・駅扱い）が入れた指示を自動で変えてよいのは、司令員が出勤していなくて、詰まり（互いに待つ形）をほどくときだけ。そのときは理由つきで記録に出す
/// ・司令員の出勤中は、サーバーは指示（と、それに従う番線の自動の変更）を自動で変えない。退勤しても、残った指示はそのまま残す
/// 決まりの外（片づけ）: 列車が駅を抜けて消す（CentralControl.ForgetAt）・ロープレ時刻の設定（ResetManual）・駅を抜けた列車を順序から外す（RemoveFromOrder など）。
/// 片づけも、消した中身と、それを入れた出所を、出来事の記録のファイルに残す（CentralControl.Recorded）。
/// </summary>
public static class AutoInstructionRule
{
    /// <summary>
    /// いま、自動の処理が人（司令員・駅扱い）の指示を変えてよいか（司令員が出勤していないときだけ）。
    /// 詰まりの手当てで出勤を見るのは、ここと <see cref="MayUntangle"/> だけ（RouteEngine の中で CrewRoster.DispatcherOnDuty を直に見ない）。
    /// 出勤は CrewRoster.DispatcherOnDuty（30分操作なしで自動退勤）。
    /// </summary>
    public static bool MayOverridePerson(CrewRoster crew) => !crew.DispatcherOnDuty();

    /// <summary>
    /// 詰まり（互いに待つ輪）で、その種類の待ちを外す・指示を直してよいか（ユーザーが決めた）。
    /// ・サーバーの決まりの待ち（入換の出発を先に など）: 司令員がいてもいなくても外す（決まりどうしの食い違い）
    /// ・指示（人の番線・接続・手動進路の取消の抑止）: 司令員がいなければだけ直す
    /// 列車の順序（出発順序・走行順）は、ダイヤと司令員だけが決める。詰まりでもサーバーは変えない（司令員がいなくなっても）。
    /// 外さない分は、進路を取る順番の表に「詰まり」と出し、司令員に直してもらう。退勤しても、残った指示はそのまま残す。
    /// </summary>
    public static bool MayUntangle(JamWaitKind kind, CrewRoster crew) => kind switch
    {
        JamWaitKind.ServerRule => true,
        _ => MayOverridePerson(crew)
    };

    /// <summary>その指示（出所 mark）を、自動の処理 me が入れたか。指示がなければ false。</summary>
    public static bool Owns(InstructionSource me, InstructionMark? mark) => mark != null && mark.Source == me;

    /// <summary>
    /// 自動の処理 me が、いま入っている指示（出所 mark）を消す・書きかえてよいか。
    /// 自分のものなら、いつでもよい。人のものは、詰まりをほどくとき（untangle）で司令員が出勤していないときだけ。ほかの自動の処理のものは、触らない。
    /// 指示がない（mark が null）ときは、新しく入れるだけなので、よい。
    /// </summary>
    public static bool MayChange(InstructionSource me, InstructionMark? mark, CrewRoster crew, bool untangle = false)
    {
        if (mark == null || mark.Source == me) return true;
        if (!mark.Source.ByPerson) return false;
        return untangle && MayOverridePerson(crew);
    }
}

/// <summary>詰まりの輪で外す・直す待ちの、決まりの上の分け方（<see cref="AutoInstructionRule.MayUntangle"/>）。</summary>
public enum JamWaitKind
{
    /// <summary>サーバーの決まりの待ち。詰まりなら、いつでも外す。</summary>
    ServerRule,

    /// <summary>指示（人が入れた番線・手動進路の取消の抑止・接続）による待ち。司令員がいなければだけ直す。</summary>
    Instruction
}

/// <summary>指示1件の出所と、入れた時刻（UTC）。</summary>
public sealed record InstructionMark(InstructionSource Source, DateTime Utc)
{
    /// <summary>司令用管理画面に返す形。</summary>
    public object View() => new { kind = Source.KindKey, name = Source.Name, label = Source.Label, at = Utc };
}
