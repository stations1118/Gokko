using System.Text;

namespace Gokko.Server.Services;

/// <summary>
/// 勤怠管理の「行路を組む」: 列車を選んで、ほかの行路（または新しい行路）へ移す。行路のない列車も入れられる。
/// いまの行路表を写して Data/Duties.{名前}.csv（既定は Duties.edit.csv）に書き、それを行路表として読む（手で作った CSV は書き換えない）。
/// 移したあとの行路は、列車を発車の順に並べ直す。前から隣り合っていた列車の間は、行路表のとおり（休憩・－・交・待・換・なし）に残し、新しく隣り合った間は、5分以上あけば「休憩」を入れる。列車がなくなった行路は消す。
/// 列車と列車の間（間のセル）は、勤怠管理で「自動（なし）・休憩・－・交・待・換」を選べる（SetGap）。自動なら、切れ目の記号は DutyRoster.MarksOf が決める。
/// 交代（Split）: 列車を途中駅で分け、残りの区間を行路のない区間にする（ほかの行路へ移せる）。行路のない列車は、乗る区間と種別（乗務・入換・便乗）を決めて入れられる。
/// 行路表では、間はどれも種別「休憩」の行にし、備考で分ける（「27分」＝休憩、「－16分」＝－、「交5分」＝交、「待16分」＝待、「換5分」＝換（終了駅に移る駅））。
/// 前の書き方の「待機16分」は待、「渡り5分」は換として読む。
/// なし（自動）は行を書かない。種別が「休憩」のままなので、いままでの行路表も、タブレットなど休憩の行を読むところも、そのまま読める。
/// </summary>
public static class DutyEdit
{
    public const string FileName = "Duties.edit.csv";
    private const int BreakSec = 300;

    /// <summary>
    /// 間のセルの種類（"" = なし＝記号は自動）。－＝同じ編成の折返しをそのまま受け持つ、交＝別の乗務員と担当列車を取り替える、待＝担当列車を別の乗務員に渡し、次に乗る列車を待って受け取る、換＝運転してきた列車を降り、次に運転する列車に移る。
    /// </summary>
    public const string GapNone = "", GapBreak = "休憩", GapKeep = "－", GapExchange = "交", GapWait = "待", GapTransfer = "換";

    /// <summary>
    /// 休憩の行の備考から、間の種類を読む（「－」「交」「待」「換」とそのあとの分数（「待16分」）だけ。前の書き方の「待機…」は待、「渡り…」は換）。
    /// ほか（「27分」「仮眠」「待ち合わせ」など手で書いた備考）は休憩。
    /// </summary>
    public static string GapKindOf(string? note)
    {
        var m = GapNote.Match((note ?? "").Trim());
        if (!m.Success) return GapBreak;
        return m.Groups[1].Value switch { "渡り" or "換" => GapTransfer, "待機" or "待" => GapWait, "－" => GapKeep, _ => GapExchange };
    }

    private static readonly System.Text.RegularExpressions.Regex BreakPlain = new(@"^(\d+分|休憩)?$"), BreakMinutes = new(@"(\d+)分", System.Text.RegularExpressions.RegexOptions.RightToLeft);

    /// <summary>
    /// 休憩の行の備考: 手で書いた言葉 label（「仮眠435分（宿泊所）」など）があれば、その中の最後の分数を min に入れ替える（分数のない言葉はそのまま）。
    /// なければ min（わからなければ「休憩」）。
    /// </summary>
    private static string BreakNote(string? label, string min)
    {
        if (string.IsNullOrEmpty(label) || BreakPlain.IsMatch(label)) return min.Length > 0 ? min : GapBreak;
        return min.Length > 0 && BreakMinutes.IsMatch(label) ? BreakMinutes.Replace(label, min, 1) : label;
    }
    private static readonly System.Text.RegularExpressions.Regex GapNote = new(@"^(渡り|待機|－|交|待|換)(\d+分)?$");

    /// <summary>間のセルで選んだ文字を、間の種類にする（なし・自動・半角の "-" は ""。全角の "－" は記号の －。前の呼び名の 渡り・待機 も受ける）。読めなければ null。</summary>
    public static string? GapOf(string? kind) => (kind ?? "").Trim() switch
    {
        "" or "-" or "なし" or "自動" => GapNone,
        "休憩" => GapBreak,
        "－" => GapKeep,
        "交" => GapExchange,
        "待" or "待機" => GapWait,
        "換" or "渡り" => GapTransfer,
        _ => null
    };

