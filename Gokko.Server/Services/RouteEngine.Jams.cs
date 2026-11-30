using System.Text;

namespace Gokko.Server.Services;

// 詰まり（列車どうしが輪になって互いに待ち、だれも動けない形）を見つけて、ほどく。
// ・待ちの理由（場内・出発・入換の待ち）に出ている列車を「待っている相手」として、列車の間の待ちの輪を毎周期さがす
// ・輪が30秒続いたら詰まりとみなす（進路を取る途中の一瞬の輪では動かさない）
// ・サーバーが自分で決めた待ち（始発の発車待ち・入換の出発を先に・単線の対向列車を先に通す・順番待ちなど）は、
//   詰まりなら、司令員がいてもいなくても待たない（決まりどうしの食い違い。どちらかが待たないと、だれも動けない）
// ・ただしダイヤの順（自動の出発順序・単線区間の走行順）は、追い越し・行き違いの駅を変えることになるので、司令員がいなければだけほどく（SkipOrderForJam）
// ・司令員（人）が入れた指示による待ち（手で決めた出発順序・走行順・接続）は、司令員がいなければ、詰まりの分だけ指示を直して出す。
//   司令員がいれば直さない。進路を取る順番の表に「詰まり」と出し、記録に輪を書いて、司令員に直してもらう
// ・在線・進路の重なりなど、物の上で動けない待ちは、ここでは外さない（輪のほかの待ちを外して動かす）
public sealed partial class RouteEngine
{
    /// <summary>輪がこれだけ続いたら詰まりとみなす。</summary>
    private static readonly TimeSpan JamAfter = TimeSpan.FromSeconds(30);

    /// <summary>詰まりの輪に入っている列車 → 輪の番号（同じ番号どうしが互いに待っている）。</summary>
    private Dictionary<string, int> _jamGroup = new();

    /// <summary>輪の番号 → 輪の列車と、それぞれの待ちの理由（記録・画面用）。</summary>
    private Dictionary<int, List<(string Train, string Wait)>> _jamMembers = new();

    /// <summary>列車が輪に入り続けている、最初の時刻（UTC）。輪から抜けたら消す。</summary>
    private readonly Dictionary<string, DateTime> _jamSince = new();

    /// <summary>サーバーの決まりの待ちを、詰まりのために外した組（待つ列車・駅・相手）。待つ列車がその駅を抜けるまで外したまま（毎周期ゆれないように）。</summary>
    private readonly HashSet<(string Waiter, string Station, string Other)> _jamSkipped = new();

    /// <summary>記録に書いた詰まりの輪（同じ輪を何度も書かない）。</summary>
    private readonly HashSet<string> _jamNoted = new();

    /// <summary>
    /// 待ちの理由の文 why に、列番 train が列番として出ているか（「回803A」の中の「803A」は数えない）。
    /// 列番の前は、文の頭・「（」・「・」・空白・「、」、後ろは、文の終わり・「）」・空白・「・」・「が」・「の」・「、」だけを区切りとする。
    /// </summary>
    internal static bool NamedIn(string why, string train)
    {
        if (train.Length == 0 || why.Length < train.Length) return false;
        for (var i = why.IndexOf(train, StringComparison.Ordinal); i >= 0; i = why.IndexOf(train, i + 1, StringComparison.Ordinal))
        {
            var before = i == 0 || why[i - 1] is '（' or '・' or ' ' or '、' or '(';
            var j = i + train.Length;
            var after = j == why.Length || why[j] is '）' or ' ' or '・' or 'が' or 'の' or '、' or ')';
            if (before && after) return true;
        }
        return false;
    }

    /// <summary>列車がいま待っている理由（まだ抜けていない駅の、場内・出発・入換の待ち）。</summary>
    private static IEnumerable<string> CurrentWaits(TrainRun run)
    {
        foreach (var s in run.Stations)
        {
            if (s.Done) continue;
            if (s.Arrive == GroupState.Waiting && s.ArriveWait.Length > 0) yield return s.ArriveWait;
            if (s.Depart == GroupState.Waiting && s.DepartWait.Length > 0) yield return s.DepartWait;
            if (s.Shunt == GroupState.Waiting && s.ShuntWait.Length > 0) yield return s.ShuntWait;
        }
    }

