using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gokko.Tests;

/// <summary>
/// データの突き合わせ。同じこと（進路が通る軌道回路・接近の回路・信号機や回路の名前）が、何か所にも手で書いてあるので、
/// 食い違い・書きまちがいを機械で探す。サーバーは起動しない（ファイルを読むだけ。数秒）。
///
/// 見るファイル:
/// ・Gokko.Server/Data: TrackCircuits.json（回路）・Signals.json（信号機）・Interlockings.json（進路。自動進路構成・自動運転列車が使う）
///   ・TrackRoutes.json（番線ごとの進路）・Stations.json・AiTrains.json（自動運転列車の距離の表）
///   ・CrossingStops.csv（自動運転列車が踏切の特発で止まる所）
/// ・Gokko.Server/wwwroot: relaypanel/stations・denshirendo/stations（信号制御盤・電子連動装置）、tid-layout.json・tid-paths.json（在線位置）
///
/// 種類は2つ:
/// ・誤り … 名前が見つからない・参照先がないなど、どう見てもおかしいもの。known には書けない（直す）
/// ・食い違い … 2か所の書き方が違うもの。わざと違えているものは data-known.txt に理由と一緒に書く（書いていないものは落とす）
/// </summary>
public static class DataCheck
{
    public sealed record Finding(string Kind, string Rule, string Station, string Name, string Text);

    private static readonly JsonDocumentOptions Json = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static int Run(string root)
    {
        var findings = Check(root);
        var known = DataKnown.Load(Path.Combine(root, "Gokko.Tests", "data-known.txt"));
        var errors = findings.Where(f => f.Kind == "誤り").ToList();
        var diffs = findings.Where(f => f.Kind == "食い違い").ToList();
        var fresh = diffs.Where(f => !known.Covers(f)).ToList();
        var stale = known.Unused(diffs);

        Console.WriteLine($"データの突き合わせ: 誤り {errors.Count}件、食い違い {diffs.Count}件（うち、data-known.txt に書いてあるもの {diffs.Count - fresh.Count}件）");
        foreach (var g in errors.Concat(fresh).GroupBy(f => (f.Kind, f.Rule)))
        {
            Console.WriteLine();
            Console.WriteLine($"■ {g.Key.Kind}: {g.Key.Rule}（{g.Count()}件）");
            foreach (var f in g) Console.WriteLine($"  ✗ {f.Station} {f.Name} … {f.Text}");
        }
        if (diffs.Count > fresh.Count)
        {
            Console.WriteLine();
            Console.WriteLine("■ data-known.txt に書いてある食い違い（わざと・まだ決めていないもの）");
            foreach (var f in diffs.Where(known.Covers)) Console.WriteLine($"  （書いてある）{f.Rule} {f.Station} {f.Name} … {f.Text}");
        }
        foreach (var s in stale)
            Console.WriteLine($"  ※ data-known.txt の「{s}」は、もう食い違っていません（行を消してください）");

        Console.WriteLine();
        var bad = errors.Count + fresh.Count;
        Console.WriteLine(bad == 0 ? "合格: データに、誤りと、data-known.txt に書いていない食い違いはありません" : $"不合格: {bad}件を直すか、わざとなら data-known.txt に理由を書いてください");
        return bad == 0 ? 0 : 1;
    }

