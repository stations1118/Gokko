using System.Collections;
using System.Reflection;
using System.Text.Json;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 詰まりの警告（進路を取る順番の表の「詰まり」）が、行き違い待ちでは出ず、互いに進めないときには出ること。
/// サーバーは起動せず、列車の在線を報告して進路の判断の周期だけを進める（数秒）。--data で見る。
///
/// 2026-12-23 の藤江: 水越から来る 1541 と大道寺から来る 回1598S が藤江で行き違うだけなのに、「詰まり 1件: 1541 ⇄ 回1598S」と出た。
/// どちらも、藤江の出発が、藤江へ向かって走ってくる相手を待っていた。
/// </summary>
public static class JamAlertCheck
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Fujie = "藤江連動装置";

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"詰まりの警告: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Check(string root, Action<bool, string> need)
    {
        // 1541 は水越〜藤江、回1598S は大道寺〜藤江を走っている（藤江は 2番線と 1番線）
        With(root, w =>
        {
            w.At("1541", "FMT");
            w.At("回1598S", "DF1T");
            w.Settle();
            need(w.Ring("1541", "回1598S"), $"前提: 行き違いの2本が、待ちの理由では互いに相手を待っている（{w.Text()}）");
            need(w.Jams().Count == 0, $"藤江へ両側から走っている2本を、詰まりにしない（{w.Text()}）");

            // 回1598S が先に1番線へ着いた
            w.At("回1598S", "TH64_12RT");
            w.Settle();
            need(w.Jams().Count == 0, $"藤江に着いて相手の到着を待つ列車を、詰まりにしない（{w.Text()}）");
        });

        // 回1598S の場内が開いたあとで、その進路の上（1番線）に対向の 1541 がいる: 回1598S は着けず、1541 は出られない
        With(root, w =>
        {
            w.At("回1598S", "DF1T");
            w.At("1541", "FMT");
            w.Settle();
            need(w.Opened("回1598S").Contains((Fujie, "12R")), $"前提: 回1598S の藤江1番線への場内が開いている（{w.Text()}）");
            w.At("1541", "TH64_12RT");
            w.Settle();
            need(w.Jams().SetEquals(["1541", "回1598S"]), $"開いた進路の上に対向列車がいて互いに進めない2本は、詰まりと出す（{w.Text()}）");
            w.At("1541", "DF2T");   // 相手がいなくなれば消える（在線だけを動かす）
            w.Tick();
            need(w.Jams().Count == 0, $"輪がなくなったら、詰まりを消す（{w.Text()}）");
        });

        // 行き違う相手が、駅間で止まったまま動かないユーザーの列車: 着く見込みがないので、そのまま知らせる
        With(root, w =>
        {
            w.At("1541", "FMT");
            w.At("回1598S", "DF1T");
            w.Stall("回1598S");
            w.Settle();
            need(w.Jams().SetEquals(["1541", "回1598S"]), $"止まったままの相手を待つ輪は、詰まりと出す（{w.Text()}）");
        });

        // 2本が両側から藤江の同じ番線へ向かう: 着いても相手が出られないので、行き違い待ちとはみなさない
        With(root, w =>
        {
            w.Track("1541", "TH64", 1);
            w.Track("回1598S", "TH64", 1);
            w.At("1541", "FMT");
            w.At("回1598S", "DF1T");
            w.Settle();
            need(w.Jams().SetEquals(["1541", "回1598S"]), $"両側から同じ番線へ向かう2本は、詰まりと出す（{w.Text()}）");
        });

        // 単線の両端: 水越1番線の 1541 は藤江2番線へ、藤江2番線の 回1598S は水越1番線へ入る。どちらも相手の番線が空かないと出られない
        With(root, w =>
        {
            w.Track("1541", "TH64", 2);
            w.Track("回1598S", "TH63", 1);
            w.Hold("1541", "TH63", true);   // 2本とも番線に着くまで、先に出発させない
            w.Hold("回1598S", "TH64", true);
            w.At("1541", "MT1T");   // 駅の手前から走ってきて着く（はじめから番線にいると、始発の列車として出発要求を待つ）
            w.At("回1598S", "DF1T");
            w.Tick();
            w.At("1541", "TH63_12RT");
            w.At("回1598S", "TH64_15LT");
            w.Tick();
            w.Hold("1541", "TH63", false);
            w.Hold("回1598S", "TH64", false);
            w.Settle();
            need(w.Jams().SetEquals(["1541", "回1598S"]), $"単線の両端で互いの番線をふさぐ2本は、詰まりと出す（{w.Text()}）");
        });
    }

    private static void With(string root, Action<World> check)
    {
        var temp = Directory.CreateTempSubdirectory("gokko-jam-");   // 乗務員の記録はリポジトリのものを使わない
        try { check(new World(Path.Combine(root, "Gokko.Server", "Data"), temp.FullName)); }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }

    /// <summary>在線を報告して周期を進める、進路の判断だけのサーバー。</summary>
    private sealed class World
    {
        private readonly PlayerRegistry _players;
        private readonly CentralControl _central;
        private readonly RouteEngine _routes;
        private readonly Dictionary<string, string[]> _at = new();

        public World(string dir, string temp)
        {
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            _central = new CentralControl(clock);
            _players = new PlayerRegistry(data, _central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            _routes = new RouteEngine(rail, new RunTimeModel(rail), _central, _players, log, clock, new ConnectionTable(rail), new CrewRoster(temp), new EventStops());
            _central.SetDiaMode(true);
            clock.Set(new TimeSpan(16, 16, 30), false);
        }

        public void At(string train, params string[] circuits)
        {
            if (!_at.ContainsKey(train)) _players.Add(train, ShareMode.Shared);
            _at[train] = circuits;
        }

        /// <summary>番線を司令員が決める。</summary>
        public void Track(string train, string station, int track) => _central.SetTrack(train, station, track, InstructionSource.Dispatcher);

        /// <summary>出発抑止をかける・外す。</summary>
        public void Hold(string train, string station, bool on) => _central.SetHold(train, station, on, InstructionSource.Dispatcher, HoldKind.Depart);

        /// <summary>運転画面にいるのに10分動かないユーザーの列車にする。</summary>
        public void Stall(string train) =>
            ((Dictionary<string, (string, double, bool)>)typeof(RouteEngine).GetField("_userStill", Any)!.GetValue(_routes)!)[train] = ("", 600, true);

        public HashSet<(string, string)> Opened(string train) => (_routes.GetOutput(train)?.Routes ?? []).Select(r => (r.Interlocking, r.RouteName)).ToHashSet();

        /// <summary>1周期。駅にいる列車は止まっている。届いた進路は、列車のゲームで全部開通する。</summary>
        public void Tick()
        {
            foreach (var (train, circuits) in _at)
                _players.ApplyReport(train, new ClientReport
                {
                    TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, Speed = circuits[0].StartsWith("TH6") ? 0 : 40, TrackCircuits = [.. circuits],
                    GameRoutes = Opened(train).Select(r => new RouteKey { Interlocking = r.Item1, RouteName = r.Item2 }).ToList()
                });
            _routes.Tick();
        }

        /// <summary>待ちが落ち着くまで進め、輪が続いた時間を31秒分進めて、もう1周期。</summary>
        public void Settle()
        {
            for (var i = 0; i < 5; i++) Tick();
            Age("_jamSince", v => (DateTime)v - TimeSpan.FromSeconds(31));
            Age("_alertJams", v => (((int, DateTime))v) is var (ring, since) ? (ring, since - TimeSpan.FromSeconds(31)) : v);
            Tick();
        }

        private void Age(string field, Func<object, object> older)
        {
            var map = (IDictionary)typeof(RouteEngine).GetField(field, Any)!.GetValue(_routes)!;
            foreach (var k in map.Keys.Cast<object>().ToList()) map[k] = older(map[k]!);
        }

        /// <summary>2本が、待ちの理由では同じ輪にいるか（警告に出すかどうかを決める前の輪）。</summary>
        public bool Ring(string a, string b)
        {
            var group = (Dictionary<string, int>)typeof(RouteEngine).GetField("_jamGroup", Any)!.GetValue(_routes)!;
            return group.TryGetValue(a, out var x) && group.TryGetValue(b, out var y) && x == y;
        }

        private List<JsonElement> Queue() =>
            JsonSerializer.SerializeToElement(typeof(RouteEngine).GetField("_queue", Any)!.GetValue(_routes)).EnumerateArray().ToList();

        /// <summary>「詰まり」と出ている列車。</summary>
        public HashSet<string> Jams() => Queue().Where(q => q.GetProperty("jam").ValueKind == JsonValueKind.String).Select(q => q.GetProperty("train").GetString()!).ToHashSet();

        public string Text() => string.Join("、", Queue().Select(q => $"{q.GetProperty("train")} {q.GetProperty("station")} {q.GetProperty("kind")}: {q.GetProperty("wait")}{(q.GetProperty("jam").ValueKind == JsonValueKind.String ? " [詰まり]" : "")}"));
    }
}
