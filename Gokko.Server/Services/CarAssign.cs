using System.Text;

namespace Gokko.Server.Services;

/// <summary>編成の1つ分（編成番号が決まらない車両は Set が null。例: 50000形・長野区の車両）。</summary>
public sealed record CarPart(string? Set, string Model, int Cars);

/// <summary>1つの運行番号に割り当てた車両。Outcome はルーレットで出たもの（入れ子の表は「代走 → 4000R形 6両固定」のようにつなぐ）。</summary>
public sealed record CarAssignment(string Unyo, string Table, string Outcome, IReadOnlyList<CarPart> Parts)
{
    /// <summary>司令用管理画面で手で決めたもの（ロープレ時刻を設定し直すと、ルーレットの結果に戻る）。</summary>
    public bool Manual { get; init; }

    public int Cars => Parts.Sum(p => p.Cars);

    /// <summary>形式と組成（「5300形 4両」「4500形+4300形 2+4両」「4000形 2+4両」）。</summary>
    public string Formation
    {
        get
        {
            var models = Parts.Select(p => p.Model).ToList();
            var cars = string.Join("+", Parts.Select(p => p.Cars));
            var model = models.Distinct().Count() == 1 ? models[0] : string.Join("+", models);
            return $"{model} {cars}両";
        }
    }

    /// <summary>編成番号（「4506F+4310F」）。編成番号のない車両だけなら空。</summary>
    public string Sets => string.Join("+", Parts.Where(p => p.Set != null).Select(p => p.Set));

    /// <summary>
    /// 乗務員に見せる文。編成番号は両数を付ける（「4506F(2)+4310F(4)」）。編成番号のない車両は形式だけ（「50000形」「4500形+5320形」）。
    /// 編成番号のない形式は両数が1つに決まっているので、司令員・乗務員には形式だけで伝わる。
    /// </summary>
    public string Text => string.Join("+", Parts.Select(p => p.Set != null ? $"{p.Set}({p.Cars})" : p.Model));
}

/// <summary>
/// 運行番号ごとの車両の割り当て（形式・組成・編成番号）。ロープレ時刻を設定し直すたびに（GameClock.Generation が変わったら）決め直す。
/// 決め方はルーレットと同じ: 運行番号ごとに表を回し、出た組成の編成を、編成の表から1本ずつ選ぶ。一度選んだ編成は、その日はほかの運行に出さない。
///
/// ・Data/CarSets.csv: 編成の表。見出し「表」「編成番号」「形式」「両数」「入れる分類」。表の名前（江原2連 など）ごとに、持っている編成を並べる。
///   入れる分類は、その編成が入ってよい分類（CarUnyo.csv の表。「46-4・56-2・試運転」。空なら縛りなし。手で決めたときの警告に使う）。
/// ・Data/CarRules.csv: 組成のルーレット。見出し「表」「出るもの」「割合」「中身」。中身は + でつなぐ。つなぐものは
///     編成の表の名前（その表から1本）／ルーレットの表の名前（その表を回す）／[形式 N両]（編成番号のない車両）／
///     余り(3/4/2+2/…|江原2連+江原4連)（ほかの運行が使わなかった編成で、どれかの組成を組む。| のあとは使ってよい編成の表。試運転用）。
///   出たものの編成が足りなければ、その出るものを外して回し直す（全部だめなら「車両が足りません」）。
/// ・Data/CarUnyo.csv: 運行番号ごとに回す表。見出し「運行番号」「表」「使える形式」（空なら何でも。「5600形」「4500形・5500形」。手で決めたときの警告に使う）。運行番号は 24・2〜28（範囲。アルファベットのない運行だけ）・*T（T の付く運行）。
///   上の行から順に回す（上の行ほど先に編成を取る）。1つの運行は、最初に当てはまった行だけ。どの行にもない運行は割り当てない。
/// 表はロープレ時刻を設定し直すたびに読み直す（書き換えたら、サーバーを再起動しなくても次の設定から効く）。
/// </summary>
public sealed class CarAssign
{
    public const string SetsFile = "CarSets.csv";
    public const string RulesFile = "CarRules.csv";
    public const string UnyoFile = "CarUnyo.csv";