    private sealed class Item
    {
        public string Kind = "乗務";
        public string Train = "";
        public string? From;
        public string? To;
        public string Note = "";
        /// <summary>いまの行路表のこの行路に前からある行（false は、ほかの行路から移した行・新しく入れた行）。泊まり行路の翌朝を決めるのに使う</summary>
        public bool Anchored;
        /// <summary>いまの行路表で、この行のすぐ前にあった休憩の行の備考と、その前の列番（休憩の行がなければ null）</summary>
        public string? BreakNote, BreakAfter;
    }

    /// <summary>列車の、from の駅の発車時刻と to の駅の着時刻（秒。4時前は翌日）。わからなければ大きな数。</summary>
    private static (int Dep, int Arr, string? FromName, string? ToName) Span(RailData rail, Item x)
    {
        if (rail.DiaOf(x.Train) is not { } d) return (int.MaxValue, int.MaxValue, x.From, x.To);
        var inLine = d.Stops.Where(s => s.StationId != null && rail.Line.ZoneOfStation(s.StationId) >= 0).ToList();
        if (inLine.Count == 0) inLine = d.Stops;
        var a = x.From != null ? d.Stops.FirstOrDefault(s => s.Name == x.From) ?? inLine[0] : inLine[0];
        var b = x.To != null ? d.Stops.LastOrDefault(s => s.Name == x.To) ?? inLine[^1] : inLine[^1];
        // 列車の途中の駅から乗る（交代）ときは、その駅の着時刻から（RouteEngine.DutySpan と同じ）
        var mid = !ReferenceEquals(a, inLine[0]) && a.Arr != null;
        return (DutyDiagram.DaySec(mid ? a.Arr : a.Dep ?? a.Arr) ?? int.MaxValue, DutyDiagram.DaySec(b.Arr ?? b.Dep) ?? int.MaxValue, a.Name, b.Name);
    }

