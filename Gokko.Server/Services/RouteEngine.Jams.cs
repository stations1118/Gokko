using System.Text;

namespace Gokko.Server.Services;

// 詰まり（列車どうしが輪になって互いに待ち、だれも動けない形）を見つけて、ほどく。入口は1つ、決まりは1つの表（JamRules）。
// ・待ちの理由（場内・出発・入換の待ち）に出ている列車を「待っている相手」として、列車の間の待ちの輪を毎周期さがす（UpdateJams）
// ・輪が30秒続いたら詰まりとみなす（進路を取る途中の一瞬の輪では動かさない）
// ・待ちの関数は、詰まりに入った待ちを見つけたら、種類（JamWait）を渡して候補に挙げるだけ（JamSkip・JamRechoose・OfferJamFix）。
//   その場では外さない・直さない
// ・毎周期の終わり（UpdateJams のあと）に、ResolveJams が輪ごとに、決まった順（JamWait の並び）で候補を試し、効いた手当てを1つだけ効かせる。
//   記録も同じ形で書く（「自動（手当ての名前）: 何をしたか（司令員不在。訳）」）
// ・外してよいか・直してよいかは、種類ごとの決まり（AutoInstructionRule.MayUntangle）だけで決まる（ユーザーが決めた。2026-11-30）:
//   サーバーの決まりの待ち（始発の発車待ち・入換の出発を先に・単線の対向列車を先に通す・順番待ちなど）は、司令員がいてもいなくても外す
//   ダイヤの順（自動の出発順序・単線区間の走行順）の待ちは、追い越し・行き違いの駅を変えることになるので、司令員がいなければだけ外す
//   指示（手で決めた出発順序・走行順・番線・接続・手動進路の取消の抑止、サーバーが決めた番線）は、司令員がいなければだけ直す
//   司令員がいれば直さない。進路を取る順番の表に「詰まり」と出し、記録に輪を書いて、司令員に直してもらう
// ・在線・進路の重なりなど、物の上で動けない待ちは、ここでは外さない（輪のほかの待ちを外して動かす）
public sealed partial class RouteEngine
{
    /// <summary>輪がこれだけ続いたら詰まりとみなす（WaitLimits.JamRing。手動進路の取消の抑止を外すのも同じ時間）。</summary>
    private static readonly TimeSpan JamAfter = WaitLimits.JamRing;

    /// <summary>詰まりの輪に入っている列車 → 輪の番号（同じ番号どうしが互いに待っている）。</summary>
    private Dictionary<string, int> _jamGroup = new();

    /// <summary>輪の番号 → 輪の列車と、それぞれの待ちの理由（記録・画面用）。</summary>
    private Dictionary<int, List<(string Train, string Wait)>> _jamMembers = new();

    /// <summary>列車が輪に入り続けている、最初の時刻（UTC）。輪から抜けたら消す。</summary>
    private readonly Dictionary<string, DateTime> _jamSince = new();

    /// <summary>サーバーの決まりの待ち・ダイヤの順の待ちを、詰まりのために外した組（待つ列車・駅・相手）。待つ列車がその駅を抜けるまで外したまま（毎周期ゆれないように）。</summary>
    private readonly HashSet<(string Waiter, string Station, string Other)> _jamSkipped = new();

    /// <summary>記録に書いた詰まりの輪（同じ輪を何度も書かない）。</summary>
    private readonly HashSet<string> _jamNoted = new();

    /// <summary>
    /// 詰まりに入った待ちの種類。並びが、輪ごとに手当てを試す順（上ほど先）。
    /// 軽いもの（サーバーが自分で決めた待ちを外す）から試し、人の指示を直すのは後にする。
    /// </summary>
    private enum JamWait
    {
        /// <summary>サーバーの決まりの待ち → その待ちを外す（駅を抜けるまで）。</summary>
        ServerRule,

