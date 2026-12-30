using System.Text.RegularExpressions;
using Gokko.Common;

namespace Gokko.Oudia;

/// <summary>差分の1件。Guess は、ファイルに書かれていないため推測で決めた内容。</summary>
public sealed record DiffItem(string Category, string Number, string Detail, string Guess = "");

public sealed class DiffResult
{
    public UntenkaFile File { get; } = new();
    public List<DiffItem> Items { get; } = new();
    /// <summary>JSON に反映されない変更など、ファイルを直すか、読み込み後に画面で補うもの。</summary>
    public List<string> Warnings { get; } = new();
    /// <summary>直すまで JSON を作れないもの。</summary>
    public List<string> Errors { get; } = new();
    public int Cancelled => Items.Count(i => i.Category == Converter.Cancel);
}

/// <summary>編集した .oud2 と所定ダイヤの差分を、運転課の形式の列車に変換する。列車は列番で合わせる。</summary>
public sealed class Converter
{
    public const string Add = "追加", Change = "変更", Cancel = "運休", Swap = "差し替え";
    /// <summary>1グループの列車の上限（サーバーと同じ）。</summary>
    public const int MaxTrains = 200;

    public static DiffResult Run(Oud2Node root, BaseDia dia, int diaIndex = 0, string name = "")
    {
        var c = new Converter(dia, Oud2Sheet.Read(root, dia, diaIndex));
        c._r.File.Name = name.Length > 30 ? name[..30] : name;
        c.Go();
        return c._r;
    }

    private readonly BaseDia _dia;
    private readonly Oud2Sheet _sheet, _base;
    private readonly DiffResult _r = new();
    private readonly Dictionary<string, Row> _rows = new(), _baseRows;
    private readonly Dictionary<Row, UntenkaFile.Train> _temps = new();
    private readonly List<UntenkaFile.Train> _extra = new();
    private readonly Dictionary<UntenkaFile.Train, List<string>> _guess = new();
    private readonly HashSet<string> _used;
    private Links _links = null!, _baseLinks = null!;

    private Converter(BaseDia dia, Oud2Sheet sheet)
    {
        _dia = dia;
        _sheet = sheet;
        _base = Oud2Sheet.Read(Oud2Node.Parse(Oud2Export.Write(dia)), dia);
        _baseRows = _base.Rows.ToDictionary(r => r.Number);
        _used = dia.Trains.Select(t => t.Number).ToHashSet();
    }

    private string St(int i) => _dia.Stations[i].Name;
    private string Id(int i) => _dia.Stations[i].Id;
    private static string Time(int? t) => t is { } v ? DayTime.Text(v) : "";
    private static string Short(int? t) => t is { } v ? DayTime.Short(DayTime.Text(v)) : "－";
    private void Warn(string s) { if (!_r.Warnings.Contains(s)) _r.Warnings.Add(s); }
    private void Guess(UntenkaFile.Train t, string s) { if (!_guess.TryGetValue(t, out var l)) _guess[t] = l = new(); if (!l.Contains(s)) l.Add(s); }
    private bool IsCut(Row r) => _baseRows.TryGetValue(r.Number, out var b) && (r.First != b.First || r.Last != b.Last);

    private void Go()
    {
        _r.File.Base = _dia.Hash;
        if (_sheet.Hash == null) Warn("どの所定ダイヤを元にしたファイルか分かりません（路線のコメントからバージョンの行が消えています）");
        else if (_sheet.Hash != _dia.Hash) Warn($"編集したファイルの元になったベース（バージョン {_sheet.Hash}）と、選択中のベース（バージョン {_dia.Hash}）が違います。編集の元にしたベースを選んでください（このまま変換すると、ベースどうしの差分も含まれます）");
        _r.Errors.AddRange(_sheet.Errors);
        foreach (var p in _sheet.Problems) Warn(p);
        foreach (var g in _sheet.Rows.GroupBy(r => r.Number))
        {
            if (g.Count() > 1) _r.Errors.Add($"{g.Key}: 同じ列番が{g.Count()}本あります。追加した列車には別の列番を付けてください");
            _rows[g.Key] = g.First();
        }
        if (_r.Errors.Count > 0) return;

        _baseLinks = new Links(_base, _ => false);
        _links = new Links(_sheet, r => !_dia.ByNumber.ContainsKey(r.Number) || IsCut(r), _baseLinks);
        _used.UnionWith(_rows.Keys);

        foreach (var r in _rows.Values.Where(r => !_dia.ByNumber.ContainsKey(r.Number))) _temps[r] = Temp(r);
        Couplings();
        Chains();
        var changes = BaseTrains();
        Orders();
        foreach (var t in _temps.Values.Concat(_extra)) Describe(t);
        foreach (var t in changes) _r.File.Trains.Add(t);
        _r.File.Trains.InsertRange(0, _temps.Values.Concat(_extra));
        if (_r.File.Trains.Count > MaxTrains) _r.Errors.Add($"列車が{_r.File.Trains.Count}本あります。1つのグループは{MaxTrains}本までです。グループを分けてください");
        _r.Items.Sort((a, b) => Array.IndexOf(ItemOrder, a.Category).CompareTo(Array.IndexOf(ItemOrder, b.Category)));
    }
    private static readonly string[] ItemOrder = [Cancel, Swap, Change, Add];