    /// <summary>
    /// 行路の列車を時刻の順に並べる（Dep・Arr は行路の始まりの日の0時からの秒）。泊まり行路は、翌朝の列車を +1日 にして夜の列車のあとに並べる:
    /// 前からある行は行路表の順に見て、休憩の行を挟んで時刻が30分より前へ戻ったら翌日（夜の列車のあと仮眠して翌朝・翌日の夕方の列車）。
    /// ただし戻りが8時間より短いときは、休憩の備考の分数が翌日として合うときだけ（休憩を挟まない戻り・合わない戻りは、重なりとしてそのまま残す）。
    /// 間の行（休憩・待・交・換）を挟んで8時間より前へ戻ったときも翌日（間の種類は問わない）。
    /// ほかから移した行・新しく入れた行:
    /// 前からある行がもう日をまたいでいれば、その日と翌日のうち、いちばん近い前からある列車のほう（泊まり行路の頭にも、2日目にも足せる）。
    /// まだ日をまたいでいなければ、行路番号に「泊」があれば泊まり行路として、前からある行の始まり（前からある行がなければ、入れる列車の発車の、いちばん長くあいた所のあと）より前に発車する列車を翌日にする。
    /// 「泊」がなければ、翌日のほうが前からある行の時間帯に4時間以上近いときだけ翌日（前からある行がなければ、発車を24時間の輪に並べ、いちばん長くあいた所を行路の外とする）。
    /// どれも1本ずつ決めるので、選んだ順では変わらない。
    /// </summary>
    private static List<(Item x, (int Dep, int Arr, string? FromName, string? ToName) s)> Ordered(RailData rail, List<Item> items, string id)
    {
        const int Day = 24 * 3600, Back = 30 * 60;
        var res = new List<(Item x, (int Dep, int Arr, string? FromName, string? ToName) s)>(items.Count);
        int? last = null, lo = null, hi = null;
        var day = 0;
        var anchors = new List<(int Dep, int End)>();
        (int Dep, int Arr, string? FromName, string? ToName) Shift((int Dep, int Arr, string? FromName, string? ToName) s, int add)
        {
            if (s.Dep == int.MaxValue) return s;
            var arr = s.Arr == int.MaxValue ? int.MaxValue : s.Arr + add < s.Dep + add ? s.Arr + add + Day : s.Arr + add; // 4時をまたぐ列車
            return (s.Dep + add, arr, s.FromName, s.ToName);
        }
        void Seen((int Dep, int Arr, string? FromName, string? ToName) s)
        {
            if (s.Dep == int.MaxValue) return;
            var end = s.Arr == int.MaxValue ? s.Dep : s.Arr;
            lo = Math.Min(lo ?? s.Dep, s.Dep);
            hi = Math.Max(hi ?? end, end);
        }
        foreach (var x in items.Where(x => x.Anchored))
        {
            var s = Span(rail, x);
            if (s.Dep != int.MaxValue && last is { } l && s.Dep + day < l - Back && x.BreakNote != null
                && (s.Dep + day < l - 8 * 3600 || (BreakMinutes.Match(x.BreakNote) is { Success: true } bm && int.Parse(bm.Groups[1].Value) * 60 >= s.Dep + day + Day - l - 3600)))
                day += Day;
            s = Shift(s, day);
            if (s.Dep != int.MaxValue) last = Math.Max(last ?? s.Dep, s.Arr == int.MaxValue ? s.Dep : s.Arr);
            Seen(s);
            if (s.Dep != int.MaxValue) anchors.Add((s.Dep, s.Arr == int.MaxValue ? s.Dep : s.Arr));
            res.Add((x, s));
        }
        var added = items.Where(x => !x.Anchored).Select(x => (x, s: Span(rail, x))).ToList();
        int? cut = null; // 前からある行がないとき: この時刻より前の発車は翌日
        var tomari = id.Contains('泊');
        if (tomari && lo is { } start) cut = start;
        if (lo == null)
        {
            var deps = added.Where(t => t.s.Dep != int.MaxValue).Select(t => t.s.Dep).Order().ToList();
            // 輪の継ぎ目（最後から翌日の最初まで）。泊まり行路は日をまたぐので、継ぎ目は選ばない
            var (gap, at) = deps.Count == 0 || tomari ? (0, -1) : (deps[0] + Day - deps[^1], -1);
            for (var i = 0; i + 1 < deps.Count; i++)
                if (deps[i + 1] - deps[i] > gap) (gap, at) = (deps[i + 1] - deps[i], i);
            if (at >= 0) cut = deps[at + 1];
        }
        int? a0 = lo, b0 = hi;
        foreach (var (x, s0) in added)
        {
            var s = s0;
            if (s.Dep != int.MaxValue)
            {
                if (day > 0)
                {
                    int Near(int t) => anchors.Min(a => t < a.Dep ? a.Dep - t : t > a.End ? t - a.End : 0);
                    if (Near(s.Dep + Day) < Near(s.Dep)) s = Shift(s, Day);
                }
                else if (tomari) { if (cut is { } c0 && s.Dep < c0) s = Shift(s, Day); }
                else if (a0 is { } a && b0 is { } b)
                {
                    int Dist(int t) => t < a ? a - t : t > b ? t - b : 0;
                    if (Dist(s.Dep + Day) + 4 * 3600 <= Dist(s.Dep)) s = Shift(s, Day);
                }
                else if (cut is { } c && s.Dep < c) s = Shift(s, Day);
            }
            res.Add((x, s));
        }
        return res.OrderBy(t => t.s.Dep).ToList();
    }

    /// <summary>
    /// 行路を組む画面の板1枚（行路の中の1行、または行路のない列車・区間）。
    /// Duty があれば、その行路のその列車の行（From・To があれば、その区間の行。交代で同じ列車が2行あるとき）。
    /// Duty がなければ、行路のない列車（From・To は乗る区間。空なら範囲の端から端。Kind は 乗務・入換・便乗）。
    /// </summary>
    public sealed record Pick(string? Duty, string Train, string? From = null, string? To = null, string? Kind = null);

    /// <summary>今までの形（列番だけ）を板にする。</summary>
    public static List<Pick> PicksOf(IEnumerable<string>? trains) => (trains ?? []).Select(t => new Pick(null, t)).ToList();

    /// <summary>行が板 p にあたるか（列番。板に区間・種別があれば、それも同じもの）。</summary>
    private static bool Matches(RailData rail, Item x, Pick p, string key)
    {
        if (x.Train != key) return false;
        if (!string.IsNullOrEmpty(p.Kind) && x.Kind != p.Kind) return false;
        if (string.IsNullOrEmpty(p.From) && string.IsNullOrEmpty(p.To)) return true;
        var s = Span(rail, x);
        return (string.IsNullOrEmpty(p.From) || s.FromName == p.From) && (string.IsNullOrEmpty(p.To) || s.ToName == p.To);
    }