    /// <summary>
    /// 毎周期、進路の判断のあとで、待ちの輪をさがす（強く結びついた組。Tarjan の方法）。2本以上の組を輪とする。
    /// 司令員が出勤していて、人の指示が入った輪なら、記録に1度だけ書く。
    /// </summary>
    private void UpdateJams(DateTime now)
    {
        var runs = _runs.Values.Where(r => r.HasPosition && r.Train.Length > 0).GroupBy(r => r.Train).Select(g => g.First()).ToList();
        var names = runs.Select(r => r.Train).ToList();
        var edges = new Dictionary<string, List<string>>();
        var waitText = new Dictionary<string, string>();
        foreach (var r in runs)
        {
            var targets = new HashSet<string>();
            var texts = new List<string>();
            foreach (var w in CurrentWaits(r))
            {
                var hit = names.Where(n => n != r.Train && NamedIn(w, n)).ToList();
                if (hit.Count == 0) continue;
                targets.UnionWith(hit);
                texts.Add(w);
            }
            edges[r.Train] = targets.ToList();
            waitText[r.Train] = string.Join(" / ", texts);
        }

        // Tarjan（列車は数十本なので、再帰で足りる）
        var index = new Dictionary<string, int>();
        var low = new Dictionary<string, int>();
        var onStack = new HashSet<string>();
        var stack = new Stack<string>();
        var groups = new List<List<string>>();
        var next = 0;
        void Visit(string v)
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
            var g = new List<string>();
            string x;
            do { x = stack.Pop(); onStack.Remove(x); g.Add(x); } while (x != v);
            if (g.Count >= 2) groups.Add(g);
        }
        foreach (var n in names) if (!index.ContainsKey(n)) Visit(n);

        var group = new Dictionary<string, int>();
        var members = new Dictionary<int, List<(string, string)>>();
        for (var i = 0; i < groups.Count; i++)
        {
            members[i] = groups[i].Select(t => (t, waitText.GetValueOrDefault(t, ""))).ToList();
            foreach (var t in groups[i]) group[t] = i;
        }
        _jamGroup = group;
        _jamMembers = members;
        foreach (var t in _jamSince.Keys.Where(t => !group.ContainsKey(t)).ToList()) _jamSince.Remove(t);
        foreach (var t in group.Keys) _jamSince.TryAdd(t, now);

        // 外した組は、待つ列車がその駅を抜けたら（列車がいなくなったら）片づける
        _jamSkipped.RemoveWhere(k => RunByTrain(k.Waiter) is not { } w || w.Stations.FirstOrDefault(s => s.St.Id == k.Station) is not { Done: false });
        _jamNoted.RemoveWhere(k => !group.Keys.Any(t => k.Contains($"[{t}]", StringComparison.Ordinal)));

