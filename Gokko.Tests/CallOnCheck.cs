using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 信号制御盤の誘導てこ。番線に列車がいても、てこを倒せば（大道寺は続けて着点ボタンを押せば）入換信号機（誘導信号機に見立てたもの）が開くこと、無視するのは着点の番線の在線だけで、
/// 転てつ器の向き・競合する進路・ほかの回路の在線は今までどおり確かめること。番線にいる列車は問わない。
/// </summary>
public static partial class RelayCheck
{
    private static IEnumerable<(string, Action)> CallOnCases(string root)
    {
        Board Open(string station, bool graduate = false, bool caps = false)
        {
            var b = new Board(root, station, graduate, "relaypanel", caps: caps);
            if (!graduate) foreach (var a in b.Data.Areas) b.Op("area", a.Id, "R");
            b.SecDir = Dir.Down;
            return b;
        }

        // 誘導てこを扱う: 倒して、着点ボタンのある進路（大道寺）は着点を押す
        void Pull(Board b, string lever, string dest) { b.Lever(lever, "L"); if (dest != "") b.Dest(dest); }

        // 盤, 誘導のてこ, ゲームの進路, 着点の番線, 番線の手前の回路, 手前の進路のてこと着点, 手前の進路の最後の1つ前の回路, 誘導の着点（なければ ""）
        var levers = new (string St, string Lever, string Game, string Track, string Before, string Home, string HomeRoute, string Dest, string Button)[]
        {
            ("TH65", "11LZ", "27L", "TH65_11LT", "TH65_45T", "13", "13LC", "LC", "3"),
            ("TH65", "12LZ", "28L", "TH65_12LT", "TH65_44T", "13", "13LD", "LD", "4"),
            ("TH67", "4LZ", "21L", "TH67_4LT", "TH67_34T", "10", "10LC", "SC", ""),
            ("TH67", "5LZ", "22L", "TH67_5LT", "TH67_34T", "10", "10LD", "SD", ""),
        };
        foreach (var x in levers)
        {
            // 777 が手前の進路で番線の手前まで来ている（手前のてこは倒れたまま）
            Board Arrived(string partner)
            {
                var b = Open(x.St);
                b.Trains($"{partner} {x.Track}");
                b.Lever(x.Home, "L"); b.Dest(x.Dest); b.Until(x.HomeRoute, 12);
                var home = b.Data.Routes.First(r => r.Name == x.HomeRoute);
                foreach (var c in home.Circuits) { b.Trains($"{partner} {x.Track}", $"777 {c}"); b.Wait(1); }
                b.Need(!b.Game.Contains(x.Game), "てこを倒す前に開いた");
                return b;
            }

            yield return ($"{x.St} 誘導てこ {x.Lever}: 番線に増結車がいても、扱えばすぐ {x.Game} が開き、入った列車だけで進入とみなし、戻せば解ける", () =>
            {
                var b = Arrived("連777");
                b.Lever(x.Lever, "L"); b.Wait(0.2);
                if (x.Button != "")
                {
                    b.Wait(8); b.Need(!b.Set.Contains(x.Lever) && !b.Game.Contains(x.Game), "着点を押す前に開いた");
                    b.Dest(x.Button); b.Wait(0.2);
                }
                b.Need(b.Go(x.Lever) && b.Game.Contains(x.Game), "扱ってもすぐ開かない");
                b.Wait(40);
                b.Need(b.Go(x.Lever), "番線の増結車だけで、列車が進路に入ったことになった");
                b.Trains($"連777 {x.Track}", $"777 {x.Before} {x.Track}"); b.Wait(0.4);
                b.Need(!b.Go(x.Lever) && !b.Game.Contains(x.Game) && b.Set.Contains(x.Lever), "列車が入っても、信号が停止にならない（または進路が解けた）");
                b.Trains($"777 {x.Track}"); b.Wait(40);   // 連結して増結車が消えた
                b.Need(!b.Go(x.Lever) && b.Set.Contains(x.Lever), "てこを戻さないのに、進路が解けた（または開き直した）");
                b.Need(!b.Go(x.HomeRoute) || !b.Data.Routes.First(r => r.Name == x.Lever).Stops.Contains(x.HomeRoute), $"誘導の進路があるのに、競合する {x.HomeRoute} が開き直した");
                b.Lever(x.Lever, "N"); b.Lever(x.Home, "N"); b.Wait(1);
                b.Need(!b.Set.Contains(x.Lever), $"てこを戻しても {x.Lever} が解けない");
            });

            yield return ($"{x.St} 誘導てこ {x.Lever}: 進入してすぐ戻しても、着点に入って30秒は解けない", () =>
            {
                var b = Arrived("連777");
                Pull(b, x.Lever, x.Button); b.Wait(0.2);
                b.Trains($"連777 {x.Track}", $"777 {x.Before} {x.Track}"); b.Wait(1);
                b.Lever(x.Lever, "N"); b.Wait(20);
                b.Need(b.Set.Contains(x.Lever), "進入中に解けた");
                b.Wait(12);
                b.Need(!b.Set.Contains(x.Lever), "30秒たっても解けない");
            });

            yield return ($"{x.St} 誘導てこ {x.Lever}: 列車が手前にいるときに戻すと、接近鎖錠の時素で解ける。いなければすぐ解ける", () =>
            {
                var b = Arrived("連777");
                Pull(b, x.Lever, x.Button); b.Wait(1); b.Lever(x.Lever, "N"); b.Wait(1);
                b.Need(!b.Go(x.Lever) && !b.Game.Contains(x.Game) && b.Timer(x.Lever), "戻しても時素がかからない（または信号が開いたまま）");
                b.Wait(31);
                b.Need(!b.Set.Contains(x.Lever), "時素がたっても解けない");
                b = Open(x.St); b.Trains($"連777 {x.Track}"); Pull(b, x.Lever, x.Button); b.Until(x.Lever, 6);
                b.Lever(x.Lever, "N"); b.Wait(0.4);
                b.Need(!b.Set.Contains(x.Lever), "手前に列車がいないのに、すぐ解けない");
            });

            yield return ($"{x.St} 誘導てこ {x.Lever}: 競合する進路が出ていれば開かず、誘導を出している間は競合する進路が開かない", () =>
            {
                var stops = Open(x.St).Data.Routes.First(r => r.Name == x.Lever).Stops.Where(n => n != x.Game).ToList();
                foreach (var n in stops)
                {
                    var b = Open(x.St); var r = b.Data.Routes.First(q => q.Name == n);
                    b.SecDir = null; b.Directions(r); b.Take(r);   // 番線が空いている間に先に取る
                    b.Trains($"連777 {x.Track}");
                    var entered = r.Circuits.Contains(x.Track);   // 番線へ入る進路は、番線の在線で進入済みになる
                    Pull(b, x.Lever, x.Button); b.Wait(8);
                    b.Need(!b.Go(x.Lever) && !b.Game.Contains(x.Game), $"{n} が出ているのに開いた");
                    if (entered) continue;
                    b.Lever(r.Lever, "N"); b.Wait(70); b.Until(x.Lever, 1);
                    b.Lever(r.Lever, r.Side); if (r.Dest != null) b.Dest(r.Dest);
                    b.Wait(8);
                    b.Need(!b.Go(n), $"誘導が出ているのに {n} が開いた");
                }
            });

            yield return ($"{x.St} 誘導てこ {x.Lever}: 盤で扱っていない間は、倒しても開かない", () =>
            {
                var b = new Board(root, x.St, false, "relaypanel", key: false);
                b.Trains($"連777 {x.Track}", $"777 {x.Before}");
                Pull(b, x.Lever, x.Button); b.Wait(8);
                b.Need(!b.Go(x.Lever) && b.Game.Count == 0, "集中のままで開いた");
            });

            yield return ($"{x.St} 誘導てこ {x.Lever}: 初めはキャップがかかっていて、外すまで倒れない。ほかのてこにはかからない", () =>
            {
                var b = Open(x.St, caps: true);
                b.Need(b.Caps.SequenceEqual(b.Data.SignalLevers.Where(l => l.Kind == "callOn").Select(l => "s:" + l.N).OrderBy(n => n)), $"初めのキャップが {string.Join("・", b.Caps)}");
                b.Trains($"連777 {x.Track}");
                b.TryOp("signal", x.Lever, "L"); b.Wait(6);
                b.Need(b.Sig(x.Lever) == "N" && !b.Go(x.Lever), "キャップがかかっているのに倒れた");
                b.Op("cap", "s:" + x.Lever); Pull(b, x.Lever, x.Button); b.Until(x.Lever, 6);
            });

            yield return ($"{x.St} {x.Lever} の番線に在線があれば、普通の入換てこと場内てこでは開かない", () =>
            {
                foreach (var r in Open(x.St).Data.Routes.Where(r => !r.CallOn && r.Circuits.Contains(x.Track)))
                {
                    var b = Open(x.St); b.Trains($"連777 {x.Track}");
                    b.Directions(r); b.Lever(r.Lever, r.Side); b.Dest(r.Dest!); b.Wait(26);
                    b.Need(!b.Go(r.Name) && !b.Game.Contains(r.Name), $"{r.Name} が在線のまま開いた");
                }
            });
        }

        foreach (var (lever, dest, track) in new[] { ("11LZ", "3", "TH65_11LT"), ("12LZ", "4", "TH65_12LT") })
            yield return ($"大道寺 誘導てこ {lever}: 番線の列車を問わず開く（在線なし・列番の分からない在線でも）", () =>
            {
                foreach (var trains in new[] { new[] { $"連777 {track}" }, [$"875C {track}"], [$"連777 {track}", $"875C {track}"], [] })
                {
                    var b = Open("TH65"); b.Trains(trains); Pull(b, lever, dest); b.Until(lever, 6);
                }
                var c = Open("TH65"); c.Occ(track); Pull(c, lever, dest); c.Until(lever, 6); c.Wait(40);
                c.Need(c.Go(lever), "列番の分からない在線で、進入したことになった");
            });

        foreach (var (lever, track, wrong) in new[] { ("4LZ", "TH67_4LT", "R"), ("5LZ", "TH67_5LT", "N") })
            yield return ($"新野崎 誘導てこ {lever}: 番線の列車を問わず開く。転てつ器 34 が違う向きなら開かない", () =>
            {
                foreach (var trains in new[] { new[] { $"1234 {track}" }, [$"連777 {track}"], [$"1234 {track}", $"1236 {track}"] })
                {
                    var b = Open("TH67"); b.Trains(trains); b.Lever(lever, "L"); b.Until(lever, 6);
                }
                var u = Open("TH67"); u.Occ(track); u.Lever(lever, "L"); u.Until(lever, 6); u.Wait(40);
                u.Need(u.Go(lever), "列番の分からない在線で、進入したことになった");

                var w = Open("TH67"); w.Trains($"1234 {track}"); w.Op("point", "34", wrong == "R" ? "R" : "L"); w.Wait(6);
                w.Need(w.Point("34") == wrong, "前提: 転てつ器を違う向きにする");
                w.Lever(lever, "L"); w.Wait(8);
                w.Need(!w.Go(lever) && w.Game.Count == 0, "転てつ器を違う向きに倒しているのに開いた");
                w.Trains($"1234 {track}", "1236 TH67_34T");
                w.Op("point", "34", wrong == "R" ? "L" : "R"); w.Wait(8);   // 自動に戻しても、列車が転てつ器の上にいる間は転換しない
                w.Need(!w.Go(lever) && w.Point("34") == wrong, "列車のいる転てつ器が転換した（または違う向きのまま開いた）");
            });

        // 29・31・32 の全部の着点: 誘導のてこ, 着点, ゲームの進路, 着点の回路, 途中の回路
        foreach (var (lever, dest, game, track, inner) in new[]
                 {
                     ("29LZ", "2", "29LB", "TH65_3RT", "TH65_45T"), ("29LZ", "LC", "29LC", "TH65_45T", "TH65_47T"), ("29LZ", "LD", "29LD", "TH65_44T", "TH65_48T"),
                     ("29LZ", "5", "29L5", "TH65_5T", "TH65_44T"), ("29LZ", "6", "29L6", "TH65_6T", "TH65_44T"),
                     ("31LZ", "1", "31LA", "TH65_2RT", "TH65_49T"), ("31LZ", "2", "31LB", "TH65_3RT", "TH65_45T"), ("31LZ", "LC", "31LC", "TH65_45T", "TH65_47T"),
                     ("31LZ", "LD", "31LD", "TH65_44T", "TH65_48T"), ("31LZ", "5", "31L5", "TH65_5T", "TH65_44T"), ("31LZ", "6", "31L6", "TH65_6T", "TH65_44T"),
                     ("32LZ", "E", "32LE", "TH65_ET", "TH65_50ロT"), ("32LZ", "1", "32LA", "TH65_2RT", "TH65_49T"), ("32LZ", "2", "32LB", "TH65_3RT", "TH65_45T"),
                     ("32LZ", "LC", "32LC", "TH65_45T", "TH65_47T"), ("32LZ", "LD", "32LD", "TH65_44T", "TH65_48T"),
                     ("32LZ", "5", "32L5", "TH65_5T", "TH65_44T"), ("32LZ", "6", "32L6", "TH65_6T", "TH65_44T"),
                 })
        {
            var name = game + "Z";
            var platform = dest is not ("LC" or "LD");
            yield return ($"大道寺 誘導てこ {lever} と着点 {dest}: {game} が開く（{(platform ? "番線の列車は問わない" : "着点の在線があれば開かない")}）。着点を押すまでと、途中に在線があるときは開かない", () =>
            {
                Board Try(params string[] trains) { var b = Open("TH65"); b.Trains(trains); b.Lever(lever, "L"); b.Wait(1); b.Need(b.Set.Count == 0 && b.Game.Count == 0, "着点を押す前に開いた"); b.Dest(dest); b.Wait(26); return b; }
                var ok = Try(platform ? [$"連777 {track}"] : []);
                ok.Need(ok.Go(name) && ok.Game.SequenceEqual([game]), $"開かない（{string.Join("・", ok.Set)}）");
                ok.Need(ok.CallOnRoutes.Contains(game) == platform, "番線の在線を無視する進路の一覧が違う");
                ok.Trains(platform ? [$"連777 {track}", $"777 {inner} {track}"] : [$"777 {inner}"]); ok.Wait(1);
                ok.Need(!ok.Go(name) && ok.Game.Count == 0, "列車が入っても、信号が停止にならない");
                if (platform)
                    foreach (var trains in new[] { new[] { $"875C {track}" }, [] }) { var b = Try(trains); b.Need(b.Go(name), $"「{string.Join("・", trains)}」で開かない"); }
                else
                {
                    var end = Try($"875C {track}");
                    end.Need(!end.Go(name) && end.Game.Count == 0, "着点の回路に在線があるのに開いた");
                }
                var no = Try($"875C {inner}");
                no.Need(!no.Go(name) && no.Game.Count == 0, "途中の回路に在線があるのに開いた");
            });
            yield return ($"大道寺 誘導てこ {lever} と着点 {dest}: 競合する進路が出ていれば開かない", () =>
            {
                foreach (var n in Open("TH65").Data.Routes.First(r => r.Name == name).Stops)
                {
                    var b = Open("TH65"); var r = b.Data.Routes.First(q => q.Name == n);
                    b.SecDir = null; b.Directions(r); b.Take(r);
                    if (platform) b.Trains($"連777 {track}");
                    b.Lever(lever, "L"); b.Dest(dest); b.Wait(26);
                    b.Need(!b.Go(name) && !b.Set.Contains(name), $"{n} が出ているのに開いた");
                }
            });
        }

        yield return ("大道寺 誘導てこ: 29LZ で 3番線の手前の 45T まで進んだあと、11LZ と着点 3 で、3番線に在線があっても 27L が開く", () =>
        {
            const string parked = "875C TH65_11LT";
            var b = Open("TH65");
            b.Trains(parked, "777 TH65_ET");
            Pull(b, "29LZ", "LC"); b.Until("29LCZ", 12);
            foreach (var c in b.Data.Routes.First(r => r.Name == "29LCZ").Circuits) { b.Trains(parked, $"777 {c}"); b.Wait(1); }
            Pull(b, "11LZ", "3"); b.Until("11LZ", 6);
            b.Need(b.Game.Contains("27L"), $"27L がゲームへ送られない（いま {string.Join("・", b.Game)}）");
        });

        yield return ("大道寺 使えない誘導てこは、キャップを外して倒しても、どの進路も開かない", () =>
        {
            foreach (var n in new[] { "2RZ", "3RZ" })
            {
                var b = Open("TH65"); b.Trains("連777 TH65_2RT", "連778 TH65_3RT"); b.Lever(n, b.Data.SignalLevers.First(l => l.N == n).Side); b.Wait(8);
                b.Need(b.Set.Count == 0 && b.Game.Count == 0, $"{n} で {string.Join("・", b.Set)} が開いた");
            }
        });
    }

    private sealed partial class Board
    {
        public List<string> Caps => List("caps");
    }
}
