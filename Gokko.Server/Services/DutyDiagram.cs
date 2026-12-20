namespace Gokko.Server.Services;

/// <summary>
/// 勤怠管理の「行路のダイヤ」と「割り当てのない列番」。範囲は館浜〜赤山町（いまの行路表で組んでいる区間）。
/// ・行路ごとに、乗る列車の区間を駅・時刻の点の並びにする（ダイヤグラムの線）。
/// ・行路表の時間（いちばん早い始まり〜いちばん遅い終わり）の中で範囲を走りきる列車のうち、どの行路にも入っていない列車を「行路のない列車」にする。
/// ・行路にある列車でも、範囲の中にどの行路も受け持たない区間（交代で残った区間）があれば、その区間を出す（行路表の時間の外でも）。
/// </summary>
public static class DutyDiagram
{
    public const string StartName = "館浜";
    public const string EndName = "赤山町";

    public sealed record Line(string Train, List<int[]> Points);
    /// <summary>行路のない列車（または交代で残った区間。Part = true）。DepIsArr: 始まりの時刻が着時刻（画面に「着」と出す）。</summary>
    public sealed record Uncovered(string Train, string Type, string From, string To, int Dep, int Arr, List<int[]> Points, bool Part, bool DepIsArr);

    public static int? Sec(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var p = text.Trim().Split(':');
        if (p.Length < 2 || !int.TryParse(p[0], out var h) || !int.TryParse(p[1], out var m)) return null;
        return h * 3600 + m * 60 + (p.Length > 2 && int.TryParse(p[2], out var s) ? s : 0);
    }

    /// <summary>
    /// 行路で使う時刻（秒）。4時前は翌日として 24時間を足す（0:30 → 24:30）。
    /// 行路を発車の順に並べる・休憩を入れる・行路のダイヤの時間の幅を決めるときは、0時をまたいでも順が崩れないようこれで読む。
    /// </summary>
    public static int? DaySec(string? text) => Sec(text) is { } v ? (v < 4 * 3600 ? v + 24 * 3600 : v) : null;