    // =========================================================================================
    // 追加した列車
    // =========================================================================================

    private UntenkaFile.Train Temp(Row r)
    {
        var t = new UntenkaFile.Train { Number = r.Number };
        var kind = _dia.Kinds.FirstOrDefault(k => k.Label == r.Kind);
        if (kind.Type != null) (t.Type, t.Label) = (kind.Type == "試運転" ? "回送" : kind.Type, kind.Label == kind.Type && kind.Type != "試運転" ? "" : kind.Label);
        else
        {
            t.Type = TrainNo.TypeOf(r.Number);
            t.Label = r.Kind == t.Type ? "" : r.Kind;
            if (r.Kind != t.Type) Guess(t, $"種別「{r.Kind}」は列番から{t.Type}とみなしました");
        }
        if (TrainNo.TypeOf(t.Number) != t.Type) Warn($"{t.Number}: 列番の付け方が種別（{t.Type}）と合いません");
        if (!TrainNo.HasDigit(t.Number) || TrainNo.IsDown(t.Number) != r.Down) Warn($"{t.Number}: 列番の末尾の数字は、下りなら奇数、上りなら偶数にしてください");
        t.Unyo = UnyoOf(r, t);
        if (r.Orders.TryGetValue("両数", out var cars)) { if (int.TryParse(cars.TrimEnd('両'), out var n) && n is > 0 and <= 10) t.Cars = n; else Warn($"{r.Number}: 備考の両数「{cars}」を読めません"); }
        if (r.Orders.TryGetValue("行先", out var dest)) t.Dest = dest;
        var blank = 0;
        foreach (var i in r.Route)
        {
            var c = r.Cells[i];
            t.Stops.Add(new UntenkaFile.Stop { St = Id(i), Kind = c.Kind == 1 ? "停" : "通", Arr = c.Kind == 1 && c.Arr != null ? Time(c.Arr) : null, Dep = (c.Kind == 1 ? c.Dep : c.Dep ?? c.Arr) is { } d ? Time(d) : null, Track = c.Track.No });
            if (c.Kind == 2 && c.Dep == null && c.Arr == null) blank++;
            if (c.Kind == 1 && (i == r.Last ? c.Arr == null && c.Dep == null : c.Dep == null) && r.Cells.Count > 1) Warn($"{r.Number}: {St(i)}の時刻を入れてください");
            if (c.Track.Line != null) Warn($"{r.Number}: {St(i)}の番線に「{c.Track.Name}」は指定できません（入換は駅作業で指定してください）");
        }
        if (blank > 0) Guess(t, $"通過時刻のない{blank}駅は、運転課の画面で前後の駅の時刻から自動で入ります");
        return t;
    }

    // 運行番号: 備考 → 出区・前列車接続の運用番号 → つながる前の列車 → 列番
    private string UnyoOf(Row r, UntenkaFile.Train? t)
    {
        if (_dia.ByNumber.TryGetValue(r.Number, out var b)) return b.Unyo;
        var seen = new HashSet<Row>();
        for (var x = r; x != null && seen.Add(x);)
        {
            if (_dia.ByNumber.TryGetValue(x.Number, out var bt)) return bt.Unyo;
            if (x.Orders.TryGetValue("運行", out var o)) { if (Unyo.Normalize(o) is { } u) return u; Warn($"{x.Number}: 備考の運行番号「{o}」を読めません"); }
            if (x.Before.LastOrDefault(p => p.Type is 3 or 5 && p.Number.Length > 0)?.Number is { } no && Unyo.Normalize(no.Split(';')[0]) is { } w) return w;
            x = _links.Pred(x) is { End.Release: false } p0 ? p0.End.Row : null;
        }
        var guess = Unyo.FromTrain(r.Number.Replace("連", "").Replace("解", "")) ?? "";
        if (t != null) Guess(t, guess.Length > 0 ? $"運行番号は列番から{guess}としました" : "運行番号がありません");
        return guess;
    }

    // =========================================================================================
    // 増結・切り離し
    // =========================================================================================

    private bool InBase(Row parent, int st, int type) => _baseRows.TryGetValue(parent.Number, out var b) && b.Couplings.Any(c => c.Station == st && c.Op.Type == type);