    /// <summary>
    /// 行路のない列車（または列車の一部）の行を作る。乗る区間は from〜to（空なら範囲（館浜〜赤山町）の端から端）。だめなら理由。
    /// 入換は開始駅と終了駅が同じ（「大道寺入換のみ」。終了駅を書かなければ開始駅と同じにする）。乗務・便乗は2駅以上。
    /// </summary>
    private static (Item? Item, string? Error) NewItem(RailData rail, string key, string? from, string? to, string? kind)
    {
        if (rail.DiaOf(key) is not { } d) return (null, $"{key} はダイヤにありません");
        var k = string.IsNullOrWhiteSpace(kind) ? "乗務" : kind.Trim();
        if (k is not ("乗務" or "入換" or "便乗")) return (null, $"種別は「乗務・入換・便乗」から選んでください（{k}）");
        var range = DutyDiagram.RangeIds(rail).ToHashSet();
        var inRange = d.Stops.Where(s => s.StationId != null && range.Contains(s.StationId)).ToList();
        var f = string.IsNullOrWhiteSpace(from) ? null : from.Trim();
        var t = string.IsNullOrWhiteSpace(to) ? null : to.Trim();
        if (k == "入換")
        {
            f ??= t;
            if (f == null) return (null, "入換は、入換をする駅を選んでください");
            t ??= f;
        }

        f ??= inRange.FirstOrDefault()?.Name;
        t ??= inRange.LastOrDefault()?.Name;
        var i0 = f != null ? d.Stops.FindIndex(s => s.Name == f) : -1;
        var i1 = t != null ? d.Stops.FindLastIndex(s => s.Name == t) : -1;
        if (i0 < 0) return (null, $"{key} は {f} を通りません");
        if (i1 < 0) return (null, $"{key} は {t} を通りません");
        if (k == "入換" ? i0 != i1 && f != t : i0 >= i1) return (null, k == "入換" ? "入換は、開始駅と終了駅を同じ駅にしてください" : $"{key} の乗る駅（{f}）は、降りる駅（{t}）より前の駅にしてください");
        return (new Item { Kind = k, Train = d.Number, From = f, To = t }, null);
    }

    /// <summary>
    /// 板 picks を target の行路へ移す（target が空なら newId の新しい行路を作る）。うまくいけば書いたファイル名、だめなら理由。
    /// 行路の中の板は、その行（交代で分けた区間ならその区間だけ）を移す。行路のない列車の板は、乗る区間（From・To）と種別で行を作って入れる。
    /// 列番だけの板（今までの形）は、その列車の行をほかの行路から全部移す（どの行路にもなければ、範囲の端から端で入れる）。
    /// </summary>
    public static (string? File, string? Error, string? Target) Move(string dataDir, RailData rail, DutyRoster roster, List<Pick> picks, string? target, string? newId, string? name = null)
    {
        var (outFile, nameErr) = OutFile(dataDir, roster, name);
        if (outFile == null) return (null, nameErr, null);
        var list = picks.Where(p => RailData.NormalizeTrain(p.Train ?? "").Length > 0).ToList();
        if (list.Count == 0) return (null, "移す列車を選んでください", null);
        var (duties, order, gaps) = Copy(roster);

        var to = (target ?? "").Trim();
        if (to.Length == 0)
        {
            to = (newId ?? "").Trim();
            if (to.Length == 0) return (null, "新しい行路の行路番号を入れてください", null);
            if (to.Contains(',') || to.StartsWith('#')) return (null, "行路番号に「,」や先頭の「#」は使えません", null);
            if (duties.ContainsKey(to)) return (null, $"行路 {to} はもうあります（移す先で選んでください）", null);
            duties[to] = new List<Item>();
            order.Add(to);
        }
        else if (!duties.ContainsKey(to)) return (null, $"行路 {to} はありません", null);

        foreach (var p in list)
        {
            var key = RailData.NormalizeTrain(p.Train);
            var from = (p.Duty ?? "").Trim();
            if (from.Length > 0)
            {
                // 行路の中の板: その行だけを移す
                if (from == to) continue;
                if (!duties.TryGetValue(from, out var src)) return (null, $"行路 {from} はありません", null);
                var i = src.FindIndex(x => Matches(rail, x, p, key));
                if (i < 0) return (null, $"行路 {from} に {key} はありません", null);
                src[i].Anchored = false;
                duties[to].Add(src[i]);
                src.RemoveAt(i);
                continue;
            }

            var sectioned = !string.IsNullOrWhiteSpace(p.From) || !string.IsNullOrWhiteSpace(p.To) || !string.IsNullOrWhiteSpace(p.Kind);
            if (!sectioned)
            {
                // 列番だけの板（今までの形）: その列車の行を、ほかの行路から全部移す
                Item? moved = null;
                foreach (var (id, items) in duties)
                {
                    if (id == to) continue;
                    var i = items.FindIndex(x => x.Train == key);
                    if (i < 0) continue;
                    moved ??= items[i];
                    items.RemoveAt(i);
                }

                if (moved != null) { moved.Anchored = false; duties[to].Add(moved); continue; }
                if (duties[to].Any(x => x.Train == key)) continue; // もうその行路にある
            }

            // 行路のない列車（または交代で残った区間）: 乗る区間と種別で行を作る
            var (item, err) = NewItem(rail, key, p.From, p.To, p.Kind);
            if (item == null) return (null, err, null);
            var dup = duties[to].FirstOrDefault(x => x.Train == item.Train && x.Kind == item.Kind && Span(rail, x) is var s && s.FromName == item.From && s.ToName == item.To);
            if (dup != null) continue; // もうその行路にある
            // ほかの行路にも同じ列車があれば、交代の駅を備考に書く（前を受け持つ行路があれば開始駅、後ろがあれば終了駅）
            var others = duties.Where(x => x.Key != to).SelectMany(x => x.Value).Where(x => x.Train == item.Train && x.Kind != "便乗").Select(x => Span(rail, x)).ToList();
            if (item.Kind != "便乗")
            {
                if (others.Any(o => o.ToName == item.From)) item.Note = $"{item.From}で交代";
                else if (others.Any(o => o.FromName == item.To)) item.Note = $"{item.To}で交代";
            }

            duties[to].Add(item);
        }

        if (Write(dataDir, outFile, rail, roster, duties, order, gaps) is { } writeErr) return (null, writeErr, null);
        return (outFile, null, to);
    }