    /// <summary>
    /// 車両の割り当ての表（サーバーの CarAssign が読む）。編成番号が重ならない・両数が1〜10・ルーレットの中身と運行番号の表の名前がある・
    /// 時刻表の運行番号が、どれも CarUnyo.csv のどれかの行に当てはまる（当てはまらない運行は、乗務員に車両を見せられない）。
    /// </summary>
    private static void CheckCarAssign(string data, Action<string, string, string, string> err)
    {
        List<string[]> Rows(string name)
        {
            var path = Path.Combine(data, name);
            if (!File.Exists(path)) { err("車両の割り当て", "-", name, "ファイルがありません"); return []; }
            return File.ReadAllLines(path).Skip(1).Where(l => l.Trim().Length > 0).Select(l => l.Split(',').Select(c => c.Trim()).ToArray()).ToList();
        }

        var pools = new HashSet<string>();
        var sets = new HashSet<string>();
        var models = new HashSet<string>(); // 形式（使える形式に書いてよい名前）
        foreach (var r in Rows("CarSets.csv"))
        {
            if (r.Length < 4 || !int.TryParse(r[3], out var n) || n is < 1 or > 10) { err("車両の割り当て", "-", string.Join(",", r), "CarSets.csv: 両数が1〜10の数字ではありません"); continue; }
            if (!sets.Add(r[1])) err("車両の割り当て", "-", r[1], "CarSets.csv: 編成番号が2回書いてあります");
            pools.Add(r[0]);
            models.Add(r[2]);
        }
        var rules = Rows("CarRules.csv");
        var tables = new HashSet<string>(pools.Concat(rules.Where(r => r.Length >= 4).Select(r => r[0])));
        foreach (var r in rules)
        {
            if (r.Length < 4 || r[2] != "優先" && !(int.TryParse(r[2], out var w) && w >= 0)) { err("車両の割り当て", "-", string.Join(",", r), "CarRules.csv: 割合が0以上の数字か「優先」ではありません"); continue; }
            if (r[3].StartsWith("余り("))
            {
                // 余り(組成|使ってよい編成の表) の表の名前
                var bar = r[3].IndexOf('|');
                if (bar >= 0)
                    foreach (var pool in r[3][(bar + 1)..].TrimEnd(')').Split('+').Select(x => x.Trim()).Where(x => x.Length > 0 && !pools.Contains(x)))
                        err("車両の割り当て", "-", r[0], $"CarRules.csv: 余りの「{pool}」という編成の表がありません");
                continue;
            }
            foreach (var item in r[3].Split('+').Select(x => x.Trim()))
                if (item.StartsWith('[') && item.EndsWith(']')) { var sp = item.LastIndexOf(' '); if (sp > 1) models.Add(item[1..sp].Trim()); }
                else if (!tables.Contains(item))
                    err("車両の割り当て", "-", r[0], $"CarRules.csv: 中身の「{item}」という表がありません");
        }
        var unyoRows = Rows("CarUnyo.csv").Where(r => r.Length >= 2).ToList();
        // 入れる分類（CarSets.csv の5列目）は、CarUnyo.csv で運行に回している表
        var unyoTables = unyoRows.Select(r => r[1]).ToHashSet();
        foreach (var r in Rows("CarSets.csv").Where(r => r.Length >= 5))
            foreach (var t in r[4].Split('・', '/', '／', ' ').Select(x => x.Trim()).Where(x => x.Length > 0 && !unyoTables.Contains(x)))
                err("車両の割り当て", "-", r[1], $"CarSets.csv: 入れる分類の「{t}」は CarUnyo.csv で運行に回している表ではありません");
        foreach (var r in unyoRows.Where(r => !tables.Contains(r[1])))
            err("車両の割り当て", "-", r[0], $"CarUnyo.csv: 表「{r[1]}」がありません");
        // 運行に回す表（分類）の組成は、どれも同じ両数（車両部の週予定が、運行に要る両数をこれで数え、2+2+2 などを組み立てる）
        var poolCars = new Dictionary<string, int>();
        foreach (var r in Rows("CarSets.csv").Where(r => r.Length >= 4 && int.TryParse(r[3], out _))) poolCars.TryAdd(r[0], int.Parse(r[3]));
        HashSet<int> Sums(string name, int depth)
        {
            if (poolCars.TryGetValue(name, out var n)) return [n];
            if (name.StartsWith('[')) { var sp = name.LastIndexOf(' '); return sp > 0 && int.TryParse(name[(sp + 1)..].TrimEnd(']').TrimEnd('両'), out var k) ? [k] : []; }
            if (depth > 10) return [];
            var res = new HashSet<int>();
            foreach (var r in rules.Where(r => r.Length >= 4 && r[0] == name && !r[3].StartsWith("余り(")))
            {
                var acc = new HashSet<int> { 0 };
                foreach (var item in r[3].Split('+').Select(x => x.Trim()))
                {
                    var sub = Sums(item, depth + 1);
                    acc = acc.SelectMany(a => sub.Select(s => a + s)).ToHashSet();
                }
                res.UnionWith(acc);
            }
            return res;
        }
        foreach (var t in unyoTables.Where(tables.Contains))
            if (Sums(t, 0) is { Count: > 1 } sums)
                err("車両の割り当て", "-", t, $"CarRules.csv: 表「{t}」の組成の両数が {string.Join("・", sums.Order())} とまちまちです（週予定で運行に要る両数を数えられません）");
        // 使える形式（3列目）は、編成の表かルーレットの表にある形式
        foreach (var r in unyoRows.Where(r => r.Length >= 3))
            foreach (var m in r[2].Split('・', '/', '／', ' ').Select(x => x.Trim()).Where(x => x.Length > 0 && !models.Contains(x)))
                err("車両の割り当て", "-", r[0], $"CarUnyo.csv: 使える形式の「{m}」という形式がありません");

        static bool Matches(string pattern, string unyo)
        {
            var p = pattern.Normalize(System.Text.NormalizationForm.FormKC).Trim().ToUpperInvariant().Replace(" ", "");
            if (p.StartsWith('*')) return p.Length > 1 && unyo.EndsWith(p[1..]) && Gokko.Common.Unyo.NumberOf(unyo)?.ToString() != unyo;
            var range = p.Split('〜', '~', '-');
            if (range.Length == 2 && int.TryParse(range[0], out var from) && int.TryParse(range[1], out var to))
                return Gokko.Common.Unyo.NumberOf(unyo) is { } n && n.ToString() == unyo && n >= from && n <= to;
            return Gokko.Common.Unyo.Normalize(p) == unyo;
        }

        var unyos = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var t in Load(Path.Combine(data, "Timetable.json")).GetProperty("trains").EnumerateArray())
            if (t.TryGetProperty("unyo", out var u) && u.ValueKind is JsonValueKind.Number or JsonValueKind.String && Gokko.Common.Unyo.Normalize(u.ToString()) is { } un)
                unyos.Add(un);
        foreach (var u in unyos.Where(u => !unyoRows.Any(r => Matches(r[0], u))))
            err("車両の割り当て", "-", "運行" + u, "CarUnyo.csv のどの行にも当てはまりません（車両を割り当てられません）");