    private void Couplings()
    {
        var linked = _links.All.Where(l => l.Start.Couple).ToDictionary(l => l.Start.Op!, l => l.End);
        foreach (var x in _rows.Values)
            foreach (var (st, op) in x.Couplings)
            {
                if (InBase(x, st, op.Type)) continue;
                var c = x.Cells[st];
                var number = (op.Type == 1 ? "連" : "解") + x.Number;
                if (op.Type == 2) continue; // 切り離した車両は、つながる列車と一緒に作る（Chains）
                if (linked.TryGetValue(op, out var e))
                {
                    if (!_temps.TryGetValue(e.Row, out var p)) { Warn($"{x.Number}: 所定の列車 {e.Row.Number} の増結は指定できません（増結車にできるのは、追加した列車だけです）"); continue; }
                    if (e.Path.Count > 0) Warn($"{p.Number}: 増結前の入換は反映されません（増結する番線に着くようにしてください）");
                    if (p.Number != number && !_used.Contains(number)) { Guess(p, $"列番を{p.Number}から{number}に変えました（増結車の列番は「連＋増結する列車の列番」です）"); p.Number = number; _used.Add(number); p.Type = "回送"; p.Label = ""; }
                    (p.TurnHow, p.TurnNext) = ("連結", x.Number);
                }
                else if (!_rows.ContainsKey(number))
                {
                    var from = op.Nested.LastOrDefault(o => o.Type == 3);
                    var t = new UntenkaFile.Train { Number = number, Type = "回送", TurnHow = "連結", TurnNext = x.Number, Unyo = Unyo.Normalize(from?.Number.Split(';')[0]) ?? "" };
                    if (t.Unyo.Length == 0) Warn($"{x.Number}: 増結車の運行番号がありません（増結の出区に運用番号を入れてください）");
                    var at = from?.Time ?? (c.Arr ?? c.Dep) - 300;
                    Guess(t, $"{x.Number} の増結から作りました" + (from?.Time == null ? "（出区の時刻がないので、増結する列車が着く5分前としました）" : ""));
                    t.Stops.Add(new UntenkaFile.Stop { St = Id(st), Kind = "停", Arr = Time(at), Dep = Time(at), Track = c.Track.No });
                    _used.Add(number);
                    _extra.Add(t);
                }
            }
        foreach (var e in _links.Ends.Where(e => e.Release && !InBase(e.Row, e.Station, 2) && !_links.All.Any(l => ReferenceEquals(l.End, e)) && !_rows.ContainsKey("解" + e.Row.Number)))
            Warn($"{e.Row.Number}: {St(e.Station)}で切り離した車両の、次の列車がありません（切り離すだけの指定はできません）");
    }

    // =========================================================================================
    // 前後の列車のつながり
    // =========================================================================================

    private void Chains()
    {
        var made = new HashSet<UntenkaFile.Train>();
        foreach (var (e, s, guess) in _links.All.Where(l => !l.Start.Couple && _temps.ContainsKey(l.Start.Row)))
        {
            var next = _temps[s.Row];
            var path = e.Path.Concat(s.Path).ToList();
            if (guess) Guess(next, $"{e.Row.Number} から続けて走るとみなしました");
            if (e.Release)
            {
                var number = "解" + e.Row.Number;
                if (next.Number == number) continue;
                if (_used.Contains(number)) { Warn($"{next.Number}: {number} がすでにあるので、切り離した車両の列車を作れません"); continue; }
                _used.Add(number);
                var part = new UntenkaFile.Train { Number = number, Type = "回送", Unyo = next.Unyo, Cars = next.Cars };
                part.Stops.Add(new UntenkaFile.Stop { St = Id(e.Station), Kind = "停", Dep = Time(e.Time), Track = e.From.No });
                Guess(part, $"{e.Row.Number} の解結から作りました");
                _extra.Add(part);
                made.Add(part);
                Chain(part, e, path, next, TrainNo.IsDown(number), false);
            }
            else if (_temps.TryGetValue(e.Row, out var prev))
            {
                if (prev.TurnHow == "連結") continue;
                made.Add(prev);
                if (next.Cars == 0 && prev.Cars > 0) { next.Cars = prev.Cars; Guess(next, $"両数は前の {prev.Number} と同じ{prev.Cars}両としました"); }
                Chain(prev, e, path, next, e.Row.Down, e.Row.Cells.Count > 1 && s.Row.Cells.Count > 1 && e.Row.Down == s.Row.Down);
            }
            else
            {
                var b = _dia.ByNumber[e.Row.Number];
                var cut = e.Row.Last != _baseRows[b.Number].Last;
                if (!cut && (b.NextNumber.Length > 0 || b.TurnKind is not ("" or "滞泊")))
                    Warn($"{next.Number}: 所定の {b.Number} は終着後も別の列車として走るので、前運用にできません（{b.Number} を途中の停車駅で打ち切れば、前運用にできます）");
                else if (path.Count > 0) Warn($"{next.Number}: 所定の {b.Number} の終着後に入換をして続けることはできません（{b.Number} が着く番線から発車させてください）");
                else next.From = b.Number;
            }
        }
        foreach (var (r, t) in _temps.Where(x => !made.Contains(x.Value) && x.Value.TurnHow.Length == 0))
        {
            var e = _links.Ends.First(e => e.Row == r && !e.Release);
            if (_links.All.Any(l => ReferenceEquals(l.End, e))) continue; // 所定の列車へ続く（BaseTrains）
            if (e.Path.Count > 0) Chain(t, e, e.Path, null, r.Down, false);
            else if (e.Leaves) t.TurnHow = "なし";
            if (e.Explicit) Warn($"{t.Number}: 次列車接続の相手が見つかりません（{St(e.Station)} {e.At.Name}から出る列車の前列車接続と番線を確認してください）");
        }
        foreach (var (r, t) in _temps)
            if (_links.Pred(r) == null && r.Before.Any(o => o.Type == 5)) Warn($"{t.Number}: 前列車接続の相手が見つかりません（{St(r.First)} {_links.Starts.First(s => s.Row == r && !s.Couple).At.Name}に着く列車の次列車接続と番線を確認してください）");
    }