        // 続いている輪は、記録に1度だけ書く（司令員が見て直せるように。不在なら、ほどいたことも別に書く）
        foreach (var (id, list) in members)
        {
            if (list.Any(m => now - _jamSince[m.Item1] < JamAfter)) continue;
            var key = string.Concat(list.Select(m => $"[{m.Item1}]").Order());
            if (!_jamNoted.Add(key)) continue;
            RouteLogLine(now, $"詰まり: {JamText(id)}" + (AutoInstructionRule.MayOverridePerson(_crew) ? "" : "（司令員が出勤中。手で決めた順序・走行順・接続は直しません）"));
        }
    }

    /// <summary>輪の中身（「A（待ちの理由） → B（…）」）。</summary>
    private string JamText(int id)
    {
        if (!_jamMembers.TryGetValue(id, out var list)) return "";
        var sb = new StringBuilder();
        foreach (var (t, w) in list)
        {
            if (sb.Length > 0) sb.Append("、");
            sb.Append($"{t}（{w}）");
        }
        return sb.ToString();
    }

    /// <summary>列車 train が、30秒以上続いている詰まりの輪に入っていれば、その輪の中身（進路を取る順番の表に出す）。</summary>
    private string? JamOf(string train, DateTime now) =>
        _jamGroup.TryGetValue(train, out var id) && _jamMembers[id].All(m => now - _jamSince[m.Item1] >= JamAfter)
            ? string.Join(" ⇄ ", _jamMembers[id].Select(m => m.Item1)) : null;

    /// <summary>run と other が、同じ詰まりの輪に入っていて、輪が30秒以上続いているか（other が run を、まわりまわって待っている）。</summary>
    private bool InJam(TrainRun run, TrainRun other)
    {
        if (!_jamGroup.TryGetValue(run.Train, out var a) || !_jamGroup.TryGetValue(other.Train, out var b) || a != b) return false;
        var now = DateTime.UtcNow;
        return _jamMembers[a].All(m => now - _jamSince[m.Item1] >= JamAfter);
    }

    /// <summary>
    /// サーバーの決まりの待ち（what）で、run が駅 st で other を待つのを、詰まりのためにやめるか。やめると決めたら、その駅を抜けるまでやめたまま。
    /// 司令員の在・不在は見ない（決まりどうしの食い違いなので、いつでもほどく）。
    /// </summary>
    private bool SkipForJam(TrainRun run, StationRun st, TrainRun other, string what)
    {
        var key = (run.Train, st.St.Id, other.Train);
        if (_jamSkipped.Contains(key)) return true;
        if (!InJam(run, other)) return false;
        _jamSkipped.Add(key);
        RouteLogLine(DateTime.UtcNow, $"詰まりをほどく: {run.Train} {st.St.Name} は {other.Train} を待たない（{what}。{JamText(_jamGroup[run.Train])}）");
        return true;
    }

    /// <summary>
    /// ダイヤの順（自動の出発順序・単線区間の走行順）で run が other を待つのを、詰まりのためにやめるか。
    /// 追い越し・行き違いの駅を変えるのは司令員のすること（ユーザーが決めた。2026-11-30）なので、司令員の出勤中はやめない
    /// （「詰まり」と出して司令員が直す）。司令員がいなければ、ほかのサーバーの決まりと同じくほどく。
    /// </summary>
    private bool SkipOrderForJam(TrainRun run, StationRun st, TrainRun other, string what) =>
        _jamSkipped.Contains((run.Train, st.St.Id, other.Train)) || AutoInstructionRule.MayOverridePerson(_crew) && SkipForJam(run, st, other, what);

    /// <summary>
    /// 手で決めた並び（出発順序・走行順）で run が other を待っていて、それが詰まりの輪なら、司令員がいなければ、
    /// 並びの中で run を other のすぐ前へ動かす（ほかの列車の前後はそのまま）。直したら true。司令員がいれば何もしない（false）。
    /// 直すのは、run と other の両方が入っていて、other が先の並び（駅の出発順序と、その駅の単線区間の走行順）だけ。
    /// </summary>
    private bool FixJammedOrder(TrainRun run, StationRun st, TrainRun other, string? sectionTo = null)
    {
        if (!InJam(run, other) || !AutoInstructionRule.MayOverridePerson(_crew)) return false;
        var fixedAny = false;
        var src = InstructionSource.StuckOrderFix;

        if (_central.Order(st.St.Id, run.Dir) is { } o && MoveBefore(o, run.Train, other.Train) is { } no
            && AutoInstructionRule.MayChange(src, _central.OrderMark(st.St.Id, run.Dir), _crew, untangle: true))
        {
            _central.SetOrder(st.St.Id, run.Dir, no, src);
            fixedAny = true;
        }
        foreach (var nb in sectionTo != null ? new[] { sectionTo } : SingleTrackNeighbors(st.St.Id).ToArray())
            if (_central.SectionOrder(st.St.Id, nb) is { } so && MoveBefore(so, run.Train, other.Train) is { } nso
                && AutoInstructionRule.MayChange(src, _central.SectionOrderMark(st.St.Id, nb), _crew, untangle: true))
            {
                _central.SetSectionOrder(st.St.Id, nb, nso, src);
                fixedAny = true;
            }

        if (fixedAny)
            _log.Note($"{src.Label}: {run.Train} を {st.St.Name} で {other.Train} より先にしました（司令員不在。手で決めた順で {other.Train} を待つと、互いに待って動けないため: {JamText(_jamGroup[run.Train])}）");
        return fixedAny;
    }

    /// <summary>
    /// 単線区間の両端で、互いに相手の番線にいる・向かう詰まり（ダイヤ運転中はダイヤの番線を選び直さないので、ずっとほどけなかった）。
    /// 次の駅 next の run の番線が、サーバーが決めた番線（ダイヤ・所定・空き番線）なら、相手 other が使わない空いている番線に選び直す。
    /// 司令員・駅扱いが入れた番線は触らない（司令員がいなければ UndoStuckTrackChange が取り消す）。選び直したら true。
    /// 番線を変えるので、司令員の出勤中はしない（出勤中はサーバーが番線を勝手に変えない決まり。進路を取る順番の表に「詰まり」と出す）。
    /// </summary>
    private bool RechooseForJam(TrainRun run, string next, TrainRun other)
    {
        if (run.Stations.FirstOrDefault(s => s.St.Id == next && !s.Done) is not { Track: { } cur } ns) return false;
        if (!AutoInstructionRule.MayOverridePerson(_crew)) return false;
        if (!ns.Locked || ns.IsStart || ns.Passing || ns.ForceArrive || ns.ForceDepart || ns.ShuntFrom != null || ns.CouplePartner != null || ns.CoupleWaiting != null) return false;
        if (ns.TrackSource is not ("ダイヤ" or "所定" or "空き番線") || _central.TrackOverride(run.Train, next) != null) return false;
        if (run.Requests.Any(r => r.Station == ns && !r.Released && r.CancelledUtc == null)) return false;

        bool Taken(int t) =>
            _runs.Values.Any(o => o != run && o.Stations.Any(s => s.St.Id == next && !s.Done && !IsCutOff(o, s) && s.Track == t))
            || ns.St.TrackCircuit.TryGetValue(t, out var tc) && _runs.Values.Any(o => o != run && o.Player.TrackCircuits.Contains(tc));
        var routes = ns.St.Routes[run.Dir];
        var candidates = ns.Terminal ? ns.Options : routes.ThroughTracks.Where(ns.Options.Contains).ToList();
        if (candidates.FirstOrDefault(t => t != cur && !Taken(t)) is not (> 0 and var alt)) return false;

        (ns.Track, ns.TrackSource) = (alt, "空き番線（詰まり）"); // CanRechoose の外の印（毎周期ダイヤの番線に戻さない）
        ResolvePaths(run, ns);
        _log.Note($"番線変更: {run.Train} {ns.St.Name} {cur}番線 → {alt}番線（司令員不在。詰まり: {other.Train} と互いに相手の番線を待って動けないため、空いている番線へ）");
        return true;
    }

    /// <summary>list で other が train より先なら、train を other のすぐ前へ動かした並び。そうでなければ null。</summary>
    private static List<string>? MoveBefore(IReadOnlyList<string> list, string train, string other)
    {
        var (i, j) = (IndexOf(list, train), IndexOf(list, other));
        if (i < 0 || j < 0 || j > i) return null;
        var res = list.ToList();
        res.RemoveAt(i);
        res.Insert(j, train);
        return res;

        static int IndexOf(IReadOnlyList<string> l, string t)
        {
            for (var k = 0; k < l.Count; k++) if (l[k] == t) return k;
            return -1;
        }
    }
}
