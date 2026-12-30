using System.Collections.Concurrent;
using System.Text.Json;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 信号制御盤・電子連動装置の全駅の点検: サーバーが使う駅データで、進路の全部の組、てこと着点の全部の組み合わせ、
/// 接近区間の条件、転てつ器の回路を機械的に回す。最後に、乱数の操作と列車で、崩れてはいけない決まりを見る。
/// </summary>
public static partial class RelayCheck
{
    /// <summary>見た組み合わせの数（結果に出す）。</summary>
    private static readonly ConcurrentDictionary<string, int> AuditCounts = new();
    private static void Count(string what, int n = 1) => AuditCounts.AddOrUpdate(what, n, (_, x) => x + n);

    /// <summary>サーバーが使う駅データ（同じ駅が両方にあれば電子連動装置）。</summary>
    private static List<(string Id, string Screen)> UsedStations(string root) =>
        new[] { "relaypanel", "denshirendo" }
            .SelectMany(s => Directory.GetFiles(Path.Combine(root, "Gokko.Server", "wwwroot", s, "stations"), "*.json").Select(f => (Id: Path.GetFileNameWithoutExtension(f), Screen: s)))
            .GroupBy(x => x.Id).Select(g => g.Last()).OrderBy(x => x.Id, StringComparer.Ordinal).ToList();

    /// <summary>
    /// 同時に開通してはいけない組のうち、進路の回路が重ならないもの。同じ番線へ反対側から入る・同じ番線から逆向きに出る進路や、
    /// 着点の先の転てつ器を反対に使う進路で、回路の重なりだけでは防げない。駅データの points と stops で防ぐ。
    /// </summary>
    private static readonly Dictionary<string, string> MustConflict = new()
    {
        ["TH58"] = "2RC-9LB 9LB-5L",
        ["TH66S"] = "12L-13RA 12L-13RB 12L-2R 1RB-11R 1RA-11R 2R-11R 5LD-15L13 5LD-16L13 4L-11R 3L-11R",
        ["TH67"] = "1RA-23R 1RB-24R 21L-2L 21L-6R 22L-3L 22L-7R 25LC-2L 25LD-3L 3L-5L 4L-6R 5L-7R 1RB-8R 1RA-8R",
        ["TH70"] = "11R-1R 12L-2L 1R-4R 1R-12L",
        ["TH75"] = "15L4-9LA 15LD5-3L 15LD5-9LA 15LD6-4L 15LD6-9LA 1RD5-25R 1RD6-26R 24R-7R 25R-7R 26R-7R 1RD5-26R 1RD5-15LD6 1RD6-25R 1RD6-15LD5 5RA-7R 3L-15LD6"
    };

    /// <summary>方向てこも効くように、駅扱いてこを全部「駅扱」にした盤。</summary>
    private static Board AuditBoard(string root, string id, string screen)
    {
        var b = new Board(root, id, false, screen);
        foreach (var a in b.Data.Areas) b.Op("area", a.Id, "R");
        b.Wait(0.2);
        return b;
    }