    /// <summary>終点のあとをつなぐ。入換が続くところは、番線ごとに構内入換の列車にする。next が null なら最後の番線に置く。</summary>
    private void Chain(UntenkaFile.Train prev, Links.End end, List<(StationTrack Track, int? Time)> path, UntenkaFile.Train? next, bool down, bool through)
    {
        var steps = new List<(StationTrack Track, int? Time)>();
        foreach (var p in path) if (p.Track.Key != (steps.Count > 0 ? steps[^1].Track.Key : end.From.Key)) steps.Add(p);
        if (steps.Count == 0)
        {
            if (next == null) prev.TurnHow = "なし";
            else (prev.TurnHow, prev.TurnNext) = (through ? "種別変更" : "発", next.Number);
            return;
        }
        var st = _dia.Stations[end.Station];
        var (cur, at) = (prev, end.From);
        for (var i = 0; i < steps.Count;)
        {
            var to = steps[i];
            var via = st.Outs.FirstOrDefault(o => o.Down == down && o.From == at.No && BaseStation.KeyOf(o.Label) == to.Track.Key).Label ?? "";
            if (via.Length > 0 && i + 1 < steps.Count) { to = (steps[i + 1].Track, steps[i + 1].Time ?? to.Time); i += 2; }
            else { via = ""; i++; }
            if (to.Track.No is not { } no)
            {
                Warn($"{prev.Number}: {st.Name} {at.Name}から{to.Track.Name}への入換は反映されません（{to.Track.Name}から次の番線への入換まで指定してください）");
                cur.TurnHow = "なし";
                return;
            }
            var target = i >= steps.Count ? next : null;
            if (target == null)
            {
                var from = via.Length > 0 ? BaseStation.KeyOf(via) : at.Key;
                var dirs = st.Shunts.Where(s => s.From == from && s.To == no).Select(s => s.Down).ToList();
                down = dirs.Count > 0 ? dirs.Contains(!down) ? !down : dirs[0] : !down;
                target = new UntenkaFile.Train { Number = YardNumber(prev.Unyo, down, to.Time), Type = "回送", Unyo = prev.Unyo, Cars = prev.Cars, TurnHow = "なし" };
                target.Stops.Add(new UntenkaFile.Stop { St = st.Id, Kind = "停", Arr = Time(to.Time), Track = no });
                Guess(target, $"{prev.Number} の構内入換から作りました");
                if (to.Time == null) Warn($"{prev.Number}: {st.Name}の入換の時刻を入れてください");
                _extra.Add(target);
            }
            (cur.TurnHow, cur.TurnNext, cur.TurnVia, cur.TurnTime) = ("入換", target.Number, via, to.Time is { } tm ? Time(tm) : null);
            cur = target;
            at = to.Track;
        }
    }

    // 構内入換の列番（運転課の画面と同じ付け方）: 回＋時＋運行番号の下2桁（下りは＋1）
    private string YardNumber(string unyo, bool down, int? time)
    {
        var m = Regex.Match(unyo, @"^(\d+)([A-Z]*)$");
        var u = m.Success ? int.Parse(m.Groups[1].Value) : 0;
        if (u % 2 != 0) Warn($"運行番号{unyo}は奇数なので、構内入換の列番を確認してください");
        var low = u % 100 / 2 * 2 + (down ? 1 : 0);
        var hour = (time ?? 0) / 3600;
        var n = u >= 300 ? 9000 + hour % 10 * 100 + low : (u >= 200 ? 6000 : u >= 100 ? 3000 : 0) + hour * 100 + low;
        var head = $"回{n}{(m.Groups[2].Value is ['S' or 'T', ..] x ? x[..1] : "")}";
        var number = head;
        for (var k = 2; !_used.Add(number); k++) number = $"{head}#{k}";
        return number;
    }

