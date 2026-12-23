using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 引き継ぎの会話（駅で交代する運転士どうし・車掌どうし）の相手と宛先。サーバーは起動せず、参加者の報告を自分で入れて確かめる。--data で見る。
///  ・停止位置の前後20m にいる、同じ運行番号の2人だけがつながる。乗客でない添乗も話せて、乗客・追従している人・駅係員・運転士と車掌の間には届かない
///  ・フリー運転・範囲の外・別の運行・別の場所・引き継ぎが済んだあとは、つながらない
/// </summary>
public static class HandoverTalkCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"引き継ぎの会話: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private const string Here = "TH70_1RAT", Away = "TH65_XT";

    private static void Check(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-handover-");
        try
        {
            var data = GameData.Load(dir);
            var central = new CentralControl(new GameClock());
            var players = new PlayerRegistry(data, central);
            var hub = new CarMonitorsCheck.FakeHub();
            var relay = new CrewRelay(hub, NullLogger<CrewRelay>.Instance);
            var platforms = StationPlatforms.Load(dir, new StopTargetTable());
            var staffs = new StationStaffs(players, platforms, NullLogger<StationStaffs>.Instance);
            var onboard = new OnboardAudio(players, relay, new CrewRoster(temp.FullName), staffs, central, null!, NullLogger<OnboardAudio>.Instance);
            central.SetDiaMode(true);

            void Drive(string id, string train, float? remaining, string circuit = Here, bool inGame = true, float speed = 0, bool supported = true)
            {
                if (!players.IsJoined(id)) players.Add(id, ShareMode.Shared, "c-" + id);
                players.ApplyReport(id, new ClientReport
                {
                    TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = inGame, TrackCircuits = inGame ? [circuit] : [],
                    PlatformStation = "駅", StopRemaining = remaining, Speed = speed, HandoverTalk = supported
                });
            }
            // 運転画面に入り直す（「交代前」かどうかは、入ったときに確かめる）
            void Enter(string id, string train)
            {
                players.Remove(id, leaveGhost: false);
                Drive(id, train, 0);
            }
            void Guard(string id, string train, string circuit = Here, bool supported = true)
            {
                if (!relay.IsConductor(id)) relay.AddConductor(id, "c-" + id);
                relay.UpdateConductor(id, new ClientReport { TrainNumber = train, TrainCrewConnected = true, InGame = true, TrackCircuits = [circuit], HandoverTalk = supported });
            }
            HashSet<string> Hears(string from, bool phone = false)
            {
                Thread.Sleep(45);   // 音声の1パケット（40ms）より空ける。続けて送ると、送りすぎとして捨てられる
                onboard.Views(); // 顔ぶれを作り直す
                var r = onboard.Route(from, new OnboardPacket { Channel = OnboardChannel.Handover, Opus = [1] }, phone);
                return [.. r.Crew, .. r.Near, .. r.Far, .. r.Leaving];
            }
            void Only(string from, string[] to, string what)
            {
                var got = Hears(from);
                need(got.SetEquals(to), $"{what}: {from} の声が届くのは [{string.Join(" ", to)}] のはずが [{string.Join(" ", got)}]");
            }

            // 1282C と、折り返しの 1383C は同じ運行（82 運行）
            Drive("old", "1282C", 5);
            Drive("new", "1383C", 0);
            Drive("late", "1383C", 0);
            relay.AddRider("rider", "c-rider", false);
            relay.UpdateRider("rider", new ClientReport { TrainNumber = "1282C", InGame = true });
            relay.AddRider("passenger", "c-passenger", true);
            relay.UpdateRider("passenger", new ClientReport { TrainNumber = "1282C", InGame = true, Passenger = true });
            staffs.Add("staff", "c-staff");
            need(staffs.SetPlatform("staff", platforms.All[0].Id).Ok, "前提: 駅係員がホームに立てる");

            Only("old", ["new", "rider"], "運転士どうし");
            Only("new", ["old", "rider"], "運転士どうし");
            Only("rider", ["old", "new"], "添乗");
            foreach (var id in new[] { "late", "passenger", "staff" }) Only(id, [], "話せない人");
            need(Hears("old", phone: true).Count == 0, "スマホのマイクから引き継ぎの会話に入れる");
            need(onboard.ViewOf("new") is { CanHandover: true, HandoverMembers: [{ Id: "old" }, { Id: "rider", Role: CrewRole.Rider }] }, "交代する運転士の状態に相手がいない");
            need(onboard.ViewOf("rider") is { CanHandover: true, CanTalk: false, HandoverMembers.Count: 2 }, "添乗が話せる状態にならない");
            need(onboard.ViewOf("passenger") is { HandoverMembers.Count: 0 } && onboard.ViewOf("staff") is { HandoverMembers.Count: 0 }, "乗客か駅係員の状態に会話の相手がいる");

            // 車掌どうし。運転士とは混ざらない
            relay.JoinAsync("old", new CrewJoinRequest { Role = CrewRole.Driver, TrainNumber = "1282C", AllowConductor = true }, "c-old", "").Wait();
            Guard("guard", "1282C");
            Guard("guard2", "1282C");
            Only("guard", [], "許可される前の車掌");
            relay.JoinAsync("guard", new CrewJoinRequest { Role = CrewRole.Conductor, TrainNumber = "1282C" }, "c-guard", "").Wait();
            relay.AnswerAsync("old", new ConductorAnswer { RequestId = hub.Request!.RequestId, Accept = true }).Wait();
            Only("guard", ["guard2", "rider"], "車掌どうし");
            Only("guard2", ["guard", "rider"], "車掌どうし");
            Only("old", ["new", "rider"], "車掌がいるときの運転士");
            Only("rider", ["old", "new", "guard", "guard2"], "運転士と車掌が両方いるときの添乗");
            need(onboard.ViewOf("rider") is { HandoverMembers.Count: 4 }, "添乗の状態に、運転士と車掌がそろわない");
            need(!onboard.SetIntercom("rider", true).Ok && !onboard.SetBroadcast("rider", OnboardChannel.Inside).Ok, "添乗が放送・連絡を使える");

            // 添乗が2人なら、互いに聞こえる。運転画面の外の添乗・交代を終えて追従している人は入らない
            relay.AddRider("rider2", "c-rider2", false);
            relay.UpdateRider("rider2", new ClientReport { TrainNumber = "1383C", InGame = true });
            Only("rider2", ["old", "new", "rider"], "2人目の添乗（車掌の組とは別の列番に乗っている）");
            relay.UpdateRider("rider2", new ClientReport { TrainNumber = "1383C", InGame = false });
            Only("rider2", [], "運転画面の外の添乗");
            relay.RemoveRider("rider2");
            relay.AddFollower("follower", "c-follower", CrewRole.Driver, "1282C");
            relay.UpdateRider("follower", new ClientReport { TrainNumber = "1282C", InGame = true });
            Only("follower", [], "追従している人");
            Only("old", ["new", "rider"], "追従している人がいるとき");
            relay.RemoveRider("follower");
            need(onboard.ViewOf("guard2") is { HandoverOnly: true, CanHandover: true }, "交代を待つ車掌に、会話だけの状態がない");
            need(!onboard.SetIntercom("guard2", true).Ok && !onboard.SetBroadcast("guard2", OnboardChannel.Inside).Ok, "許可されていない車掌が放送・連絡を使える");
            Guard("guard2", "1282C", Away);
            Only("guard", [], "別の場所の車掌");
            Guard("guard2", "1282C");

            // 範囲
            foreach (var (m, on) in new (float?, bool)[] { (20, true), (-20, true), (20.5f, false), (-20.5f, false), (null, false), (float.NaN, false) })
            {
                Drive("old", "1282C", m);
                need(Hears("old").Contains("new") == on && Hears("guard").Contains("guard2") == on, $"停止位置まで {m}m で会話が{(on ? "つながらない" : "つながる")}");
            }
            Drive("old", "1282C", 0);

            // 交代する側は、停止位置までの距離が取れなくても（次の駅までの距離でも）、止まっていればつながる
            foreach (var m in new float?[] { null, 900 })
            {
                Drive("new", "1383C", m);
                Only("old", ["new", "rider"], $"交代する側の残りが {m?.ToString() ?? "不明"}");
            }
            Drive("late", "1383C", 0, inGame: false);
            Drive("new", "1383C", 0, speed: 20);
            Only("old", [], "走っている運転士");
            Drive("new", "1383C", 0);

            // 対応していない古いクライアント・スマホのマイクを使っている人
            Drive("new", "1383C", 0, supported: false);
            Only("old", [], "古いクライアントの運転士");
            Drive("new", "1383C", 0);
            Guard("guard2", "1282C", supported: false);
            Only("guard", [], "古いクライアントの車掌");
            Guard("guard2", "1282C");
            onboard.SetPhoneMic("c-old", "phone", true);
            Only("old", [], "スマホのマイクを使っている運転士");
            onboard.SetPhoneMic("c-old", "phone", false);

            // 運転士に断られた車掌は、ほかの車掌の会話に入れない
            relay.JoinAsync("new", new CrewJoinRequest { Role = CrewRole.Driver, TrainNumber = "1383C", AllowConductor = true }, "c-new", "").Wait();
            relay.JoinAsync("guard2", new CrewJoinRequest { Role = CrewRole.Conductor, TrainNumber = "1383C" }, "c-guard2", "").Wait();
            Guard("guard2", "1383C");
            Only("guard", ["guard2", "rider"], "許可を待っている車掌");
            relay.AnswerAsync("new", new ConductorAnswer { RequestId = hub.Request!.RequestId, Accept = false }).Wait();
            Only("guard", [], "断られた車掌");
            relay.LeaveAsync("guard2").Wait();
            relay.LeaveAsync("new").Wait();
            Guard("guard2", "1282C");

            // 自動運転の車掌（参加者にも入っている）は、交代する運転士にしない
            relay.AddConductor("new", "c-new");
            Only("old", [], "自動運転の車掌");
            relay.RemoveConductor("new");

            // 同じ回路に、範囲の外で止まっている同じ運行の列車が先にいても、範囲の中の人がつながる
            Drive("old", "1282C", 60);
            players.Add("near", ShareMode.Shared, "c-near");
            players.ApplyReport("near", new ClientReport
            {
                TrainNumber = "1282C", TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, TrackCircuits = [Here], PlatformStation = "駅", StopRemaining = 3, HandoverTalk = true
            });
            players.IgnoreAppearCheck("near");
            Drive("near", "1282C", 3);
            Only("near", ["new", "rider"], "範囲の外の列車が先にいるとき");
            players.Remove("near", leaveGhost: false);
            Drive("old", "1282C", 0);

            // 別の場所・別の運行
            Drive("new", "1383C", 0, Away);
            Only("old", [], "別の場所の運転士");
            Enter("new", "1284C");
            Only("old", [], "別の運行の運転士");
            Enter("new", "1282C");
            Only("old", ["new", "rider"], "同じ列番の運転士");

            // フリー運転では、つながらない
            central.SetDiaMode(false);
            Only("old", [], "フリー運転");
            Only("guard", [], "フリー運転");
            central.SetDiaMode(true);
            Enter("new", "1282C");
            Only("old", ["new", "rider"], "ダイヤ運転に戻す");

            // 前の運転士が運転画面を出たら終わる
            Drive("old", "1282C", 0, inGame: false);
            Only("old", [], "引き継ぎのあと");
            Only("new", [], "引き継ぎのあと");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }
}