    private readonly GameClock _clock;
    private readonly RailData _rail;
    private readonly string _dataDir;
    private readonly ILogger<CarAssign>? _log;
    private readonly object _lock = new();
    private int _generation = int.MinValue;
    private Dictionary<string, CarAssignment> _byUnyo = new();
    private readonly Dictionary<string, CarAssignment> _manual = new(); // 司令用管理画面で手で決めたもの（運行番号 → 割り当て）
    private Tables _tables = new();
    private List<string> _problems = [];
    private DateTime _decidedUtc;
    private string? _decidedGameTime;

    public CarAssign(GameClock clock, RailData rail, string dataDir, ILogger<CarAssign>? log = null)
    {
        _clock = clock;
        _rail = rail;
        _dataDir = dataDir;
        _log = log;
    }

    /// <summary>その運行番号の割り当て（表にない運行・運行番号がなければ null）。</summary>
    public CarAssignment? Of(string? unyo)
    {
        if (Gokko.Common.Unyo.Normalize(unyo) is not { } u) return null;
        lock (_lock)
        {
            Refresh();
            return _manual.GetValueOrDefault(u) ?? _byUnyo.GetValueOrDefault(u);
        }
    }

    /// <summary>全部の割り当て（運行番号の順）と、表のおかしな所、決めたとき。</summary>
    public (IReadOnlyList<CarAssignment> List, IReadOnlyList<string> Problems, DateTime DecidedUtc, string? GameTime) All()
    {
        lock (_lock)
        {
            Refresh();
            // 並びは運行番号の順。S・T など英字の付く運行（地下鉄・長野区の車両）は、英字ごとに下へまとめる
            var list = _byUnyo.Keys.Union(_manual.Keys).Select(u => _manual.GetValueOrDefault(u) ?? _byUnyo[u])
                .OrderBy(a => Suffix(a.Unyo), StringComparer.Ordinal).ThenBy(a => a.Unyo, Gokko.Common.Unyo.Comparer).ToList();
            // 同じ編成を2つの運行に出しているとき（手で決めるときに断るので、ふつうは出ない。念のため）
            var twice = list.SelectMany(a => a.Parts.Where(p => p.Set != null).Select(p => (p.Set!, a.Unyo))).GroupBy(x => x.Item1).Where(g => g.Count() > 1)
                .Select(g => $"{g.Key} は {string.Join("・", g.Select(x => "運行" + x.Unyo))} で走行中です");
            return (list, [.. _problems, .. twice], _decidedUtc, _decidedGameTime);
        }
    }

    /// <summary>
    /// 運用制限に合わない所（手で決めたときに出ることがある。ルーレットは表のとおりに選ぶので出ない）。
    /// ・CarUnyo.csv の「使える形式」があれば、その形式だけ（運行40〜46 の大道寺〜新大路は 5600形 だけ、など）
    /// ・2+4 の6両のとき、2両は 4500形か 5500形
    /// </summary>
    public string? Limit(CarAssignment a)
    {
        if (a.Parts.Count == 0) return null;
        List<string>? allowed;
        (CarPart Part, List<string> Tables)? outside;
        lock (_lock)
        {
            Refresh();
            allowed = _tables.Unyo.FirstOrDefault(x => Matches(x.Pattern, a.Unyo)).Models;
            // 編成の入れる分類（急行系は江急の運行だけ）。分類は、ルーレットでその運行に回す表
            var table = _tables.Unyo.FirstOrDefault(x => Matches(x.Pattern, a.Unyo)).Table;
            outside = a.Parts.Where(p => p.Set != null && _tables.SetTables.TryGetValue(p.Set, out var l) && table != null && !l.Contains(table))
                .Select(p => ((CarPart, List<string>)?)(p, _tables.SetTables[p.Set!])).FirstOrDefault();
        }
        if (outside is { } o)
            return $"{o.Part.Set}（{o.Part.Model}）は {string.Join("・", o.Tables)} の運行にしか入れません";
        if (allowed is { Count: > 0 } && a.Parts.FirstOrDefault(p => !allowed.Contains(p.Model)) is { } bad)
            return $"運行{a.Unyo} に使える形式は {string.Join("・", allowed)} だけです（{bad.Set ?? bad.Model} は {bad.Model}）";
        return FormationLimit(a.Parts);
    }