    private static IEnumerable<(string, Action)> AuditCases(string root)
    {
        var links = ReadLinks(root);
        foreach (var (id, screen) in UsedStations(root))
        {
            Board Open() => AuditBoard(root, id, screen);
            // 隣の駅へ出す進路と受ける進路のように、方向てこの向きが違う組は、同時に取れない
            static bool Together(RelayStationData d, RelayRoute a, RelayRoute b) =>
                !d.Directions.Any(x => x.Out.Contains(a.Name) && x.In.Contains(b.Name) || x.In.Contains(a.Name) && x.Out.Contains(b.Name))
                && a.Points.All(p => b.Points.GetValueOrDefault(p.Key, p.Value) == p.Value)
                && !a.Circuits.Intersect(b.Circuits).Except(a.Overrun).Except(b.Overrun).Any() && !a.Stops.Contains(b.Game) && !b.Stops.Contains(a.Game);

            yield return ($"{id}: 進路の全部の組で、競合する組は同時に取れず、競合しない組は両方取れる", () =>
            {
                var bad = new List<string>();
                var data = Open().Data;
                var must = MustConflict.GetValueOrDefault(id, "").Split(' ', StringSplitOptions.RemoveEmptyEntries).SelectMany(x => { var p = x.Split('-'); return new[] { (p[0], p[1]), (p[1], p[0]) }; }).ToHashSet();
                foreach (var n in must.Select(m => m.Item1)) if (data.Routes.All(r => r.Name != n)) bad.Add($"{n} という進路がない");
                // 増結車がいるときだけ開く誘導の進路は、在線がないと取れないので、CallOnCheck.cs で見る（ほかの機械的な点検も同じ）
                foreach (var r1 in data.Routes.Where(r => !r.CoupleOnly))
                foreach (var r2 in data.Routes.Where(r => r.Lever != r1.Lever && !r.CoupleOnly))
                {
                    Count("進路の組");
                    var b = Open();
                    b.Directions(r1); b.Take(r1);
                    foreach (var d in data.Directions.Where(d => (d.Out.Contains(r2.Name) || d.In.Contains(r2.Name)) && !d.Out.Contains(r1.Name) && !d.In.Contains(r1.Name)))
                        b.Op("direction", d.N, d.Out.Contains(r2.Name) ? d.OutSide : d.InSide);
                    b.Lever(r2.Lever, r2.Side); if (r2.Dest != null) b.Dest(r2.Dest);
                    b.Wait(26);   // 転換4秒＋踏切の現示時素20秒
                    var both = b.Go(r2.Name) && b.Set.Contains(r2.Name);
                    if (!b.Go(r1.Name)) bad.Add($"{r1.Name} のあとに {r2.Name} を扱うと {r1.Name} が消える");
                    if (both && must.Contains((r1.Name, r2.Name))) bad.Add($"{r1.Name} と {r2.Name} が両方取れる");
                    else if (both != Together(data, r1, r2)) bad.Add($"{r1.Name} のあとの {r2.Name} が{(both ? "取れてしまう" : "取れない")}");
                    // 先の進路のてこを戻せば、待っていた進路が取れる（待ったまま戻せなくならない）
                    b.Lever(r1.Lever, "N"); b.Directions(r2); b.Wait(26);
                    if (!b.Go(r2.Name)) bad.Add($"{r1.Name} を戻しても {r2.Name} が取れない（選んでいる進路 {b.Request(r2.Lever)}、取っている進路 {string.Join("・", b.Set)}）");
                    b.Lever(r2.Lever, "N"); b.Wait(1);
                    if (b.Set.Count > 0) bad.Add($"{r1.Name}・{r2.Name} を戻しても {string.Join("・", b.Set)} が残る");
                }
                if (bad.Count > 0) throw new InvalidOperationException($"{bad.Count}件: " + string.Join("、", bad.Take(12)));
            });

            yield return ($"{id}: てこの向きと着点の全部の組み合わせで、その進路だけが取れる", () =>
            {
                var data = Open().Data;
                foreach (var l in data.SignalLevers)
                foreach (var side in l.Side.Select(c => c.ToString()))
                foreach (var dest in data.DestButtons.Select(x => (string?)x.Id).Prepend(null))
                {
                    Count("てこと着点の組み合わせ");
                    var want = data.Routes.Where(r => r.Lever == l.N && r.Side == side && !r.CoupleOnly && (r.ByLever || dest != null && r.HasDest(dest))).ToList();
                    if (want.Count > 1) throw new InvalidOperationException($"{l.N}{side}・着点 {dest} に進路が {want.Count} つある");
                    var through = dest == null ? [] : data.Routes.Where(r => r.Lever == l.N && r.Side == side).SelectMany(r => r.Through.Where(t => t.Key == dest).SelectMany(t => new[] { r.Name, t.Value })).ToList();
                    var names = want.Select(r => r.Name).Concat(want.Count == 0 ? through : []).OrderBy(x => x).ToList();
                    var b = Open();
                    foreach (var n in names) b.Directions(data.Routes.First(r => r.Name == n));
                    b.Lever(l.N, side); if (dest != null) b.Dest(dest);
                    b.Wait(26);
                    b.Need(b.Set.OrderBy(x => x).SequenceEqual(names), $"{l.N}{side}・着点 {dest}: 取れるはずは {string.Join("・", names)}、取れたのは {string.Join("・", b.Set)}");
                    b.Lever(l.N, "N"); b.Wait(1);
                    foreach (var n in names.Where(b.Set.Contains)) { var r = data.Routes.First(x => x.Name == n); b.Lever(r.Lever, r.Side); b.Lever(r.Lever, "N"); }   // 総括制御で保った進路
                    b.Wait(1);
                    b.Need(b.Set.Count == 0 && b.LitCount == 0, $"{l.N}{side}・着点 {dest}: 戻しても {string.Join("・", b.Set)} が残る");
                }
            });

            yield return ($"{id}: てこを戻した進路の途中に列車が止まっていても、前方の転てつ器は時素で解けない", () =>
            {
                var bad = new List<string>();
                foreach (var r in Open().Data.Routes.Where(r => !r.CoupleOnly))
                {
                    var path = r.Circuits.Except(r.Overrun).ToList();
                    for (var i = 0; i < path.Count - 1; i++)   // 着点に入った列車は数えない（着点の区分は時素で解けてよい）
                    {
                        var b = Open(); b.Directions(r); b.Take(r);
                        b.Occ(path[0]); b.Lever(r.Lever, "N"); b.Wait(0.4);
                        for (var k = 1; k <= i; k++) { b.Occ(path[k]); b.Wait(0.4); }
                        b.Wait(Math.Max(30, r.GroupTimes?.Max() ?? 0) + 1);
                        foreach (var (n, was) in r.Points)
                        {
                            var at = b.Data.Points.First(p => p.N == n).All.Select(c => path.IndexOf(c)).Where(x => x >= 0).ToList();
                            if (at.Count == 0 || at.Min() <= i) continue;
                            Count("途中に止まった列車の前方の転てつ器");
                            b.TryOp("point", n, was == "N" ? "R" : "L"); b.Wait(6);
                            if (b.Point(n) != was) bad.Add($"{r.Name}: {path[i]} に止まったままで {n} が動く");
                        }
                    }
                }
                if (bad.Count > 0) throw new InvalidOperationException($"{bad.Count}件: " + string.Join("、", bad.Take(12)));
            });

            if (screen == "denshirendo" && File.Exists(Path.Combine(root, "Gokko.Server", "wwwroot", "relaypanel", "stations", id + ".json")))
                yield return ($"{id}: 接近鎖錠の時素が、信号制御盤のデータと電子連動装置のデータで同じ", () =>
                {
                    var (d, p) = (Open().Data, AuditBoard(root, id, "relaypanel").Data);
                    var bad = d.Routes.Select(r => (r.Name, A: r.ApproachTime ?? d.ApproachTime, B: p.Routes.FirstOrDefault(x => x.Name == r.Name) is { } q ? q.ApproachTime ?? p.ApproachTime : -1))
                        .Where(x => x.A != x.B).Select(x => $"{x.Name} 電子連動装置 {x.A}秒・信号制御盤 {x.B}秒").ToList();
                    if (bad.Count > 0) throw new InvalidOperationException(string.Join("、", bad));
                });

            yield return ($"{id}: 接近鎖錠は、接近区間の条件がそろっているときだけかかる", () =>
            {
                var bad = new List<string>();
                foreach (var r in Open().Data.Routes.Where(r => !r.CoupleOnly))
                {
                    // 条件のない回路は、いつでもかかる
                    foreach (var c in r.Approach.Where(c => !r.ApproachIf.Any(a => a.Circuits.Contains(c))))
                    {
                        Count("接近区間の回路");
                        var b = Open(); b.Directions(r); b.Take(r);
                        b.Occ(c); b.Lever(r.Lever, "N"); b.Wait(1);
                        if (!b.Timer(r.Name)) bad.Add($"{r.Name}: {c} に列車がいるのに、すぐ解ける");
                    }
                    foreach (var a in r.ApproachIf)
                    foreach (var c in a.Circuits)
                    foreach (var (hold, back) in new[] { (true, false), (true, true), (false, false) })   // back: 手前の信号のてこを先に戻す
                    {
                        if (back && a.Signals.Count == 0) continue;
                        Count("接近区間の条件");
                        var b = Open();
                        b.Neighbor = hold ? a.Other.ToHashSet() : [];
                        b.NeighborPoints = a.OtherPoints.ToDictionary(p => p.Key, p => hold ? p.Value : p.Value == "N" ? "R" : "N");
                        var why = string.Join("・", a.Signals.Concat(a.Points.Select(p => p.Key + p.Value)).Concat(a.Other).Concat(a.OtherPoints.Select(p => p.Key + p.Value)).Append(a.Dir).Append(a.Occ).Where(x => x != null));
                        foreach (var d in b.Data.Directions.Where(d => a.Dir?[..^1] == d.N))
                            b.SecDir = d.DirOf(hold ? a.Dir![^1..] : a.Dir!.EndsWith('L') ? "R" : "L");
                        // 受ける進路は、出す向きの区間では初めから取れない（方向てこの鎖錠）。取ってから区間の向きを変える
                        var flip = !hold && a.Dir != null ? b.SecDir : null;
                        if (flip != null && b.Data.Directions.Any(d => a.Dir![..^1] == d.N && d.In.Contains(r.Name))) b.SecDir = flip == Dir.Up ? Dir.Down : Dir.Up;
                        var signals = a.Signals.Select(n => b.Data.Routes.First(x => x.Name == n)).ToList();
                        if (hold && signals.Any(s => s.Stops.Contains(r.Name))) continue;   // 組で取る進路（新野崎の 25LC と 21L）は、盤では別々に取らない
                        if (hold) foreach (var s in signals) { b.Directions(s); b.Take(s); }
                        foreach (var (p, pos) in a.Points)
                        {
                            if (r.Points.ContainsKey(p)) { if (r.Points[p] != pos) bad.Add($"{r.Name}: 条件の転てつ器 {p} が進路の向きと逆"); continue; }
                            b.Op("point", p, (hold ? pos : pos == "N" ? "R" : "N") == "N" ? "L" : "R");
                        }
                        b.Wait(6); b.Directions(r); b.Take(r);
                        if (flip != null) { b.SecDir = flip; b.Wait(0.2); }
                        b.Occ(hold && a.Occ != null ? $"{c} {a.Occ}" : c); b.Wait(0.2);
                        if (back) foreach (var s in signals) b.Lever(s.Lever, "N");
                        b.Lever(r.Lever, "N"); b.Wait(1);
                        // 同じ回路が別の条件にもあって、そちらがそろっていれば、かかってよい
                        var others = r.ApproachIf.Any(o => o != a && o.Circuits.Contains(c));
                        if (hold && !b.Timer(r.Name)) bad.Add($"{r.Name}: {why} がそろって{(back ? "（先にてこを戻した）" : "")} {c} に列車がいるのに、すぐ解ける");
                        if (!hold && !others && b.Set.Contains(r.Name) && !a.Points.Keys.Any(r.Points.ContainsKey)) bad.Add($"{r.Name}: {why} がそろっていないのに、{c} の列車で時素がかかる");
                    }
                }
                if (bad.Count > 0) throw new InvalidOperationException($"{bad.Count}件: " + string.Join("、", bad.Take(12)));
            });

            yield return ($"{id}: 駅データの形（接近区間・条件・転てつ器の回路）", () =>
            {
                var data = Open().Data;
                var bad = new List<string>();
                foreach (var r in data.Routes)
                {
                    // 接近区間が、駅の両側の回路にまたがらない（隣の駅の同じ名前の回路と取り違えていない）
                    var next = r.Approach.Concat(r.ApproachIf.SelectMany(a => a.Circuits)).Where(c => System.Text.RegularExpressions.Regex.IsMatch(c, "^TH[0-9]+S?_")).Select(c => c.Split('_')[0]).Where(s => s != id).Distinct().ToList();
                    if (next.Count > 1) bad.Add($"{r.Name} の接近区間が {string.Join("・", next)} の両方にある");
                    // 手前の信号の、そのまた接近区間は、手前の進路がこの進路へ向いているときだけ接近区間になる。
                    // 条件がないと、駅を出ていった列車や、ほかの番線へ入る列車でも時素がかかる
                    var before = data.Routes.Where(q => q.Side == r.Side && q.Name != r.Name && q.Circuits.Except(q.Overrun).LastOrDefault() is { } to && r.Approach.Contains(to)).ToList();
                    foreach (var c in r.Approach.Where(c => !r.ApproachIf.Any(a => a.Circuits.Contains(c)) && before.Any(q => q.Approach.Contains(c) && !q.Circuits.Contains(c))))
                        bad.Add($"{r.Name} の接近区間 {c} に条件がない（{before.First(q => q.Approach.Contains(c)).Name} の接近区間でもある）");
                    foreach (var a in r.ApproachIf)
                    {
                        if (a.Signals.Count + a.Points.Count + a.Other.Count + a.OtherPoints.Count == 0 && a.Dir == null && a.Occ == null) bad.Add($"{r.Name} の接近区間に、条件の書いていないものがある");
                        foreach (var n in a.Signals.Where(n => data.Routes.All(x => x.Name != n))) bad.Add($"{r.Name} の条件の進路 {n} がない");
                        foreach (var p in a.Points.Keys.Where(p => data.Points.All(x => x.N != p))) bad.Add($"{r.Name} の条件の転てつ器 {p} がない");
                        if (a.Dir != null && data.Directions.All(d => d.N != a.Dir[..^1])) bad.Add($"{r.Name} の条件の方向てこ {a.Dir} がない");
                        foreach (var p in a.OtherPoints.Keys)
                            if (UsedStations(root).All(s => !p.StartsWith(s.Id + "_") || new Board(root, s.Id, false, s.Screen).Data.Points.All(x => $"{s.Id}_{x.N}" != p))) bad.Add($"{r.Name} の条件の隣の駅の転てつ器 {p} がない");
                        foreach (var o in a.Other)
                            if (UsedStations(root).Select(s => new Board(root, s.Id, false, s.Screen).Data).All(d => d.Routes.All(x => $"{d.Interlock}/{x.Name}" != o))) bad.Add($"{r.Name} の条件の隣の駅の進路 {o} がない");
                    }
                }
                // 転てつ器の回路: 分かれ目のある回路は、その転てつ器の回路に入っている（入っていないと、列車の下で転換できてしまう）
                foreach (var l in links.SelectMany(g => g).Where(l => l.C.StartsWith(id + "_")))
                foreach (var p in l.When.Keys)
                {
                    var def = data.Points.FirstOrDefault(x => x.N == p);
                    if (def == null) bad.Add($"つながりの表の転てつ器 {p} が駅データにない");
                    else if (!def.All.Contains(l.C)) bad.Add($"転てつ器 {p} の回路に {l.C} がない");
                }
                if (bad.Count > 0) throw new InvalidOperationException($"{bad.Count}件: " + string.Join("、", bad.Distinct().Take(12)));
            });

            yield return ($"{id}: 乱数の操作と列車で、競合・在線下の転換・消え残りがない", () => Fuzz(root, id, screen, links));
        }

        yield return ("大道寺: 駅を出ていく列車が藤江方にいても、6L はてこを戻せばすぐ解け、続けて 5L が取れる", () =>
        {
            var b = new Board(root, "TH65", false, "relaypanel");
            b.Lever("6", "L"); b.Dest("T"); b.Until("6L", 10);
            b.SecDir = Dir.Up; b.Occ("DF2T"); b.Wait(1);
            b.Lever("6", "N"); b.Wait(0.4);
            b.Need(b.Set.Count == 0 && b.LitCount == 0, "6L が解けない（灯が残る）");
            b.Lever("5", "L"); b.Dest("T"); b.Until("5L", 6);
        });
        yield return ("大道寺: 4番線へ来る列車が藤江方にいる（13L・12L が開通）ときは、6L に時素がかかる", () =>
        {
            var b = new Board(root, "TH65", false, "relaypanel");
            var r = b.Data.Routes.ToDictionary(x => x.Name);
            b.SecDir = Dir.Down;
            b.Directions(r["13LD"]); b.Take(r["13LD"]); b.Take(r["12L"]); b.Take(r["6L"]);
            b.Occ("DF2T"); b.Wait(1); b.Lever("6", "N"); b.Wait(58);
            b.Need(b.Timer("6L"), "60秒たつ前に 6L が解けた");
            b.Wait(3); b.Need(!b.Set.Contains("6L"), "60秒で 6L が解けない");
        });
        // 「ゲームに載っていない」の点滅は、その進路へ来る列車がいるときだけ（TrackNotInGame）
        yield return ("大道寺: 3R・7R は、別の番線へ来る列車では点滅せず、その進路へ来る列車がいてゲームに載らないときは点滅する", () =>
        {
            foreach (var (name, first, on) in new[] { ("3R", "1RA", false), ("3R", "1RB", true), ("7R", "1RB", false), ("7R", "2R", true) })
            {
                var b = AuditBoard(root, "TH65", "relaypanel");
                var r = b.Data.Routes.ToDictionary(x => x.Name);
                b.Directions(r[name]); b.Take(r[name]); b.Take(r[first]);
                b.NoGame = true; b.Occ("上り156T"); b.Wait(7);
                b.Need(b.NotInGame.Contains(name) == on, $"{first} へ来る列車で {name} が" + (on ? "点滅しない" : "点滅する"));
            }
        });
        yield return ("三郷（人間卒業モードの画面だけで扱う）: 進路の全部の組で、競合する組は同時に取れず、取り消すと何も残らず、取り直せる", () =>
        {
            var routes = new Board(root, "TH57", true, "ctc").Data.Routes;
            foreach (var r1 in routes) foreach (var r2 in routes.Where(r => r != r1))
            {
                Count("進路の組");
                var b = new Board(root, "TH57", true, "ctc");
                b.Op("take", r1.Name); b.Until(r1.Name, 10);
                var conflict = r1.Stops.Contains(r2.Name) || r2.Stops.Contains(r1.Name);
                var refused = b.TryOp("take", r2.Name) != null; b.Wait(10);
                b.Need(b.Set.Contains(r2.Name) != conflict && b.Set.Contains(r1.Name) && refused == (r1.Lever == r2.Lever), $"{r1.Name} のあとの {r2.Name}（取っている進路 {string.Join("・", b.Set)}）");
                b.TryOp("cancel", r1.Name); b.TryOp("cancel", r2.Name); b.Wait(1);
                b.Need(!b.Set.Any() && b.LitCount == 0, $"{r1.Name}・{r2.Name} を取り消しても残る");
                b.Op("take", r2.Name); b.Until(r2.Name, 10);
            }
        });
        yield return ("進路てこ式: 列車が抜けた区分の転てつ器を転換してからてこを倒し直しても、違う向きのまま信号が開かず、向きがそろってから開く", () =>
        {
            var n = 0;
            foreach (var (id, screen) in UsedStations(root))
            foreach (var r in AuditBoard(root, id, screen).Data.Routes.Where(r => r.ByLever && r.Points.Count > 0 && r.Groups.Count > 1))
            {
                var b = AuditBoard(root, id, screen);
                b.Directions(r); b.Take(r);
                foreach (var g in r.Groups.Where(g => !g.All(r.Overrun.Contains))) { b.Occ(g[0]); b.Wait(2); }
                b.Lever(r.Lever, "N"); b.Wait(40);
                var turned = r.Points.Where(p => b.TryOp("point", p.Key, p.Value == "N" ? "R" : "L") == null).Select(p => p.Key).ToList();
                b.Wait(6);
                if (turned.All(p => b.Point(p) == r.Points[p])) continue;   // どの区分もまだ解けていない
                n++;
                b.Lever(r.Lever, r.Side); b.Occ("");
                for (var i = 0; i < 10; i++) { b.Wait(1); b.Need(!b.Go(r.Name) || r.Points.All(p => b.Point(p.Key) == p.Value), $"{id} {r.Name}: 転てつ器の向きが違うまま信号が開いた"); }
                foreach (var p in turned) while (b.PtLever(p) != "A") b.Op("point", p, b.PtLever(p) == "N" ? "R" : "L");
                b.Until(r.Name, 40);
            }
            if (n == 0) throw new InvalidOperationException("転換できた進路が1つもない");
        });
        yield return ("人間卒業モード: 解ける途中の進路があるときは、取り消せとは言わず、解けるまでの秒数を返す", () =>
        {
            var b = new Board(root, "TH76", true, "relaypanel");
            var r = b.Data.Routes.First(x => x.Name == "5LC");
            b.Op("take", "5LC"); b.Until("5LC", 10);
            b.Occ(r.Approach.First(c => !r.ApproachIf.Any(a => a.Circuits.Contains(c)))); b.Wait(1);
            b.Op("cancel", "5LC"); b.Wait(1);
            b.Need(b.TryOp("take", "5LA")?.Contains("時素で解ける途中") == true, "理由が違う: " + b.TryOp("take", "5LA"));
        });
        yield return ("電子連動装置の画面: 進路の線が、信号機から着点まで切れ目なく1本につながり、通らない線は点かない", () =>
        {
            var bad = new List<string>();
            var n = 0;
            foreach (var file in Directory.GetFiles(Path.Combine(root, "Gokko.Server", "wwwroot", "denshirendo", "screens"), "*.json"))
            {
                var screen = JsonDocument.Parse(File.ReadAllText(file)).RootElement;
                var segments = screen.GetProperty("segments").EnumerateArray().ToList();
                foreach (var id in screen.GetProperty("stations").EnumerateArray().Select(s => s.GetString()!))
                foreach (var r in new Board(root, id, false, "denshirendo").Data.Routes)
                {
                    n++;
                    bool Open(JsonElement leg) => leg.ValueKind != JsonValueKind.Array
                        || (leg[0].ValueKind == JsonValueKind.Array ? leg.EnumerateArray().ToList() : [leg])
                            .All(l => l[0].GetString() == id && r.Points.GetValueOrDefault(l[1].GetString()!) == l[2].GetString());
                    var circuits = r.Circuits.Except(r.Overrun).ToHashSet();
                    var lit = segments.Where(s => circuits.Contains(s.GetProperty("c").GetString()!)
                        && (!s.TryGetProperty("leg", out var leg) || Open(leg)) && (!s.TryGetProperty("lit", out var on) || Open(on))).ToList();
                    // 線の端を数える: ほかの線の端と重ならない端が、信号機側と着点側の2つだけなら、切れ目も余りもない
                    var ends = lit.Select(s => s.GetProperty("p").EnumerateArray().Select(p => (X: p[0].GetDouble(), Y: p[1].GetDouble())).ToList())
                        .SelectMany(p => new[] { p[0], p[^1] }).ToList();
                    var free = ends.Where(p => ends.Count(q => Math.Abs(p.X - q.X) < .01 && Math.Abs(p.Y - q.Y) < .01) == 1).ToList();
                    if (free.Count != 2) bad.Add($"{id} {r.Name}: 線の端が {free.Count} 個（{string.Join(" ", free.Select(p => $"{p.X},{p.Y}"))}）");
                }
            }
            if (n == 0 || bad.Count > 0) throw new Exception($"{bad.Count}件（進路 {n}）: {string.Join("、", bad.Take(12))}");
        });
    }