    /// <summary>
    /// 板 picks を行路から外す（行路の中の板はその行だけ。列番だけの板は、その列車の行を全部）。列車がなくなった行路は消す。
    /// うまくいけば書いたファイル名と外した行の数、だめなら理由。
    /// </summary>
    public static (string? File, string? Error, int Count) Unassign(string dataDir, RailData rail, DutyRoster roster, List<Pick> picks, string? name = null)
    {
        var list = picks.Where(p => RailData.NormalizeTrain(p.Train ?? "").Length > 0).ToList();
        if (list.Count == 0) return (null, "外す列車を選んでください", 0);
        var (outFile, nameErr) = OutFile(dataDir, roster, name);
        if (outFile == null) return (null, nameErr, 0);
        var (duties, order, gaps) = Copy(roster);
        var count = 0;
        foreach (var p in list)
        {
            var key = RailData.NormalizeTrain(p.Train);
            var from = (p.Duty ?? "").Trim();
            if (from.Length > 0)
            {
                if (!duties.TryGetValue(from, out var items)) continue;
                var i = items.FindIndex(x => Matches(rail, x, p, key));
                if (i < 0) continue;
                items.RemoveAt(i);
                count++;
            }
            else
            {
                var found = false; // 同じ列車が2つの行路にあっても1本
                foreach (var items in duties.Values) found |= items.RemoveAll(x => x.Train == key) > 0;
                if (found) count++;
            }
        }

        if (count == 0) return (null, "選んだ列車は、どの行路にも入っていません", 0);
        if (Write(dataDir, outFile, rail, roster, duties, order, gaps) is { } writeErr) return (null, writeErr, 0);
        return (outFile, null, count);
    }

