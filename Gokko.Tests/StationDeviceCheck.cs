using System.Text.RegularExpressions;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>駅の非常停止ボタン（範囲・復帰・権限）と、駅係員のトランシーバー（同時に送れるのは1人）。サーバーは起動しない。</summary>
public static class StationDeviceCheck
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public static int Run(string root)
    {
        var failed = new List<string>();
        void Need(bool ok, string what) { if (!ok) failed.Add(what); }

        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-station-");
        try
        {
            var data = GameData.Load(dir);
            var clock = new GameClock();
            var central = new CentralControl(clock);
            var players = new PlayerRegistry(data, central);
            // 停目の表（ホームの番線）は、サーバーの起動と同じ作り方で
            var rail = RailData.Load(dir, data.Line);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            var crew = new CrewRoster(temp.FullName);
            var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), crew, new EventStops());
            var relay = new CrewRelay(null!, NullLogger<CrewRelay>.Instance);
            var trainRadio = new TrainRadio(players, relay, crew, new RadioPhones(players, relay), TimeProvider.System);
            var markers = StopMarkers.Load(dir, rail.BaseDia.Values.SelectMany(d => d.Stops).Select(s => s.Name));
            var ai = new AiTrains(dir, rail, players, clock, routes, central, log, crew, new DutyRosters(dir, rail), relay,
                new ProtectionRadio(data, players, relay, log), new DispatcherProtection(data, trainRadio, log), markers);
            var platforms = StationPlatforms.Load(dir, StopTargets.Build(ai, markers, rail));
            var staffs = new StationStaffs(players, platforms, NullLogger<StationStaffs>.Instance);

            foreach (var s in platforms.Stations)
                Need(data.Line.ZoneOfStation(data.Line.StationIdByName(s.Name) ?? "") >= 0, $"{s.Name}の駅番号が分かる");

            Emergency(dir, data, players, platforms, staffs, log, Need);
            Transceiver(data, players, staffs, central, temp.FullName, Need);
            StaffList(players, platforms, Need);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }

        Console.WriteLine(failed.Count == 0 ? "非常停止ボタンとトランシーバー: 合格" : "非常停止ボタンとトランシーバー: 不合格 " + string.Join(" / ", failed));
        return failed.Count == 0 ? 0 : 1;
    }

    /// <summary>出勤簿の駅係員の一覧: 同じ人のまとめ・駅とホームの順・ホーム未選択は最後・退出で消える。</summary>
    private static void StaffList(PlayerRegistry players, StationPlatforms platforms, Action<bool, string> need)
    {
        var staffs = new StationStaffs(players, platforms, NullLogger<StationStaffs>.Instance);
        var first = platforms.Stations[0].Platforms[0];
        var later = platforms.Stations[1].Platforms[0];
        void Join(string id, string crewId, string platform = "")
        {
            staffs.Add(id, crewId);
            staffs.SetPlatform(id, platform);
            Thread.Sleep(20); // 参加した時刻に差を付ける
        }
        string List() => string.Join(" ", staffs.List().Select(s => $"{s.CrewId}:{s.Station}/{s.Platform}"));
        string At(string crewId, StationPlatforms.Platform p) => $"{crewId}:{p.Station}/{p.Name}";

        Join("none", "9");
        Join("b", "2", later.Id);
        Join("a1", "1");
        Join("c", "3", first.Id);
        Join("a2", "1", first.Id); // 同じ人の2つ目の接続（ホームを選んでいる）
        Join("x", "");
        Join("y", "");
        // 同じホームは時刻順（1 は1つ目の接続の時刻なので、3 より先）
        var expected = string.Join(" ", At("1", first), At("3", first), At("2", later), "9:/", ":/", ":/");
        need(List() == expected, $"駅係員の一覧: {List()}（{expected} のはず）");

        foreach (var id in new[] { "a2", "b", "c", "x", "y", "none" }) staffs.Remove(id);
        need(List() == "1:/", $"退出したあとの駅係員の一覧: {List()}");
        staffs.Remove("a1");
        need(staffs.List().Count == 0, "全員が退出しても駅係員の一覧に残る");
    }

    private static void Emergency(string dir, GameData data, PlayerRegistry players, StationPlatforms platforms, StationStaffs staffs, IncidentManager log, Action<bool, string> need)
    {
        var alarm = new StationEmergency(data, staffs, log);
        var zone = data.Line.ZoneOfStation(data.Line.StationIdByName("駒野")!);
        var circuits = Regex.Matches(File.ReadAllText(Path.Combine(dir, "TrackCircuits.json")), "\"name\"\\s*:\\s*\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        string At(int z) => circuits.First(c => data.Line.ZonesOf([c]) is [var one] && one == z);
        foreach (var z in new[] { zone - 2, zone - 1, zone, zone + 1, zone + 2 })
        {
            var id = "train" + z;
            players.Add(id, ShareMode.Shared, "c-" + id);
            players.ApplyReport(id, new ClientReport { TrainNumber = "10" + z, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, TrackCircuits = [At(z)] });
        }

        staffs.Add("a", "1");
        staffs.Add("b", "2");
        staffs.Add("other", "3");
        need(!alarm.Press("a").Ok, "担当ホームがなければ押せない");

        // 司令が動作させた発報は、押した駅係員が抜けても残る
        need(!alarm.Activate("どこでもない").Ok && alarm.Activate("駒野").Ok && !alarm.Activate("駒野").Ok, "司令は駅を指定して1つだけ動作させられる");
        staffs.SetPlatform("a", "駒野 1/2番線");
        alarm.Press("a");
        alarm.Remove("a");
        need(alarm.Sources() is [{ Station: "駒野", Position: "非常停止ボタン" }], "司令が動作させた発報は、駅係員が抜けても残る");
        need(alarm.Release("dispatcher", "駒野", true).Ok, "司令が復帰できる");
        staffs.SetPlatform("a", "");
        staffs.SetPlatform("a", "駒野 1/2番線");
        staffs.SetPlatform("b", "駒野 3番線");
        staffs.SetPlatform("other", "館浜 5番のりば");
        need(alarm.Press("a").Ok, "押せる");

        var hit = alarm.ReceiverKeys(players.Snapshot()).Keys.ToHashSet();
        need(hit.SetEquals([$"train{zone - 1}", $"train{zone}", $"train{zone + 1}"]), $"担当駅と両隣の駅間だけに届く（{string.Join(" ", hit)}）");
        need(alarm.ViewFor("b").Count == 1 && alarm.ViewFor("other").Count == 0, "同じ駅の駅係員にだけ出る");
        need(alarm.Sources() is [{ Station: "駒野" }], "司令機の一覧に出る");

        // 警報音は、ホームにかかっている列車だけ
        var (platformDir, platformStation, platformTrack) = platforms.All.First(p => p.Station == "駒野").Keys.First();
        players.ApplyReport($"train{zone}", new ClientReport
        {
            TrainNumber = "10" + zone, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, TrackCircuits = [At(zone)],
            PlatformStation = platformStation, PlatformDir = platformDir, PlatformTrack = platformTrack
        });
        Thread.Sleep(300); // ホームにいる列車の表は 0.25 秒ごとに作り直す
        var sound = alarm.SoundKeys(alarm.ReceiverKeys(players.Snapshot()), []);
        need(sound.Keys.SequenceEqual([$"train{zone}"]), $"警報音はホームにかかっている列車だけ（{string.Join(" ", sound.Keys)}）");

        // 在線に数えない車掌: 自分の報告の位置で、運転士と同じ範囲
        var relay = new CrewRelay(null!, NullLogger<CrewRelay>.Instance);
        bool Sounds(Action<ClientReport> set)
        {
            var report = new ClientReport
            {
                TrainNumber = "9999", TrainCrewConnected = true, InGame = true, TrackCircuits = [At(zone)],
                PlatformStation = platformStation, PlatformDir = platformDir, PlatformTrack = platformTrack, CarModels = ["", "", "", ""]
            };
            set(report);
            relay.AddConductor("guard", "c-guard");
            relay.UpdateConductor("guard", report);
            var guards = relay.Conductors().Select(ProtectionRadio.AsParticipant).ToList();
            var received = alarm.ReceiverKeys(players.Snapshot().Concat(guards).ToList());
            need(received.ContainsKey("guard"), "車掌が非常停止の警報を受ける");
            var keys = alarm.SoundKeys(received, guards);
            need(keys.ContainsKey($"train{zone}"), "車掌がいても、運転士の警報音は変わらない");
            return keys.ContainsKey("guard");
        }
        need(Sounds(_ => { }), "ホームにかかっている車掌に、非常停止の警報音が鳴る");
        need(Sounds(r => r.PlatformRemaining = 130) && !Sounds(r => r.PlatformRemaining = 131), "車掌の手前の範囲は運転士と同じ");
        need(Sounds(r => r.PlatformRemaining = -100) && !Sounds(r => r.PlatformRemaining = -101), "車掌の先の範囲は、4両の最後尾が抜けるまで");
        need(!Sounds(r => r.PlatformStation = "館浜"), "ほかの駅のホームにいる車掌には鳴らない");
        need(!Sounds(r => (r.PlatformStation, r.CarModels) = ("", [])), "ホームの位置を送らない古いクライアントは、通常の警報のまま");
        need(staffs.TrainsNear("a").All(t => t.Train != "9999") && !staffs.DriversOnPlatforms("駒野").Contains("guard"), "車掌が、駅係員の在線と放送の範囲に入った");

        staffs.SetPlatform("a", "館浜 5番のりば");
        need(alarm.ViewFor("a").Count == 1 && alarm.ReceiverKeys(players.Snapshot()).Count == 3, "押した人がホームを変えても残る");
        need(!alarm.Release("other", "駒野", false).Ok, "ほかの駅の駅係員は復帰できない");
        need(!alarm.Release("stranger", "駒野", false).Ok, "駅係員でも司令員でもない人は復帰できない");
        need(alarm.Release("a", "駒野", false).Ok, "押した本人は復帰できる");
        alarm.Press("b");
        staffs.SetPlatform("a", "駒野 1/2番線");
        need(alarm.Release("a", "駒野", false).Ok, "同じ駅の駅係員は復帰できる");
        alarm.Press("b");
        need(alarm.Release("dispatcher", "駒野", true).Ok, "司令員は復帰できる");
        alarm.Press("b");
        alarm.Remove("a");
        need(alarm.Sources().Count == 1, "押していない人が抜けても残る");
        alarm.Press("other");
        alarm.Remove("b");
        need(alarm.Sources().Count == 1, "ほかの駅の発報は残る");
        staffs.SetPlatform("a", "駒野 1/2番線");
        alarm.Press("a");
        alarm.Press("b");
        alarm.Remove("b");
        need(alarm.Sources().Any(s => s.Station == "駒野"), "2人が押した発報は、片方が抜けても残る");
        alarm.Remove("a");
        need(alarm.Sources().All(s => s.Station != "駒野"), "押した人が全員抜けたら解除");
    }

    private static void Transceiver(GameData data, PlayerRegistry players, StationStaffs staffs, CentralControl central, string temp, Action<bool, string> need)
    {
        var clock = new Clock();
        var radio = new StationTransceiver(staffs, clock);
        var onboard = new OnboardAudio(players, new CrewRelay(new CarMonitorsCheck.FakeHub(), NullLogger<CrewRelay>.Instance), new CrewRoster(temp), staffs, central,
            null!, NullLogger<OnboardAudio>.Instance, radio);
        foreach (var id in new[] { "x", "y", "z" }) staffs.Add(id, id);
        List<string> Heard(string from, OnboardChannel channel = OnboardChannel.Transceiver) =>
            onboard.Route(from, new OnboardPacket { Channel = channel, Opus = [1] }).Crew.ToList();

        need(!radio.SetChannel("x", 0).Ok && !radio.SetChannel("x", 77).Ok && !radio.SetChannel("train", 76).Ok, "チャンネルは 1〜76、駅係員だけ");
        radio.SetChannel("x", 76);
        radio.SetChannel("y", 76);
        radio.SetChannel("z", 75);
        need(Heard("x").Count == 0, "送信ボタンを押していない声は流さない");
        need(radio.Key("x", true).Ok, "空いていれば送れる");
        need(!radio.Key("y", true).Ok && radio.StateOf("y").Busy, "同じチャンネルは1人だけ");
        need(Heard("y").Count == 0, "取れなかった人の声は流さない");
        need(Heard("x") is ["y"], "同じチャンネルの駅係員だけに届く");
        need(radio.Key("z", true).Ok, "ほかのチャンネルは別に送れる");
        radio.Key("x", false);
        need(radio.Key("y", true).Ok, "離したら次の人が送れる");
        clock.Now += TimeSpan.FromSeconds(3);
        need(radio.Voice("y"), "声が途切れても、押したままなら続ける");
        clock.Now += TimeSpan.FromSeconds(3);
        need(radio.Key("x", true).Ok && !radio.Voice("y"), "声が届かない間に、ほかの人が送れる");
        radio.SetChannel("x", 75);
        need(radio.Key("y", true).Ok, "チャンネルを変えたら前のチャンネルは空く");
        radio.Remove("y");
        radio.SetChannel("x", 76);
        need(radio.Key("x", true).Ok, "抜けた人のチャンネルは空く");

        // 放送とトランシーバーは同時に送らない
        staffs.SetPlatform("x", "駒野 1/2番線");
        staffs.SetPlatform("y", "駒野 1/2番線");
        staffs.SetBroadcast("x", true);
        need(Heard("x", OnboardChannel.Station).Count == 0 && onboard.Route("x", new OnboardPacket { Channel = OnboardChannel.Station, Opus = [1] }).Near.Count == 0,
            "送信中は放送の声を流さない");
        radio.Key("x", false);
        need(onboard.Route("x", new OnboardPacket { Channel = OnboardChannel.Station, Opus = [1] }).Near.Contains("y"), "離したら放送が流れる");

        // ブラウザのトランシーバー（信号扱い・スマホ）。社員番号 x は、PC の駅係員 x と同じ人
        radio.JoinWeb("panel", "signal");
        radio.JoinWeb("phone", "x");
        radio.SetChannel("y", 76); // 上で抜けた y を戻す
        need(radio.SetChannel("panel", 76).Ok && radio.SetChannel("phone", 76).Ok, "ブラウザで電源を入れた人もチャンネルを選べる");
        need(Heard("panel").Count == 0 && radio.Key("panel", true).Ok, "ブラウザからも送信ボタンで取る");
        need(Heard("panel").Order().SequenceEqual(["phone", "y"]), "ブラウザで入れている人は、PC には鳴らさない");
        radio.Key("panel", false);
        radio.Key("phone", true);
        need(Heard("phone").Order().SequenceEqual(["panel", "y"]), "同じ社員番号の PC には届けない");
        need(onboard.Route("x", new OnboardPacket { Channel = OnboardChannel.Station, Opus = [1] }).Count == 0, "スマホのトランシーバーで送信中は、放送の声を流さない");
        radio.Remove("phone");
        need(radio.Key("panel", true).Ok && Heard("panel").Order().SequenceEqual(["x", "y"]), "スマホを切ったら PC に戻る");
    }
}