    // =========================================================================================
    // 所定の列車: 時刻・番線の変更、運休、差し替え
    // =========================================================================================

    private List<UntenkaFile.Train> BaseTrains()
    {
        var sim = new CancelSim(_dia);
        var result = new List<UntenkaFile.Train>();
        var changed = new List<(UntenkaFile.Train Train, string Detail)>();
        var gone = _dia.Trains.Where(t => !_rows.ContainsKey(t.Number)).Select(t => t.Number).ToHashSet();
        var cuts = new List<(string Number, string Kind, int At)>();
        var relinks = new List<(string Number, string From, int At, bool Guess)>();
        var held = new List<(string Number, string Kind, int At)>(); // 「まで」の運休のうち、差し替えに含まれるもの。差し替えにできなければ、運休だけを出力する
        foreach (var r in _rows.Values.Where(r => _dia.ByNumber.ContainsKey(r.Number)))
        {
            var b = _baseRows[r.Number];
            if (r.Down != b.Down) { Warn($"{r.Number}: 所定の列車の向きは変更できません"); continue; }
            var (cutAt, kind) = CutOf(r, b);
            if (kind == "全") { gone.Add(r.Number); continue; }
            if (kind == "×") continue;
            var from = RelinkOf(r);
            if (from is { } f) relinks.Add((r.Number, f.Number, f.At, f.Guess));
            if (kind == "まで" && from != null) held.Add((r.Number, kind, cutAt));
            else if (kind != null) cuts.Add((r.Number, kind, cutAt));
            var (spec, detail) = ChangeOf(r, b);
            if (detail.Length > 0)
            {
                if (kind != null) Warn($"{r.Number}: 途中までの運休と時刻・番線の変更は併用できません（変更「{detail}」は反映されません）");
                else changed.Add((spec, detail));
            }
            if (r.Kind != b.Kind) Warn($"{r.Number}: 所定の列車の種別は変更できません（別の列番で追加し、所定の列車を運休にしてください）");
            // 終着の駅作業は、追加した列車へつないだときは変わっていてもよい
            var joined = _links.Next(r)?.Start.Row is { } nx && _temps.ContainsKey(nx);
            if (from == null && (kind != "まで" && OpsText(r.Before) != OpsText(b.Before) || kind != "先" && !joined && OpsText(r.After) != OpsText(b.After)))
                Warn($"{r.Number}: 所定の列車の駅作業の変更は反映されません");
            foreach (var c in b.Couplings.Where(c => c.Station != b.First && c.Station != b.Last && r.Cells.ContainsKey(c.Station)))
                if (!r.Couplings.Any(x => x.Station == c.Station && x.Op.Type == c.Op.Type && x.Op.Time == c.Op.Time))
                    Warn($"{r.Number}: {St(c.Station)}の所定の{(c.Op.Type == 1 ? "増結" : "解結")}の変更は反映されません");
        }

        // 車両を回す列車の打ち切りは、差し替えに含まれる
        var sources = relinks.Select(x => x.From).ToHashSet();
        var all = gone.Select(n => (Number: n, Kind: "全", At: -1)).Concat(cuts.Where(c => !(c.Kind == "先" && sources.Contains(c.Number))))
            .OrderBy(c => _dia.ByNumber[c.Number].Start ?? 0).ToList();
        void Emit((string Number, string Kind, int At) c)
        {
            var at = c.At < 0 ? null : Id(c.At);
            if (c.Kind == "全" && sim.Map.TryGetValue(c.Number, out var have) && have.Kind == "全") return; // つながって運休になる
            sim.Add(c.Number, c.Kind, at);
            result.Add(new UntenkaFile.Train { Number = c.Number, Cancel = c.Kind, CancelAt = at ?? "" });
        }
        foreach (var c in all) Emit(c);

        var swaps = new Dictionary<string, string>();
        for (var again = true; again;)
        {
            again = false;
            foreach (var x in relinks.Where(x => sim.Map.TryGetValue(x.Number, out var c) && c.Kind == "全").OrderBy(x => _dia.ByNumber[x.Number].Start).ToList())
            {
                relinks.Remove(x);
                var isBase = _rows.TryGetValue(x.From, out var m) && _dia.ByNumber.ContainsKey(x.From);
                if (m == null || m.Last != x.At) { Warn($"{x.Number}: 車両を回す {x.From} が{St(x.At)}で終わっていません"); continue; }
                if (sim.Map.TryGetValue(x.From, out var mc)) { Warn($"{x.Number}: 車両を回す {x.From} は運休になる列車です（{mc.Kind}）"); continue; }
                if (_temps.TryGetValue(m, out var temp)) (temp.TurnHow, temp.TurnNext) = ("なし", "");
                sim.Swap(x.Number, x.From, Id(x.At), isBase, isBase && m.Last == _baseRows[x.From].Last);
                var t = new UntenkaFile.Train { Number = x.Number, Cancel = "差替", CancelAt = Id(x.At), SwapFrom = temp?.Number ?? x.From };
                result.Add(t);
                swaps[x.Number] = x.From;
                var head = x.At == _baseRows[x.Number].First ? "" : $"{St(x.At)}まで運休、{St(x.At)}から ";
                _r.Items.Add(new DiffItem(Swap, x.Number, $"{head}{t.SwapFrom} の車両で運転", x.Guess ? "駅作業がないので、番線と時刻から推測しました" : "つながりが所定と違うので、差し替えとみなしました"));
                again = true;
                break;
            }
        }
        foreach (var x in relinks) Unswapped(x);
        foreach (var c in held.Where(c => !swaps.ContainsKey(c.Number) && !sim.Map.ContainsKey(c.Number))) { cuts.Add(c); Emit(c); }
        foreach (var c in cuts.Where(c => c.Kind == "先" && sources.Contains(c.Number) && !swaps.ContainsValue(c.Number))) { Emit(c); }

        // 運休の一覧（つながって運休になる列車も）
        foreach (var (n, c) in sim.Map.OrderBy(x => _dia.ByNumber[x.Key].Start ?? 0))
        {
            if (c.Kind == "差替") continue;
            var cut = cuts.FirstOrDefault(x => x.Number == n);
            var what = c.Kind switch { "先" => $"{St(c.To != null ? _rows[n].Last : cut.At)}から先を運休", "まで" => $"{St(cut.At)}まで運休", _ => "全区間運休" };
            var why = c.By == null ? c.To != null ? $"（車両を {c.To} に回す）" : gone.Contains(n) && !_rows.ContainsKey(n) ? "（ファイルに列車がありません）" : ""
                : c.To != null ? $"（{c.By} の車両を {c.To} に回すため）" : $"（{c.By} の運休につながる列車）";
            _r.Items.Add(new DiffItem(Cancel, n, what + why, c.By != null && !gone.Contains(n) ? "ファイルには残っていますが、運休になります" : ""));
        }
        foreach (var n in gone.Where(n => !sim.Map.TryGetValue(n, out var c) || c.Kind != "全"))
            Warn($"{n}: ファイルに列車がありませんが、差し替えた列車の後運用なので運休にできません");

        foreach (var (t, detail) in changed)
        {
            if (sim.Map.ContainsKey(t.Number)) { Warn($"{t.Number}: 運休・差し替えになる列車の時刻・番線は変更できません（変更「{detail}」は反映されません）"); continue; }
            result.Insert(0, t);
            _r.Items.Add(new DiffItem(Change, t.Number, detail));
        }
        foreach (var t in _temps.Values.Where(t => t.From.Length > 0))
            if (sim.Map.TryGetValue(t.From, out var c) && c.Kind != "先") { Warn($"{t.Number}: 前運用の {t.From} は運休になる列車です"); t.From = ""; }
        return result;
    }

