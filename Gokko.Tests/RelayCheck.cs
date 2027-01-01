using System.Text.Json;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 信号制御盤の鎖錠の決まり。サーバーの RelayStation（RelayPanels.cs）に本物の駅データを読ませ、時計と在線を自分で進めて、
/// てこ・着点ボタンを扱う。サーバーは起動しない（全駅・全進路の点検 RelayAuditCheck.cs を合わせて、数十秒かかる）。--data と、既定の走らせる試験の初めに見る。
///
/// 決まりの中心は、同じてこで列車を続けて入れる場面（本番 2026-12-16 の館浜: 5LC の列車が着点に入ったあと、てこ 5 を倒し直して
/// 着点 A を押しても 5LA が取れず、前の 5LC が生き返った）。時刻は本番の記録の秒どおり。
/// </summary>
public static partial class RelayCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        var count = 0;
        // 場面はそれぞれ自分の盤を作るので、並べて走らせてよい（全駅・全進路のラインライトを見るため）
        foreach (var error in Cases(root).Concat(CallOnCases(root)).Concat(LampCases(root)).Concat(AuditCases(root)).AsParallel().AsOrdered().Select(x =>
        {
            try { x.Item2(); return null; }
            catch (Exception e) { return $"{x.Item1}: {e.Message}"; }
        }))
        {
            count++;
            if (error != null) bad.Add(error);
        }
        Console.WriteLine($"信号制御盤の点検: {string.Join("、", AuditCounts.OrderBy(x => x.Key).Select(x => $"{x.Key} {x.Value}"))}");
        Console.WriteLine($"信号制御盤の鎖錠: {(bad.Count == 0 ? $"合格（{count}つの場面）" : $"不合格 {bad.Count}件（{count}つの場面のうち）")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        if (LampSkips.Count > 0) Console.WriteLine($"  ラインライトの検査で見ていない状態: {string.Join("、", LampSkips)}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static IEnumerable<(string, Action)> Cases(string root)
    {
        Board Open(string station, bool graduate = false, string screen = "relaypanel") => new(root, station, graduate, screen);
        const string near = "下り7T";   // 館浜の接近区間

        yield return ("大道寺 接近: 藤江方へ出る列車では鳴らさず、藤江方から来る列車では鳴らす", () =>
        {
            var b = Open("TH65");
            b.SecDir = Dir.Up; b.Occ("DF1T"); b.Wait(1);
            b.Need(!b.Ringing("down"), "上りで出ていく列車で下りの接近が鳴った");
            b.Occ(""); b.Wait(1);
            b.SecDir = Dir.Down; b.Occ("DF1T"); b.Wait(1);
            b.Need(b.Ringing("down"), "下りで来る列車で接近が鳴らない");
        });

        // 鳴り始めと、鳴り直さないこと。steps は「開いている隣の駅の進路 | 在線 | この在線で新しく鳴る（*）か」
        foreach (var (name, id, bell, dir, steps) in new (string, string, string, Dir, string[])[]
        {
            ("大道寺 館浜方の接近: 新野崎を出た時ではなく、江ノ原に入った時に鳴る", "TH65", "up", Dir.Up,
                ["江ノ原信号場/1RC|TH67_SST 上り136T|", "江ノ原信号場/1RC|上り146T|", "江ノ原信号場/1RC|上り146T TH66S_1RT|*", "|TH66S_55T TH66S_1RCT|", "|上り156T|", "|TH65_1RT|"]),
            ("大道寺 館浜方の接近: 前の列車がまだ接近区間にいても、江ノ原から出庫する列車で鳴る", "TH65", "up", Dir.Up,
                ["|上り156T|*", "|上り156T TH66S_13T|", "江ノ原信号場/2R|上り156T TH66S_13T|*", "江ノ原信号場/2R|TH66S_54T TH66S_55T|", "|TH66S_1RCT 上り156T|", "|上り156T|", "||"]),
            ("大道寺 館浜方の接近: 車庫へ入る列車では鳴らない", "TH65", "up", Dir.Up,
                ["江ノ原信号場/1RA|上り146T TH66S_1RT|", "江ノ原信号場/1RA|TH66S_55T TH66S_54T|", "|TH66S_1RAT|"]),
            ("大道寺 新大路方の接近: 下り列車が藤江の場内を踏んだ時に鳴り、出発の進路が開いても、藤江を出ても鳴り直さない（1番線）", "TH65", "down", Dir.Down,
                ["藤江/14L|FMT|", "藤江/14L|FMT TH64_22T|*", "|TH64_14RT|", "|TH64_12RT|", "藤江/12L|TH64_12RT|", "藤江/12L|TH64_12LT TH64_21T|", "|TH64_21T DF2T|", "|DF1T|", "||"]),
            ("大道寺 新大路方の接近: 藤江を通過する列車も、場内を踏んだ時に1回だけ鳴る（2番線）", "TH65", "down", Dir.Down,
                ["藤江/15L 藤江/13L|FMT|", "藤江/15L 藤江/13L|FMT TH64_22T|*", "藤江/13L|TH64_15RT TH64_15LT|", "藤江/13L|TH64_13LT TH64_21T|", "|TH64_21T|", "|DF2T|", "||"]),
            ("大道寺 新大路方の接近: 藤江で待つ上り列車がいても、下り列車の出発の進路が開いただけでは鳴らない", "TH65", "down", Dir.Down,
                ["|TH64_12RT|", "藤江/15L 藤江/13L|TH64_12RT|", "藤江/15L 藤江/13L|TH64_12RT TH64_22T|*", "藤江/13L|TH64_12RT TH64_15LT|"]),
            ("大道寺 新大路方の接近: 藤江を通る上り列車では鳴らない", "TH65", "down", Dir.Up,
                ["藤江/12R|DF1T DF2T|", "藤江/12R|DF2T TH64_21T|", "|TH64_12LT TH64_12RT|", "藤江/14R|TH64_14RT TH64_22T|", "藤江/14R|TH64_22T FMT|", "||"]),
            ("大道寺 新大路方の接近: 先行列車が藤江を出切る前でも、続く下り列車が場内を踏めば鳴る", "TH65", "down", Dir.Down,
                ["藤江/15L|TH64_22T|*", "|TH64_13LT TH64_21T|", "藤江/15L|TH64_21T FMT|", "藤江/15L|TH64_21T TH64_22T|*", "藤江/15L|DF2T TH64_22T|", "|DF2T TH64_15RT|", "|TH64_13LT|", "|TH64_21T DF2T|", "||"]),
            ("大道寺 新大路方の接近: 藤江に下り列車が止まっている間に上り列車が藤江を出ても、鳴り直さない", "TH65", "down", Dir.Down,
                ["藤江/14L|TH64_22T|*", "|TH64_12RT TH64_15LT|", "藤江/15R|TH64_12RT TH64_15RT TH64_22T|", "|TH64_12RT FMT|", "藤江/12L|TH64_12RT|", "|TH64_12LT TH64_21T|", "|DF2T|", "||"]),
            ("高見沢 館浜方の接近: 水越に着いた時に鳴り、水越を出た時には鳴り直さない（1番線側）", "TH62", "up", Dir.Up,
                ["水越/12R|FMT|", "水越/12R|FMT TH63_21イT|*", "|TH63_12RT|", "水越/14R|TH63_12RT TH63_22イT|", "|TH63_22イT TH63_22ロT|", "|TH63_22ロT MT1T|", "|MT1T|", "||"]),
            ("高見沢 館浜方の接近: 水越に着いた時に鳴り、水越を出た時には鳴り直さない（2番線側）", "TH62", "up", Dir.Up,
                ["水越/13R|TH63_21イT TH63_21ロT|*", "|TH63_15LT|", "水越/15R|TH63_15LT TH63_22ロT|", "|TH63_22ロT MT1T|", "|MT2T|", "||"]),
            ("高見沢 館浜方の接近: 水越に着いた下り列車では鳴らない", "TH62", "up", Dir.Down,
                ["水越/14L|MT1T TH63_22ロT|", "|TH63_12RT|", "水越/12L|TH63_12RT TH63_21イT|", "|FMT|"]),
            ("高見沢 新大路方の接近: 日野森に着いた時に鳴り、日野森を出た時には鳴り直さない", "TH62", "down", Dir.Down,
                ["日野森/6L|下り249T|", "日野森/6L|下り249T TH61_6LT|*", "|TH61_6LT|", "日野森/4L|TH61_6LT TH61_21ロT|", "|TH61_2RT TH2T|", "|TH2T TH1T|", "||"]),
            ("駒野 館浜方の接近: 館浜を出た時に鳴り、駅間へ入った時には鳴り直さない", "TH75", "up", Dir.Up,
                ["館浜/1R|TH76_5LAT|", "館浜/1R|TH76_5LAT TH76_22T|*", "|TH76_26ロT|", "|TH76_26ロT 上り6T|", "|上り8T|", "||", "館浜/4R|TH76_5LDT TH76_21ロT|*"]),
            ("駒野 館浜方の接近: 館浜に着く列車では鳴らない", "TH75", "up", Dir.Up,
                ["館浜/5LA|下り7T TH76_27T|", "館浜/5LA|TH76_26イT TH76_25T TH76_22T|", "|TH76_5LAT|"]),
        })
            yield return (name, () =>
            {
                var b = Open(id);
                b.SecDir = dir;
                foreach (var step in steps)
                {
                    var p = step.Split('|');
                    if (b.Ringing(bell)) b.Op("bell", bell);   // 確認を押して止めてから次へ。鳴れば新しく鳴ったもの
                    b.Open(p[0].Length == 0 ? [] : p[0].Split(' ').Select(r => r.Replace("/", "連動装置/")).ToArray());
                    b.Occ(p[1]); b.Wait(1);
                    b.Need(b.Ringing(bell) == (p[2] == "*"), $"{step}: {(p[2] == "*" ? "鳴らない" : "鳴った")}");
                }
            });

        // ---- 方向てこ: 全駅共通で L = 下り、R = 上り ----
        foreach (var (screen, file) in new[] { "relaypanel", "denshirendo" }.SelectMany(s => Directory.GetFiles(Path.Combine(root, "Gokko.Server", "wwwroot", s, "stations"), "*.json").Select(f => (s, f))))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (Open(id, screen: screen).Data.Directions.Count == 0) continue;
            yield return ($"{id} 方向てこ: 倒した向きに区間が開き、その向きの進路だけが開通する（{screen}）", () =>
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
                foreach (var d in Open(id, screen: screen).Data.Directions)
                {
                    if (d.Section[1] != "")
                    {
                        var first = Open(id, screen: screen);
                        if (d.Area != null) { first.Op("area", d.Area, "R"); first.Wait(1); }
                        var coming = first.Data.Routes.First(r => r.Name == d.In[0]).Side == "L" ? Dir.Down : Dir.Up;
                        first.Need(first.SectionDirs[d.Key] == coming, $"てこ {d.N} は、初めは受ける向き");
                    }
                    foreach (var (lever, dir) in new[] { ("L", Dir.Down), ("R", Dir.Up) })
                    foreach (var name in d.Out.Concat(d.In))
                    {
                        var b = Open(id, screen: screen);
                        if (d.Area != null) b.Op("area", d.Area, "R");   // 駅扱いてこが駅扱のときだけ効く
                        b.Op("direction", d.N, lever); b.Wait(1);
                        if (d.Section[1] != "") b.Need(b.SectionDirs[d.Key] == dir, $"てこ {d.N} を {lever} に倒したら {dir.Label()}");
                        b.Need(b.DirLamp(d.N) == lever, $"てこ {d.N} を {lever} に倒したら、{lever} の灯が点く");
                        var route = b.Data.Routes.First(r => r.Name == name);
                        b.Lever(route.Lever, route.Side);
                        if (route.Dest != null) b.Dest(route.Dest);
                        b.Wait(15);
                        b.Need(b.Set.Contains(name) == (route.Side == lever), $"てこ {d.N} が {lever} のとき、{name} が開通{(route.Side == lever ? "しない" : "する")}");
                    }
                    // 灯（＜ ＞）は、てこの倒れる側にある
                    var json = doc.RootElement.GetProperty("directions").EnumerateArray().First(x => x.GetProperty("n").GetString() == d.N);
                    if (!json.TryGetProperty("at", out var at)) continue;
                    if (json.GetProperty("lampsL").EnumerateArray().Any(l => l[0].GetDouble() >= at[0].GetDouble())) throw new InvalidOperationException($"てこ {d.N} の L の灯が左にない");
                    if (json.GetProperty("lampsR").EnumerateArray().Any(l => l[0].GetDouble() <= at[0].GetDouble())) throw new InvalidOperationException($"てこ {d.N} の R の灯が右にない");
                }
            });
        }
        yield return ("方向てこ: 両端の駅が駅扱いなら、てこがそろうまで区間の向きは変わらない（高見沢〜水越）", () =>
        {
            Board a = Open("TH62"), c = Open("TH63");
            Dir? now = Dir.Down;
            void Turn()
            {
                for (var i = 0; i < 5; i++)
                {
                    var dirs = RelayPanels.AgreedDirs([.. a.Levers, .. c.Levers], _ => now);
                    if (dirs.TryGetValue(("TH62", "TH63"), out var d) || dirs.TryGetValue(("TH63", "TH62"), out d)) now = d;
                    a.SecDir = c.SecDir = now;
                    a.Wait(0.2); c.Wait(0.2);
                }
            }
            a.Op("area", "98", "R"); a.Op("direction", "11", "R"); Turn();
            a.Need(now == Dir.Up, "片方だけ駅扱いなら、その駅のてこで変わる");
            c.Op("area", "99", "R"); c.Op("direction", "16", "L"); Turn();
            a.Need(now == Dir.Up, "水越だけ L に倒しても上りのまま");
            a.Need(a.DirLamp("11") == "R" && c.DirLamp("16") == "R", "灯は両駅とも今の向き（上り）");
            a.Lever("12", "L"); a.Wait(15);
            a.Need(!a.Set.Contains("12L"), "そろう前に、高見沢から下りが出られる");
            a.Lever("12", "N"); a.Op("direction", "11", "L"); Turn();
            a.Need(now == Dir.Down && a.DirLamp("11") == "L" && c.DirLamp("16") == "L", "両駅とも L にそろったら下り");
            a.Lever("12", "L"); a.Wait(15);
            a.Need(a.Set.Contains("12L"), "そろったら、高見沢から下りが出られる");
        });
        foreach (var panel in new[] { true, false })
        foreach (var name in new[] { "6R", "7R", "8R" })
            yield return ($"三郷〜赤山町の単線: 赤山町 {name}（{(panel ? "信号制御盤" : "人間卒業モード")}）と三郷 12L は、先に取ったほうだけが開通する", () =>
            {
                foreach (var misatoFirst in new[] { false, true })
                {
                    var sections = new SectionDirections();
                    var a = new Board(root, "TH58", !panel, "relaypanel", sections: sections); var m = new Board(root, "TH57", true, "ctc", sections: sections);
                    void Both(int sec) { for (var i = 0; i < sec; i++) { a.Wait(1); m.Wait(1); } }
                    void Akayama()
                    {
                        var r = a.Data.Routes.First(x => x.Name == name);
                        if (panel) { a.Op("area", "99", "R"); a.Directions(r); a.Lever(r.Lever, r.Side); a.Dest(r.Dest!); } else a.Op("take", name);
                    }
                    if (misatoFirst) { m.Op("take", "12L"); Both(40); Akayama(); } else { Akayama(); Both(40); m.Op("take", "12L"); }
                    Both(40);
                    m.Need(m.Set.Contains("12L") == misatoFirst && a.Set.Contains(name) == !misatoFirst, $"{(misatoFirst ? "三郷" : "赤山町")}が先: 赤山町 {string.Join("・", a.Set)}、三郷 {string.Join("・", m.Set)}");
                    if (misatoFirst) m.Op("cancel", "12L"); else if (panel) a.Lever(name[..^1], "N"); else a.Op("cancel", name);
                    Both(40);
                    m.Need(m.Set.Contains("12L") == !misatoFirst && a.Set.Contains(name) == misatoFirst, "先の進路を取り消したら、待っていた進路が開通する");
                }
            });
        foreach (var name in new[] { "1RD5", "1RD6" })
            yield return ($"駒野 {name}: 43号が反位のままでも、43ロT に列車がいれば進行にならない。列車が抜けたら進行になる", () =>
            {
                var b = Open("TH75"); var r = b.Data.Routes.First(x => x.Name == name);
                b.Take(r); b.Until(name, 20); b.Lever("1", "N"); b.Wait(5);
                b.Need(b.Point("43") == "R" && !b.Set.Contains(name), "取り消したあと、43号は反位のまま");
                b.Occ("TH75_43ロT"); b.Lever("1", "R"); b.Dest(r.Dest!); b.Wait(20); b.Need(!b.Go(name), "43ロT に列車がいるのに進行になった");
                b.Occ(""); b.Until(name, 10);
                b.Occ("TH75_43ロT"); b.Wait(1); b.Need(!b.Go(name), "開通したあと 43ロT に列車が入っても進行のまま");
            });
        yield return ("方向てこ: 人間卒業モードの駅（てこを倒せない）は、そろうかどうかに数えない", () =>
        {
            var b = Open("TH62");
            var dirs = RelayPanels.AgreedDirs([(("TH62", "TH61"), Dir.Down, true), (("TH61", "TH62"), Dir.Up, false)], _ => Dir.Up);
            b.Need(dirs.Count == 1 && dirs.Values.Single() == Dir.Down, "鍵で駅扱いにしている駅のてこで決まる");
            b.Need(RelayPanels.AgreedDirs([(("TH62", "TH61"), Dir.Down, true), (("TH61", "TH62"), Dir.Up, true)], _ => null).Count == 0, "まだ向きが決まっていない区間は、そろうまで決まらない");
        });
        foreach (var (id, bell, circuits, coming) in new[] { ("TH61", "up", "TH2T TH1T", Dir.Up), ("TH59", "down", "NA1T NA2T", Dir.Down) })
            yield return ($"{id} 電子連動装置の接近音: こちらへ来る列車が駅間にいる間だけ鳴る", () =>
            {
                var b = Open(id, screen: "denshirendo");
                b.SecDir = coming == Dir.Up ? Dir.Down : Dir.Up; b.Occ(circuits); b.Wait(1);
                b.Need(!b.Ringing(bell), "出ていく列車で鳴った");
                b.Occ(""); b.Wait(1);
                b.SecDir = coming;
                foreach (var c in circuits.Split(' ')) { b.Occ(c); b.Wait(1); b.Need(b.Ringing(bell), $"{c} に来た列車で鳴らない"); }
                b.Occ(""); b.Wait(1);
                b.Need(!b.Ringing(bell), "列車が駅間を出ても鳴り続ける");
                var c0 = circuits.Split(' ');
                b.Occ(c0[0]); b.Wait(1); b.Op("bell", bell); b.Wait(1);
                b.Need(!b.Ringing(bell), "接近確認を押しても鳴り止まない");
                b.Occ(c0[1]); b.Wait(1);
                b.Need(!b.Ringing(bell), "確認したあと、同じ列車でまた鳴った");
                b.Occ(""); b.Wait(1); b.Occ(c0[0]); b.Wait(1);
                b.Need(b.Ringing(bell), "次の列車で鳴らない");
            });

        // ---- 続けての入線（本番の3つ） ----
        yield return ("館浜 5LC → 5LA（1283C のあとに 回1213A）", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("C"); b.Until("5LC", 10);
            b.Run("TH76_27T 下り7T", 9, "TH76_24T TH76_27T 下り7T", 1);
            b.Lever("5", "N");
            b.Run("TH76_24T TH76_27T", 9, "TH76_24T", 2, "TH76_21ロT TH76_24T", 8, "TH76_21イT TH76_21ロT TH76_24T", 4,
                "TH76_21イT TH76_21ロT TH76_5LCT", 11, "TH76_21イT TH76_5LCT", 15, "TH76_5LCT", 2);
            b.Lever("5", "L"); b.Dest("A");   // 着点に入ってから28秒
            b.Until("5LA", 5, never: "5LC");   // 転てつ器の転換 4 秒
            b.Need(b.Set.Contains("5LA") && b.Game.SequenceEqual(["5LA"]), $"全員のゲームに送る進路は 5LA だけ（いま {string.Join("・", b.Game)}）");
        });
        yield return ("館浜 5LD → 5LB（1165 のあとに 1121A。着点に入りきる前に着点ボタンを押し、待って開通する）", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("D"); b.Until("5LD", 10);
            b.Run("TH76_27T 下り7T", 6, "TH76_27T", 3, "TH76_24T TH76_27T", 7);
            b.Lever("5", "N");
            b.Run("TH76_24T", 6, "TH76_21ロT TH76_24T", 6);
            b.Lever("5", "L"); b.Occ("TH76_21ロT TH76_5LDT"); b.Wait(1); b.Dest("B");
            b.Need(b.Request("5") == "5LB", "5LB を選んで待つ"); b.NotOpen("5LD");
            b.Until("5LB", 9, never: "5LD");
        });
        yield return ("館浜 5LB → 5LC（1121A のあとに 1283C）", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("B"); b.Until("5LB", 10);
            b.Run("TH76_27T 下り7T", 10, "TH76_26イT TH76_27T", 4, "TH76_25T TH76_26イT TH76_27T", 5, "TH76_23T TH76_25T TH76_26イT", 6, "TH76_23T TH76_25T TH76_5LBT", 4, "TH76_23T TH76_5LBT", 9, "TH76_5LBT", 1);
            b.Lever("5", "N"); b.Wait(3); b.Lever("5", "L"); b.Wait(3); b.Dest("C");
            b.Until("5LC", 5, never: "5LB");
        });

        // ---- 続けて取るときの鎖錠 ----
        yield return ("館浜: 先行列車がまだ途中の区分にいるうちは、選んだまま待ち、転てつ器を動かさない", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("C"); b.Until("5LC", 10);
            b.Run("TH76_27T 下り7T", 5, "TH76_24T TH76_27T", 2);
            b.Lever("5", "N"); b.Wait(1); b.Lever("5", "L"); b.Dest("A");
            b.Wait(60);
            b.Need(b.Request("5") == "5LA" && !b.Set.Contains("5LA") && b.Set.Contains("5LC"), "5LA は選んだまま、5LC は鎖錠のまま");
            b.Need(b.Point("27") == "N" && b.Point("24") == "N" && b.Point("21") == "R", "5LC の転てつ器は動かない");
            b.NotOpen("5LC", "5LA");
            b.Run("TH76_24T TH76_21ロT", 3);
            b.Need(b.Point("27") == "N" && b.Lit("TH76_21イT", "TH76_5LCT"), "通り終わった 27 が転換している間も、列車の先の 21イT・5LCT の白い灯は消えない");
            b.Run("TH76_21ロT TH76_21イT", 3, "TH76_21イT TH76_5LCT", 1);
            b.Until("5LA", 5, never: "5LC");
            b.Need(b.Set.Contains("5LC") && b.Point("21") == "R", "5LC は着点の区分が残り、列車のいる 21 は動かない");
            b.Run("TH76_5LCT", 32);
            b.Need(b.Set.SequenceEqual(["5LA"]), "着点に入って30秒を過ぎたら 5LC は解ける");
        });
        yield return ("館浜: 同じ番線へ続けて取ると、列車がいる間は選んだまま待ち、出たら新しく開通する", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("C"); b.Until("5LC", 10);
            b.Run("TH76_27T", 2, "TH76_24T", 2, "TH76_21ロT", 2, "TH76_21イT TH76_5LCT", 2);
            b.Lever("5", "N"); b.Occ("TH76_5LCT"); b.Wait(2); b.Lever("5", "L"); b.Dest("C"); b.Wait(60);
            b.NotOpen("5LC"); b.Need(b.Request("5") == "5LC", "5LC を選んだまま待つ");
            b.Occ(""); b.Until("5LC", 1);
        });
        yield return ("館浜 5LD → 5LC: 5LD の回路にない 21 は、列車が 21ロT を通り終わるまで動かさず、着点だけになったら転換して開通する", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("D"); b.Until("5LD", 10);
            b.Run("TH76_27T", 2, "TH76_24T", 2); b.Lever("5", "N"); b.Wait(1); b.Lever("5", "L"); b.Dest("C");
            b.Run("TH76_21ロT", 20, "TH76_21ロT TH76_5LDT", 20);
            b.Need(b.Point("21") == "N" && b.Request("5") == "5LC", "21 は定位のまま、5LC を選んで待つ");
            b.Occ("TH76_5LDT"); b.Until("5LC", 5, never: "5LD");
        });
        yield return ("駒野 9LC → 9LA: 列車が 50ロT を通り終わったら、着点の30秒を待たずに 50 を転換して開通する", () =>
        {
            var b = Open("TH75");
            b.Lever("9", "L"); b.Dest("C"); b.Until("9LC", 10);
            b.Run("TH75_9LT", 2); b.Lever("9", "N"); b.Wait(1); b.Lever("9", "L"); b.Dest("A");
            b.Run("TH75_9LT TH75_50ロT", 2, "TH75_50ロT TH75_9LCT", 20);
            b.Need(b.Point("50") == "N" && b.Request("9") == "9LA", "50 は定位のまま、9LA を選んで待つ");
            b.Occ("TH75_9LCT"); b.Until("9LA", 5, never: "9LC");
        });
        yield return ("大道寺 32LE → 32LD: 着点の先の過走余裕にある 48 は、着点に入って30秒たつまで動かさない", () =>
        {
            var b = Open("TH65");
            b.Lever("32", "L"); b.Dest("E"); b.Until("32LE", 10);
            b.Run("TH65_50ロT", 2, "TH65_50ロT TH65_ET", 1); b.Lever("32", "N"); b.Wait(1); b.Lever("32", "L"); b.Dest("LD");
            b.Run("TH65_ET", 25); b.Need(b.Point("48") == "N" && b.Request("32") == "32LD", "48 は定位のまま、32LD を選んで待つ");
            b.Until("32LD", 15, never: "32LE");
        });
        yield return ("駅データの behindPoints: 進路の転てつ器で、過走余裕の回路の上にない", () =>
        {
            foreach (var dir in new[] { "relaypanel", "denshirendo" })
            foreach (var file in Directory.GetFiles(Path.Combine(root, "Gokko.Server", "wwwroot", dir, "stations"), "*.json"))
            {
                var data = Open(Path.GetFileNameWithoutExtension(file), screen: dir).Data;
                foreach (var r in data.Routes)
                foreach (var p in r.BehindPoints)
                    if (!r.Points.ContainsKey(p) || data.Points.First(x => x.N == p).All.Any(r.Overrun.Contains))
                        throw new InvalidOperationException($"{data.Name} {r.Name} の {p}");
            }
        });
        yield return ("館浜: 選んで待っている進路は、てこを戻すと取りやめる", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("C"); b.Until("5LC", 10);
            b.Run("TH76_27T", 2, "TH76_24T", 2);
            b.Lever("5", "N"); b.Lever("5", "L"); b.Dest("A"); b.Need(b.Request("5") == "5LA", "5LA を選ぶ");
            b.Lever("5", "N"); b.Run("TH76_21ロT", 2, "TH76_21イT", 2, "TH76_5LCT", 40);
            b.Need(b.Set.Count == 0 && b.Request("5") == "", "どの進路も残らない");
        });

        // ---- 解放の鍵（電子連動装置の画面の操作: insert → turn R → turn N → remove） ----
        foreach (var file in Directory.GetFiles(Path.Combine(root, "Gokko.Server", "wwwroot", "denshirendo", "stations"), "*.json").OrderBy(f => f))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            Board Keyed(bool adminLocal)
            {
                var b = new Board(root, id, false, "denshirendo", key: false) { AdminLocal = adminLocal };
                b.Op("key", "insert"); b.Op("key", "turn", "R"); b.Wait(1);
                b.Need(b.Key == (true, "R", adminLocal), $"鍵を R にした状態が {b.Key}");
                return b;
            }
            void Back(Board b)
            {
                b.Op("key", "turn", "N");
                b.Need(b.Key == (true, "N", false), $"鍵が N に戻らない（{b.Key}）");
                b.Op("key", "remove");
                b.Need(b.Key == (false, "N", false), $"鍵が抜けない（{b.Key}）");
            }
            yield return ($"電子連動装置 {id}: 駅扱から CTC に戻せる", () => Back(Keyed(true)));
            yield return ($"電子連動装置 {id}: 許可待ちから CTC に戻せる。許可されたあとも戻せる", () =>
            {
                Back(Keyed(false));
                var b = Keyed(false);
                b.AdminLocal = true; b.Wait(1);
                b.Need(b.Key == (true, "R", true), $"許可されたのに駅扱にならない（{b.Key}）");
                Back(b);
            });
            yield return ($"電子連動装置 {id}: 接近の列車がいる間に CTC に戻すと、鍵は抜け、時素のあと進路が解ける", () =>
            {
                var b = Keyed(true);
                bool Plain(RelayRoute r, string c) => !r.Circuits.Contains(c) && !r.ApproachIf.Any(a => a.Circuits.Contains(c));
                var r = b.Data.Routes.First(r => r.Dest != null && r.Approach.Any(c => Plain(r, c)));
                b.Directions(r); b.Take(r);
                b.Occ(r.Approach.First(c => Plain(r, c))); b.Wait(1);
                Back(b);
                var sec = r.ApproachTime ?? b.Data.ApproachTime;
                b.Need(b.Set.Contains(r.Name) && b.Timer(r.Name), $"{r.Name} に時素がかからない");
                b.Wait(sec + 1);
                b.Need(!b.Set.Contains(r.Name), $"{sec}秒たっても {r.Name} が解けない");
            });
        }

        // ---- 接近鎖錠は、一度でも進行にした進路だけにかける ----
        yield return ("館浜 5LB: てこを倒したまま列車が着点に入り、一度も進行にならずに戻すと、次の列車が接近にいてもすぐ解ける", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("B"); b.Until("5LB", 10);
            b.Run("TH76_27T", 3, "TH76_26イT TH76_27T", 3, "TH76_26イT", 2, "TH76_25T TH76_26イT", 3, "TH76_25T", 2,
                "TH76_23T TH76_25T", 3, "TH76_23T", 2, "TH76_23T TH76_5LBT", 3, "TH76_5LBT", 3);
            b.Need(b.Sig("5") == "L" && b.Set.Contains("5LB") && !b.Go("5LB"), "前提: てこは L のまま、5LB は残って停止");
            b.Run("TH76_5LBT 下り9T", 5, "TH76_5LBT 下り7T", 5);
            b.Lever("5", "N");
            b.Need(!b.Set.Contains("5LB") && !b.Timer("5LB"), "5LB がすぐ解けない（時素が出る）");
            b.Occ("TH76_5LBT 下り7T TH76_5LDT");
            b.Directions(b.Data.Routes.First(r => r.Name == "4R"));
            b.Lever("4", "R"); b.Dest("S"); b.Until("4R", 6);
        });
        yield return ("館浜 5LB: 進行にした進路は、接近に列車がいて戻すと60秒の時素で解ける", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("B"); b.Until("5LB", 10);
            b.Occ(near); b.Wait(1); b.Lever("5", "N");
            b.Need(b.Timer("5LB"), "時素がかからない");
            b.Wait(59); b.Need(b.Set.Contains("5LB"), "59秒で解けた");
            b.Wait(2); b.Need(!b.Set.Contains("5LB"), "61秒でも解けない");
        });
        yield return ("館浜 5LB: 進行にしたあと、一斉停止や着点の在線で停止になってから戻しても、時素がかかる", () =>
        {
            foreach (var allStop in new[] { true, false })
            {
                var b = Open("TH76");
                b.Lever("5", "L"); b.Dest("B"); b.Until("5LB", 10);
                if (allStop) { b.Op("allStop", "", "R"); b.Occ(near); }
                else b.Occ($"TH76_5LBT {near}");
                b.Wait(2); b.Need(!b.Go("5LB"), "前提: 停止になる");
                b.Lever("5", "N");
                b.Need(b.Set.Contains("5LB") && b.Timer("5LB"), $"{(allStop ? "一斉停止" : "着点の在線")}で停止にしたあと、時素がかからない");
            }
        });

        yield return ("館浜 5L: 一斉停止の間に構成して、一度も進行にならずに戻した進路は、接近に列車がいてもすぐ解ける。一斉停止は N に戻せる", () =>
        {
            var b = Open("TH76");
            b.Op("allStop", "", "R"); b.Lever("5", "L"); b.Dest("B"); b.Wait(10); b.Occ(near); b.Wait(1);
            b.Need(b.Set.Contains("5LB") && !b.Go("5LB"), "前提: 構成したが停止のまま");
            b.Lever("5", "N"); b.Need(!b.Set.Contains("5LB"), "すぐ解けない");
            b.Occ(""); b.Op("allStop", "", "N"); b.Lever("5", "L"); b.Dest("B"); b.Until("5LB", 10);
        });
        yield return ("館浜 5LC: 列車が通り抜けて、また進行になった進路を、接近に列車がいるときに戻すと時素がかかる", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("C"); b.Until("5LC", 10);
            b.Run("TH76_27T", 2, "TH76_24T", 2, "TH76_21ロT", 2, "TH76_21イT", 2, "TH76_5LCT", 60);
            b.Occ(""); b.Until("5LC", 1);
            b.Occ(near); b.Wait(1); b.Lever("5", "N");
            b.Need(b.Set.Contains("5LC") && b.Timer("5LC"), "時素がかからない");
        });

        // ---- 変えていない決まり ----
        yield return ("館浜: てこを倒したまま列車が全部通り抜けたら、信号はまた進行になる", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("C"); b.Until("5LC", 10);
            b.Run("TH76_27T", 2, "TH76_24T", 2, "TH76_21ロT", 2, "TH76_21イT", 2, "TH76_5LCT", 60);
            b.NotOpen("5LC"); b.Need(b.Set.Contains("5LC"), "列車がいる間は残る");
            b.Dest("A"); b.Wait(1); b.Need(b.Request("5") == "", "てこを戻していない進路があるうちは、別の着点を選べない");
            b.Occ(""); b.Until("5LC", 1);
        });
        yield return ("館浜: 接近鎖錠の時素の間は、倒し直しただけでは戻らず、同じ着点ボタンで戻る（取り直し）", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("C"); b.Until("5LC", 10);
            b.Occ(near); b.Lever("5", "N"); b.Wait(5); b.Lever("5", "L"); b.Wait(5);
            b.NotOpen("5LC"); b.Need(b.Timer("5LC"), "時素の間");
            b.Dest("A"); b.Wait(1); b.NotOpen("5LC", "5LA"); b.Need(b.Request("5") == "" && b.Timer("5LC"), "別の着点ボタンでは、何も変わらない");
            b.Dest("C"); b.Wait(0.2); b.Need(b.Go("5LC") && !b.Timer("5LC"), "同じ着点ボタンですぐ戻る");
            b.Lever("5", "N"); b.Wait(59); b.Need(b.Set.Contains("5LC"), "60秒たつまでは解けない");
            b.Wait(2); b.Need(b.Set.Count == 0, "60秒で解ける");
        });
        yield return ("館浜: 接近鎖錠の時素の間にてこを倒し直し、取り直さないまま列車が入った進路も、生き返らない", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("C"); b.Until("5LC", 10);
            b.Occ(near); b.Lever("5", "N"); b.Wait(5); b.Lever("5", "L"); b.Wait(5);
            b.Run("TH76_27T", 2, "TH76_24T", 2, "TH76_21ロT", 2, "TH76_21イT", 2, "TH76_5LCT", 2);
            b.Dest("A"); b.Until("5LA", 5, never: "5LC");
        });
        yield return ("新野崎 23R: 着点の区分は、てこを戻して30秒で解ける。その前は解けない", () =>
        {
            var b = Open("TH67");
            b.Lever("23", "R"); b.Dest(b.Data.Routes.First(r => r.Name == "23R").Dest!); b.Until("23R", 10);
            b.Run("TH67_33イT", 2, "TH67_36ロT", 2); b.Lever("23", "N"); b.Occ("TH67_23RT");
            b.Wait(29); b.Need(b.Set.Contains("23R"), "29秒ではまだ解けない"); b.Wait(2); b.Need(b.Set.Count == 0, "30秒で解ける");
        });
        yield return ("館浜 5LC: 着点の区分がない進路は、手前の区分を抜けたら、30秒を待たずに解ける", () =>
        {
            var b = Open("TH76");
            b.Lever("5", "L"); b.Dest("C"); b.Until("5LC", 10);
            b.Run("TH76_27T", 2, "TH76_24T", 2, "TH76_21ロT", 2); b.Lever("5", "N"); b.Run("TH76_21イT TH76_5LCT", 40);
            b.Need(b.Set.Contains("5LC"), "21イT に列車がいる間は解けない"); b.Occ("TH76_5LCT"); b.Wait(1); b.Need(b.Set.Count == 0, "着点だけになったら解ける");
        });
        yield return ("津崎 3L: 最後の区分の 22T に列車がいる間は、30秒たっても解けず、6LD を取れない", () =>
        {
            var b = Open("TH71");
            b.Directions(b.Data.Routes.First(r => r.Name == "3L")); b.Lever("3", "L"); b.Dest(b.Data.Routes.First(r => r.Name == "3L").Dest!); b.Until("3L", 40);
            b.Occ("TH71_22T"); b.Wait(1); b.Lever("3", "N"); b.Lever("6", "L"); b.Dest(b.Data.Routes.First(r => r.Name == "6LD").Dest!); b.Wait(60);
            b.Need(b.Set.Contains("3L") && !b.Set.Contains("6LD"), "22T に列車がいる間は 3L が残る"); b.Occ("TH71_TST"); b.Until("6LD", 10, never: "3L");
        });
        yield return ("館浜 5LA: 駒野の 3L で出る列車が接近区間にいれば、てこを戻しても60秒解けない。3L がなく駒野の5番線にいるだけなら、すぐ解ける", () =>
        {
            foreach (var open in new[] { true, false })
            {
                var b = Open("TH76"); b.Neighbor = open ? ["駒野連動装置/3L"] : []; b.NeighborPoints = new() { ["TH75_41"] = open ? "R" : "N", ["TH75_43"] = open ? "R" : "N" };
                b.Lever("5", "L"); b.Dest("A"); b.Until("5LA", 10); b.Occ("TH75_5T"); b.Wait(1); b.Lever("5", "N"); b.Wait(2);
                b.Need(b.Set.Contains("5LA") == open, open ? "3L が開通していれば、すぐには解けない" : "3L が開通していなければ、すぐ解ける");
                if (!open) continue;
                b.Occ("TH75_43イT"); b.Wait(55); b.Need(b.Set.Contains("5LA"), "57秒ではまだ解けない"); b.Wait(5); b.Need(!b.Set.Contains("5LA"), "60秒で解ける");
            }
        });
        yield return ("新野崎 25LC: 着点 SC でも取れ、ゲームの 21L も送る。引上線に戻る列車に続けて 25LD が取れる", () =>
        {
            var b = Open("TH67");
            b.Occ("TH67_23RT"); b.Lever("25", "L"); b.Dest("SC"); b.Until("25LC", 10);
            b.Need(b.Game.OrderBy(x => x).SequenceEqual(["21L", "25LC"]), $"ゲームへ 25LC と 21L（いま {string.Join("・", b.Game)}）");
            b.Run("TH67_36ロT", 2, "TH67_36イT", 2, "TH67_35ロT", 2, "TH67_35イT", 2, "TH67_34T", 2, "TH67_4LT", 2);
            b.Lever("25", "N"); b.Wait(1); b.Lever("25", "L"); b.Dest("SD"); b.Until("25LD", 5, never: "25LC");
            b.Need(b.Game.OrderBy(x => x).SequenceEqual(["22L", "25LD"]), $"ゲームへ 25LD と 22L だけ（いま {string.Join("・", b.Game)}）");
        });
        yield return ("新野崎 25LD: 列車が入ったあと、てこを戻しても倒したままでも、着点の区分に入りきるまでゲームへ 22L と 25LD を送り続ける", () =>
        {
            foreach (var back in new[] { true, false })
            {
                var b = Open("TH67");
                b.Occ("TH67_23RT"); b.Lever("25", "L"); b.Dest("SD"); b.Until("25LD", 10);
                b.Run("TH67_36ロT", 2, "TH67_36イT", 2, "TH67_35ロT", 2);
                if (back) { b.Lever("25", "N"); b.Wait(1); }
                var both = new[] { "22L", "25LD" };
                b.Run("TH67_35イT TH67_35ロT", 3, "TH67_34T TH67_35イT", 3);
                b.Need(b.Game.OrderBy(x => x).SequenceEqual(both), $"{(back ? "てこを戻した" : "てこを倒した")}まま途中まで: ゲームへ 22L と 25LD（いま {string.Join("・", b.Game)}）");
                b.Need(b.Set.Contains("25LD"), "25LD は盤に残る");
                b.Run("TH67_34T TH67_5LT", 2);
                b.Need(b.Game.Count == 0, $"着点の区分に入ったら送らない（いま {string.Join("・", b.Game)}）");
            }
        });
        yield return ("新野崎 25LD: てこを戻して入りきるまでのあいだに、同じてこで次の進路（25LC）を選ぶと、前の進路はゲームへ送らない", () =>
        {
            var b = Open("TH67");
            b.Occ("TH67_23RT"); b.Lever("25", "L"); b.Dest("SD"); b.Until("25LD", 10);
            b.Run("TH67_36ロT", 2, "TH67_36イT", 2, "TH67_35ロT", 2);
            b.Lever("25", "N"); b.Wait(1); b.Lever("25", "L"); b.Dest("SC"); b.Wait(1);
            b.Need(!b.Game.Contains("25LD") && !b.Game.Contains("22L"), $"前の 25LD は生き返らない（いま {string.Join("・", b.Game)}）");
        });
        yield return ("新野崎 25LC: 列車が入ったあと、てこを戻しても倒したままでも、着点の区分に入りきるまでゲームへ 21L と 25LC を送り続ける", () =>
        {
            foreach (var back in new[] { true, false })
            {
                var b = Open("TH67");
                b.Occ("TH67_23RT"); b.Lever("25", "L"); b.Dest("SC"); b.Until("25LC", 10);
                b.Run("TH67_36ロT", 2, "TH67_36イT", 2, "TH67_35ロT", 2);
                if (back) { b.Lever("25", "N"); b.Wait(1); }
                var both = new[] { "21L", "25LC" };
                b.Run("TH67_35イT TH67_35ロT", 3, "TH67_34T TH67_35イT", 3);
                b.Need(b.Game.OrderBy(x => x).SequenceEqual(both), $"{(back ? "てこを戻した" : "てこを倒した")}まま途中まで: ゲームへ 21L と 25LC（いま {string.Join("・", b.Game)}）");
                b.Need(b.Set.Contains("25LC"), "25LC は盤に残る");
                b.Run("TH67_34T TH67_4LT", 2);
                b.Need(b.Game.Count == 0, $"着点の区分に入ったら送らない（いま {string.Join("・", b.Game)}）");
            }
        });
        yield return ("新野崎 25LC: てこを戻して入りきるまでのあいだに、同じてこで次の進路（25LD）を選ぶと、前の進路はゲームへ送らない", () =>
        {
            var b = Open("TH67");
            b.Occ("TH67_23RT"); b.Lever("25", "L"); b.Dest("SC"); b.Until("25LC", 10);
            b.Run("TH67_36ロT", 2, "TH67_36イT", 2, "TH67_35ロT", 2);
            b.Lever("25", "N"); b.Wait(1); b.Lever("25", "L"); b.Dest("SD"); b.Wait(1);
            b.Need(!b.Game.Contains("25LC") && !b.Game.Contains("21L"), $"前の 25LC は生き返らない（いま {string.Join("・", b.Game)}）");
        });
        yield return ("大道寺の総括制御: 第一場内のてこを戻しても 2R は残り、2 のてこを倒して戻すと解ける", () =>
        {
            var b = Open("TH65");
            b.Lever("1", "R"); b.Dest("1"); b.Until("1RA", 10); b.Need(b.Go("2R"), "2R もいっしょに開通");
            b.Lever("1", "N"); b.Wait(1); b.Need(b.Set.SequenceEqual(["2R"]) && b.Go("2R"), "1 のてこを戻しても 2R は残る");
            b.Lever("2", "R"); b.Wait(1); b.Need(b.Go("2R"), "2 のてこを倒すと、ふつうの進路");
            b.Lever("2", "N"); b.Wait(1); b.Need(b.Set.Count == 0, "2 のてこを戻すと解ける");
        });
        yield return ("大道寺の総括制御: 先行列車が1番線にいるうちに続けて取ると、両方とも待ち、出たら 2R と 1RA が開通する", () =>
        {
            var b = Open("TH65");
            b.Lever("1", "R"); b.Dest("1"); b.Until("1RA", 10);
            b.Run("TH65_1RT", 2); b.Lever("1", "N"); b.Run("TH65_1RT TH65_41T", 2, "TH65_41T TH65_2RT", 2, "TH65_2RT", 2);
            b.Lever("1", "R"); b.Dest("1"); b.Wait(5); b.NotOpen("2R"); b.Need(b.Game.Count == 0, "1番線に列車がいる間は、1RA もゲームへ送らない");
            b.Wait(60); b.NotOpen("2R"); b.Need(b.Game.Count == 0, "30秒を過ぎても同じ");
            b.Occ(""); b.Until("2R", 1); b.Need(b.Go("1RA") && b.Game.SequenceEqual(["2R", "1RA"]), "2R が先、1RA が後");
        });
        yield return ("藤江（進路てこ式）: 列車が入ったあとにてこを戻して倒し直すと、もとのとおり進路が続き、通り抜けたら進行になる", () =>
        {
            var b = Open("TH64");
            b.Lever("12", "R"); b.Until("12R", 10);
            b.Run("TH64_21T", 2); b.Lever("12", "N"); b.Wait(2); b.Lever("12", "R"); b.Run("TH64_12LT", 60);
            b.NotOpen("12R"); b.Need(b.Set.SequenceEqual(["12R"]) && b.Request("12") == "", "進路は残ったまま");
            b.Occ(""); b.Until("12R", 1);
            b.Occ("DF1T"); b.Lever("12", "N"); b.Wait(3); b.NotOpen("12R"); b.Lever("12", "R"); b.Wait(0.2); b.Need(b.Go("12R"), "時素の間に倒し直すと、すぐ戻る");
        });
        yield return ("江ノ原信号場（電子連動装置）: 列車が入るとてこは自動で戻り、続けて次の進路が取れる", () =>
        {
            var b = Open("TH66S", screen: "denshirendo");
            var r = b.Data.Routes.First(x => x.Name == "1RA"); var r2 = b.Data.Routes.First(x => x.Name == "1RB");
            b.Lever(r.Lever, r.Side); b.Dest(r.Dest!); b.Until("1RA", 10);
            foreach (var g in r.Groups) { b.Occ(string.Join(' ', g)); b.Wait(2); }
            b.Occ(End(r)); b.Wait(1);
            b.Need(b.Sig(r.Lever) == "N", "てこは定位に戻っている");
            b.Lever(r.Lever, r.Side); b.Dest(r2.Dest!); b.Need(b.Request(r.Lever) == "1RB" || b.Set.Contains("1RB"), "1RB を選べる");
            b.Until("1RB", 40, never: "1RA");
        });
        yield return ("館浜の人間卒業モード: 取る・取り消すは前と同じ。前の進路が解けるまで、同じ信号機の別の進路は断る", () =>
        {
            var b = Open("TH76", graduate: true);
            b.Op("take", "5LC"); b.Until("5LC", 10);
            b.Need(b.TryOp("take", "5LA")?.Contains("先に取り消して") == true, "取ってある間は断る");
            b.Run("TH76_27T", 2, "TH76_24T", 2, "TH76_21ロT", 2, "TH76_21イT", 2);
            b.Need(b.Sig(b.Data.Routes.First(x => x.Name == "5LC").Lever) == "N", "列車が進んだら、自動進路構成と同じく、てこは自分で定位へ戻る（取り消さなくても消える）");
            b.Wait(1);
            b.Need(b.TryOp("cancel", "5LC")?.Contains("列車が中にいる") == true, "取り消しても、列車がいる間は残る");
            b.Need(b.TryOp("take", "5LA")?.Contains("列車が中にいる") == true, "残っている間は断る（取り消せないので、取り消せとは言わない）");
            b.Occ("TH76_5LCT"); b.Wait(1); b.Op("take", "5LA"); b.Until("5LA", 5);
            b.Op("cancel", "5LA"); b.Wait(1); b.Need(b.Set.Count == 0, "列車がいなければ、取り消すとすぐ解ける");
        });

        // ---- 着点ボタン式の全部の駅: 同じてこ・同じ向きの2つの進路を、続けて取る ----
        foreach (var screen in new[] { "relaypanel", "denshirendo" })
        foreach (var file in Directory.GetFiles(Path.Combine(root, "Gokko.Server", "wwwroot", screen, "stations"), "*.json").OrderBy(f => f))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            yield return ($"{screen} {id}: 同じてこで続けて取る全部の組み合わせ", () =>
            {
                var routes = Open(id, screen: screen).Data.Routes;
                foreach (var r1 in routes.Where(r => !r.ByLever))
                foreach (var r2 in routes.Where(r => !r.ByLever && r.Lever == r1.Lever && r.Side == r1.Side))
                {
                    var b = Open(id, screen: screen);
                    var what = $"{r1.Name} → {r2.Name}";
                    b.Directions(r1);
                    b.Lever(r1.Lever, r1.Side); b.Dest(r1.Dest!); b.Until(r1.Name, 40, what: what);   // 踏切の現示時素のある進路（津崎の 2L）は、その分だけ信号が遅く開く
                    if (b.Data.AutoCancel) b.Occ(string.Join(' ', r1.Groups[0]));
                    for (var i = 0; i < r1.Groups.Count; i++)
                    {
                        // 列車は前にだけ進む: この区分だけ → 次の区分にもまたがる（いちど先の区分から下がると、そこを通り終わったことになって早く解ける）
                        b.Occ(string.Join(' ', r1.Groups[i])); b.Wait(1);
                        if (i == 0) { b.Lever(r1.Lever, "N"); b.Wait(1); b.Lever(r1.Lever, r1.Side); b.Dest(r2.Dest!); b.Need(b.Request(r1.Lever) == r2.Name, $"{what}: {r2.Name} を選んで待つ"); }
                        b.SafeFollow(r1, r2, what);
                        b.Occ(string.Join(' ', r1.Groups.Skip(i).Take(2).SelectMany(g => g))); b.Wait(1);
                        b.SafeFollow(r1, r2, what);
                    }
                    // 着点が鎖錠の区分に入っていない進路は、着点だけになるまで進める
                    if (!r1.Groups[^1].Contains(End(r1))) b.Occ(End(r1));
                    // 着点の回路を使わず、過走余裕の転てつ器を動かさない進路なら、着点の30秒を待たずに取れる（転換の4秒＋踏切の現示時素）
                    var waits = r2.Circuits.Any(c => c == End(r1) || r1.Groups[^1].Contains(End(r1)) && r1.Groups[^1].Contains(c))
                        || r1.Points.Any(p => r2.Points.TryGetValue(p.Key, out var w) && w != p.Value
                            && (id == "TH75" && p.Key == "47" || b.Data.Points.First(x => x.N == p.Key).All.Any(r1.Overrun.Contains)));   // 駒野の 47 は、着点 5T・6T の先にある
                    for (var i = 0; i < 40; i++)
                    {
                        b.Wait(1); b.SafeFollow(r1, r2, what);
                        if (i == 5 && !waits) b.Need(b.Set.Contains(r2.Name), $"{what}: 列車が着点だけになっても、すぐに取れない（{r1.Name} の behindPoints を確かめる）");
                    }
                    if (!b.Go(r2.Name)) b.Occ("");   // 着点の回路が同じ（同じ番線・行き先だけ違う）なら、列車が出てから
                    b.Until(r2.Name, 40, never: r1.Name == r2.Name ? null : r1.Name, what: what);
                }
            });
        }
    }

    /// <summary>進路の着点の回路。</summary>
    private static string End(RelayRoute r) => r.Circuits.Last(c => !r.Overrun.Contains(c));

    /// <summary>1駅の盤と、自分で進める時計・在線。ゲームの進路の一覧には、盤が送った進路がそのまま載るとみなす。</summary>
    private sealed partial class Board
    {
        private long _now = 1_000_000;
        public HashSet<string>? Neighbor;   // 隣の駅の開通している進路（null は分からない）
        public Dictionary<string, string>? NeighborPoints;   // 隣の駅の転てつ器の向き（駅ID_番号）
        public Action? OnTick;   // 待っている間の、1回ごとの検査
        /// <summary>番線の在線を無視してゲームに送る進路。</summary>
        public IReadOnlyList<string> CallOnRoutes => _s.CallOnRoutes;
        public bool AdminLocal = true;   // 管理画面でこの駅が「駅扱い」になっているか（人間卒業モードの盤では、いつも false）
        /// <summary>解放の鍵（刺さっているか・位置）と、駅扱いになっているか。</summary>
        public (bool Inserted, string Pos, bool Local) Key => (_state.GetProperty("key").GetProperty("inserted").GetBoolean(),
            _state.GetProperty("key").GetProperty("pos").GetString()!, _state.GetProperty("local").GetBoolean());
        /// <summary>転換中でない転てつ器（状態を読むより速い）。</summary>
        public Dictionary<string, string> Settled => _s.TidPoints();
        public bool NoGame;   // ゲームの一覧に、盤の進路が載らない
        public IEnumerable<string> NotInGame => List("notInGame");
        public Dir? SecDir;   // 単線区間の向き（未設定は向きなし）
        public Dictionary<(string, string), Dir> SectionDirs => _s.PanelSectionDirs().ToDictionary(x => x.Section, x => x.Dir);
        public List<((string, string) Section, Dir Dir, bool ByKey)> Levers => _s.PanelSectionDirs().ToList();
        public string DirLamp(string n) => _state.GetProperty("dirActual").GetProperty(n).GetString()!;
        /// <summary>ゲームで開いている進路（"連動装置/進路"）。</summary>
        public void Open(string[] routes) => _game = routes.ToHashSet();
        public bool Ringing(string bell) => _state.GetProperty("bells").GetProperty(bell).GetProperty("ringing").GetBoolean();
        private readonly RelayStation _s;
        private HashSet<string> _occ = new();
        private JsonElement? _read;   // 盤が配る状態。見るときに読む（待つ間の1回ごとには読まない）
        private JsonElement _state => _read ??= JsonDocument.Parse(_s.Read(long.MaxValue).Json).RootElement.GetProperty("state");
        public RelayStationData Data => _s.Data;

        public Board(string root, string station, bool graduate, string screen, bool key = true, SectionDirections? sections = null, bool caps = false)
        {
            var text = File.ReadAllText(Path.Combine(root, "Gokko.Server", "wwwroot", screen, "stations", station + ".json"));
            var data = JsonSerializer.Deserialize<RelayStationData>(text, new JsonSerializerOptions
                { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
            _s = new RelayStation(data, text, () => !graduate && AdminLocal, sectionDir: _ => SecDir, sections: sections, graduateAllowed: () => graduate, clock: () => _now);
            ReadLamps(text);
            if (graduate) Op("graduate", "on");
            else if (key) { Op("key", "insert"); Op("key", "turn", "R"); }
            if (!caps) foreach (var l in data.SignalLevers.Where(l => l.Kind == "callOn")) Op("cap", "s:" + l.N);   // 誘導てこのキャップは、キャップの場面のほかでは外しておく
            Wait(0.2);
        }

        public string? TryOp(string op, string id, string? dir = null) { var e = _s.Operate(op, id, dir, true, null); Read(); return e; }
        public void Op(string op, string id, string? dir = null) { if (TryOp(op, id, dir) is { } e) throw new InvalidOperationException($"{op} {id} が断られました: {e}"); }
        public void Lever(string n, string to)
        {
            if (Sig(n) != to) Op("signal", n, to != "N" ? to : Sig(n) == "L" ? "R" : "L");
            Need(Sig(n) == to, $"てこ {n} が {to} にならない（いま {Sig(n)}）");
        }
        public void Dest(string id) => Op("dest", id);
        /// <summary>この進路の向きに方向てこを合わせる（その向きの方向てこのある駅だけ）。</summary>
        public void Directions(RelayRoute r)
        {
            foreach (var d in Data.Directions)
                if (d.Out.Contains(r.Name) || d.In.Contains(r.Name)) Op("direction", d.N, d.Out.Contains(r.Name) ? d.OutSide : d.InSide);
            Wait(0.2);
        }

        /// <summary>列番の分かる在線（"列番 回路 回路 …" を列車ごとに）。</summary>
        public void Trains(params string[] trains)
        {
            _trains = trains.Select(t => t.Split(' ')).Select(p => new RelayTrain(p[1..].ToHashSet(), p[1..].ToHashSet(), "id-" + p[0], p[0])).ToList();
            _occ = _trains.SelectMany(t => t.Occ).ToHashSet();
            Tick();
        }
        private List<RelayTrain>? _trains;
        public void Occ(string circuits) { _trains = null; _occ = circuits.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(); Tick(); }
        private void Tick()
        {
            var game = (NoGame ? [] : _s.GameRoutes).Select(r => $"{r.Interlocking}/{r.RouteName}").ToHashSet();
            if (_game != null) game.UnionWith(_game);
            _s.Tick(_occ, game, _trains, autoOpen: _open?.Select(r => (Data.Interlock, r)), neighborOpen: Neighbor, neighborPoints: NeighborPoints);
            Read();
        }
        public void Wait(double sec) { for (var i = 0; i < Math.Round(sec * 5); i++) { _now += 200; Tick(); OnTick?.Invoke(); } }
        /// <summary>在線と、その在線でいる秒数を順に。</summary>
        public void Run(params object[] steps) { for (var i = 0; i < steps.Length; i += 2) { Occ((string)steps[i]); Wait(Convert.ToDouble(steps[i + 1])); } }

        private void Read() => _read = null;
        private List<string> List(string key) => _state.GetProperty(key).EnumerateArray().Select(x => x.GetString()!).ToList();
        public List<string> Set => List("set");
        public List<string> Game => List("game");
        public bool Go(string route) => List("go").Contains(route);
        public string Sig(string lever) => _state.GetProperty("sig").GetProperty(lever).GetString()!;
        public string Request(string lever) => _state.GetProperty("req").TryGetProperty(lever, out var r) ? r.GetString()! : "";
        public string Point(string p) => _state.GetProperty("point").GetProperty(p).GetString()!;
        public bool Lit(params string[] circuits) => circuits.All(List("route").Contains);
        public bool Timer(string route) => _state.GetProperty("timers").TryGetProperty(route, out _);

        public void Need(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }
        /// <summary>信号が開いていない・選んでもいない・ゲームへ送っていない。</summary>
        public void NotOpen(params string[] routes)
        {
            foreach (var r in routes) Need(!Go(r) && !Game.Contains(r), $"{r} が開いている");
        }
        /// <summary>sec 秒以内に route の信号が開く。それまで never は一度も開かず、選ばれもしない。</summary>
        public void Until(string route, double sec, string? never = null, string? what = null)
        {
            for (var t = 0.0; ; t += 0.2)
            {
                if (never != null) Need(!Go(never) && !Game.Contains(never) && _state.GetProperty("req").EnumerateObject().All(x => x.Value.GetString() != never), $"{what}前の進路 {never} が要求されている");
                if (Go(route)) return;
                if (t >= sec) throw new InvalidOperationException($"{(what != null ? what + ": " : "")}{route} が {sec}秒で開通しない（取っている進路 {string.Join("・", Set)}、選んで待っている進路 {_state.GetProperty("req")}）");
                Wait(0.2);
            }
        }

        /// <summary>続けて取った進路 r2 が、列車のいる回路・前の進路 r1 の残っている回路・向きの違う転てつ器の上にできていない。r1 は生き返っていない。</summary>
        public void SafeFollow(RelayRoute r1, RelayRoute r2, string what)
        {
            if (r1.Name != r2.Name) Need(!Go(r1.Name) && !Game.Contains(r1.Name), $"{what}: {r1.Name} が生き返った");
            if (!Go(r2.Name)) return;
            Need(!r2.Circuits.Any(c => _occ.Contains(c) && c != r2.CallOnTrack), $"{what}: 列車のいる回路に {r2.Name} ができた");
            Need(r2.Points.All(p => Point(p.Key) == p.Value), $"{what}: 転てつ器の向きが違うのに {r2.Name} ができた");
            var at = r1.Groups.FindIndex(g => g.Any(_occ.Contains));
            Need(at < 0 || r1.Name == r2.Name || !r1.Groups.Skip(at + 1).SelectMany(g => g).Any(r2.Circuits.Contains), $"{what}: 列車がこれから通る回路に {r2.Name} ができた");
        }
    }
}