        // 運用の輪（CarCycle.csv）: 翌日の運行が表にあり、時刻表にもある。輪はどれも閉じていて、交換点（○）がちょうど1つ
        var cycleRows = Rows("CarCycle.csv").Skip(0).ToList();
        var head = File.ReadLines(Path.Combine(data, "CarCycle.csv")).First().TrimStart('\uFEFF').Split(',');
        int ci(string h) => Array.IndexOf(head, h);
        var (cu, cn, cx) = (ci("運行番号"), ci("翌日の運行"), ci("交換点"));
        if (cu < 0 || cn < 0 || cx < 0) { err("車両の割り当て", "-", "CarCycle.csv", "見出しに「運行番号」「翌日の運行」「交換点」がありません"); return; }
        var next = cycleRows.Where(r => r.Length > Math.Max(cn, cx) && r[cn].Length > 0).ToDictionary(r => r[cu], r => (Next: r[cn], Ex: r[cx].Length > 0));
        foreach (var (u, (n, _)) in next)
        {
            if (!next.ContainsKey(n)) err("車両の割り当て", "-", "運行" + u, $"CarCycle.csv: 翌日の運行 {n} の行がない（輪が閉じていません）");
            if (!unyos.Contains(u)) err("車両の割り当て", "-", "運行" + u, "CarCycle.csv: 時刻表にない運行です");
        }
        if (next.Values.GroupBy(v => v.Next).FirstOrDefault(g => g.Count() > 1) is { } two)
            err("車両の割り当て", "-", "運行" + two.Key, "CarCycle.csv: 2つの運行から翌日に入ります");
        var seenRing = new HashSet<string>();
        foreach (var start in next.Keys)
        {
            if (seenRing.Contains(start)) continue;
            var ring = new List<string>();
            for (var u = start; u != null && next.ContainsKey(u) && !ring.Contains(u); u = next[u].Next) ring.Add(u);
            seenRing.UnionWith(ring);
            var ex = ring.Count(u => next[u].Ex);
            if (ex != 1) err("車両の割り当て", "-", "運行" + string.Join("→", ring), $"CarCycle.csv: 輪の交換点（○）が {ex} 個です（1つにします）");
        }
    }

    /// <summary>
    /// 駅係員のホームの表（StationPlatforms.csv）。サーバーは回路を停目の表の駅・番線に読み替えるので、
    /// 回路は「N番線へ」の進路の最後の回路か、停止位置の閉塞信号機の手前の閉塞回路（自動運転列車の距離の表 stops の before）でないといけない。
    /// </summary>
    private static void CheckStationPlatforms(string data, HashSet<string> circuits, Action<string, string, string, string> err)
    {
        var path = Path.Combine(data, "StationPlatforms.csv");
        if (!File.Exists(path)) { err("駅係員のホーム", "-", "-", "StationPlatforms.csv がありません"); return; }

        // 番線の回路: 「N番線へ」の進路の最後の回路
        var trackCircuits = new HashSet<string>();
        foreach (var il in Load(Path.Combine(data, "Interlockings.json")).GetProperty("interlockings").EnumerateArray())
        foreach (var r in il.GetProperty("routes").EnumerateArray())
            if (Regex.IsMatch(Str(r, "to"), @"^\d+番線$") && Arr(r, "circuits") is { Count: > 0 } cs) trackCircuits.Add(cs[^1]);

        // 停留所の閉塞回路: 停止位置の信号機（before）を、その向きの信号機として持つ回路
        var bySignal = new Dictionary<(string, string), List<string>>();
        foreach (var tc in Load(Path.Combine(data, "TrackCircuits.json")).GetProperty("trackCircuits").EnumerateArray())
        foreach (var (prop, dir) in new[] { ("upSignals", "up"), ("downSignals", "down") })
        foreach (var s in Arr(tc, prop))
        {
            if (!bySignal.TryGetValue((dir, s), out var l)) bySignal[(dir, s)] = l = new List<string>();
            l.Add(Str(tc, "name"));
        }
        var ai = Load(Path.Combine(data, "AiTrains.json"));
        var stopCircuits = new HashSet<string>();
        foreach (var s in ai.GetProperty("stops").EnumerateArray())
            if (s.TryGetProperty("before", out _) && bySignal.TryGetValue((Str(s, "dir"), Str(s, "signal")), out var l))
                stopCircuits.UnionWith(l);

        var names = new HashSet<string>();
        var perStation = new Dictionary<string, int>();
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("駅,", StringComparison.Ordinal)) continue;
            var cells = line.Split(',');
            var name = cells.Length >= 2 ? cells[0].Trim() + " " + cells[1].Trim() : "";
            var list = cells.Length >= 3 ? cells[2].Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            if (cells.Length < 3 || cells[0].Trim().Length == 0 || cells[1].Trim().Length == 0 || list.Length == 0) { err("駅係員のホーム", "-", line, "駅・ホームの名前か回路がありません"); continue; }
            if (!Regex.IsMatch(cells[1].Trim(), @"^(\d+(/\d+)?(番線|番のりば)|上り|下り)$")) err("駅係員のホーム", name, "-", "ホームの名前は「1/2番線」「5番のりば」「上り」の形にしてください（スイッチの銘板に書くため）");
            if (!names.Add(name)) err("駅係員のホーム", name, "-", "同じ名前のホームが2つあります");
            // 放送範囲の切り替えスイッチは F1〜F4 の4つで、F4 は一斉。ホームは駅ごとに3つまで
            if ((perStation[cells[0].Trim()] = perStation.GetValueOrDefault(cells[0].Trim()) + 1) == 4)
                err("駅係員のホーム", cells[0].Trim(), "-", "ホームが4つ以上あります（放送範囲のスイッチに入るのは3つまで）");
            foreach (var c in list)
            {
                if (!circuits.Contains(c)) err("駅係員のホーム", name, c, "回路が、回路の一覧（TrackCircuits.json）にありません");
                else if (!trackCircuits.Contains(c) && !stopCircuits.Contains(c))
                    err("駅係員のホーム", name, c, "番線の回路（「N番線へ」の進路の最後の回路）でも、停留所の閉塞回路（停止位置の信号機の手前）でもありません");
            }
        }
    }

    public static List<Finding> Check(string root)
    {
        var data = Path.Combine(root, "Gokko.Server", "Data");
        var www = Path.Combine(root, "Gokko.Server", "wwwroot");
        var list = new List<Finding>();
        void Err(string rule, string st, string name, string text) => list.Add(new Finding("誤り", rule, st, name, text));
        void Diff(string rule, string st, string name, string text) => list.Add(new Finding("食い違い", rule, st, name, text));

        // ---- 元になるもの: 回路・信号機・進路 ----
        var circuits = Load(Path.Combine(data, "TrackCircuits.json")).GetProperty("trackCircuits").EnumerateArray()
            .Select(c => Str(c, "name")).ToHashSet();
        var signals = Load(Path.Combine(data, "Signals.json")).GetProperty("signals").EnumerateArray().Select(s => Str(s, "name")).ToHashSet();
        var stations = Load(Path.Combine(data, "Stations.json")).EnumerateArray()
            .ToDictionary(s => Str(s, "id"), s => (Name: Str(s, "name"), Interlock: Str(s, "interlock"), Control: s.TryGetProperty("routeControl", out var rc) && rc.ValueKind == JsonValueKind.True));

        // 進路のデータ（駅 → 進路名 → 通る回路・接近の回路・信号機）
        var routes = new Dictionary<string, Dictionary<string, (List<string> Circuits, List<string> Approach, string Signal)>>();
        foreach (var il in Load(Path.Combine(data, "Interlockings.json")).GetProperty("interlockings").EnumerateArray())
        {
            var st = Str(il, "stationId");
            var map = routes[st] = new();
            if (!stations.TryGetValue(st, out var sd)) Err("駅がない", st, "-", "進路のデータの駅が、駅の一覧（Stations.json）にありません");
            else if (sd.Interlock != Str(il, "interlock")) Err("連動装置の名前", st, "-", $"進路のデータは「{Str(il, "interlock")}」、駅の一覧は「{sd.Interlock}」");
            foreach (var r in il.GetProperty("routes").EnumerateArray())
            {
                var name = Str(r, "name");
                if (!map.TryAdd(name, (Arr(r, "circuits"), Arr(r, "approach"), Str(r, "signal")))) Err("進路が2つ", st, name, "進路のデータに、同じ名前の進路が2つあります");
                foreach (var c in Arr(r, "circuits").Concat(Arr(r, "approach")).Where(c => !circuits.Contains(c)))
                    Err("回路の名前", st, name, $"進路のデータの回路 {c} が、回路の一覧（TrackCircuits.json）にありません");
                if (Arr(r, "circuits").Count == 0) Err("通る回路がない", st, name, "進路のデータに、通る回路が書かれていません");
                if (Str(r, "signal") is { Length: > 0 } sig && !signals.Contains(sig)) Err("信号機の名前", st, name, $"進路の信号機「{sig}」が、信号機の一覧（Signals.json）にありません");
            }
        }

        // ---- 番線ごとの進路（TrackRoutes.json）: 進路の名前が進路のデータにある・回路の名前がある ----
        foreach (var s in Load(Path.Combine(data, "TrackRoutes.json")).GetProperty("stations").EnumerateArray())
        {
            var st = Str(s, "id");
            var have = routes.GetValueOrDefault(st);
            if (have == null) { Err("駅がない", st, "-", "番線ごとの進路（TrackRoutes.json）の駅が、進路のデータにありません"); continue; }
            foreach (var (path, el) in Walk(s, ""))
            {
                if (el.ValueKind != JsonValueKind.Array) continue;
                var key = path[(path.LastIndexOf('.') + 1)..];
                if (key is "routes" or "thenRoutes")
                    foreach (var n in el.EnumerateArray().Select(x => x.GetString() ?? "").Where(n => !have.ContainsKey(n)))
                        Err("進路の名前", st, n, $"番線ごとの進路（{path}）の進路が、進路のデータにありません");
                if (key is "requireFree")
                    foreach (var c in el.EnumerateArray().Select(x => x.GetString() ?? "").Where(c => !circuits.Contains(c)))
                        Err("回路の名前", st, c, $"番線ごとの進路（{path}）の回路が、回路の一覧にありません");
            }
            foreach (var (path, el) in Walk(s, ""))
                if (el.ValueKind == JsonValueKind.String && path.EndsWith("fromCircuit") && !circuits.Contains(el.GetString() ?? ""))
                    Err("回路の名前", st, el.GetString() ?? "", $"番線ごとの進路（{path}）の回路が、回路の一覧にありません");
        }

        // ---- 駅係員のホーム（StationPlatforms.csv）: 回路の名前がある・番線の回路か、停留所の閉塞回路か ----
        CheckStationPlatforms(data, circuits, Err);

        // ---- 車両の割り当て（CarSets.csv・CarRules.csv・CarUnyo.csv）: 表の名前がある・時刻表のどの運行にも回す表がある ----
        CheckCarAssign(data, Err);

        // ---- 信号制御盤・電子連動装置 ----
        var panels = new Dictionary<string, (string File, JsonElement Data)>();
        foreach (var dir in new[] { Path.Combine(www, "relaypanel", "stations"), Path.Combine(www, "denshirendo", "stations") })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
            {
                var d = Load(file);
                var id = Str(d, "id");
                var rel = Path.GetRelativePath(www, file).Replace('\\', '/');
                // サーバーは relaypanel → denshirendo の順に読み、同じ駅はあとのもので上書きする
                if (panels.TryGetValue(id, out var prev))
                    Diff("盤のデータが2つ", id, "-", $"{prev.File} と {rel} の両方に、この駅のデータがあります（サーバーが使うのは {rel}。{prev.File} は使われていません）");
                panels[id] = (rel, d);
            }
        }

        foreach (var (id, (file, d)) in panels.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var have = routes.GetValueOrDefault(id);
            if (have == null) { Err("駅がない", id, "-", $"盤（{file}）の駅が、進路のデータにありません"); continue; }
            if (stations.TryGetValue(id, out var sd) && Str(d, "interlock") != sd.Interlock)
                Err("連動装置の名前", id, "-", $"盤（{file}）は「{Str(d, "interlock")}」、駅の一覧は「{sd.Interlock}」");

            var points = Items(d, "points").Select(p => Str(p, "n")).ToHashSet();
            var levers = Items(d, "signalLevers").Select(l => Str(l, "n")).ToHashSet();
            var dests = Items(d, "destButtons").Select(b => Str(b, "id")).ToHashSet();
            var panelRoutes = new HashSet<string>();
            foreach (var r in Items(d, "routes"))
            {
                var name = Str(r, "name");
                if (!panelRoutes.Add(name)) Err("進路が2つ", id, name, $"盤（{file}）に、同じ名前の進路が2つあります");
                foreach (var c in Arr(r, "circuits").Concat(Arr(r, "approach")).Concat(Arr(r, "overrun")).Where(c => !circuits.Contains(c)))
                    Err("回路の名前", id, name, $"盤の進路の回路 {c} が、回路の一覧にありません");
                if (Str(r, "lever") is { Length: > 0 } lever && !levers.Contains(lever)) Err("盤の部品", id, name, $"進路のてこ {lever} が、盤のてこにありません");
                if (Str(r, "dest") is { Length: > 0 } dest && dests.Count > 0 && !dests.Contains(dest)) Err("盤の部品", id, name, $"進路の着点 {dest} が、盤の着点ボタンにありません");
                if (r.TryGetProperty("points", out var ps) && ps.ValueKind == JsonValueKind.Object)
                    foreach (var p in ps.EnumerateObject().Where(p => !points.Contains(p.Name)))
                        Err("盤の部品", id, name, $"進路の転てつ器 {p.Name} が、盤の転てつ器にありません");

                // 誘導の進路は、gameName の入換の進路を開ける。接近の回路は、誘導で入る列車が来る側に合わせてあるので比べない
                var callOn = Str(r, "gameName") is { Length: > 0 };
                if (!have.TryGetValue(callOn ? Str(r, "gameName") : name, out var ir)) { Err("進路の名前", id, name, $"盤（{file}）の進路が、進路のデータ（Interlockings.json）にありません"); continue; }
                // 通る回路。盤の進路は、過走防護の回路（overrun）も circuits に入れている（鎖錠のため。ラインライトは点けない）ので、除いて比べる。
                // 進路のデータ（自動進路構成・自動運転列車が使う）は、行き先の回路までにして、その先の過走防護の回路を入れない決まり。
                // ゲームの進路のデータどおりに残すと決めた進路は、data-known.txt に理由と一緒に書いてある
                var over = Arr(r, "overrun").ToHashSet();
                var (pc, ic) = (Arr(r, "circuits").Where(c => !over.Contains(c)).ToHashSet(), ir.Circuits.ToHashSet());
                foreach (var c in over.Where(ic.Contains))
                    Diff("過走防護が進路のデータにある", id, name, $"盤で過走防護にしている回路 {c} が、進路のデータの通る回路に入っています");
                foreach (var c in over.Where(c => !Arr(r, "circuits").Contains(c)))
                    Diff("過走防護が盤の回路にない", id, name, $"過走防護の回路 {c} が、盤の進路の回路に入っていません（ほかの進路は入れています）");
                ic.ExceptWith(over);
                if (!pc.SetEquals(ic))
                    Diff("通る回路", id, name, $"盤だけ: {Join(pc.Except(ic))}　進路のデータだけ: {Join(ic.Except(pc))}");
                // 接近の回路。盤は、条件つきの接近（approachIf。ほかの進路・転てつ器の向きしだいで接近になる回路）も持っているので、合わせて比べる
                var pa = Arr(r, "approach").ToHashSet();
                foreach (var cond in Items(r, "approachIf"))
                    foreach (var c in Arr(cond, "circuits"))
                    {
                        pa.Add(c);
                        if (!circuits.Contains(c)) Err("回路の名前", id, name, $"盤の進路の条件つきの接近の回路 {c} が、回路の一覧にありません");
                    }
                var ia = ir.Approach.ToHashSet();
                if (!callOn && !pa.SetEquals(ia))
                    Diff("接近の回路", id, name, $"盤だけ: {Join(pa.Except(ia))}　進路のデータだけ: {Join(ia.Except(pa))}");
            }
            foreach (var n in have.Keys.Where(n => !panelRoutes.Contains(n)))
                Diff("盤にない進路", id, n, $"進路のデータにある進路が、盤（{file}）にありません");

            foreach (var h in Items(d, "signalHeads"))
                foreach (var n in Arr(h, "routes").Where(n => !panelRoutes.Contains(n)))
                    Diff("灯だけの信号", id, n, "盤に信号の灯はありますが、その進路が盤にも進路のデータにもありません（取れない進路）");
            foreach (var r in Items(d, "routes"))
                foreach (var n in Arr(r, "stops").Where(n => !panelRoutes.Contains(n)))
                    Err("盤の部品", id, Str(r, "name"), $"この進路が止める相手の進路 {n} が、盤の進路にありません");
            foreach (var l in Items(d, "trackLamps"))
                if (Str(l, "c") is { Length: > 0 } c && !circuits.Contains(c)) Err("回路の名前", id, c, "盤の軌道回路の灯の回路が、回路の一覧にありません");
            foreach (var p in Items(d, "points"))
                foreach (var c in Arr(p, "circuits").Append(Str(p, "circuit")).Where(c => c.Length > 0 && !circuits.Contains(c)))
                    Err("回路の名前", id, c, $"盤の転てつ器 {Str(p, "n")} の回路が、回路の一覧にありません");
            foreach (var x in Items(d, "directions"))
            {
                foreach (var c in Arr(x, "circuits").Where(c => !circuits.Contains(c))) Err("回路の名前", id, c, "盤の方向てこの回路が、回路の一覧にありません");
                foreach (var n in Arr(x, "out").Concat(Arr(x, "in")).Where(n => !panelRoutes.Contains(n)))
                    Err("盤の部品", id, n, "盤の方向てこが指す進路が、盤の進路にありません");
                // 当駅から出す向き。書き忘れや取り違えは、その駅だけ逆向きに開通する
                var side = Str(x, "outSide");
                if (side is not ("L" or "R")) Err("方向てこの向き", id, Str(x, "n"), "outSide（当駅から出すときのてこの向き）が L か R ではありません");
                foreach (var r in Items(d, "routes"))
                    if (Arr(x, "out").Contains(Str(r, "name")) && Str(r, "side") != side || Arr(x, "in").Contains(Str(r, "name")) && Str(r, "side") == side)
                        Err("方向てこの向き", id, Str(r, "name"), $"方向てこ {Str(x, "n")} の outSide（{side}）と、進路のてこの向きが合いません");
            }
        }
        foreach (var (id, sd) in stations.Where(s => s.Value.Control && !panels.ContainsKey(s.Key)))
            Diff("盤のない駅", id, sd.Name, "進路を扱う駅ですが、信号制御盤・電子連動装置のデータがありません");

        // ---- 在線位置（tid-layout.json・tid-paths.json） ----
        var drawn = new HashSet<string>();
        foreach (var (path, el) in Walk(Load(Path.Combine(www, "tid-layout.json")), ""))
        {
            if (!path.EndsWith(".circuits") && path != "circuits") continue;
            // 駅の線は「回路名 → 線」、駅間の線は [回路名, 長さ] の並び
            var here = el.ValueKind == JsonValueKind.Object ? el.EnumerateObject().Select(c => c.Name).ToList()
                : el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0 && el[0].ValueKind == JsonValueKind.Array
                    ? el.EnumerateArray().Where(x => x.GetArrayLength() > 0 && x[0].ValueKind == JsonValueKind.String).Select(x => x[0].GetString() ?? "").ToList()
                    : new List<string>();
            foreach (var c in here)
            {
                drawn.Add(c);
                if (!circuits.Contains(c)) Err("回路の名前", "在線位置", c, "在線位置の線（tid-layout.json）の回路が、回路の一覧にありません");
            }
        }
        foreach (var p in Load(Path.Combine(www, "tid-paths.json")).GetProperty("paths").EnumerateArray())
            foreach (var c in p.EnumerateArray().Select(x => x.GetString() ?? ""))
            {
                if (!circuits.Contains(c)) Err("回路の名前", "在線位置", c, "在線位置の通り道（tid-paths.json）の回路が、回路の一覧にありません");
                else if (!drawn.Contains(c)) Err("在線位置に線がない", "在線位置", c, "通り道（tid-paths.json）にある回路が、在線位置の線（tid-layout.json）にありません");
            }
        // 進路が通る回路は、在線位置に線がある（ないと、その進路・在線が画面に出ない）
        foreach (var (st, map) in routes)
            foreach (var (name, r) in map)
                foreach (var c in r.Circuits.Where(c => circuits.Contains(c) && !drawn.Contains(c)))
                    Diff("在線位置に線がない", st, name, $"進路が通る回路 {c} が、在線位置の線（tid-layout.json）にありません");

        // ---- 自動運転列車の距離の表（AiTrains.json） ----
        var ai = Load(Path.Combine(data, "AiTrains.json"));
        var names = stations.Values.Select(s => s.Name).ToHashSet();
        if (Load(Path.Combine(data, "LineData.json")).TryGetProperty("stations", out var lineStations))
            foreach (var x in lineStations.EnumerateObject()) names.Add(x.Value.GetString() ?? "");
        foreach (var (path, el) in Walk(Load(Path.Combine(data, "Timetable.json")), "")) // ダイヤに出てくる駅名（江原検 など、駅の一覧にない呼び名）
            if (el.ValueKind == JsonValueKind.String && path.EndsWith("stops.name")) names.Add(el.GetString() ?? "");
        foreach (var s in Items(ai, "stops"))
        {
            var where = $"{Str(s, "station")} {Str(s, "dir")} {(s.TryGetProperty("track", out var t) ? t.ToString() : "")}番線";
            if (!names.Contains(Str(s, "station"))) Err("駅がない", "自動運転", where, "停止位置の表（AiTrains.json の stops）の駅が、路線の駅にも、ダイヤの駅名にもありません");
            if (Str(s, "signal") is { Length: > 0 } sig && !signals.Contains(sig)) Err("信号機の名前", "自動運転", where, $"停止位置の表の信号機「{sig}」が、信号機の一覧にありません");
        }
        foreach (var run in Items(ai, "signalRuns"))
            if (run.TryGetProperty("signals", out var sg) && sg.ValueKind == JsonValueKind.Object)
                foreach (var s in sg.EnumerateObject().Where(s => !signals.Contains(s.Name)))
                    Err("信号機の名前", "自動運転", Str(run, "train"), $"走ったときの記録（signalRuns）の信号機「{s.Name}」が、信号機の一覧にありません");
        if (ai.TryGetProperty("circuitLengths", out var cl) && cl.ValueKind == JsonValueKind.Object)
        {
            var lengths = cl.EnumerateObject().Select(x => x.Name).ToHashSet();
            foreach (var c in lengths.Where(c => !circuits.Contains(c))) Err("回路の名前", "自動運転", c, "回路の長さの表（circuitLengths）の回路が、回路の一覧にありません");
            // 進路が通る回路は、長さが分かる（分からないと、自動運転列車の位置がずれる）
            foreach (var (st, map) in routes)
                foreach (var c in map.Values.SelectMany(r => r.Circuits).Distinct().Where(c => circuits.Contains(c) && !lengths.Contains(c)))
                    Diff("回路の長さがない", st, c, "進路が通る回路の長さが、自動運転列車の表（AiTrains.json の circuitLengths）にありません");
        }

        // ---- 自動運転列車が踏切の特発で止まる所（CrossingStops.csv: 踏切, 信号機, 距離） ----
        var crossings = Load(Path.Combine(data, "Crossings.json")).EnumerateArray().Select(c => c.GetString() ?? "").ToHashSet();
        var stopsPath = Path.Combine(data, "CrossingStops.csv");
        var guarded = new HashSet<string>();
        if (!File.Exists(stopsPath)) Err("ファイルがない", "踏切", "CrossingStops.csv", "自動運転列車が踏切の特発で止まる所の表がありません");
        else
        {
            var rows = File.ReadAllLines(stopsPath).Select((l, i) => (Line: l.Trim().TrimStart('﻿'), No: i + 1))
                .Where(x => x.Line.Length > 0 && !x.Line.StartsWith('#') && !x.Line.StartsWith("踏切,"));
            foreach (var (line, no) in rows)
            {
                var c = line.Split(',').Select(x => x.Trim()).ToArray();
                var where = $"{no}行目";
                if (c.Length < 3) { Err("形", "踏切", where, "「踏切, 信号機, 距離」の形ではありません"); continue; }
                if (!crossings.Contains(c[0])) Err("踏切の名前", "踏切", where, $"踏切「{c[0]}」が踏切の一覧（Crossings.json）にありません");
                if (!signals.Contains(c[1])) Err("信号機の名前", "踏切", where, $"信号機「{c[1]}」が信号機の一覧にありません");
                if (!double.TryParse(c[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m) || m < 0 || m > 3000)
                    Err("距離", "踏切", where, $"距離「{c[2]}」が 0〜3000 の m ではありません");
                guarded.Add(c[0]);
            }
        }
        foreach (var c in crossings.Where(c => !guarded.Contains(c)))
            Diff("踏切の止まる所がない", "踏切", c, "CrossingStops.csv に行がないので、自動運転列車はこの踏切の特発で止まりません");

        // ---- 自動運転列車を途中の駅から出すのは、アリにした・時刻を飛ばしたときから6時間だけ（AiTrains.CatchUpWindow） ----
        // その時刻に走っているはずだった列車が線区を走り終える（進路を扱う駅の最初から最後まで＋始発駅で待つ10分）より長くなければならない
        var window = TimeSpan.FromHours(6);
        foreach (var t in Items(Load(Path.Combine(data, "Timetable.json")), "trains"))
        {
            var times = Items(t, "stops")
                .Where(s => stations.TryGetValue(Str(s, "st"), out var sd) && sd.Control)
                .Select(s => Str(s, "dep") is { Length: > 0 } d ? d : Str(s, "arr"))
                .Select(x => x.Split(':') is [var h, var m, ..] && int.TryParse(h, out var hh) && int.TryParse(m, out var mm) ? new TimeSpan(hh, mm, x.Split(':') is [_, _, var sec] && int.TryParse(sec, out var ss) ? ss : 0) : (TimeSpan?)null) // 24時を過ぎた時刻（24:10:00）もある
                .OfType<TimeSpan>().ToList();
            if (times.Count < 2) continue;
            var span = times[^1] - times[0];
            if (span < TimeSpan.Zero) span += TimeSpan.FromDays(1);
            if (span + TimeSpan.FromMinutes(10) >= window)
                Err("途中から出す長さ", "自動運転", Str(t, "number"), $"線区の中を {span.TotalMinutes:0}分走るので、途中の駅から出す長さ（6時間）に収まりません（AiTrains.CatchUpWindow を見直す）");
        }

        return list.Distinct().ToList();
    }

    // ---- 読むための小さな道具 ----

    private static JsonElement Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path), Json);
        return doc.RootElement.Clone();
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static List<string> Arr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList() : new();

    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    /// <summary>JSON の中身を、場所の名前（a.b.c）つきで全部たどる。</summary>
    private static IEnumerable<(string Path, JsonElement El)> Walk(JsonElement e, string path)
    {
        yield return (path, e);
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject())
                foreach (var x in Walk(p.Value, path.Length == 0 ? p.Name : $"{path}.{p.Name}"))
                    yield return x;
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var item in e.EnumerateArray())
                foreach (var x in Walk(item, path))
                    yield return x;
    }

    private static string Join(IEnumerable<string> items)
    {
        var l = items.OrderBy(x => x, StringComparer.Ordinal).ToList();
        return l.Count == 0 ? "なし" : string.Join("・", l);
    }
}