    private void Unswapped((string Number, string From, int At, bool Guess) x)
    {
        var temp = _rows.TryGetValue(x.From, out var m) ? _temps.GetValueOrDefault(m) : null;
        var pred = _dia.Predecessor(x.Number);
        if (temp != null && pred == null)
        {
            // 追加した列車から所定の始発の列車へ（終夜運転のグループだけでできる）
            Chain(temp, _links.Ends.First(e => e.Row == m && !e.Release), _links.Pred(_rows[x.Number]) is { } l && l.End.Row == m ? l.End.Path.Concat(l.Start.Path).ToList() : [],
                new UntenkaFile.Train { Number = x.Number }, m!.Down, false);
            _r.File.Overnight = true;
            Guess(temp, $"所定の始発 {x.Number} へ続くので、終夜運転のグループにしました");
        }
        else if (pred == null) Warn($"{x.Number}: 所定で出区する列車なので、{x.From} の車両で走らせることはできません");
        else Warn($"{x.Number}: {x.From} の車両で走らせるには、所定の前運用 {pred} も運休にしてください");
    }

    // 区間の変更: 途中から先（先）・途中まで（まで）の運休。×は反映できない変更
    private (int At, string? Kind) CutOf(Row r, Row b)
    {
        if (r.Orders.TryGetValue("運休", out var o))
        {
            if (o is "" or "全" or "全区間") return (-1, "全");
            var m = Regex.Match(o, "^(.+?)(から|まで)$");
            var at = m.Success ? _dia.Stations.FindIndex(s => s.Name == m.Groups[1].Value) : -1;
            if (at < 0) { Warn($"{r.Number}: 備考の「運休:{o}」を読めません（運休:全、運休:浜園から、運休:浜園まで のどれかにしてください）"); return (-1, "×"); }
            return Checked(at, m.Groups[2].Value == "から" ? "先" : "まで");
        }
        bool Inside(int i) => i >= Math.Min(b.First, b.Last) && i <= Math.Max(b.First, b.Last);
        if (!Inside(r.First) || !Inside(r.Last)) { Warn($"{r.Number}: 所定の列車の区間は延長できません（延長する区間は、別の列番で追加してください）"); return (-1, "×"); }
        if (r.First != b.First && r.Last != b.Last) { Warn($"{r.Number}: 始発側と終着側の両方の運休は指定できません（所定の列車を運休にして、走る区間を別の列番で追加してください）"); return (-1, "×"); }
        return r.First != b.First ? Checked(r.First, "まで") : r.Last != b.Last ? Checked(r.Last, "先") : (-1, null);

        (int, string?) Checked(int at, string kind)
        {
            if (_dia.ByNumber[r.Number].Stops.FirstOrDefault(s => s.St == Id(at)) is { Stop: "停" } && at != b.First && at != b.Last) return (at, kind);
            Warn($"{r.Number}: {St(at)}は所定で停車する途中の駅ではないので、そこ{(kind == "先" ? "から先" : "まで")}の運休は指定できません");
            return (-1, "×");
        }
    }