    /// <summary>
    /// 交代: 行路 duty の列車の行（板 p）を、途中の駅 station で分ける。keep が「後」なら station から先を、そうでなければ station までを、その行路に残す。
    /// 残りの区間は行路のない区間になり（未割り当ての板に出る）、ほかの行路へ移せる。交代の駅は停車駅でなくてよい（時刻表にある駅ならどこでも）。
    /// 備考に「（駅）で交代」と書く。うまくいけば書いたファイル名、だめなら理由。
    /// </summary>
    public static (string? File, string? Error) Split(string dataDir, RailData rail, DutyRoster roster, Pick p, string? station, string? keep, string? name = null)
    {
        var id = (p.Duty ?? "").Trim();
        var key = RailData.NormalizeTrain(p.Train ?? "");
        var st = (station ?? "").Trim();
        if (st.Length == 0) return (null, "交代する駅を選んでください");
        var (outFile, nameErr) = OutFile(dataDir, roster, name);
        if (outFile == null) return (null, nameErr);
        var (duties, order, gaps) = Copy(roster);
        if (!duties.TryGetValue(id, out var items)) return (null, $"行路 {id} はありません");
        var x = items.FirstOrDefault(i => Matches(rail, i, p, key));
        if (x == null) return (null, $"行路 {id} に {key} はありません");
        if (x.Kind == "入換") return (null, "入換の行は分けられません");
        if (rail.DiaOf(key) is not { } d) return (null, $"{key} はダイヤにありません");
        var s = Span(rail, x);
        var a = d.Stops.FindIndex(z => z.Name == s.FromName);
        var b = d.Stops.FindLastIndex(z => z.Name == s.ToName);
        var k = d.Stops.FindIndex(z => z.Name == st);
        if (k < 0) return (null, $"{key} は {st} を通りません");
        if (!(a < k && k < b)) return (null, $"{st} は {key} の乗る区間（{s.FromName}〜{s.ToName}）の途中の駅ではありません");
        x.From = s.FromName;
        x.To = s.ToName;
        if (keep == "後") x.From = st; else x.To = st;
        var mark = $"{st}で交代";
        if (!x.Note.Contains(mark)) x.Note = x.Note.Length > 0 ? $"{x.Note} {mark}" : mark;
        if (Write(dataDir, outFile, rail, roster, duties, order, gaps) is { } writeErr) return (null, writeErr);
        return (outFile, null);
    }

    /// <summary>
    /// 行路 duty の、列車 after と次の列車の間を kind（"" = 自動・休憩・－・交・待・換）にする。うまくいけば書いたファイル名、だめなら理由。
    /// 次の列車は、発車の順に並べたときの次（書くときと同じ並び）。
    /// </summary>
    public static (string? File, string? Error) SetGap(string dataDir, RailData rail, DutyRoster roster, string? duty, string? after, string? kind, string? name = null)
    {
        var id = (duty ?? "").Trim();
        var key = RailData.NormalizeTrain(after ?? "");
        if (GapOf(kind) is not { } k) return (null, $"間は「自動・休憩・－・交・待・換」から選んでください（{(kind ?? "").Trim()}）");
        var (outFile, nameErr) = OutFile(dataDir, roster, name);
        if (outFile == null) return (null, nameErr);
        var (duties, order, gaps) = Copy(roster);
        if (!duties.TryGetValue(id, out var items)) return (null, $"行路 {id} はありません");
        var sortedItems = Ordered(rail, items, id).Select(t => t.x).ToList();
        var i = sortedItems.FindIndex(x => x.Train == key);
        if (i < 0) return (null, $"行路 {id} に {key} はありません");
        if (i == sortedItems.Count - 1) return (null, $"{key} は行路 {id} の最後の列車なので、あとに間はありません");
        gaps[(key, sortedItems[i + 1].Train)] = k;
        if (Write(dataDir, outFile, rail, roster, duties, order, gaps) is { } writeErr) return (null, writeErr);
        return (outFile, null);
    }

    /// <summary>行路番号 from を to に変える（中の列車はそのまま）。うまくいけば書いたファイル名、だめなら理由。</summary>
    public static (string? File, string? Error) Rename(string dataDir, RailData rail, DutyRoster roster, string? from, string? to, string? name = null)
    {
        var a = (from ?? "").Trim();
        var b = (to ?? "").Trim();
        if (a.Length == 0 || b.Length == 0) return (null, "変える行路と、新しい行路名を入れてください");
        if (b.Contains(',') || b.StartsWith('#')) return (null, "行路名に「,」や先頭の「#」は使えません");
        var (outFile, nameErr) = OutFile(dataDir, roster, name);
        if (outFile == null) return (null, nameErr);
        var (duties, order, gaps) = Copy(roster);
        if (!duties.Remove(a, out var items)) return (null, $"行路 {a} はありません");
        if (a == b) return (null, "新しい行路名が、いまと同じです");
        if (duties.ContainsKey(b)) return (null, $"行路 {b} はもうあります");
        duties[b] = items;
        order[order.IndexOf(a)] = b;
        if (Write(dataDir, outFile, rail, roster, duties, order, gaps) is { } writeErr) return (null, writeErr);
        return (outFile, null);
    }

