using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 駅での運転士・車掌の交代（交代ボタン）。サーバーは起動せず、参加者の報告と配信の周期（HandoverDesk.Step → RouteEngine.Tick）を自分で進める。--data で見る。
///  ・双方が押し、停車してブレーキが入っているときだけ成立する。片方だけの間は取り消せる
///  ・成立すると、在線と進路が交代した人へ移り、列車は1本のまま。前の人は在線から外れて、同じ向きの列車なら追従する
/// </summary>
public static class HandoverDeskCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var check in new Action<string, Action<bool, string>>[] { SameTrain, Turnback, Conductors, Crew })
        {
            try { check(root, Need); }
            catch (Exception e) { bad.Add($"{check.Method.Name}: {e}"); }
        }
        Console.WriteLine($"乗務員の交代: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private sealed class World : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("gokko-swap-");
        public PlayerRegistry Players { get; }
        public CrewRelay Relay { get; }
        public RouteEngine Routes { get; }
        public ProtectionRadio Protection { get; }
        public HandoverDesk Desk { get; }
        public CentralControl Central { get; }
        public CarMonitorsCheck.FakeHub Hub { get; } = new();

        public World(string root)
        {
            var dir = Path.Combine(root, "Gokko.Server", "Data");
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            Central = new CentralControl(clock);
            Players = new PlayerRegistry(data, Central);
            Relay = new CrewRelay(Hub, NullLogger<CrewRelay>.Instance);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            var crew = new CrewRoster(_temp.FullName);
            Routes = new RouteEngine(rail, new RunTimeModel(rail), Central, Players, log, clock, new ConnectionTable(rail), crew, new EventStops());
            Protection = new ProtectionRadio(data, Players, Relay, log);
            Desk = new HandoverDesk(Players, Relay, Central, Protection, new TrainRadio(Players, Relay, crew, new RadioPhones(Players, Relay), TimeProvider.System), crew,
                NullLogger<HandoverDesk>.Instance);
            Central.SetDiaMode(true);
            clock.Set(new TimeSpan(12, 56, 0), false);
        }

        public void Drive(string id, string train, float? remaining = 0, float speed = 0, bool brake = true, bool inGame = true, bool routes = true)
        {
            if (!Players.IsJoined(id)) Players.Add(id, ShareMode.Shared, "c-" + id);
            var game = routes ? (Routes.GetOutput(id)?.Routes ?? []).Select(r => new RouteKey { Interlocking = r.Interlocking, RouteName = r.RouteName }).ToList() : [];
            Players.ApplyReport(id, new ClientReport
            {
                TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = inGame, TrackCircuits = inGame ? ["TH70_1RAT"] : [],
                PlatformStation = "浜園", StopRemaining = remaining, Speed = speed, BrakeOn = brake, HandoverTalk = true, GameRoutes = game
            });
        }

        public void Turn()
        {
            Desk.Step();
            Routes.Tick();
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { _temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }

    /// <summary>同じ列番のまま、途中の駅で交代する。</summary>
    private static void SameTrain(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        const string train = "1284C";
        for (var i = 0; i < 4; i++) { w.Drive("old", train); w.Turn(); }
        var own = (w.Routes.GetOutput("old")?.Routes ?? []).Select(r => (r.Interlocking, r.RouteName)).ToHashSet();
        need(own.Count > 0, "前提: 乗ってきた列車が自分の進路を持っている");

        // 車掌が許可されて乗っている
        w.Relay.JoinAsync("old", new CrewJoinRequest { Role = CrewRole.Driver, TrainNumber = train, AllowConductor = true }, "c-old", "").Wait();
        w.Relay.JoinAsync("guard", new CrewJoinRequest { Role = CrewRole.Conductor, TrainNumber = train }, "c-guard", "").Wait();
        w.Relay.AnswerAsync("old", new ConductorAnswer { RequestId = w.Hub.Request!.RequestId, Accept = true }).Wait();
        need(w.Relay.IsApprovedConductor("c-guard", train), "前提: 車掌が乗っている");

        // 会話の範囲の手前: ブレーキとドアは合わせるが、ボタンは押せない
        w.Drive("old", train, 80, speed: 30);
        w.Drive("new", train);
        w.Turn();
        need(w.Desk.ViewOf("new") is { WatchTrain: train, Partner: "" }, "範囲の手前で、交代を待つ人が到着する列車に合わせない");
        need(w.Desk.ViewOf("old") == null, "範囲の手前で、乗ってきた人に交代が出る");
        w.Desk.Press("new", true);

        w.Drive("old", train, 5, speed: 10, brake: false);
        w.Turn();
        need(w.Desk.ViewOf("new") is { Pressed: false, Partner.Length: > 0 }, "範囲の外で押したボタンが効いている");

        // 片方だけ・取り消し
        w.Desk.Press("new", true);
        w.Turn();
        need(w.Desk.ViewOf("old") is { PartnerPressed: true, Pressed: false, WatchTrain: null } && w.Players.IsJoined("old"), "片方が押しただけの状態が違う");
        w.Desk.Press("new", false);
        w.Desk.Press("old", true);
        w.Turn();
        need(w.Desk.ViewOf("new") is { PartnerPressed: true, Pressed: false }, "取り消しが効かない");

        // 双方が押しても、走っている・ブレーキが入っていない・防護無線を発報している間は成立しない
        w.Desk.Press("new", true);
        bool Waits() { w.Turn(); return w.Players.IsJoined("old") && w.Desk.ViewOf("old") is { Blocked.Length: > 0 }; }
        need(Waits(), "走っている間に成立した");
        w.Drive("old", train, brake: false);
        need(Waits(), "ブレーキが入っていないのに成立した");
        w.Drive("old", train);
        w.Protection.Toggle("old");
        need(Waits(), "防護無線を発報したまま成立した");
        w.Protection.Toggle("old");

        // 成立
        w.Turn();
        need(!w.Players.IsJoined("old") && w.Players.Ghosts().Count == 0, "前の運転士の在線が残っている");
        need(w.Players.Get("new") is { AppearReason: null }, "交代した人が出現待ちのまま");
        need(w.Desk.ViewOf("old") is { FollowTrain: train } && w.Desk.ViewOf("new") is { Completed: true, WatchTrain: null, Partner: "" }, "前の運転士が追従しない");
        need(w.Routes.GetOutput("old") == null && w.Routes.GetOutput("new") != null, "進路の扱いが交代した人へ移っていない");
        need(own.SetEquals((w.Routes.GetOutput("new")?.Routes ?? []).Select(r => (r.Interlocking, r.RouteName))), "交代した人の列車が、前の列車と同じ進路を持っていない");
        for (var i = 0; i < 3; i++) { w.Drive("new", train, null); w.Turn(); }
        need(w.Players.Snapshot().Count(p => p.AppearReason == null && p.CountsAsOnTrack) == 1, "同じ列車が1本ではない");
        need(w.Players.Get("new") is { AppearReason: null, TookOver: true }, "報告のあとで、交代した人が出現待ちに戻った");

        // 乗っていた車掌は、申し込み直さずに乗り続ける
        w.Relay.JoinAsync("old", new CrewJoinRequest { Role = CrewRole.Rider, TrainNumber = train }, "c-old", "").Wait();
        w.Relay.JoinAsync("new", new CrewJoinRequest { Role = CrewRole.Driver, TrainNumber = train }, "c-new", "").Wait();
        need(w.Relay.IsApprovedConductor("c-guard", train), "運転士が交代したら、車掌の許可がなくなった");

        // 動き出したら、交代の扱いを終える
        w.Drive("new", train, null, speed: 20, brake: false);
        need(w.Players.Get("new") is { TookOver: false }, "走り出しても、交代したばかりとみなしている");

        // 追従: 自分のゲームの列番ではなく、追従する列車に乗っているとみなす。運転画面を出たら元の役に戻す
        w.Relay.UpdateRider("old", new ClientReport { TrainNumber = "9999", InGame = true });
        need(w.Relay.Riders() is [{ TrainNumber: train }], "追従する人の列番が違う");
        need(w.Relay.FollowEnded("old", DateTime.UtcNow.AddMinutes(1)) == null, "運転画面にいるのに追従が終わる");
        w.Relay.UpdateRider("old", new ClientReport { TrainNumber = "9999", InGame = false });
        need(w.Relay.FollowEnded("old", DateTime.UtcNow) == null, "運転画面を出た瞬間に追従が終わる");
        need(w.Relay.FollowEnded("old", DateTime.UtcNow.AddSeconds(5)) is (CrewRole.Driver, "c-old"), "運転画面を出ても追従が終わらない");
        w.Desk.EndFollow("old");
        need(w.Desk.ViewOf("old") is { FollowTrain: "" }, "追従を終えられない");

        // ふつうの添乗は、運転画面を出ても役が変わらない
        w.Relay.AddRider("rider", "c-rider", false);
        w.Relay.UpdateRider("rider", new ClientReport { TrainNumber = train, InGame = false });
        need(w.Relay.FollowEnded("rider", DateTime.UtcNow.AddMinutes(1)) == null && w.Desk.ViewOf("rider") == null, "ふつうの添乗が、交代を終えた人として扱われる");
    }

    /// <summary>車掌どうしの交代。続けて運転士も交代する。</summary>
    private static void Conductors(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        const string train = "1284C";
        void Guard(string id, bool brake = true) => w.Relay.UpdateConductor(id, new ClientReport
        {
            TrainNumber = train, InGame = true, TrainCrewConnected = true, HandoverTalk = true, BrakeOn = brake, TrackCircuits = ["TH70_1RAT"]
        });
        string? Join(string id, CrewRole role) => w.Relay.JoinAsync(id, new CrewJoinRequest { Role = role, TrainNumber = train, AllowConductor = true }, "c-" + id, "").Result;

        w.Drive("old", train);
        foreach (var id in new[] { "guard", "guard2" }) { w.Relay.AddConductor(id, "c-" + id); Guard(id); }
        Join("old", CrewRole.Driver);
        Join("guard", CrewRole.Conductor);
        w.Relay.AnswerAsync("old", new ConductorAnswer { RequestId = w.Hub.Request!.RequestId, Accept = true }).Wait();
        need(Join("guard2", CrewRole.Conductor) != null, "前提: 交代する前は、2人目の車掌は乗れない");

        w.Turn();
        need(w.Desk.ViewOf("guard2") is { WatchTrain: train, Partner.Length: > 0 } && w.Desk.ViewOf("guard") is { WatchTrain: null, Partner.Length: > 0 }, "車掌どうしの交代が出ない");
        need(w.Desk.ViewOf("old") == null, "車掌の交代が運転士に出る");
        w.Desk.Press("guard", true);
        w.Desk.Press("guard2", true);
        w.Drive("old", train, 5, speed: 10);
        w.Turn();
        need(w.Relay.IsConductor("guard"), "走っている間に車掌の交代が成立した");
        w.Drive("old", train);
        need(w.Protection.Toggle("guard"), "前提: 車掌が発報できる");
        w.Turn();
        need(w.Relay.IsConductor("guard") && w.Desk.ViewOf("guard") is { Blocked.Length: > 0 }, "車掌が防護無線を発報したまま交代が成立した");
        w.Protection.Toggle("guard");
        w.Turn();
        need(!w.Relay.IsConductor("guard") && w.Relay.IsRider("guard") && w.Desk.ViewOf("guard") is { FollowTrain: train }, "前の車掌が追従しない");
        need(w.Players.IsJoined("old") && w.Relay.IsConductor("guard2"), "車掌の交代で、運転士か交代した車掌が外れた");

        // 交代した車掌は、前の車掌が抜けたら、申し込まずに乗れる
        need(Join("guard2", CrewRole.Conductor) != null, "前提: 前の車掌が抜けるまでは乗れない");
        Join("guard", CrewRole.Rider);
        need(Join("guard2", CrewRole.Conductor) == null && w.Relay.IsApprovedConductor("c-guard2", train), "交代した車掌が、運転士の許可済みになっていない");
        w.Relay.UpdateRider("guard", new ClientReport { TrainNumber = train, InGame = false });
        need(w.Relay.FollowEnded("guard", DateTime.UtcNow.AddSeconds(5)) is (CrewRole.Conductor, "c-guard"), "前の車掌が車掌に戻らない");

        // 前の車掌の許可は取り消される（交代した車掌が一瞬切れても、枠を取り返せない）
        w.Relay.AddConductor("guard", "c-guard");
        Join("guard2", CrewRole.StationStaff);
        need(Join("guard", CrewRole.Conductor) == null && !w.Relay.IsApprovedConductor("c-guard", train), "前の車掌の許可が残っている");
        w.Relay.RemoveConductor("guard");
        Join("guard", CrewRole.Rider);
        Join("guard2", CrewRole.Conductor);

        // 運転士が先に交代しても（停止位置が分からなくても）、続けて車掌が交代できる
        w.Relay.AddConductor("guard3", "c-guard3");
        Guard("guard3");
        w.Drive("new", train);
        w.Turn();
        w.Desk.Press("old", true);
        w.Desk.Press("new", true);
        w.Turn();
        need(!w.Players.IsJoined("old"), "前提: 運転士が交代した");
        Join("old", CrewRole.Rider);
        Join("new", CrewRole.Driver);
        w.Drive("new", train, null);
        w.Turn();
        need(w.Desk.ViewOf("guard2") is { Partner.Length: > 0 } && w.Desk.ViewOf("guard3") is { WatchTrain: train }, "運転士が先に交代すると、車掌が交代できない");
        need(w.Relay.IsApprovedConductor("c-guard2", train), "運転士が交代すると、交代した車掌の許可が切れる");
    }

    /// <summary>運転士と車掌が同じ駅で交代する。どの順序でも、交代した車掌は交代した運転士の許可済みになる。next は交代したあとの列番。</summary>
    private static void Crew(string root, Action<bool, string> need)
    {
        foreach (var next in new[] { "1284C", "1285C" })
        foreach (var order in new[] { "同時", "運転士が先", "車掌が先" })
        {
            if (next != "1284C" && order == "運転士が先") continue; // 折り返しで運転士が先に交代すると、車掌の組が切れる（今の制限）
            using var w = new World(root);
            const string train = "1284C";
            void Guard(string id, string number) => w.Relay.UpdateConductor(id, new ClientReport
            {
                TrainNumber = number, InGame = true, TrainCrewConnected = true, HandoverTalk = true, BrakeOn = true, TrackCircuits = ["TH70_1RAT"]
            });
            string? Join(string id, CrewRole role, string number) => w.Relay.JoinAsync(id, new CrewJoinRequest { Role = role, TrainNumber = number, AllowConductor = true }, "c-" + id, "").Result;
            void Press(params string[] ids) { foreach (var id in ids) w.Desk.Press(id, true); w.Turn(); }

            w.Drive("old", train);
            w.Relay.AddConductor("guard", "c-guard");
            Guard("guard", train);
            Join("old", CrewRole.Driver, train);
            Join("guard", CrewRole.Conductor, train);
            w.Relay.AnswerAsync("old", new ConductorAnswer { RequestId = w.Hub.Request!.RequestId, Accept = true }).Wait();
            w.Drive("new", next);
            w.Relay.AddConductor("guard2", "c-guard2");
            Guard("guard2", next);
            w.Turn();
            if (order == "同時") Press("old", "new", "guard", "guard2");
            else if (order == "運転士が先") { Press("old", "new"); w.Turn(); Press("guard", "guard2"); }
            else { Press("guard", "guard2"); Press("old", "new"); }
            var name = $"{next}・{order}";
            need(!w.Players.IsJoined("old") && !w.Relay.IsConductor("guard"), $"{name}: 運転士か車掌の交代が成立しない");
            need(w.Desk.ViewOf("guard")?.FollowTrain == (next == train ? train : ""), $"{name}: 前の車掌の追従先が違う");

            Join("old", CrewRole.Rider, train);
            Join("guard", CrewRole.Rider, train);
            Join("new", CrewRole.Driver, next);
            Join("guard2", CrewRole.Conductor, next);
            need(w.Relay.IsApprovedConductor("c-guard2", next), $"{name}: 交代した車掌が、交代した運転士の許可済みになっていない");
        }
    }

    /// <summary>折り返しで列番と向きが変わる交代。前の人は追従しない。</summary>
    private static void Turnback(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        w.Drive("old", "1282C");
        w.Turn();
        w.Drive("new", "1383C");
        w.Turn();
        w.Desk.Press("old", true);
        w.Desk.Press("new", true);
        w.Turn();
        need(w.Desk.ViewOf("old") is { FollowTrain: "" }, "折り返す列車に追従しようとする");
        w.Drive("new", "1383C");
        w.Turn();
        need(w.Players.Get("new") is { AppearReason: null } && w.Routes.GetOutput("new") != null && w.Routes.GetOutput("old") == null, "折り返した列車が始まらない");

        // フリー運転では交代しない
        w.Central.SetDiaMode(false);
        w.Turn();
        need(w.Desk.Press("new", true).Contains("いません"), "フリー運転で交代ボタンを押せる");
    }
}
