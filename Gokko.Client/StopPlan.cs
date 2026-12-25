using System.Text.RegularExpressions;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 自動車掌と停目の表示で使う、止まる駅の決め方。ゲームの停車駅の一覧（シナリオ）に、サーバーの予定と列番のダイヤを重ねる。
/// ・ダイヤ運転中は、シナリオで通過でも、列番のダイヤで止まる駅は止まる駅にする（準急のシナリオに普通の列番を入れたとき）
/// ・逆に、シナリオで停車でも、列番のダイヤで通過する駅は止まる駅にしない（停車予告もドア扱いもしない）。
///   シナリオの最初の駅（もう止まっている）・最後の駅（ゲームがそこで終わる）と、運転停車（信号場・引上線など）は残す
/// ・ダイヤにない駅と、ダイヤ運転でないときは、シナリオのまま
/// 自動運転（AutoDriver）には使わない。
/// </summary>
public sealed partial class StopPlan
{
    private List<StationPlanView> _plan = [];
    private List<DiaStopView>? _dia;
    private List<GameStop>? _from, _applied;

    /// <param name="plan">サーバーの予定（進路を扱う駅だけ。臨時停車などを入れたもの）。</param>
    /// <param name="dia">列番のダイヤの駅ごとの停車・通過（臨時停車などを入れたもの）。ダイヤ運転でなければ null。</param>
    public void Set(List<StationPlanView> plan, List<DiaStopView>? dia)
    {
        _plan = plan;
        _dia = dia;
        _from = null;
    }

    /// <summary>ダイヤ・予定の停車種別（"停車"・"運転停車"・"通過"）。どちらにもなければ null。</summary>
    private string? KindOf(string station) =>
        _dia?.FirstOrDefault(d => d.Name == station)?.StopType
        ?? (_plan.FirstOrDefault(p => p.Name == station) is { StopType.Length: > 0 } p ? p.StopType : null);

    /// <summary>止まる駅を直した一覧（並びは元のまま）。元の一覧と予定が同じ間は、前に作ったものを返す。</summary>
    public List<GameStop> Apply(List<GameStop> stops)
    {
        if (_dia == null) return stops;
        if (_applied != null && ReferenceEquals(_from, stops)) return _applied;
        string StationOf(GameStop s) => StopDistance.ParseStopPos(s.StopPosName, s.Name).Station;
        // 同じ駅が引上線と番線で2つあるときは、シナリオで止まる方だけを使う
        var stopping = stops.Where(s => s.Stops).Select(StationOf).ToHashSet();
        var last = stops.FindLastIndex(s => s.Stops);
        _applied = stops.Select((s, i) =>
        {
            var station = StationOf(s);
            var kind = KindOf(station);
            if (!s.Stops) return kind is "停車" or "運転停車" && !stopping.Contains(station) ? s with { Stops = true, ScenarioPasses = true } : s;
            return kind == "通過" && !s.Operation && i != 0 && i != last ? s with { Stops = false } : s;
        }).ToList();
        _from = stops;
        return _applied;
    }

    /// <summary>終着か。scenarioLast は、一覧の最後に止まる駅か。</summary>
    public bool IsTerminal(string station, bool scenarioLast) => scenarioLast || _dia?.FirstOrDefault(d => d.Name == station)?.Terminal == true;

    /// <summary>
    /// 次に止まるのが同じ駅の引上線・別の番線か（終着のホームから入換で動く）。ホームに着いたところで終着として開けたままにせず、乗降のあとに閉める。
    /// stops は <see cref="Apply"/> の一覧、index は今の駅。引上線の停止位置名は「新野崎駅5番上り」「大道寺駅引上上り」の2通りある。
    /// </summary>
    public static bool ShuntsNext(IReadOnlyList<GameStop> stops, int index)
    {
        if (index < 0 || index >= stops.Count) return false;
        var station = StopDistance.ParseStopPos(stops[index].StopPosName, stops[index].Name).Station;
        var next = stops.Skip(index + 1).FirstOrDefault(s => s.Stops);
        if (next == null || station.Length == 0) return false;
        var to = StopDistance.ParseStopPos(next.StopPosName, next.Name).Station;
        return to == station || to == station + "駅引上";
    }

    /// <summary>
    /// 自動車掌に渡す停車種別。scenario はシナリオの停車種別。回送の途中の停車は、シナリオが営業列車でも運転停車とする。
    /// 回送の終着は、折り返して営業列車になることがあるので停車のまま（客扱いしない番線では、番線の側で開けない）。
    /// </summary>
    public string Kind(string station, string scenario, string trainNumber, bool terminal)
    {
        var kind = KindOf(station) ?? scenario;
        return kind == "停車" && !terminal && IsDeadhead(trainNumber) ? "運転停車" : kind;
    }

    /// <summary>客扱いをしない列番か（回送・臨時の回送・試運転・増結車・切り離した車両。サーバーの列番の読み方と同じ）。</summary>
    public static bool IsDeadhead(string trainNumber) => DeadheadPattern().IsMatch(trainNumber.Trim());

    [GeneratedRegex("^(回|臨回|試|連|解)")]
    private static partial Regex DeadheadPattern();
}