    /// <summary>書く先: 名前を決めればその CSV。決めなければ、いまの行路表が勤怠管理で作ったものならそれ、手で作ったものなら Duties.edit.csv。</summary>
    private static (string? File, string? Error) OutFile(string dataDir, DutyRoster roster, string? name)
    {
        if (!string.IsNullOrWhiteSpace(name)) return FileNameFor(name, dataDir);
        return (MadeByKintai(Path.Combine(dataDir, roster.File)) ? roster.File : FileName, null);
    }

    /// <summary>
    /// いまの行路表を写す。休憩の行は書くときに入れ直すので除き、隣り合う列車の間の種類（Gaps。前の列番・次の列番 → 種類）として覚える。
    /// 休憩の行のない間は「なし」と覚える（手で作った行路表でも、書いてあったとおりに残す）。
    /// </summary>
    private static (Dictionary<string, List<Item>> Duties, List<string> Order, Dictionary<(string, string), string> Gaps) Copy(DutyRoster roster)
    {
        var gaps = new Dictionary<(string, string), string>();
        foreach (var d in roster.Duties)
        {
            string? prev = null, gap = null;
            foreach (var x in d.Items)
            {
                if (x.Kind == "休憩") { gap = GapKindOf(x.Note); continue; }
                if (prev != null) gaps[(prev, x.Train)] = gap ?? GapNone;
                prev = x.Train;
                gap = null;
            }
        }

        return (roster.Duties.ToDictionary(d => d.Id, d =>
            {
                var list = new List<Item>();
                DutyItem? brk = null;
                foreach (var x in d.Items)
                {
                    if (x.Kind == "休憩") { brk = x; continue; }
                    list.Add(new Item { Kind = x.Kind, Train = x.Train, From = x.From, To = x.To, Note = x.Note, Anchored = true,
                        BreakNote = brk == null ? null : (brk.Note ?? "").Trim(), BreakAfter = brk == null ? null : list.LastOrDefault()?.Train });
                    brk = null;
                }
                return list;
            }),
            roster.Duties.Select(d => d.Id).ToList(), gaps);
    }

    /// <summary>
    /// 行路を CSV に書く。列車を発車の順に並べ、間は gaps のとおりに書く（gaps にない間は、5分以上あけば「休憩」）。列車のない行路は書かない。書けなければ理由を返す。
    /// </summary>
    private static string? Write(string dataDir, string outFile, RailData rail, DutyRoster roster, Dictionary<string, List<Item>> duties, List<string> order,
        Dictionary<(string, string), string> gaps)
    {
        var csv = new StringBuilder();
        csv.AppendLine("行路番号,順,種別,列車番号,開始駅,終了駅,備考");
        csv.AppendLine($"# 勤怠管理の「行路を組む」で組んだ行路（もとは {roster.File}）。組み直すと上書きされます");

        foreach (var id in order.OrderBy(x => x, DutyRoster.IdOrder))
        {
            var items = Ordered(rail, duties[id], id);
            var n = 0;
            (Item x, (int Dep, int Arr, string? FromName, string? ToName) s)? prev = null;
            foreach (var t in items)
            {
                if (prev is { } p)
                {
                    var known = p.s.Arr != int.MaxValue && t.s.Dep != int.MaxValue;
                    var min = known ? $"{Math.Max(0, t.s.Dep - p.s.Arr + 59) / 60}分" : "";
                    var gap = gaps.TryGetValue((p.x.Train, t.x.Train), out var g) ? g : known && t.s.Dep - p.s.Arr >= BreakSec ? GapBreak : GapNone;
                    if (gap == GapBreak) csv.AppendLine($"{id},{++n},休憩,,{p.s.ToName},,{BreakNote(t.x.BreakAfter == p.x.Train && t.x.BreakNote is { } bn && GapKindOf(bn) == GapBreak ? bn : null, min)}");
                    else if (gap == GapTransfer) csv.AppendLine($"{id},{++n},休憩,,{p.s.ToName},{t.s.FromName},{GapTransfer}{min}");
                    else if (gap is GapKeep or GapWait or GapExchange) csv.AppendLine($"{id},{++n},休憩,,{p.s.ToName},,{gap}{min}");
                }
                csv.AppendLine($"{id},{++n},{t.x.Kind},{t.x.Train},{t.x.From},{t.x.To},{t.x.Note}");
                prev = t;
            }
        }

        return SaveCsv(dataDir, outFile, csv.ToString());
    }