/// <summary>
/// わざと違えている食い違い（data-known.txt）。1行に「決まりの名前 TAB 駅 TAB 進路や回路の名前（どれでもなら *）」。# から後ろに理由を書く。
/// </summary>
public sealed class DataKnown
{
    private readonly List<(string Rule, string Station, string Name, string Raw)> _items = new();

    public static DataKnown Load(string path)
    {
        var k = new DataKnown();
        if (!File.Exists(path)) return k;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = Regex.Replace(raw, "#.*$", "").Trim();
            if (line.Length == 0) continue;
            var p = line.Split('\t', StringSplitOptions.TrimEntries);
            if (p.Length < 2) continue;
            k._items.Add((p[0], p[1], p.Length > 2 ? p[2] : "*", line.Replace('\t', ' ')));
        }
        return k;
    }

    private static bool Match((string Rule, string Station, string Name, string Raw) x, DataCheck.Finding f) =>
        x.Rule == f.Rule && (x.Station == "*" || x.Station == f.Station) && (x.Name == "*" || x.Name == f.Name);

    public bool Covers(DataCheck.Finding f) => _items.Any(x => Match(x, f));

    /// <summary>もう当てはまる食い違いがない行（消し忘れ）。</summary>
    public List<string> Unused(List<DataCheck.Finding> diffs) => _items.Where(x => !diffs.Any(f => Match(x, f))).Select(x => x.Raw).ToList();
}