    /// <summary>組成の運用制限（運行番号によらない）。2+4 の6両のとき、2両は 4500形か 5500形。</summary>
    internal static string? FormationLimit(IReadOnlyList<CarPart> p)
    {
        if (p.Count == 2 && p.Sum(x => x.Cars) == 6 && p.FirstOrDefault(x => x.Cars == 2) is { } two && two.Model is not ("4500形" or "5500形"))
            return $"6両（2+4）の2両は 4500形か 5500形 です（{two.Set ?? two.Model} は {two.Model}）";
        return null;
    }

    /// <summary>運行番号の英字の部分（"24S" → "S"。英字がなければ ""）。</summary>
    private static string Suffix(string unyo) => Gokko.Common.Unyo.NumberOf(unyo) is { } n ? unyo[n.ToString().Length..] : unyo;

    private void Refresh()
    {
        var generation = _clock.Generation;
        if (generation == _generation) return;
        _generation = generation;
        var unyos = _rail.BaseDia.Values.Select(d => d.Unyo).OfType<string>().Distinct().ToList();
        var tables = _tables = Tables.Load(_dataDir);
        _manual.Clear();
        (_byUnyo, var problems) = Decide(tables, unyos, Random.Shared);
        _problems = [.. tables.Problems, .. problems];
        _decidedUtc = DateTime.UtcNow;
        _decidedGameTime = _clock.NowText;
        _log?.LogInformation("車両の割り当てを決めました: {Count}運行{Problems}", _byUnyo.Count,
            _problems.Count > 0 ? "（" + string.Join("／", _problems) + "）" : "");
    }

    /// <summary>
    /// 手で差し替えるときの候補（司令用管理画面の選ぶ窓）。編成の表の編成（どの運行で走行中か）と、ルーレットの表に書いた編成番号のない車両（[4000R形 6両] など）。
    /// </summary>
    public (IReadOnlyList<(string Pool, CarPart Part, string? UsedBy)> Sets, IReadOnlyList<CarPart> Literals) Catalog()
    {
        lock (_lock)
        {
            Refresh();
            var used = new Dictionary<string, string>();
            foreach (var a in _byUnyo.Keys.Union(_manual.Keys).Select(u => _manual.GetValueOrDefault(u) ?? _byUnyo[u]).OrderBy(a => a.Unyo, Gokko.Common.Unyo.Comparer))
                foreach (var p in a.Parts.Where(p => p.Set != null))
                    used.TryAdd(p.Set!, a.Unyo);
            var sets = _tables.Sets.SelectMany(kv => kv.Value.Select(p => (kv.Key, p, used.GetValueOrDefault(p.Set!)))).ToList();
            return (sets, Literals());
        }
    }

    /// <summary>
    /// その表（分類）が、編成番号のある車両だけを出すか（[形式 N両] にたどり着かない）。江般などは編成番号のある車両だけなので、
    /// 手で決めるときも編成番号のない車両（長野区の 4300形 など）は入れない。
    /// </summary>
    public bool NumberedOnly(string table)
    {
        lock (_lock)
        {
            Refresh();
            return NumberedOnly(_tables, table, 0);
        }
    }

    private static bool NumberedOnly(Tables t, string name, int depth)
    {
        if (depth > 10 || t.Sets.ContainsKey(name)) return true;
        if (!t.Rules.TryGetValue(name, out var outcomes)) return false; // 表にない（手で決めた運行など）: 何でも入れてよい
        return outcomes.All(o => o.Body.Trim().StartsWith("余り(")
            || o.Body.Split('+').Select(x => x.Trim()).All(x => !(x.StartsWith('[') && x.EndsWith(']')) && NumberedOnly(t, x, depth + 1)));
    }

