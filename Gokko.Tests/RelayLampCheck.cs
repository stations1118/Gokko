using System.Text.Json;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 信号制御盤のラインライト: 全駅・全進路で、進路を取り、列車を回路の順に進め、点くべき線と画面が描く線が合うかを見る。
/// 点くべき線は、盤の駅データの点灯条件とは別に、進路の転てつ器の向きと point-links.json（回路の中のつながり）をたどって決める。
/// 画面が描く線は、engine.js の draw と同じ決まり（白 = 進路の転てつ器の向きに合う灯、赤 = 列車がいる向きの灯）で、サーバーが配る状態から求める。
/// </summary>
public static partial class RelayCheck
{
    internal sealed record Link(string C, string A, string B, Dictionary<string, string> When);

    internal static ILookup<string, Link> ReadLinks(string root)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Gokko.Server", "wwwroot", "point-links.json")));
        return doc.RootElement.GetProperty("links").EnumerateArray()
            .Select(l => new Link(l.GetProperty("c").GetString()!, l.GetProperty("a").GetString()!, l.GetProperty("b").GetString()!,
                l.GetProperty("when").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)))
            .ToLookup(l => l.C);
    }

    /// <summary>進路の転てつ器の向きで、列車が通る回路の順。進路の回路（過走余裕を除く）を全部通り、進路にない回路は1つまで足す。決まらなければ null。</summary>
    internal static List<string>? TrainPath(RelayRoute r, ILookup<string, Link> links)
    {
        var need = r.Circuits.Except(r.Overrun).ToList();
        if (need.Count == 1) return need;
        bool Fits(Link l) => l.When.All(w => r.Points.TryGetValue(w.Key, out var v) && v == w.Value);
        var all = links.SelectMany(g => g).ToList();
        IEnumerable<string> Next(string? prev, string c)
        {
            if (links.Contains(c))
                return links[c].Where(Fits).SelectMany(l => prev == null ? new[] { l.A, l.B } : l.A == prev ? new[] { l.B } : l.B == prev ? new[] { l.A } : []).Where(x => x != "");
            // 分かれ目のない回路: 隣は、相手の回路の表から。表にない（分かれ目のない回路どうしの）つながりは、進路の並びで隣り合うもの
            var i = need.IndexOf(c);
            var side = new[] { i - 1, i + 1 }.Where(k => i >= 0 && k >= 0 && k < need.Count).Select(k => need[k]).Where(x => !links.Contains(x));
            return all.Where(l => l.A == c || l.B == c).Select(l => l.C).Concat(side).Where(x => x != prev);
        }
        List<string>? Walk(List<string> path)
        {
            if (need.All(path.Contains)) return path;
            foreach (var n in Next(path.Count > 1 ? path[^2] : null, path[^1]).Distinct())
            {
                if (path.Contains(n) || !need.Contains(n) && path.Any(x => !need.Contains(x))) continue;
                if (links.Contains(n) && !links[n].Any(l => Fits(l) && (l.A == path[^1] || l.B == path[^1]))) continue;
                if (Walk([.. path, n]) is { } done) return done;
            }
            return null;
        }
        // 進路の回路は、おおむね列車が進む順に書いてある。初めの回路が途中にある進路（水越）は、ほかの回路からも試す
        foreach (var start in need)
            if (Walk([start]) is { } p) return p;
        return null;
    }

    /// <summary>信号制御盤の駅データ。</summary>
    internal static RelayStationData StationData(string root, string id) => new Board(root, id, false, "relaypanel").Data;

    /// <summary>ラインライトの検査で見なかった状態。</summary>
    private static readonly SortedSet<string> LampSkips = new(StringComparer.Ordinal);

    private static IEnumerable<(string, Action)> LampCases(string root)
    {
        var links = ReadLinks(root);
        foreach (var file in Directory.GetFiles(Path.Combine(root, "Gokko.Server", "wwwroot", "relaypanel", "stations"), "*.json").OrderBy(f => f))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            foreach (var mode in new[] { "駅扱い・てこは倒したまま", "駅扱い・列車が入ったらてこを戻す", "集中（自動の進路）" })
                yield return ($"{id} ラインライト全進路（{mode}）", () =>
                {
                    var bad = new List<string>();
                    foreach (var r in new Board(root, id, false, "relaypanel").Data.Routes.Where(r => !r.CoupleOnly && !(r.CallOn && mode[0] == '集')))
                    {
                        var path = TrainPath(r, links);
                        if (path == null) { bad.Add($"{r.Name} の通り道が決まらない"); continue; }
                        var auto = mode[0] == '集';
                        var b = new Board(root, id, false, "relaypanel", key: !auto);
                        if (auto) { b.Game1(r.Name, open: true); b.Wait(1); }
                        else { b.Directions(r); b.Take(r); }
                        void See(string when, int rear, int front)
                        {
                            for (var j = 0; j < path.Count; j++)
                            {
                                var now = b.Lamp(path[j]);
                                var want = j > front ? "white" : j >= rear ? "red" : null;
                                if (want != null && !now.Contains(want)) bad.Add($"{r.Name} {when}: {path[j]} が{(want == "red" ? "赤く" : "白く")}点かない");
                                // 列車が通り終わった回路は、鎖錠の区分ごとに消える（区分のほかの回路に列車がいる間は点いたまま）
                                if (j < rear && mode[^1] != 'ま' && now.Count > 0 && !r.Groups.Any(g => g.Contains(path[j]) && g.Any(path.Skip(rear).Contains)))
                                    bad.Add($"{r.Name} {when}: 通り終わった {path[j]} が点いたまま");
                            }
                            foreach (var c in b.LampCircuits.Except(path))
                                if (b.Lamp(c).Count > 0) bad.Add($"{r.Name} {when}: 進路にない {c} が点く");
                        }
                        See("構成", 0, -1);
                        for (var i = 0; i < path.Count; i++)
                        {
                            // 途中にあって鎖錠の区分に入っていない回路だけに列車が収まると、連動は列車が進路を抜けたとみなして解く。
                            // 列車はこの短い回路より長いので、前後の回路にまたがった所だけを見る（見ない所は LampSkips に出す）
                            if (i == 0 || i + 1 == path.Count || r.Groups.Any(g => g.Contains(path[i])))
                            {
                                b.Occ(path[i]); b.Wait(1);
                                if (i == 0 && mode.EndsWith("戻す")) { b.Lever(r.Lever, "N"); b.Wait(1); }
                                See($"{path[i]} に在線", i, i);
                            }
                            else if (!auto) lock (LampSkips) LampSkips.Add($"{id} {r.Name}: {path[i]} だけに在線");
                            if (i + 1 == path.Count) break;
                            b.Occ($"{path[i]} {path[i + 1]}"); b.Wait(1);
                            See($"{path[i]}・{path[i + 1]} に在線", i, i + 1);
                        }
                        if (mode[^1] == 'ま') continue;   // てこを倒したままなら、列車が抜けると進路ができ直す（決まりどおり）
                        b.Occ(""); b.Wait(1);
                        foreach (var c in b.LampCircuits) if (b.Lamp(c).Count > 0) bad.Add($"{r.Name} 列車が抜けたあと: {c} が点いたまま");
                    }
                    if (bad.Count > 0) throw new InvalidOperationException($"{bad.Count}件: " + string.Join("、", bad.Take(12)));
                });

            yield return ($"{id} ラインライト全進路（取り消した進路が、だれかのゲームに残っている）", () =>
            {
                foreach (var r in new Board(root, id, false, "relaypanel").Data.Routes.Where(r => !r.CallOn))
                {
                    // 自動の進路をサーバーが取り消した。ゲームの一覧には残っている。集中のまま・駅扱いに切り替えたあと
                    var b = new Board(root, id, false, "relaypanel", key: false);
                    b.Game1(r.Name, open: true); b.Wait(1);
                    b.Need(b.LampCircuits.Any(c => b.Lamp(c).Contains("white")), $"{r.Name}: 自動の進路が点かない");
                    b.Op("key", "insert"); b.Op("key", "turn", "R"); b.Wait(1);
                    b.Need(b.LampCircuits.Any(c => b.Lamp(c).Contains("white")), $"{r.Name}: 駅扱いにしても、サーバーが持っている進路は点いている");
                    b.Game1(r.Name, open: false); b.Wait(1);
                    b.Need(b.LampCircuits.All(c => b.Lamp(c).Count == 0) && !b.Go(r.Name), $"{r.Name}: 取り消した進路の灯が消えない");
                    // 盤で取り直し、てこを戻して解いたあと
                    b.Directions(r); b.Take(r); b.Lever(r.Lever, "N"); b.Wait(1);
                    b.Need(b.Set.Count == 0 && b.LampCircuits.All(c => b.Lamp(c).Count == 0) && !b.Go(r.Name), $"{r.Name}: てこを戻しても灯が消えない");
                }
            });
        }
    }

    private sealed partial class Board
    {
        private sealed record LampDef(string C, string At, Dictionary<string, string> When);
        private List<LampDef> _lamps = new();
        private HashSet<string>? _game, _open;   // ゲームの進路の一覧と、サーバーが持っている開通した進路（決めなければ、盤が送った進路だけ）

        public IEnumerable<string> LampCircuits => _lamps.Select(l => l.C).Distinct();

        private void ReadLamps(string json)
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("trackLamps", out var list)) return;
            foreach (var l in list.EnumerateArray())
            {
                var when = l.TryGetProperty("when", out var w) ? w.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)
                    : l.TryGetProperty("point", out var p1) ? new Dictionary<string, string> { [p1.GetString()!] = l.GetProperty("pos").GetString()! } : new();
                _lamps.Add(new(l.GetProperty("c").GetString()!, l.GetProperty("at").ToString(), when));
            }
        }

        /// <summary>自動の進路 route を、ゲームの一覧に載せる。open はサーバーも持っている（false は、取り消したのにゲームに残っている）。</summary>
        public void Game1(string route, bool open)
        {
            _game = [$"{Data.Interlock}/{route}"];
            _open = open ? [route] : [];
            Tick();
        }

        /// <summary>進路を取り、開通するまで待つ（着点ボタン式も進路てこ式も）。</summary>
        public void Take(RelayRoute r)
        {
            Lever(r.Lever, r.Side);
            if (r.Dest != null) Dest(r.Dest);
            Until(r.Name, 40);
        }

        /// <summary>回路 c の灯のうち、点いているものの色（engine.js の draw と同じ決まり）。</summary>
        public HashSet<string> Lamp(string c)
        {
            var occ = List("occ").ToHashSet();
            var moving = List("moving").ToHashSet();
            var lit = _state.GetProperty("lit").EnumerateArray()
                .SelectMany(x => x.GetProperty("c").EnumerateArray().Select(y => (C: y.GetString()!, R: x.GetProperty("r").GetString()!)))
                .ToLookup(x => x.C, x => Data.Routes.First(r => r.Name == x.R).Points);
            bool RouteOk(LampDef l) => lit[l.C].Any(pts => l.When.All(w => pts.TryGetValue(w.Key, out var v) && v == w.Value));
            bool PointOk(LampDef l) => l.When.All(w => !moving.Contains(w.Key) && Point(w.Key) == w.Value);
            var at = _lamps.Where(l => l.C == c).Select(l => l.At).ToHashSet();
            var colors = new HashSet<string>();
            foreach (var g in _lamps.Where(l => at.Contains(l.At)).GroupBy(l => l.At))
                if (g.Any(l => occ.Contains(l.C) && (lit.Contains(l.C) ? RouteOk(l) : PointOk(l)))) colors.Add("red");
                else if (g.Any(RouteOk)) colors.Add("white");
            return colors;
        }
    }
}
