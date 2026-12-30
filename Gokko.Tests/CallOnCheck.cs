using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 信号制御盤の誘導てこ。番線に列車がいても、てこを倒せば入換信号機（誘導信号機に見立てたもの）が開くこと、無視するのは着点の番線の在線だけで、
/// 転てつ器の向き・競合する進路・ほかの回路の在線は今までどおり確かめること。大道寺は番線に増結車（列番「連」）がいるときだけ、新野崎は列車を問わない。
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

        // 盤, 誘導のてこ, ゲームの進路, 着点の番線, 番線の手前の回路, 手前の進路のてこと着点, 手前の進路の最後の1つ前の回路
        var levers = new (string St, string Lever, string Game, string Track, string Before, string Home, string HomeRoute, string Dest)[]
        {
            ("TH65", "11LZ", "27L", "TH65_11LT", "TH65_45T", "13", "13LC", "LC"),
            ("TH65", "12LZ", "28L", "TH65_12LT", "TH65_44T", "13", "13LD", "LD"),
            ("TH67", "4LZ", "21L", "TH67_4LT", "TH67_34T", "10", "10LC", "SC"),
            ("TH67", "5LZ", "22L", "TH67_5LT", "TH67_34T", "10", "10LD", "SD"),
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

            yield return ($"{x.St} 誘導てこ {x.Lever}: 番線に増結車がいても、倒せばすぐ {x.Game} が開き、入った列車だけで進入とみなし、戻せば解ける", () =>
            {
                var b = Arrived("連777");
                b.Lever(x.Lever, "L"); b.Wait(0.2);
                b.Need(b.Go(x.Lever) && b.Game.Contains(x.Game), "倒してもすぐ開かない");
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
                b.Lever(x.Lever, "L"); b.Wait(0.2);
                b.Trains($"連777 {x.Track}", $"777 {x.Before} {x.Track}"); b.Wait(1);
                b.Lever(x.Lever, "N"); b.Wait(20);
                b.Need(b.Set.Contains(x.Lever), "進入中に解けた");
                b.Wait(12);
                b.Need(!b.Set.Contains(x.Lever), "30秒たっても解けない");
            });

            yield return ($"{x.St} 誘導てこ {x.Lever}: 列車が手前にいるときに戻すと、接近鎖錠の時素で解ける。いなければすぐ解ける", () =>
            {
                var b = Arrived("連777");
                b.Lever(x.Lever, "L"); b.Wait(1); b.Lever(x.Lever, "N"); b.Wait(1);
                b.Need(!b.Go(x.Lever) && !b.Game.Contains(x.Game) && b.Timer(x.Lever), "戻しても時素がかからない（または信号が開いたまま）");
                b.Wait(31);
                b.Need(!b.Set.Contains(x.Lever), "時素がたっても解けない");
                b = Open(x.St); b.Trains($"連777 {x.Track}"); b.Lever(x.Lever, "L"); b.Until(x.Lever, 6);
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
                    b.Lever(x.Lever, "L"); b.Wait(8);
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
                b.Lever(x.Lever, "L"); b.Wait(8);
                b.Need(!b.Go(x.Lever) && b.Game.Count == 0, "集中のままで開いた");
            });

            yield return ($"{x.St} 誘導てこ {x.Lever}: 初めはキャップがかかっていて、外すまで倒れない。ほかのてこにはかからない", () =>
            {
                var b = Open(x.St, caps: true);
                b.Need(b.Caps.SequenceEqual(b.Data.SignalLevers.Where(l => l.Kind == "callOn").Select(l => "s:" + l.N).OrderBy(n => n)), $"初めのキャップが {string.Join("・", b.Caps)}");
                b.Trains($"連777 {x.Track}");
                b.TryOp("signal", x.Lever, "L"); b.Wait(6);
                b.Need(b.Sig(x.Lever) == "N" && !b.Go(x.Lever), "キャップがかかっているのに倒れた");
                b.Op("cap", "s:" + x.Lever); b.Lever(x.Lever, "L"); b.Until(x.Lever, 6);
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

        foreach (var (lever, track, other) in new[] { ("11LZ", "TH65_11LT", "TH65_12LT"), ("12LZ", "TH65_12LT", "TH65_11LT") })
            yield return ($"大道寺 誘導てこ {lever}: 番線にいるのが増結車でなければ開かない", () =>
            {
                foreach (var trains in new[] { new[] { $"連777 {other}" }, [$"875C {track}"], [$"回730 {track}"], [$"連777 {track}", $"875C {track}"], [$"777 {other}"] })
                {
                    var b = Open("TH65"); b.Trains(trains); b.Lever(lever, "L"); b.Wait(8);
                    b.Need(!b.Go(lever) && b.Game.Count == 0, $"{string.Join("・", trains)} で開いた");
                }
                var c = Open("TH65"); c.Occ(track); c.Lever(lever, "L"); c.Wait(8);
                c.Need(!c.Go(lever), "列番の分からない在線で開いた");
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

        foreach (var (lever, dest, name, game, track, wrongTrack, inner) in new[]
                 {
                     ("29LZ", "2", "29LBZ", "29LB", "TH65_3RT", "TH65_2RT", "TH65_45T"),
                     ("31LZ", "1", "31LAZ", "31LA", "TH65_2RT", "TH65_3RT", "TH65_49T"), ("31LZ", "2", "31LBZ", "31LB", "TH65_3RT", "TH65_2RT", "TH65_45T"),
                     ("32LZ", "1", "32LAZ", "32LA", "TH65_2RT", "TH65_3RT", "TH65_49T"), ("32LZ", "2", "32LBZ", "32LB", "TH65_3RT", "TH65_2RT", "TH65_45T"),
                 })
        {
            yield return ($"大道寺 誘導てこ {lever} と着点 {dest}: 増結車のいる番線へ {game} が開く。着点を押すまでと、増結車でない在線・番線の手前の在線では開かない", () =>
            {
                Board Try(params string[] trains) { var b = Open("TH65"); b.Trains(trains); b.Lever(lever, "L"); b.Wait(1); b.Need(b.Set.Count == 0 && b.Game.Count == 0, "着点を押す前に開いた"); b.Dest(dest); b.Wait(26); return b; }
                var ok = Try($"連777 {track}");
                ok.Need(ok.Go(name) && ok.Game.SequenceEqual([game]), $"開かない（{string.Join("・", ok.Set)}）");
                ok.Trains($"連777 {track}", $"777 {inner} {track}"); ok.Wait(1);
                ok.Need(!ok.Go(name) && ok.Game.Count == 0, "列車が入っても、信号が停止にならない");
                foreach (var trains in new[] { new[] { $"連777 {wrongTrack}" }, [$"875C {track}"], [$"連777 {track}", $"875C {inner}"] })
                {
                    var b = Try(trains);
                    b.Need(!b.Go(name) && b.Game.Count == 0, $"{string.Join("・", trains)} で開いた");
                }
            });
            yield return ($"大道寺 誘導てこ {lever} と着点 {dest}: 競合する進路が出ていれば開かない", () =>
            {
                foreach (var n in Open("TH65").Data.Routes.First(r => r.Name == name).Stops)
                {
                    var b = Open("TH65"); var r = b.Data.Routes.First(q => q.Name == n);
                    b.SecDir = null; b.Directions(r); b.Take(r);
                    b.Trains($"連777 {track}"); b.Lever(lever, "L"); b.Dest(dest); b.Wait(26);
                    b.Need(!b.Go(name) && !b.Set.Contains(name), $"{n} が出ているのに開いた");
                }
            });
        }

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
