namespace Gokko.Server.Services;

// 詰まりとして知らせる輪を決める（進路を取る順番の表・司令用管理画面の警告・進路の記録）。
// 待ちの輪（UpdateJams）は列車の単位で見るので、行き違いの2本が同じ駅へ両側から走っているだけでも輪になる
// （藤江の 1541 と 回1598S: どちらも、藤江の出発が、藤江へ向かって走ってくる相手を待つ。2本とも藤江に着けば解ける）。
// そこで、輪の中の待ちを列車の段階（駅ごとの場内・入換・出発）に分け、待ちが解けるのに要る相手の段階だけをたどる。
// 段階でたどっても元に戻る輪だけが、相手が動けないと自分も動けない詰まり。
// ・行き違い待ち・接続待ちは、相手がこの駅に着けば解ける。要るのは相手のこの駅の場内までで、その先の出発は要らない
// ・相手の場内が開いていても、進路の上にほかの列車がいれば、その列車がどくまで着けない（進路の上に列車が現れた形）
// ・着く見込みがない（同じ番線に入る）、または何で解けるか決められない待ちは、相手の待ちを全部たどる（詰まりとして知らせる側に倒す）
// ・10分動かないユーザーの列車（StalledUser）が入っている輪は、着く見込みを立てられないので、待ちの輪のまま知らせる
// 知らせるかどうかだけに使う。待ちを外す・指示を直す判断（InJam）と進路の判断には使わない
public sealed partial class RouteEngine
{
    /// <summary>列車の段階。Order は、列車の駅の並び×3＋（0=場内・1=入換・2=出発）。</summary>
    private readonly record struct JamStage(string Train, int Order);

    /// <summary>相手のどの段階まで進めば解けるか決められない待ち（相手の待ちを全部たどる）。</summary>
    private const int AnyStage = int.MaxValue;

    private const int ArriveStage = 0, ShuntStage = 1, DepartStage = 2;

    /// <summary>詰まりとして知らせる列車 → 輪の番号と、続いている最初の時刻（UTC）。輪から抜けたら消す。</summary>
    private readonly Dictionary<string, (int Ring, DateTime Since)> _alertJams = new();

    /// <summary>詰まりとして知らせる輪の番号 → 輪の列車と、それぞれの待ちの理由。</summary>
    private Dictionary<int, List<(string Train, string Wait)>> _alertMembers = new();

    /// <summary>待ちの輪（_jamGroup）のうち、段階でたどっても元に戻る輪を、知らせる輪とする。</summary>
    private void UpdateJamAlerts(List<TrainRun> runs, DateTime now)
    {
        var members = new Dictionary<int, List<(string, string)>>();
        var ring = new Dictionary<string, int>();
        foreach (var list in _jamMembers.Values)
        {
            var names = list.Select(m => m.Train).ToHashSet();
            var group = runs.Where(r => names.Contains(r.Train)).ToList();
            foreach (var trains in group.Any(StalledUser) ? [names] : StageRings(group))
            {
                var n = members.Count;
                members[n] = list.Where(m => trains.Contains(m.Train)).ToList();
                foreach (var t in trains) ring[t] = n;
            }
        }
        _alertMembers = members;
        foreach (var t in _alertJams.Keys.Where(t => !ring.ContainsKey(t)).ToList()) _alertJams.Remove(t);
        foreach (var (t, n) in ring) _alertJams[t] = (n, _alertJams.TryGetValue(t, out var had) ? had.Since : now);
    }

    /// <summary>輪が <see cref="JamAfter"/> 以上続いているか。</summary>
    private bool AlertLasted(int ring, DateTime now) => _alertMembers[ring].All(m => now - _alertJams[m.Train].Since >= JamAfter);

    /// <summary>列車 train が、続いている詰まりの輪に入っていれば、その輪の中身（進路を取る順番の表に出す）。</summary>
    private string? JamOf(string train, DateTime now) =>
        _alertJams.TryGetValue(train, out var a) && AlertLasted(a.Ring, now) ? string.Join(" ⇄ ", _alertMembers[a.Ring].Select(m => m.Train)) : null;

    /// <summary>列車 runs の中で、互いに相手の段階を待って進めない輪（列番の組。2本以上）。</summary>
    private List<HashSet<string>> StageRings(List<TrainRun> runs)
    {
        // 待っている段階 → 解けるのに要る相手と、相手のどの段階までか
        var needs = new Dictionary<JamStage, List<(string Train, int UpTo)>>();
        var waiting = new HashSet<JamStage>(); // 待ちの理由がある段階（進路の上の在線だけで足した段階は入らない）
        foreach (var r in runs)
            for (var i = 0; i < r.Stations.Count; i++)
            {
                var s = r.Stations[i];
                if (s.Done) continue;
                void Wait(int stage, GroupState state, string why)
                {
                    if (state != GroupState.Waiting || why.Length == 0) return;
                    var key = new JamStage(r.Train, i * 3 + stage);
                    foreach (var o in runs.Where(o => o != r && NamedIn(why, o.Train)))
                    {
                        waiting.Add(key);
                        Need(key, o.Train, StageToClear(r, s, stage, why, o));
                    }
                }
                Wait(ArriveStage, s.Arrive, s.ArriveWait);
                Wait(ShuntStage, s.Shunt, s.ShuntWait);
                Wait(DepartStage, s.Depart, s.DepartWait);
                foreach (var stage in new[] { ArriveStage, ShuntStage, DepartStage })
                {
                    var circuits = CircuitsAhead(r, s, stage);
                    foreach (var o in runs.Where(o => o != r && o.Player.TrackCircuits.Any(circuits.Contains)))
                        Need(new JamStage(r.Train, i * 3 + stage), o.Train, StageToLeave(s, o));
                }
            }
        void Need(JamStage key, string train, int upTo)
        {
            if (!needs.TryGetValue(key, out var list)) needs[key] = list = new();
            list.Add((train, upTo));
        }

        // 相手がその段階まで進むには、それより手前の段階も全部済まなければならない
        // 決められない待ちは、相手のいちばん先の待ちまでを全部たどる（途中の、進路の上の在線だけで足した段階も入る）
        var last = waiting.GroupBy(k => k.Train).ToDictionary(g => g.Key, g => g.Max(k => k.Order));
        var edges = needs.ToDictionary(n => n.Key, n => n.Value
            .SelectMany(x => needs.Keys.Where(k => k.Train == x.Train && k.Order <= (x.UpTo == AnyStage ? last.GetValueOrDefault(x.Train, -1) : x.UpTo)))
            .Distinct().ToList());
        return Rings(edges.Keys.ToList(), edges).Select(g => g.Select(k => k.Train).ToHashSet()).Where(g => g.Count >= 2).ToList();
    }