    /// <summary>ルーレットの表に書いた編成番号のない車両（[4000R形 6両] など。両数・形式の順）。</summary>
    private List<CarPart> Literals() =>
        _tables.Rules.Values.SelectMany(l => l).SelectMany(o => o.Body.Split('+'))
            .Select(x => x.Trim()).Where(x => x.StartsWith('[') && x.EndsWith(']'))
            .Select(x => x[1..^1].Trim()).Distinct()
            .Select(x => { var sp = x.LastIndexOf(' '); return sp > 0 && int.TryParse(x[(sp + 1)..].TrimEnd('両'), out var n) ? new CarPart(null, x[..sp].Trim(), n) : null; })
            .OfType<CarPart>().OrderBy(p => p.Cars).ThenBy(p => p.Model, StringComparer.Ordinal).ToList();

    /// <summary>
    /// 司令用管理画面で、その運行の車両を手で決める。text は「4506F+4310F」のように編成番号を + でつなぐ（両数は編成の表から）。
    /// 編成番号のない車両は形式だけ（「50000形」。両数はルーレットの表の [50000形 6両] から）か「4000形 6両」。空なら手で決めたのを取り消して、ルーレットの結果に戻す。
    /// 返すのは、だめなときの理由（よければ null）。
    /// </summary>
    public string? SetManual(string? unyo, string? text)
    {
        if (Gokko.Common.Unyo.Normalize(unyo) is not { } u) return "運行番号を入れてください";
        lock (_lock)
        {
            Refresh();
            if (string.IsNullOrWhiteSpace(text)) { _manual.Remove(u); return null; }
            if (!_byUnyo.ContainsKey(u) && !_rail.BaseDia.Values.Any(d => d.Unyo == u)) return $"運行{u} は時刻表にない運行番号です";
            var sets = _tables.Sets.Values.SelectMany(l => l).ToDictionary(p => p.Set!, StringComparer.OrdinalIgnoreCase);
            var literals = Literals();
            var parts = new List<CarPart>();
            foreach (var raw in text.Normalize(NormalizationForm.FormKC).Split('+'))
            {
                var item = raw.Trim().Trim('[', ']').Trim();
                if (item.Length == 0) continue;
                // 「4506F(2)」のように両数を付けて書いてもよい（両数は編成の表の値を使う）
                var bare = System.Text.RegularExpressions.Regex.Replace(item, @"\(\d+\)$", "").Trim();
                if (sets.TryGetValue(bare, out var set)) { parts.Add(set); continue; }
                // 形式だけ（「50000形」）: ルーレットの表にある、その形式の編成番号のない車両
                if (literals.FirstOrDefault(p => p.Model == bare) is { } lit) { parts.Add(lit); continue; }
                var sp = item.LastIndexOf(' ');
                if (sp > 0 && int.TryParse(item[(sp + 1)..].TrimEnd('両'), out var n) && n is >= 1 and <= 10)
                {
                    parts.Add(new CarPart(null, item[..sp].Trim(), n));
                    continue;
                }
                return $"「{item}」は編成の表にない編成番号です（編成番号のない車両は「50000形」のように形式で書きます）";
            }
            if (parts.Count == 0) return "編成番号を入れてください";
            var table = _byUnyo.TryGetValue(u, out var was) ? was.Table : "手で決めた";
            if (parts.Any(p => p.Set == null) && NumberedOnly(_tables, table, 0))
                return $"{table} には編成番号のある車両しか入れられません（{string.Join("・", parts.Where(p => p.Set == null).Select(p => p.Model))}）";
            // ほかの運行に出している編成は使わない（先に、その運行を別の編成に変える）
            var busy = parts.Where(p => p.Set != null).Select(p => p.Set!).Distinct()
                .Select(set => (Set: set, Unyos: _byUnyo.Keys.Union(_manual.Keys).Where(o => o != u)
                    .Where(o => (_manual.GetValueOrDefault(o) ?? _byUnyo[o]).Parts.Any(x => x.Set == set))
                    .OrderBy(o => o, Gokko.Common.Unyo.Comparer).ToList()))
                .Where(x => x.Unyos.Count > 0)
                .Select(x => $"{x.Set} は {string.Join("・", x.Unyos.Select(o => "運行" + o))} で走行中です").ToList();
            if (busy.Count > 0) return string.Join("。", busy);
            _manual[u] = new CarAssignment(u, table, "手で決めた", parts) { Manual = true };
            return null;
        }
    }

