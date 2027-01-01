using System.Collections.Concurrent;
using Gokko.Common;
using Gokko.Server.Services;

namespace Gokko.Tests;

// 転てつ器の鎖錠: 要る向きが逆の進路は、どの扱い方で取っても同時に開通しない。先の列車が抜けたら、あとの進路が開通する。
// 組は全駅の駅データから作る
internal static class PointLockCheck
{
    public static int Run(string root)
    {
        var bad = new ConcurrentQueue<string>();
        Rules((ok, what) => { if (!ok) bad.Enqueue(what); });
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var rail = RailData.Load(dir, GameData.Load(dir).Line);
        foreach (var r in rail.RoutesWithoutPoints) bad.Enqueue($"{r.Interlock} {r.Route}: 駅データに転てつ器の向きがない");

        var pairs = Pairs(rail);
        foreach (var g in pairs.GroupBy(p => p.A.Interlock)) Console.WriteLine($"  {g.Key}: {string.Join("・", g.Select(p => $"{p.A.Name}×{p.B.Name}"))}");
        if (pairs.Count < 40) bad.Enqueue($"回路が重ならず、転てつ器の向きが逆の組が {pairs.Count} 組しか見つからない");
        var skipped = new ConcurrentQueue<string>();
        Parallel.ForEach(pairs.SelectMany(p => new[] { p, (A: p.B, B: p.A) }), new ParallelOptions { MaxDegreeOfParallelism = 24 }, p =>
        {
            var temp = Directory.CreateTempSubdirectory("gokko-points-");
            var name = $"{p.A.Interlock} {p.A.Name} → {p.B.Name}";
            try
            {
                using var w = new PanelOpposingCheck.World(root, temp.FullName);
                if (Play(w, p.A, p.B, (ok, what) => { if (!ok) bad.Enqueue($"{name}: {what}（{w.Text()}）"); }) is { } why) skipped.Enqueue($"{name}: {why}");
            }
            catch (Exception e) { bad.Enqueue($"{name}: {e}"); }
        });
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var s in skipped) bad.Enqueue($"確かめられない: {s}");
        Console.WriteLine($"転てつ器の鎖錠（{pairs.Count}組）: {(bad.IsEmpty ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad.Order()) Console.WriteLine($"  ✗ {b}");
        return bad.IsEmpty ? 0 : 1;
    }

    /// <summary>回路が重ならないのに、転てつ器の向きが逆の組。</summary>
    private static List<(RouteDef A, RouteDef B)> Pairs(RailData rail)
    {
        var list = new List<(RouteDef, RouteDef)>();
        foreach (var g in rail.Routes.Values.GroupBy(r => r.Interlock))
        {
            var routes = g.ToList();
            for (var i = 0; i < routes.Count; i++)
            for (var j = i + 1; j < routes.Count; j++)
                if (!routes[i].Circuits.Intersect(routes[j].Circuits).Any()
                    && rail.PointsOf(g.Key, routes[i].Name).Any(a => rail.PointsOf(g.Key, routes[j].Name).Any(b => a.Point == b.Point && a.Position != b.Position)))
                    list.Add((routes[i], routes[j]));
        }
        return list;
    }

    /// <summary>1本の列車が手動進路で a を取って進む間、司令員が b を取れるか。</summary>
    private static string? Play(PanelOpposingCheck.World w, RouteDef a, RouteDef b, Action<bool, string> need)
    {
        var train = a.Name.Contains('L') ? "1541" : "1604A";
        foreach (var st in w.Rail.Stations.Keys) w.Central.SetHold(train, st, true, InstructionSource.Dispatcher);
        var from = a.Approach.Concat(w.Rail.Stations[a.StationId].TrackCircuit.Where(x => a.From == $"{x.Key}番線").Select(x => x.Value))
            .LastOrDefault(c => !b.Circuits.Contains(c) && !a.Circuits.Contains(c))
            ?? "上り92T";   // 出る番線があとの進路の中にある組は、関係のない回路に置く
        w.At(train, from); w.Run(1);
        var reply = w.Routes.ManualRoute(train, a.Interlock, a.Name, true);
        if (!w.Auto(a.Interlock, a.Name)) return $"先の進路を取れない: {reply}";
        bool Take() { var ok = w.Dispatch(b.Interlock, b.Name); if (ok) w.Dispatch(b.Interlock, b.Name, false); return ok; }
        need(!Take(), "先の進路が開通しているのに取れた");
        w.Run(1);

        var opposite = w.Rail.PointsOf(b.Interlock, b.Name).ToDictionary(p => p.Point, p => p.Position);
        var points = w.Rail.PointsOf(a.Interlock, a.Name).Where(p => opposite.GetValueOrDefault(p.Point, p.Position) != p.Position).ToList();
        w.At(train, from, a.Circuits[0]); w.Run(1);
        need(!Take(), "先の列車が進入した直後に取れた");
        // 進路の外の転てつ器は、行き先の回路に収まるまで鎖錠が残る
        if (points.Any(p => p.Circuits.Count == 0) && a.Circuits.Count > 1)
        {
            w.At(train, a.Circuits[^2], a.Circuits[^1]); w.Run(1);
            need(!Take(), "先の列車が番線に収まる前に取れた");
        }
        // 番線の手前で止まっても、列車が載っている転てつ器は解けない
        if (points.SelectMany(p => p.Circuits).FirstOrDefault(c => c != a.Circuits[^1]) is { } under)
        {
            w.At(train, under, a.Circuits[^1]); w.Run(6.5);
            need(!Take(), "転てつ器の上で止まっているのに取れた");
        }
        // 行き先が転てつ器の回路の進路は、列車がそこを出るまで鎖錠が残る
        w.At(train, points.Any(p => p.Circuits.Contains(a.Circuits[^1])) ? from : a.Circuits[^1]); w.Run(1);
        var seconds = points.Max(p => p.ReleaseSeconds);
        if (seconds > 0)
        {
            need(!Take(), "番線に収まった直後に取れた");
            w.Run(seconds);
        }
        need(w.Dispatch(b.Interlock, b.Name), "先の列車が抜けたのに取れない: " + w.Routes.DispatchRoute(b.Interlock, b.Name, true).Message);
        return null;
    }

    /// <summary>判定だけの確認: 同じ向きは重なってよい。逆の向きは、どちらの持ち主が先でも断る。</summary>
    private static void Rules(Action<bool, string> need)
    {
        static PointHold[] P(string pos, string route, string? conn = null) => [new("連動", "21", pos, route, conn, "")];
        var locks = new PointLocks();
        need(locks.Take(P("N", "1R", "a"), "自動") == null, "空いている転てつ器を取れない");
        need(locks.Take(P("N", "3R"), "盤") == null, "同じ向きの進路を取れない");
        need(locks.Take(P("R", "4R"), "司令員")?.Route == "1R", "逆の向きに鎖錠されているのに取れた");
        need(locks.Refusal(P("R", "4R"), except: "盤", ignore: "a") == null, "見ない持ち主・列車の鎖錠で断った");
        locks.SetHolds("自動", []);
        need(locks.Refusal(P("R", "4R"))?.Route == "3R" && !locks.HoldsRoute("連動", "1R"), "渡し直した鎖錠が残っている");
        locks.SetHolds("盤", []);
        need(locks.Take(P("R", "4R"), "司令員") == null, "解けた転てつ器を取れない");
    }
}
