namespace Gokko.Server.Services;

/// <summary>
/// 待つのをあきらめる時間（2026-11-30 ユーザー: 待つ時間のばらつきをなくす）。
/// あきらめる時間はここにだけ置き、ほかの所はここを読む。値は、まとめる前にそれぞれの所で使っていた値のまま。
/// それぞれ「何をあきらめる時間か」と「実時間かゲーム時刻（ロープレ時刻）か」を書く。
/// ゲーム時刻で数えるものは、ロープレ時刻が止まっている間は進まず、倍速なら速く進む。実時間で数えるものは、ロープレ時刻によらない。
/// </summary>
public static class WaitLimits
{
    /// <summary>
    /// あきらめる10分（ゲーム時刻）。目的が同じ「これだけ待って来ない・動かないなら、もう待たない」なので1つにしている。使う所:
    /// ・遅れた自動運転列車を消す: ダイヤからの遅れ（人が止めている分は除く）がこれを超えたら（<see cref="AiTrains"/> の RemoveIfLate）
    /// ・始発駅で出せない自動運転列車を、もう出さない: 発車時刻（◆でずらした時刻・抑止していた間は除く）をこれだけ過ぎたら（AiTrains の AutoSpawn）
    /// ・増結車の相手が来ない: 連結する列車の発車時刻をこれだけ過ぎたら、増結車を消す（AiTrains の Step）
    /// ・止まったユーザーの列車を待たない: 運転画面にいるのに、これだけ動かないユーザーの列車は、順序の待ちで待たない（RouteEngine.Stalled.cs）
    /// ・接続を切る: 接続の相手の遅れ見込みがこれを超えたら切る（RouteEngine.Connections.cs に置く値と同じ。まとめる時に、Connections.cs からここを読むように差し替える）
    /// </summary>
    public static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 待ちの輪とみなす時間（実時間 30秒）。列車どうしが互いに待つ形がこれだけ続いたら「詰まり」とする（手動進路の取消の抑止を外すのも同じ時間）。
    /// RouteEngine.Jams.cs の JamAfter と同じ値。まとめる時に、Jams.cs（と ManualHold.cs）からここを読むように差し替える。
    /// </summary>
    public static readonly TimeSpan JamRing = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 赤山町でユーザーを待つ時間（ゲーム時刻 3分）。三郷から走ってきた自動運転列車が、赤山町で始めるはずのユーザーの列車を、
    /// ダイヤの発車時刻からこれだけ待つ。過ぎたら待つのをあきらめて、自動運転のまま先へ行く（3番線をふさぎ続けない）。
    /// </summary>
    public static readonly TimeSpan StandInWait = TimeSpan.FromMinutes(3);

    /// <summary>
    /// 継続乗務の在線を引き継ぐまでの時間（実時間 3分）。ダイヤ運転中、ユーザーが運転画面を出て残した在線が、これだけ残ったら、
    /// 次の乗務員を待つのをあきらめて、自動運転列車として引き継ぐ。
    /// </summary>
    public static readonly TimeSpan GhostTakeOver = TimeSpan.FromMinutes(3);

    /// <summary>
    /// 継続乗務の在線を消すまでの時間（実時間 6分）。引き継げないまま、残ってからこれだけたったら、引き継ぐのをあきらめて在線を消す
    /// （番線・駅間をふさいで後ろの列車が詰まるので、残し続けない）。
    /// </summary>
    public static readonly TimeSpan GhostGiveUp = TimeSpan.FromMinutes(6);

    /// <summary>
    /// 入換で残した在線を消すまでの時間（実時間 15分）。X線入換などで残した在線の持ち主（同じ接続・同じ乗務員）が参加していないまま、
    /// これだけたったら、持ち主が戻るのを待つのをあきらめて在線を消す。
    /// </summary>
    public static readonly TimeSpan ParkedGhostOrphan = TimeSpan.FromMinutes(15);
}