    /// <summary>割り当てを決める（試験からも呼べるように、表と乱数を渡す）。</summary>
    internal static (Dictionary<string, CarAssignment> ByUnyo, List<string> Problems) Decide(Tables tables, IEnumerable<string> unyos, Random random)
    {
        var draw = new Draw(tables, random);
        var result = new Dictionary<string, CarAssignment>();
        var sorted = unyos.Distinct().OrderBy(u => u, Gokko.Common.Unyo.Comparer).ToList();
        foreach (var (pattern, table, _) in tables.Unyo)
        {
            foreach (var unyo in sorted.Where(u => !result.ContainsKey(u) && Matches(pattern, u)))
            {
                var path = new List<string>();
                if (draw.Table(table, path) is { } parts)
                    result[unyo] = new CarAssignment(unyo, table, string.Join(" → ", path), parts);
                else
                {
                    result[unyo] = new CarAssignment(unyo, table, "車両が足りません", []);
                    draw.Problems.Add($"運行{unyo}: 表「{table}」の車両が足りません");
                }
            }
        }

        return (result, draw.Problems);
    }

    /// <summary>運行番号の書き方（24・2〜28・*T）に当てはまるか。</summary>
    internal static bool Matches(string pattern, string unyo)
    {
        var p = pattern.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant().Replace(" ", "");
        if (p.StartsWith('*')) return p.Length > 1 && unyo.EndsWith(p[1..]) && Gokko.Common.Unyo.NumberOf(unyo)?.ToString() != unyo;
        var range = p.Split('〜', '~', '-');
        if (range.Length == 2 && int.TryParse(range[0], out var from) && int.TryParse(range[1], out var to))
            return Gokko.Common.Unyo.NumberOf(unyo) is { } n && n.ToString() == unyo && n >= from && n <= to;
        return Gokko.Common.Unyo.Normalize(p) == unyo;
    }

    /// <summary>ルーレットを回す（編成を取った順に覚えておき、だめなら戻す）。</summary>
    private sealed class Draw(Tables tables, Random random)
    {
        private readonly Dictionary<string, List<CarPart>> _left = tables.Sets.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
        private readonly List<(string Pool, CarPart Part)> _taken = [];
        public List<string> Problems { get; } = [];

        /// <summary>表（ルーレットか編成の表）を回す。出せなければ null（取った編成は戻してある）。</summary>
        public List<CarPart>? Table(string name, List<string> path, int depth = 0)
        {
            if (depth > 10) { Note($"表「{name}」: 入れ子が深すぎます（表が自分を回していませんか）"); return null; }
            if (tables.Sets.ContainsKey(name)) return Take(name) is { } one ? [one] : null;
            if (!tables.Rules.TryGetValue(name, out var outcomes)) { Note($"表「{name}」がありません"); return null; }
            var left = outcomes.ToList();
            while (left.Count > 0)
            {
                var pick = Weighted(left);
                var mark = _taken.Count;
                var sub = new List<string>();
                if (Body(pick.Body, sub, depth) is { } parts)
                {
                    path.Add(pick.Name);
                    path.AddRange(sub);
                    return parts;
                }
                Restore(mark);
                left.Remove(pick);
            }
            return null;
        }

        private (string Name, int Weight, string Body) Weighted(List<(string Name, int Weight, string Body)> list)
        {
            var total = list.Sum(x => x.Weight);
            var r = random.Next(total);
            foreach (var x in list)
            {
                if (r < x.Weight) return x;
                r -= x.Weight;
            }
            return list[^1];
        }

        private List<CarPart>? Body(string body, List<string> path, int depth)
        {
            var b = body.Trim();
            if (b.StartsWith("余り(") && b.EndsWith(')')) return Leftover(b[3..^1]);
            var items = b.Split('+').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            var parts = new List<CarPart>();
            foreach (var item in items)
            {
                if (item.StartsWith('[') && item.EndsWith(']'))
                {
                    if (Literal(item[1..^1]) is not { } lit) { Note($"「{item}」は [形式 N両] の形ではありません"); return null; }
                    parts.Add(lit);
                    continue;
                }
                if (Table(item, path, depth + 1) is not { } got) return null;
                parts.AddRange(got);
            }
            // 同じ編成の表から2本以上つなぐときは、編成番号の小さい方を前に（48 と 56 が出たら 48+56）
            if (items.Count > 1 && items.Distinct().Count() == 1 && tables.Sets.ContainsKey(items[0]))
                parts = parts.OrderBy(p => p.Set, StringComparer.Ordinal).ToList();
            return parts;
        }