    /// <summary>範囲の駅（館浜〜赤山町。線区の並び）。</summary>
    public static List<string> RangeIds(RailData rail)
    {
        var ids = rail.Line.StationIds.ToList();
        var a = ids.FindIndex(x => rail.Line.StationName(x) == StartName);
        var b = ids.FindIndex(x => rail.Line.StationName(x) == EndName);
        if (a < 0 || b < 0) return ids;
        return ids.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1).ToList();
    }

    /// <summary>列車の、from〜to（駅名。null なら範囲の端まで）の点（[駅の段, 秒]）。範囲の外の駅は入れない。</summary>
    public static List<int[]> PointsOf(DiaTrain d, Dictionary<string, int> row, string? from, string? to)
    {
        var stops = d.Stops;
        var i0 = from != null ? stops.FindIndex(s => s.Name == from) : -1;
        var i1 = to != null ? stops.FindLastIndex(s => s.Name == to) : -1;
        if (i0 < 0) i0 = 0;
        if (i1 < 0) i1 = stops.Count - 1;
        var pts = new List<int[]>();
        for (var i = i0; i <= i1 && i < stops.Count; i++)
        {
            var s = stops[i];
            if (s.StationId == null || !row.TryGetValue(s.StationId, out var r)) continue;
            if (DaySec(s.Arr) is { } a) pts.Add([r, a]);
            if (DaySec(s.Dep) is { } b && b != DaySec(s.Arr)) pts.Add([r, b]);
        }

        // 日をまたぐ列車は、前の点より小さくなった時刻に24時間を足す（4時前は DaySec で翌日にしてあるので、ふつうは当たらない）
        for (var k = 1; k < pts.Count; k++)
            if (pts[k][1] < pts[k - 1][1] - 12 * 3600) pts[k][1] += 24 * 3600;
        return pts;
    }

    public static object Build(RailData rail, DutyRoster roster, Func<string, string?> userOf, Func<string, List<string>> extrasOf)
    {
        var range = RangeIds(rail);
        var row = range.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        // 列車ごとに、行路が受け持つ区間（時刻表の駅の並びの番号。乗務・入換。便乗は受け持たない）
        var covered = new Dictionary<string, List<(int From, int To)>>();
        var duties = roster.Duties.Select(d =>
        {
            var lines = d.Items.Where(x => x.Kind != "休憩" && rail.DiaOf(x.Train) != null).Select(x =>
            {
                if (x.Kind != "便乗" && DutyRoster.SectionOf(rail, x) is { } sec)
                {
                    if (!covered.TryGetValue(x.Train, out var list)) covered[x.Train] = list = new();
                    list.Add(sec);
                }

                return new Line(x.Train, PointsOf(rail.DiaOf(x.Train)!, row, x.From, x.To));
            }).Where(l => l.Points.Count > 0).ToList();
            return new { id = d.Id, user = userOf(d.Id), extras = extrasOf(d.Id), lines };
        }).Where(d => d.lines.Count > 0).ToList();
        // 便乗だけの列車も、行路にある列車として数える（一覧に出さない）
        foreach (var d in roster.Duties)
            foreach (var x in d.Items.Where(x => x.Kind == "便乗"))
                covered.TryAdd(x.Train, new());

        var all = duties.SelectMany(d => d.lines).SelectMany(l => l.Points).Select(p => p[1]).ToList();
        int? from = all.Count > 0 ? all.Min() : null, to = all.Count > 0 ? all.Max() : null;

        var uncovered = new List<Uncovered>();
        foreach (var d in rail.Dia.Values)
        {
            // 範囲の中の駅（時刻表の駅の並びの番号）
            var inRange = Enumerable.Range(0, d.Stops.Count).Where(i => d.Stops[i].StationId is { } sid && row.ContainsKey(sid)).ToList();
            if (inRange.Count < 2) continue;
            if (covered.TryGetValue(d.Number, out var secs))
            {
                // 行路にある列車: 受け持つ区間の外の、範囲の中の区間（交代で残った区間）。行路表の時間の外でも出す
                if (secs.Count == 0) continue; // 便乗だけ
                foreach (var (a, b) in Holes(inRange[0], inRange[^1], secs))
                {
                    var pts = PointsOf(d, row, d.Stops[a].Name, d.Stops[b].Name);
                    if (pts.Count < 2) continue;
                    uncovered.Add(new Uncovered(d.Number, d.Type, d.Stops[a].Name, d.Stops[b].Name, pts[0][1], pts[^1][1], pts, true, d.Stops[a].Arr != null));
                }

                continue;
            }

            // 行路のない列車（行路表の時間に範囲を走るもの）
            if (from == null) continue;
            var whole = PointsOf(d, row, null, null);
            if (whole.Count < 2) continue;
            if (whole[0][1] < from || whole[^1][1] > to)
            {
                // 0時をまたいだ時間で比べる
                if (!(whole[0][1] + 86400 >= from && whole[^1][1] + 86400 <= to)) continue;
                foreach (var p in whole) p[1] += 86400;
            }

            uncovered.Add(new Uncovered(d.Number, d.Type, d.Stops[inRange[0]].Name, d.Stops[inRange[^1]].Name, whole[0][1], whole[^1][1], whole, false, d.Stops[inRange[0]].Arr != null));
        }

        return new
        {
            stations = range.Select(id => rail.Line.StationName(id)).ToList(),
            from, to,
            duties,
            uncovered = uncovered.OrderBy(x => x.Dep).ToList()
        };
    }

    /// <summary>first〜last のうち、secs（受け持つ区間）のどれにも入らない区間（2駅以上）。</summary>
    public static List<(int From, int To)> Holes(int first, int last, List<(int From, int To)> secs)
    {
        var holes = new List<(int, int)>();
        var at = first;
        foreach (var (a, b) in secs.Where(s => s.To > s.From).OrderBy(s => s.From))
        {
            if (a > at) holes.Add((at, Math.Min(a, last)));
            at = Math.Max(at, b);
            if (at >= last) break;
        }

        if (at < last) holes.Add((at, last));
        return holes.Where(h => h.Item2 > h.Item1).ToList();
    }
}