    // 行路表の CSV を書く間のロック（行路を組む・運行番号から作るが同時に来ても、同じファイルを同時に書かない）
    private static readonly object FileLock = new();

    /// <summary>
    /// 行路表の CSV（勤怠管理で作るもの）を書く。一時ファイルに書いてから置きかえる（途中で止まっても、前の中身が半分だけ残らない）。
    /// 書く直前にも、手で作った行路表でないかを確かめる。書けなければ理由を返す。
    /// </summary>
    public static string? SaveCsv(string dataDir, string file, string text)
    {
        var path = Path.Combine(dataDir, file);
        lock (FileLock)
        {
            if (File.Exists(path) && !MadeByKintai(path)) return $"{file} は手で作った行路表なので上書きしません。ほかの名前にしてください";
            var tmp = path + ".tmp";
            try
            {
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(tmp); } catch { /* 消せなくても、次に書くときに上書きする */ }
                return $"{file} に書けませんでした（{ex.Message}）";
            }
        }
    }

    /// <summary>
    /// 名前から行路表のファイル名（Duties.{名前}.csv）を作る。「Duties.」「.csv」は付けても付けなくてもよい。
    /// 手で作った行路表（勤怠管理で作った印の行がないもの）と同じ名前なら、上書きしないよう断る。
    /// </summary>
    public static (string? File, string? Error) FileNameFor(string? name, string dataDir)
    {
        var n = (name ?? "").Trim();
        if (n.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
        if (n.StartsWith("Duties.", StringComparison.OrdinalIgnoreCase)) n = n[7..];
        if (n.Length == 0) return (null, "行路表の名前を入れてください");
        if (n.Length > 40 || n.StartsWith('.') || n.Contains("..") || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return (null, "行路表の名前に使えない字が入っています（/ \\ : * ? \" < > | など）");
        if (n.Equals("sample", StringComparison.OrdinalIgnoreCase)) return (null, "その名前は使えません");
        var file = $"Duties.{n}.csv";
        var path = Path.Combine(dataDir, file);
        if (File.Exists(path) && !MadeByKintai(path)) return (null, $"{file} は手で作った行路表なので上書きしません。ほかの名前にしてください");
        return (file, null);
    }

    /// <summary>
    /// ブラウザに残しておいた行路表（勤怠管理で作った CSV の中身）を、サーバーに書き戻す（反映・再起動で Data の行路表が消えたとき）。
    /// 勤怠管理で作った印の行がない中身・見出しの違う中身は断る。手で作った行路表と同じ名前なら上書きしない。うまくいけば書いたファイル名、だめなら理由。
    /// </summary>
    public static (string? File, string? Error) Restore(string dataDir, string? file, string? text)
    {
        var (name, nameErr) = FileNameFor(file, dataDir);
        if (name == null) return (null, nameErr);
        if (name != (file ?? "").Trim()) return (null, $"{file} には戻せません（戻せるのは Duties.名前.csv の行路表だけです）");
        var t = (text ?? "").Replace("\r\n", "\n");
        if (t.Length == 0 || t.Length > 2_000_000) return (null, "戻す行路表の中身がありません（または大きすぎます）");
        var lines = t.Split('\n');
        if (lines.Length < 2 || lines[0].Trim() != "行路番号,順,種別,列車番号,開始駅,終了駅,備考") return (null, "戻す中身が、行路表の形になっていません");
        if (!(lines[1].StartsWith("# 運行番号から作った行路") || lines[1].StartsWith("# 勤怠管理の「行路を組む」")))
            return (null, "戻せるのは、勤怠管理で作った行路表だけです");
        return SaveCsv(dataDir, name, t) is { } err ? (null, err) : (name, null);
    }

    /// <summary>勤怠管理で作った行路表か（2行目に作った印の「#」の行がある）。</summary>
    public static bool MadeByKintai(string path)
    {
        try
        {
            var second = File.ReadLines(path).Skip(1).FirstOrDefault() ?? "";
            return second.StartsWith("# 運行番号から作った行路") || second.StartsWith("# 勤怠管理の「行路を組む」");
        }
        catch { return false; }
    }
}