        /// <summary>ダイヤの順（自動の出発順序・単線区間の走行順）の待ち → その待ちを外す（駅を抜けるまで）。</summary>
        DiaOrder,

        /// <summary>手で決めた出発順序・走行順の待ち → 両方が入った並びを全部、待つ列車を先にそろえる。</summary>
        ManualOrder,

        /// <summary>単線の両端で、サーバーが決めた番線を互いにふさぐ → 空いている番線に選び直す。</summary>
        ServerTrack,

        /// <summary>人が入れた番線に対向列車がいて、互いに待つ → 番線の指示を取り消して選び直す。</summary>
        PersonTrack,

        /// <summary>接続待ち（詰まりの形・待つ上限を超えた遅れ） → 接続を切る。</summary>
        Connection,

        /// <summary>手動進路の取消で入った抑止の列車を、ほかの列車が待つ → その抑止を外す。</summary>
        CancelHold
    }

    /// <summary>
    /// 種類ごとの決まり（1つの表）。Kind: 外してよいか（AutoInstructionRule.MayUntangle の分け方）、Name: 記録に出す手当ての名前、
    /// EventLog: 出来事の記録（司令用管理画面）に書くか（false は進路の記録だけ。指示を変えない待ちの外しは数が多いので）。
    /// </summary>
    private static readonly IReadOnlyDictionary<JamWait, (JamWaitKind Kind, string Name, bool EventLog)> JamRules =
        new Dictionary<JamWait, (JamWaitKind, string, bool)>
        {
            [JamWait.ServerRule] = (JamWaitKind.ServerRule, "詰まりの待ちの外し", false),
            [JamWait.DiaOrder] = (JamWaitKind.DiaOrder, "詰まりのダイヤの順の外し", false),
            [JamWait.ManualOrder] = (JamWaitKind.Instruction, InstructionSource.StuckOrderFix.Name, true),
            [JamWait.ServerTrack] = (JamWaitKind.Instruction, "詰まりの番線の選び直し", true),
            [JamWait.PersonTrack] = (JamWaitKind.Instruction, InstructionSource.StuckTrackUndo.Name, true),
            [JamWait.Connection] = (JamWaitKind.Instruction, InstructionSource.StuckConnectionCut.Name, true),
            [JamWait.CancelHold] = (JamWaitKind.Instruction, InstructionSource.ManualRouteCancel.Name, true),
        };

    /// <summary>効かせた手当て1件の記録（何をしたか・訳）。</summary>
    private sealed record JamDone(string Body, string Reason);

    /// <summary>手当ての候補。Train・Other: どの輪の候補か（Train が輪にいなければ Other の輪、どちらもいなければ Train だけの組）。Apply: 効かせる（効かなければ空）。</summary>
    private sealed record JamFix(JamWait Wait, string Train, string? Other, Func<List<JamDone>> Apply);