        /// <summary>「4000形 6両」→ 編成番号のない車両。</summary>
        private static CarPart? Literal(string text)
        {
            var t = text.Trim();
            var sp = t.LastIndexOf(' ');
            if (sp <= 0) return null;
            var cars = t[(sp + 1)..].TrimEnd('両');
            return int.TryParse(cars, out var n) && n is >= 1 and <= 10 ? new CarPart(null, t[..sp].Trim(), n) : null;
        }

        /// <summary>
        /// 余った編成で、並べた組成のどれか（ランダムな順に試す）を組む。「3/4/2+2|江原2連+江原4連」のように | のあとに編成の表を書くと、その表の編成だけを使う。
        /// </summary>
        private List<CarPart>? Leftover(string text)
        {
            var bar = text.IndexOf('|');
            var options = bar < 0 ? text : text[..bar];
            var only = bar < 0 ? null : text[(bar + 1)..].Split('+').Select(x => x.Trim()).Where(x => x.Length > 0).ToHashSet();
            foreach (var name in only ?? [])
                if (!tables.Sets.ContainsKey(name)) Note($"余り(…|{name}): 「{name}」という編成の表がありません");
            var comps = options.Split('/', '／').Select(s => s.Trim()).Where(s => s.Length > 0).OrderBy(_ => random.Next()).ToList();
            // 運用制限で断ることがあるので、選ぶ表を変えて何度か試す
            foreach (var comp in Enumerable.Repeat(comps, 8).SelectMany(c => c))
            {
                var lengths = comp.Split('+').Select(s => int.TryParse(s.Trim(), out var n) ? n : 0).ToList();
                if (lengths.Any(n => n <= 0)) { Note($"余り({options}): 「{comp}」が両数の形ではありません"); continue; }
                var mark = _taken.Count;
                var parts = new List<CarPart>();
                foreach (var len in lengths)
                {
                    var pools = _left.Where(kv => (only == null || only.Contains(kv.Key)) && kv.Value.Any(p => p.Cars == len)).Select(kv => kv.Key).OrderBy(_ => random.Next()).ToList();
                    if (pools.Count == 0 || Take(pools[0], len) is not { } part) break;
                    parts.Add(part);
                }
                // 余りでも運用制限は守る（2+4 の2両は 4500形か 5500形）
                if (parts.Count == lengths.Count && FormationLimit(parts) == null) return parts;
                Restore(mark);
            }
            return null;
        }

        private CarPart? Take(string pool, int? cars = null)
        {
            var list = _left[pool];
            var can = list.Where(p => cars == null || p.Cars == cars).ToList();
            if (can.Count == 0) return null;
            var part = can[random.Next(can.Count)];
            list.Remove(part);
            _taken.Add((pool, part));
            return part;
        }

        private void Restore(int mark)
        {
            for (var i = _taken.Count - 1; i >= mark; i--) _left[_taken[i].Pool].Add(_taken[i].Part);
            _taken.RemoveRange(mark, _taken.Count - mark);
        }

        private void Note(string text)
        {
            if (!Problems.Contains(text)) Problems.Add(text);
        }
    }

    /// <summary>3つの表（読めなかった所は Problems に残す）。</summary>
    internal sealed class Tables
    {
        public Dictionary<string, List<CarPart>> Sets { get; } = new();
        /// <summary>編成ごとの入れる分類（急行系の 4800形・5600形 は 46-4・56-2・試運転 だけ、など）。書いていない編成は縛りなし。</summary>
        public Dictionary<string, List<string>> SetTables { get; } = new();
        public Dictionary<string, List<(string Name, int Weight, string Body)>> Rules { get; } = new();
        public List<(string Pattern, string Table, List<string>? Models)> Unyo { get; } = [];
        public List<string> Problems { get; } = [];