    /// <summary>列車 run の、駅 st の段階 stage の待ち why が解けるのに、相手 o のどの段階まで要るか。</summary>
    private int StageToClear(TrainRun run, StationRun st, int stage, string why, TrainRun o)
    {
        var tag = TagOf(why) is { Wrapped: false } t && t.Train == o.Train ? t : null;
        if (stage == ArriveStage && (tag?.Kind == WaitKind.Occupied || why.StartsWith("進路が重なる（", StringComparison.Ordinal)))
            return StageToLeave(st, o);
        if (stage != DepartStage) return AnyStage;
        // 単線区間の対向列車は、この駅に入れば区間が空く。接続は、相手がこの駅に着けばよい
        var opposing = o.Dir != run.Dir && LeadsToSingleTrack(run, st)
            && (tag?.Kind == WaitKind.Opposing || why.StartsWith("走行順待ち（", StringComparison.Ordinal) || why.StartsWith("ダイヤの列車（", StringComparison.Ordinal));
        return opposing || tag?.Kind == WaitKind.Connection ? StageToReach(st, o) : AnyStage;
    }

    /// <summary>相手 o が、こちらのいる（入る）駅 st に着くのに要る段階。着く見込みがなければ <see cref="AnyStage"/>。</summary>
    private int StageToReach(StationRun st, TrainRun o)
    {
        var i = o.Stations.FindIndex(s => s.St.Id == st.St.Id);
        if (i < 0 || o.Stations[i] is not { Done: false, IsStart: false, Overhang: false, Track: { } track } || track == st.Track) return AnyStage;
        return i * 3 + ArriveStage;
    }

    /// <summary>駅 st の、これから通る回路にいる（進路がかかっている）相手 o が、そこを空けるのに要る段階。駅を出るまで空かないとみなす。</summary>
    private static int StageToLeave(StationRun st, TrainRun o)
    {
        var i = o.Stations.FindIndex(s => s.St.Id == st.St.Id);
        // 出発信号機を過ぎて最後尾だけが残っているなら、その先へ進めないと空かない
        return i >= 0 && o.Stations[i] is { Done: false } os && !DepartedFrom(o, os) ? i * 3 + DepartStage : AnyStage;
    }

    /// <summary>列車 run が駅 st の段階でこれから通る回路。場内は、開く前なら入る予定の進路と番線。入換と出発は、開いているときだけ。</summary>
    private HashSet<string> CircuitsAhead(TrainRun run, StationRun st, int stage)
    {
        var depart = stage == DepartStage;
        if (!depart && (st.IsStart != (stage == ShuntStage) || st.InTrackUtc != null)) return [];
        if ((depart ? st.Depart : stage == ShuntStage ? st.Shunt : st.Arrive) == GroupState.Requested)
            return run.Requests.Where(q => q.Station == st && q.Departure == depart && !q.Released && q.CancelledUtc == null)
                .SelectMany(q => LiveCircuits(run, q)).ToHashSet();
        if (stage != ArriveStage) return [];
        var ahead = Circuits(st.ArrivePath).ToHashSet();
        if (st.Track is { } t && st.St.TrackCircuit.TryGetValue(t, out var platform)) ahead.Add(platform);
        return ahead;
    }

    /// <summary>有向グラフの強く結びついた組（Tarjan の方法。列車は数十本なので、再帰で足りる）。2つ以上の組だけを返す。</summary>
    private static List<List<T>> Rings<T>(List<T> nodes, Dictionary<T, List<T>> edges) where T : notnull
    {
        var index = new Dictionary<T, int>();
        var low = new Dictionary<T, int>();
        var onStack = new HashSet<T>();
        var stack = new Stack<T>();
        var groups = new List<List<T>>();
        var next = 0;
        void Visit(T v)
        {
            index[v] = low[v] = next++;
            stack.Push(v);
            onStack.Add(v);
            foreach (var w in edges[v])
            {
                if (!index.ContainsKey(w)) { Visit(w); low[v] = Math.Min(low[v], low[w]); }
                else if (onStack.Contains(w)) low[v] = Math.Min(low[v], index[w]);
            }
            if (low[v] != index[v]) return;
            var g = new List<T>();
            T x;
            do { x = stack.Pop(); onStack.Remove(x); g.Add(x); } while (!x.Equals(v));
            if (g.Count >= 2) groups.Add(g);
        }
        foreach (var n in nodes) if (!index.ContainsKey(n)) Visit(n);
        return groups;
    }
}