    // 所定と違う列車の車両で走るか
    private (string Number, int At, bool Guess)? RelinkOf(Row r)
    {
        if (r.Orders.TryGetValue("車両", out var o))
        {
            var p = o.Split('/');
            var at = p.Length > 1 ? _dia.Stations.FindIndex(s => s.Name == p[1]) : r.First;
            if (at >= 0) return (TrainNo.Normalize(p[0]), at, false);
            Warn($"{r.Number}: 備考の「車両:{o}」の駅を読めません");
            return null;
        }
        var now = _links.Pred(r);
        if (now is not { } n) return null;
        var old = _baseLinks.Pred(_baseRows[r.Number])?.End;
        if (old != null && old.Row.Number == n.End.Row.Number && old.Release == n.End.Release) return null;
        if (n.End.Release) { Warn($"{r.Number}: {n.End.Row.Number} から切り離した車両で所定の列車を走らせることはできません"); return null; }
        return (n.End.Row.Number, r.First, n.Guess);
    }

    // 時刻・番線・停車の変更。駅の並びは所定のまま
    private (UntenkaFile.Train, string) ChangeOf(Row r, Row b)
    {
        var d = _dia.ByNumber[r.Number];
        var t = new UntenkaFile.Train { Number = r.Number, Base = true, Unyo = d.Unyo, Type = d.Type == "試運転" ? "回送" : d.Type };
        var text = new List<string>();
        foreach (var s in d.Stops.Where(s => s.Arr != null || s.Dep != null))
        {
            var i = _dia.Order[s.St];
            var was = b.Cells[i];
            var now = r.Cells.GetValueOrDefault(i);
            var stop = new UntenkaFile.Stop { St = s.St, Kind = s.Stop is "停" or "運停" ? s.Stop : "通", Arr = Norm(s.Arr), Dep = Norm(s.Dep), Track = s.Track };
            if (now == null)
            {
                if (Between(i, r)) Warn($"{r.Number}: {St(i)}を「経由なし」には変更できません");
            }
            else if (now != was)
            {
                var parts = new List<string>();
                if (now.Kind != was.Kind) parts.Add(now.Kind == 1 ? "停車" : "通過");
                // 運転停車は OuDiaSecond では停車なので、止まるままなら運転停車に戻す
                stop.Kind = now.Kind != 1 ? "通" : s.Stop == "運停" ? "運停" : "停";
                var arr = now.Kind == 1 ? now.Arr : null;
                var dep = now.Kind == 1 ? now.Dep : now.Dep ?? now.Arr;
                // 途中までの運休にした駅は、走らない側の時刻を比べない
                if (now.Arr != was.Arr && !(i == r.First && i != b.First)) parts.Add($"着 {Short(was.Arr)}→{Short(arr)}");
                if ((now.Kind == 1 ? now.Dep : dep) != was.Dep && !(i == r.Last && i != b.Last)) parts.Add($"{(now.Kind == 1 ? "発" : "通過")} {Short(was.Dep)}→{Short(dep)}");
                (stop.Arr, stop.Dep) = (arr == null ? null : Time(arr), dep == null ? null : Time(dep));
                if (now.Track.Key != was.Track.Key)
                {
                    if (now.Track.Line != null) Warn($"{r.Number}: {St(i)}の番線に「{now.Track.Name}」は指定できません");
                    else { stop.Track = now.Track.No; parts.Add($"{was.Track.Name}→{now.Track.Name}"); }
                }
                if (dep == null && arr == null) Warn($"{r.Number}: {St(i)}の時刻を入れてください");
                if (parts.Count > 0) text.Add($"{St(i)} {string.Join("・", parts)}");
            }
            t.Stops.Add(stop);
        }
        // スタフに載っていない駅
        var listed = d.Stops.Where(s => s.Arr != null || s.Dep != null).Select(s => _dia.Order[s.St]).ToHashSet();
        foreach (var (i, now) in r.Cells.Where(c => !listed.Contains(c.Key)))
            if (b.Cells.TryGetValue(i, out var was) && (now.Kind != was.Kind || now.Arr != was.Arr || now.Dep != was.Dep || now.Track.Key != was.Track.Key))
                Warn($"{r.Number}: {St(i)}は所定のスタフに時刻がない駅なので、変更は反映されません");
        return (t, string.Join("、", text));

        static string? Norm(string? s) => DayTime.Sec(s) is { } v ? DayTime.Text(v) : null;
        static bool Between(int i, Row r) => i > Math.Min(r.First, r.Last) && i < Math.Max(r.First, r.Last);
    }