        public static Tables Load(string dataDir)
        {
            var t = new Tables();
            foreach (var (row, c) in Read(dataDir, SetsFile, ["表", "編成番号", "形式", "両数", "入れる分類"], t.Problems))
            {
                if (!int.TryParse(c[3], out var n) || n is < 1 or > 10) { t.Problems.Add($"{SetsFile} {row}行目: 両数「{c[3]}」が1〜10の数字ではありません（読みません）"); continue; }
                if (c[0].Length == 0 || c[1].Length == 0) { t.Problems.Add($"{SetsFile} {row}行目: 表か編成番号が空です（読みません）"); continue; }
                if (t.Sets.Values.Any(l => l.Any(p => p.Set == c[1]))) { t.Problems.Add($"{SetsFile} {row}行目: 編成 {c[1]} が2回書いてあります（読みません）"); continue; }
                if (!t.Sets.TryGetValue(c[0], out var list)) t.Sets[c[0]] = list = [];
                list.Add(new CarPart(c[1], c[2].Length > 0 ? c[2] : "形式不明", n));
                var only = c[4].Split('・', '/', '／', ' ').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                if (only.Count > 0) t.SetTables[c[1]] = only;
            }
            foreach (var (row, c) in Read(dataDir, RulesFile, ["表", "出るもの", "割合", "中身"], t.Problems))
            {
                if (!int.TryParse(c[2], out var w) || w < 1) { t.Problems.Add($"{RulesFile} {row}行目: 割合「{c[2]}」が1以上の数字ではありません（読みません）"); continue; }
                if (c[0].Length == 0 || c[3].Length == 0) { t.Problems.Add($"{RulesFile} {row}行目: 表か中身が空です（読みません）"); continue; }
                if (t.Sets.ContainsKey(c[0])) { t.Problems.Add($"{RulesFile} {row}行目: 表「{c[0]}」は編成の表と同じ名前です（読みません）"); continue; }
                if (!t.Rules.TryGetValue(c[0], out var list)) t.Rules[c[0]] = list = [];
                list.Add((c[1].Length > 0 ? c[1] : c[3], w, c[3]));
            }
            foreach (var (row, c) in Read(dataDir, UnyoFile, ["運行番号", "表", "使える形式"], t.Problems))
            {
                if (c[0].Length == 0 || c[1].Length == 0) { t.Problems.Add($"{UnyoFile} {row}行目: 運行番号か表が空です（読みません）"); continue; }
                if (!t.Sets.ContainsKey(c[1]) && !t.Rules.ContainsKey(c[1])) t.Problems.Add($"{UnyoFile} {row}行目: 表「{c[1]}」がありません");
                var models = c[2].Split('・', '/', '／', ' ').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                t.Unyo.Add((c[0], c[1], models.Count > 0 ? models : null));
            }
            return t;
        }

        /// <summary>見出しの名前で列を探し、(行番号, 列の値) を返す。ファイルがない・見出しがなければ Problems に残して空。</summary>
        private static IEnumerable<(int Row, string[] Cells)> Read(string dataDir, string name, string[] heads, List<string> problems)
        {
            var path = Path.Combine(dataDir, name);
            if (!File.Exists(path)) { problems.Add($"{name} がありません"); return []; }
            List<List<string>> rows;
            try { rows = UnyoCars.ParseCsv(File.ReadAllText(path, Encoding.UTF8)); }
            catch (Exception ex) { problems.Add($"{name} を読めませんでした（{ex.Message}）"); return []; }
            var head = rows.Count == 0 ? [] : rows[0].Select(h => h.Trim().TrimStart('﻿')).ToList();
            var cols = heads.Select(h => head.IndexOf(h)).ToArray();
            if (cols.Any(c => c < 0)) { problems.Add($"{name} の1行目に「{string.Join("」「", heads)}」の見出しがありません"); return []; }
            var list = new List<(int, string[])>();
            for (var i = 1; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.All(x => x.Trim().Length == 0)) continue;
                list.Add((i + 1, cols.Select(c => c < r.Count ? r[c].Trim() : "").ToArray()));
            }
            return list;
        }
    }
}