    /// <summary>
    /// 乱数の操作と列車。列車は開通した進路に接近区間から入り、回路を順に進んで着点に止まり、しばらくして消える。
    /// 操作のたびに、同時に開通してはいけない進路・在線している転てつ器の転換・灯の過不足を見る。終わったら全部戻し、何も残らず、全部の進路が取り直せることを見る。
    /// </summary>
    private static void Fuzz(string root, string id, string screen, ILookup<string, Link> links)
    {
        for (var seed = 1; seed <= 12; seed++)
        {
            var rnd = new Random(seed * 7919);
            var b = AuditBoard(root, id, screen);
            var data = b.Data;
            var routes = data.Routes.ToDictionary(r => r.Name);
            var plain = data.Routes.Where(r => !r.CallOn).ToList();   // 誘導の進路は在線があっても開くので、乱数の操作には入れない（CallOnCheck.cs）
            var trains = new List<(List<string> Path, int At, int Stay)>();   // At: 先頭のいる回路。最後尾は1つ手前
            var points = data.Points.ToDictionary(p => p.N, p => b.Point(p.N));
            var log = new Queue<string>();
            void Say(string s) { log.Enqueue(s); if (log.Count > 14) log.Dequeue(); }
            string Where() => $"（種 {seed}: {string.Join(" → ", log)}）";
            void OccSet()
            {
                // 着点に入りきった列車は、着点の回路だけにいる
                var occ = trains.SelectMany(t => t.At >= t.Path.Count ? t.Path.TakeLast(1) : t.Path.Skip(Math.Max(0, t.At - 1)).Take(t.At == 0 ? 1 : 2)).ToHashSet();
                b.Occ(string.Join(' ', occ));
            }
            var still = data.Points.Select(p => p.N).ToHashSet();
            b.OnTick = () =>
            {
                var now = b.Settled;
                foreach (var p in data.Points.Where(p => !now.ContainsKey(p.N) && still.Contains(p.N)))
                    b.Need(!p.All.Any(b.NowOcc.Contains), $"列車のいる転てつ器 {p.N} が転換を始めた{Where()}");
                still = now.Keys.ToHashSet();
            };
            void Check()
            {
                Count("乱数の操作の手順");
                var live = b.Set.Select(n => routes[n]).ToList();
                var go = live.Where(r => b.Go(r.Name)).ToList();
                var occ = b.OccList;
                foreach (var r in go)
                {
                    b.Need(!r.Circuits.Any(occ.Contains), $"在線のある {r.Name} の信号が開いている{Where()}");
                    b.Need(r.Points.All(p => b.Point(p.Key) == p.Value && !b.Moving.Contains(p.Key)), $"{r.Name} の転てつ器が合っていないのに信号が開いている{Where()}");
                    foreach (var o in go.Where(o => string.CompareOrdinal(o.Name, r.Name) > 0))
                        b.Need(!r.Circuits.Intersect(o.Circuits).Except(r.Overrun).Except(o.Overrun).Any() && !r.Stops.Contains(o.Name) && !o.Stops.Contains(r.Name), $"競合する {r.Name} と {o.Name} が同時に開いている{Where()}");
                }
                foreach (var p in data.Points)
                {
                    if (b.Moving.Contains(p.N) && points[p.N] == "") continue;
                    // 転換を始めた瞬間に、転てつ器の上に列車がいない
                    if (b.Moving.Contains(p.N)) { b.Need(!p.All.Any(occ.Contains), $"列車のいる転てつ器 {p.N} が転換を始めた{Where()}"); points[p.N] = ""; }
                    else points[p.N] = b.Point(p.N);
                }
                if (screen != "relaypanel") return;
                var lit = b.LitList;
                foreach (var c in b.LampCircuits)
                {
                    var now = b.Lamp(c);
                    if (occ.Contains(c)) b.Need(now.Contains("red") || b.PointsOf(c).Any(b.Moving.Contains), $"在線の {c} が赤く点かない{Where()}");
                    else b.Need(!now.Contains("red") && (now.Count == 0 || lit.Contains(c) || b.SharedLamp(c)), $"在線も進路もない {c} が点く{Where()}");
                }
            }
            for (var step = 0; step < 160; step++)
            {
                switch (rnd.Next(10))
                {
                    case < 4:
                    {
                        var r = plain[rnd.Next(plain.Count)];
                        if (rnd.Next(3) == 0) b.Directions(r);
                        if (b.Sig(r.Lever) == "N") b.Lever(r.Lever, r.Side);
                        if (r.Dest != null) b.Dest(rnd.Next(8) == 0 ? data.DestButtons[rnd.Next(data.DestButtons.Count)].Id : r.Dest);
                        Say($"{r.Name} を扱う");
                        break;
                    }
                    case < 6:
                    {
                        var l = data.SignalLevers.Where(l => b.Sig(l.N) != "N").OrderBy(_ => rnd.Next()).FirstOrDefault();
                        if (l != null) { b.Lever(l.N, "N"); Say($"てこ {l.N} を戻す"); }
                        break;
                    }
                    case 6 when data.Points.Count > 0:
                    {
                        var p = data.Points[rnd.Next(data.Points.Count)].N;
                        b.TryOp("point", p, rnd.Next(2) == 0 ? "L" : "R"); Say($"転てつ器 {p}");
                        break;
                    }
                    default:
                    {
                        // 開いている信号へ列車を1本
                        var open = data.Routes.Where(r => b.Go(r.Name) && trains.All(t => !t.Path.Intersect(r.Circuits).Any())).ToList();
                        if (open.Count == 0 || trains.Count > 2) break;
                        var r = open[rnd.Next(open.Count)];
                        var path = TrainPath(r, links) ?? r.Circuits.Except(r.Overrun).ToList();
                        trains.Add((path, 0, 0)); Say($"{r.Name} に列車");
                        break;
                    }
                }
                OccSet(); Check();
                b.Wait(rnd.Next(1, 12)); Check();
                for (var i = trains.Count - 1; i >= 0; i--)
                {
                    var t = trains[i];
                    if (t.At < t.Path.Count) trains[i] = (t.Path, t.At + 1, 0);
                    else if (t.Stay < 3 + seed % 6) trains[i] = (t.Path, t.At, t.Stay + 1);
                    else trains.RemoveAt(i);
                }
                OccSet(); Check();
            }
            // 全部戻す
            trains.Clear(); OccSet();
            foreach (var l in data.SignalLevers) b.Lever(l.N, "N");
            foreach (var p in data.Points) while (b.PtLever(p.N) != "A") b.Op("point", p.N, b.PtLever(p.N) == "N" ? "R" : "L");
            b.Wait(65);
            foreach (var n in b.Set.Where(n => data.Routes.Any(q => q.Through.ContainsValue(n))).ToList()) { b.Lever(routes[n].Lever, routes[n].Side); b.Lever(routes[n].Lever, "N"); }   // 総括制御で保っている進路は、そのてこを扱って戻す
            b.Wait(65); Say("全部戻す"); Check();
            b.Need(b.Set.Count == 0 && b.LitCount == 0 && data.SignalLevers.All(l => b.Request(l.N) == ""), $"全部戻しても {string.Join("・", b.Set)} が残る{Where()}");
            foreach (var r in plain)
            {
                b.Directions(r); b.Take(r); b.Lever(r.Lever, "N"); b.Wait(1);
                b.Need(b.Set.Count == 0, $"{r.Name} を取り直して戻しても残る{Where()}");
            }
        }
    }

    private sealed partial class Board
    {
        public HashSet<string> NowOcc => _occ;
        public int LitCount => _state.GetProperty("route").GetArrayLength();
        public List<string> LitList => List("route");
        public List<string> OccList => List("occ");
        public List<string> Moving => List("moving");
        public string PtLever(string p) => _state.GetProperty("ptLever").GetProperty(p).GetString()!;
        public IEnumerable<string> PointsOf(string c) => _lamps.Where(l => l.C == c).SelectMany(l => l.When.Keys).Distinct();
        /// <summary>灯の場所を、ほかの回路の灯と共用している。</summary>
        public bool SharedLamp(string c) { var at = _lamps.Where(l => l.C == c).Select(l => l.At).ToHashSet(); return _lamps.Any(l => l.C != c && at.Contains(l.At)); }
    }
}