    // 駅作業を比べる文字列（出区・入区の時刻は、列車の時刻と一緒に動くので比べない）
    private static string OpsText(IEnumerable<Op> ops) => string.Join(",", ops.Select(o => $"{o.Type}{o.Track?.Key}{(o.Type is 0 ? o.Time : null)}{(o.Type == 3 ? o.Number.TrimStart('0') : "")}"));

    // =========================================================================================
    // 備考の指定と一覧の文面
    // =========================================================================================

    private void Orders()
    {
        foreach (var (r, t) in _temps)
        {
            if (r.Orders.TryGetValue("前運用", out var from)) t.From = TrainNo.Normalize(from);
            if (!r.Orders.TryGetValue("後運用", out var o)) continue;
            var p = o.Split('/');
            var how = p[0] switch { "なし" or "入換" or "種別変更" or "連結" => p[0], "折返" or "発" => "発", _ => "" };
            if (how.Length == 0) { how = "発"; p = [how, .. p]; }
            t.TurnHow = how;
            t.TurnNext = how == "なし" ? "" : TrainNo.Normalize(p.ElementAtOrDefault(1));
            (t.TurnVia, t.TurnTime) = ("", null);
            if (how != "入換") continue;
            foreach (var x in p.Skip(2))
                if (Regex.IsMatch(x, @"^\d{1,2}[:：]?\d{2}$"))
                {
                    try { t.TurnTime = Time(DayTime.FromOudia(Regex.Replace(x, "[:：]", ""))); }
                    catch (FormatException e) { Warn($"{r.Number}: 備考の後運用の{e.Message}"); }
                }
                else t.TurnVia = _dia.Stations[r.Last].Outs.Select(v => v.Label).FirstOrDefault(v => v == x || BaseStation.KeyOf(v) == BaseStation.KeyOf(x)) ?? x;
        }
        foreach (var r in _rows.Values.Where(r => !_temps.ContainsKey(r)))
            foreach (var k in r.Orders.Keys.Where(k => k is not ("運休" or "車両"))) Warn($"{r.Number}: 備考の「{k}」は、追加した列車だけに指定できます");
        foreach (var r in _temps.Keys)
            foreach (var k in r.Orders.Keys.Where(k => k is "運休" or "車両")) Warn($"{r.Number}: 備考の「{k}」は、所定の列車だけに指定できます");
    }

    private void Describe(UntenkaFile.Train t)
    {
        string Name(string id) => _dia.Station(id).Name;
        UntenkaFile.Stop a = t.Stops[0], b = t.Stops[^1];
        var text = $"運行{(t.Unyo.Length > 0 ? t.Unyo : "なし")} {(t.Label.Length > 0 ? t.Label : t.Type)}{(t.Cars > 0 ? $" {t.Cars}両" : "")} {Name(a.St)} {DayTime.Short(a.Dep ?? a.Arr)}";
        text += t.Stops.Count > 1 ? $"→{Name(b.St)} {DayTime.Short(b.Arr ?? b.Dep)}" : a.Track != null ? $"（{a.Track}番線）" : "";
        if (t.From.Length > 0) text += $"、前運用 {t.From}";
        if (t.TurnHow.Length > 0) text += t.TurnHow == "なし" ? "、後運用なし" : $"、後運用 {(t.TurnHow == "発" ? "折返" : t.TurnHow)} {t.TurnNext}{(t.TurnVia.Length > 0 ? $"（{t.TurnVia}）" : "")}{(t.TurnTime != null ? $" {DayTime.Short(t.TurnTime)}" : "")}";
        _r.Items.Add(new DiffItem(Add, t.Number, text, string.Join("、", _guess.GetValueOrDefault(t) ?? [])));
    }
}
