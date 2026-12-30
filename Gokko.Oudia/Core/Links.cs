namespace Gokko.Oudia;

/// <summary>
/// 車両のつながり。OuDiaSecond と同じく、列車どうしは「次列車接続」「前列車接続」の指定だけで、相手の列番は書かれていないので、
/// 同じ駅の同じ線で、発車（増結）の前に直前に着いた列車（切り離した車両）を相手にする。
/// </summary>
public sealed class Links
{
    /// <summary>車両が駅に残る側。Release は、途中の駅か終点で切り離した車両。</summary>
    public sealed record End(Row Row, int Station, bool Release, int? Time, StationTrack From, List<(StationTrack Track, int? Time)> Path, bool Explicit, bool Leaves)
    {
        public StationTrack At => Path.Count > 0 ? Path[^1].Track : From;
        /// <summary>つながる線に入った時刻（入換があれば、最後の入換が終わる時刻）。</summary>
        public int? Ready => Path.Count > 0 && (Until ?? Path[^1].Time) is { } t ? t : Time;
        /// <summary>最後の入換が終わる時刻。</summary>
        public int? Until { get; init; }
    }

    /// <summary>車両が出る側。Couple は、停車中の列車に増結する車両。</summary>
    public sealed record Start(Row Row, int Station, bool Couple, int? Time, StationTrack At, List<(StationTrack Track, int? Time)> Path, bool Explicit, string Unyo, Op? Op)
    {
        /// <summary>つながる線から動く時刻（発車前の入換があれば、最初の入換の時刻）。</summary>
        public int? Ready => Path.Count > 0 && Path[0].Time is { } t ? t : Time;
    }

    public List<(End End, Start Start, bool Guess)> All { get; } = new();
    public List<End> Ends { get; } = new();
    public List<Start> Starts { get; } = new();

    private readonly Dictionary<Row, (End End, Start Start, bool Guess)> _pred = new(), _next = new();

    /// <summary>前の列車（増結の相手は含まない）。</summary>
    public (End End, Start Start, bool Guess)? Pred(Row r) => _pred.TryGetValue(r, out var x) ? x : null;
    public (End End, Start Start, bool Guess)? Next(Row r) => _next.TryGetValue(r, out var x) ? x : null;

    /// <summary>つながりが書かれていない列車（駅作業のない列車）も、もう一方の列車に書いてあれば、時刻の近い列車とつなぐ。その時間差の上限。</summary>
    private const int LooseGap = 3 * 3600;

    /// <param name="known">所定のつながり。両方の列車がそのまま残っていれば、間に列車を追加しても所定の相手どうしのままにする。</param>
    /// <param name="loose">追加した列車・区間を変えた列車か（駅作業が書かれていなくても、つながりを推測する列車）。</param>
    public Links(Oud2Sheet sheet, Func<Row, bool> loose, Links? known = null)
    {
        foreach (var r in sheet.Rows)
        {
            Cell a = r.Cells[r.First], b = r.Cells[r.Last];
            Starts.Add(NewStart(r, r.First, false, r.StartTime, a.Track, r.Before, null));
            Ends.Add(NewEnd(r, r.Last, false, r.EndTime, b.Track, r.After));
            foreach (var (st, op) in r.Couplings)
            {
                var c = r.Cells[st];
                if (op.Type == 1) Starts.Add(NewStart(r, st, true, op.Time ?? c.Arr ?? c.Dep, c.Track, op.Nested, op));
                else Ends.Add(NewEnd(r, st, true, op.Time ?? c.Arr ?? c.Dep, c.Track, op.Nested));
            }
        }
        var usedEnd = new HashSet<End>(ReferenceEqualityComparer.Instance);
        var usedStart = new HashSet<Start>(ReferenceEqualityComparer.Instance);
        void Join(End e, Start s, bool guess)
        {
            usedEnd.Add(e);
            usedStart.Add(s);
            var link = (e, s, guess);
            All.Add(link);
            if (!s.Couple) _pred[s.Row] = link;
            if (!e.Release) _next[e.Row] = link;
        }
        if (known != null)
        {
            var ends = Ends.Where(e => e.Explicit && e.Ready != null).ToLookup(e => (e.Row.Number, e.Release, e.Station));
            var starts = Starts.Where(s => s.Explicit && s.Ready != null).ToLookup(s => (s.Row.Number, s.Couple, s.Station));
            foreach (var (e0, s0, _) in known.All)
                if (ends[(e0.Row.Number, e0.Release, e0.Station)].FirstOrDefault() is { } e && starts[(s0.Row.Number, s0.Couple, s0.Station)].FirstOrDefault() is { } s
                    && e.At.Key == s.At.Key && DayTime.Mod(s.Ready!.Value - e.Ready!.Value) <= DayTime.DaySec / 2) Join(e, s, false);
        }
        void Match(Func<Start, bool> starts, Func<End, bool> ends, int limit, bool guess)
        {
            var pool = Ends.Where(e => ends(e) && !usedEnd.Contains(e) && e.Ready != null).ToLookup(e => (e.Station, e.At.Key));
            foreach (var s in Starts.Where(s => starts(s) && !usedStart.Contains(s) && s.Ready != null).OrderBy(s => DayTime.Day(s.Ready!.Value)))
            {
                var e = pool[(s.Station, s.At.Key)].Where(e => !usedEnd.Contains(e) && e.Row != s.Row && (!guess || loose(s.Row) || loose(e.Row)))
                    .Select(e => (E: e, Gap: DayTime.Mod(s.Ready!.Value - e.Ready!.Value))).Where(x => x.Gap <= limit).OrderBy(x => x.Gap).FirstOrDefault().E;
                if (e == null) continue;
                Join(e, s, guess);
            }
        }
        Match(s => s.Explicit, e => e.Explicit, DayTime.DaySec / 2, false);
        Match(s => s.Explicit, e => !e.Leaves, LooseGap, true);
        Match(s => !s.Explicit && !s.Leaves() && loose(s.Row), e => e.Explicit, LooseGap, true);
    }

    private static Start NewStart(Row r, int st, bool couple, int? time, StationTrack cell, List<Op> ops, Op? op)
    {
        // 発車前の入換の番線は、入換の元の線（最後の入換で発車の番線に入る）
        var shunts = ops.Where(o => o.Type == 0 && o.Track != null).ToList();
        var path = shunts.Select((o, i) => (i + 1 < shunts.Count ? shunts[i + 1].Track! : cell, o.Time)).ToList();
        var link = ops.LastOrDefault(o => o.Type is 3 or 5);
        return new Start(r, st, couple, time, shunts.Count > 0 ? shunts[0].Track! : cell, path, link?.Type == 5, link?.Number ?? "", op);
    }

    private static End NewEnd(Row r, int st, bool release, int? time, StationTrack cell, List<Op> ops)
    {
        var link = ops.LastOrDefault(o => o.Type is 3 or 5);
        return new End(r, st, release, time, cell, ops.Where(o => o.Type == 0 && o.Track != null).Select(o => (o.Track!, o.Time)).ToList(), link?.Type == 5, link?.Type == 3) { Until = ops.LastOrDefault(o => o.Type == 0)?.Until };
    }
}

file static class StartExtensions
{
    /// <summary>出区（前の列車がない）と書いてあるか。</summary>
    public static bool Leaves(this Links.Start s) => !s.Explicit && (s.Couple ? s.Op!.Nested : s.Row.Before).Any(o => o.Type == 3);
}