    /// <summary>この周期に挙がった手当ての候補（挙がった順）。ResolveJams で片づける。</summary>
    private readonly List<JamFix> _jamFixes = new();
    private readonly HashSet<(JamWait, string)> _jamFixKeys = new();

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
    /// 続いている輪は記録に1度だけ書き、そのあと、この周期に挙がった手当ての候補を片づける（ResolveJams）。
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
            RouteLogLine(now, $"詰まり: {JamText(id)}"
                + (AutoInstructionRule.MayUntangle(JamWaitKind.Instruction, _crew) ? "" : "（司令員が出勤中。サーバーの決まりの待ちのほかは、ダイヤの順・手で決めた順序・走行順・番線・接続・抑止を直しません）"));
        }

        ResolveJams(now);
    }

    /// <summary>
    /// 毎周期の終わりに、この周期に挙がった手当ての候補を、輪ごとに決まった順（JamWait の並び。同じ種類なら挙がった順）で試し、
    /// 効いた手当てを輪ごとに1つだけ効かせる（同じ輪に、いくつもの手当てが同じ周期に重ねて効かないように）。
    /// 外してよいか・直してよいかは JamRules の種類と AutoInstructionRule.MayUntangle だけで決める。記録の形もここでそろえる。
    /// </summary>
    private void ResolveJams(DateTime now)
    {
        if (_jamFixes.Count == 0) return;
        var fixes = _jamFixes.OrderBy(f => f.Wait).ToList(); // OrderBy は安定（同じ種類なら挙がった順）
        _jamFixes.Clear();
        _jamFixKeys.Clear();
        var settled = new HashSet<string>();
        foreach (var f in fixes)
        {
            var group = _jamGroup.TryGetValue(f.Train, out var g) || f.Other != null && _jamGroup.TryGetValue(f.Other, out g) ? $"輪{g}" : $"列車{f.Train}";
            if (settled.Contains(group)) continue;
            var rule = JamRules[f.Wait];
            if (!AutoInstructionRule.MayUntangle(rule.Kind, _crew)) continue; // 出勤中は「詰まり」と出したまま（司令員が直す）
            var done = f.Apply();
            if (done.Count == 0) continue; // 効かなければ、次の手当てを試す
            settled.Add(group);
            var duty = AutoInstructionRule.MayOverridePerson(_crew) ? "司令員不在" : "司令員が出勤中でも外す。サーバーの決まりの待ち";
            foreach (var d in done)
            {
                var text = $"自動（{rule.Name}）: {d.Body}（{duty}。{d.Reason}）";
                if (rule.EventLog) _log.Note(text);
                else RouteLogLine(now, text);
            }
        }
    }

    /// <summary>手当ての候補を挙げる（同じ種類・同じ key は1周期に1つ）。効かせるかは ResolveJams が決める。</summary>
    private void OfferJamFix(JamWait wait, string key, string train, string? other, Func<List<JamDone>> apply)
    {
        if (_jamFixKeys.Add((wait, key))) _jamFixes.Add(new JamFix(wait, train, other, apply));
    }

    /// <summary>輪の候補を、効かせる時（ResolveJams。輪をさがし直したあと）にも、run と other がまだ同じ輪で30秒以上続いているときだけ効かせる。</summary>
    private Func<List<JamDone>> WhileInJam(string run, string other, Func<List<JamDone>> apply) =>
        () => InJam(run, other) ? apply() : [];

    /// <summary>
    /// 詰まりの入口（待ちの関数から呼ぶ）。run が駅 st で other を待つ待ち（種類 wait。ServerRule・DiaOrder・ManualOrder）が、
    /// 30秒以上続く詰まりの輪に入っていれば、手当ての候補に挙げる。その場では外さない（外すのは周期の終わりの ResolveJams）。
    /// 戻り値: この待ちを、もう外してあるか（ServerRule・DiaOrder で、前の周期までに外したもの。駅を抜けるまで外したまま）。
    /// sectionTo: 単線区間の走行順の待ちなら、相手の駅（記録用）。
    /// </summary>
    private bool JamSkip(JamWait wait, TrainRun run, StationRun st, TrainRun other, string what, string? sectionTo = null)
    {
        var key = (run.Train, st.St.Id, other.Train);
        if (wait is JamWait.ServerRule or JamWait.DiaOrder && _jamSkipped.Contains(key)) return true;
        if (!InJam(run, other)) return false;
        Func<List<JamDone>> apply = wait switch
        {
            JamWait.ServerRule or JamWait.DiaOrder => () =>
            {
                _jamSkipped.Add(key);
                var where = sectionTo != null ? $"{st.St.Name}〜{_data.Line.StationName(sectionTo)}" : st.St.Name;
                return [new JamDone($"{run.Train} {where} は {other.Train} を待たない（{what}）", JamLoopText(run.Train))];
            },
            JamWait.ManualOrder => () => FixJammedOrder(run, other),
            _ => throw new ArgumentOutOfRangeException(nameof(wait), wait, "JamSkip で扱わない種類")
        };
        OfferJamFix(wait, $"{run.Train}|{st.St.Id}|{other.Train}", run.Train, other.Train, WhileInJam(run.Train, other.Train, apply));
        return false;
    }

    /// <summary>run が駅 st で other を待つ待ちを、詰まりのためにもう外してあるか（候補には挙げない）。</summary>
    private bool JamSkipped(TrainRun run, StationRun st, TrainRun other) => _jamSkipped.Contains((run.Train, st.St.Id, other.Train));

    /// <summary>
    /// 単線区間の両端で、互いに相手の番線にいる・向かう詰まり（SingleTrackHold から呼ぶ）。30秒以上続く輪なら、番線の選び直し（RechooseForJam）を候補に挙げる。
    /// </summary>
    private void JamRechoose(TrainRun run, string next, TrainRun other)
    {
        if (!InJam(run, other)) return;
        OfferJamFix(JamWait.ServerTrack, $"{run.Train}|{next}", run.Train, other.Train, WhileInJam(run.Train, other.Train, () => RechooseForJam(run, next, other)));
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

    /// <summary>記録の訳に付ける、train の入っている輪（「輪: A（…）、B（…）」）。輪にいなければ空。</summary>
    private string JamLoopText(string train) => _jamGroup.TryGetValue(train, out var id) ? $"輪: {JamText(id)}" : "";

    /// <summary>列車 train が、30秒以上続いている詰まりの輪に入っていれば、その輪の中身（進路を取る順番の表に出す）。</summary>
    private string? JamOf(string train, DateTime now) =>
        _jamGroup.TryGetValue(train, out var id) && _jamMembers[id].All(m => now - _jamSince[m.Item1] >= JamAfter)
            ? string.Join(" ⇄ ", _jamMembers[id].Select(m => m.Item1)) : null;

    /// <summary>run と other が、同じ詰まりの輪に入っていて、輪が30秒以上続いているか（other が run を、まわりまわって待っている）。</summary>
    private bool InJam(TrainRun run, TrainRun other) => InJam(run.Train, other.Train);

    private bool InJam(string run, string other)
    {
        if (!_jamGroup.TryGetValue(run, out var a) || !_jamGroup.TryGetValue(other, out var b) || a != b) return false;
        var now = DateTime.UtcNow;
        return _jamMembers[a].All(m => now - _jamSince[m.Item1] >= JamAfter);
    }

    /// <summary>
    /// 手で決めた並び（出発順序・走行順）で run が other を待っていて、それが詰まりの輪のとき（ResolveJams から。司令員不在のときだけ）、
    /// run と other の両方が入っている手の並びを全部（どの駅の出発順序・どの単線区間の走行順でも）、run が other より先になるようにそろえる
    /// （並びの中で run を other のすぐ前へ動かす。ほかの列車の前後はそのまま）。
    /// 1か所だけ直すと、ほかの区間・駅の並び（other が先のまま）と新しく食い違い、別の輪になるため（2026-11-30 の大渋滞のあと）。
    /// 直した並びごとに1件の記録を返す。直せる並びがなければ空。
    /// </summary>
    private List<JamDone> FixJammedOrder(TrainRun run, TrainRun other)
    {
        var src = InstructionSource.StuckOrderFix;
        var why = $"手で決めた順で {other.Train} を待つと、互いに待って動けないため。{JamLoopText(run.Train)}";
        var done = new List<JamDone>();

        // 駅の出発順序（向きごとの並び。両方が入るのは同じ向きの列車どうしだけ）
        foreach (var id in _data.Stations.Keys)
            foreach (var dir in new[] { Dir.Down, Dir.Up })
                if (_central.Order(id, dir) is { } o && MoveBefore(o, run.Train, other.Train) is { } no
                    && AutoInstructionRule.MayChange(src, _central.OrderMark(id, dir), _crew, untangle: true))
                {
                    _central.SetOrder(id, dir, no, src);
                    var name = _data.Line.StationName(id);
                    done.Add(new JamDone($"{run.Train} を {name} で {other.Train} より先にしました", $"{name} {dir.Label()}の出発順序。{why}"));
                }

        // 単線区間の走行順（どの区間でも）。記録の駅は、run が先に通る方の端
        var sections = _data.SingleTrackSections.Select(p => string.CompareOrdinal(p.Item1, p.Item2) <= 0 ? p : (p.Item2, p.Item1)).Distinct();
        foreach (var (a, b) in sections)
            if (_central.SectionOrder(a, b) is { } so && MoveBefore(so, run.Train, other.Train) is { } nso
                && AutoInstructionRule.MayChange(src, _central.SectionOrderMark(a, b), _crew, untangle: true))
            {
                _central.SetSectionOrder(a, b, nso, src);
                var (ia, ib) = (run.Stations.FindIndex(s => s.St.Id == a), run.Stations.FindIndex(s => s.St.Id == b));
                var near = ia >= 0 && (ib < 0 || ia <= ib) ? a : ib >= 0 ? b : a;
                done.Add(new JamDone($"{run.Train} を {_data.Line.StationName(near)} で {other.Train} より先にしました",
                    $"{_data.Line.StationName(a)}〜{_data.Line.StationName(b)}の走行順。{why}"));
            }
        return done;
    }

    /// <summary>
    /// 単線区間の両端で、互いに相手の番線にいる・向かう詰まり（ダイヤ運転中はダイヤの番線を選び直さないので、ずっとほどけなかった）。
    /// 次の駅 next の run の番線が、サーバーが決めた番線（ダイヤ・所定・空き番線）なら、相手 other が使わない空いている番線に選び直す。
    /// 司令員・駅扱いが入れた番線は触らない（司令員がいなければ UndoStuckTrackChange が取り消す）。選び直したら記録1件、できなければ空。
    /// 番線を変えるので、司令員の出勤中はしない（JamRules で指示の扱い。ResolveJams が出勤中は呼ばない）。
    /// </summary>
    private List<JamDone> RechooseForJam(TrainRun run, string next, TrainRun other)
    {
        if (run.Stations.FirstOrDefault(s => s.St.Id == next && !s.Done) is not { Track: { } cur } ns) return [];
        if (!ns.Locked || ns.IsStart || ns.Passing || ns.ForceArrive || ns.ForceDepart || ns.ShuntFrom != null || ns.CouplePartner != null || ns.CoupleWaiting != null) return [];
        if (ns.TrackSource is not ("ダイヤ" or "所定" or "空き番線") || _central.TrackOverride(run.Train, next) != null) return [];
        if (run.Requests.Any(r => r.Station == ns && !r.Released && r.CancelledUtc == null)) return [];

        bool Taken(int t) =>
            _runs.Values.Any(o => o != run && o.Stations.Any(s => s.St.Id == next && !s.Done && !IsCutOff(o, s) && s.Track == t))
            || ns.St.TrackCircuit.TryGetValue(t, out var tc) && _runs.Values.Any(o => o != run && o.Player.TrackCircuits.Contains(tc));
        var routes = ns.St.Routes[run.Dir];
        var candidates = ns.Terminal ? ns.Options : routes.ThroughTracks.Where(ns.Options.Contains).ToList();
        if (candidates.FirstOrDefault(t => t != cur && !Taken(t)) is not (> 0 and var alt)) return [];

        (ns.Track, ns.TrackSource) = (alt, "空き番線（詰まり）"); // CanRechoose の外の印（毎周期ダイヤの番線に戻さない）
        ResolvePaths(run, ns);
        return [new JamDone($"番線変更: {run.Train} {ns.St.Name} {cur}番線 → {alt}番線",
            $"{other.Train} と互いに相手の番線を待って動けないため、空いている番線へ。{JamLoopText(run.Train)}")];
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
