using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>防護無線の「確認」（警報音を小さくする）と、発報の識別子。サーバーは起動しない。</summary>
public static class ProtectionCheck
{
    public static int Run(string root)
    {
        var failed = new List<string>();
        void Need(bool ok, string what) { if (!ok) failed.Add(what); }

        Acknowledge(Need);
        Keys(root, Need);
        Conductors(root, Need);

        Console.WriteLine(failed.Count == 0 ? "防護無線の確認: 問題なし" : "防護無線の確認: " + string.Join(" / ", failed));
        return failed.Count == 0 ? 0 : 1;
    }

    private static void Acknowledge(Action<bool, string> need)
    {
        var ack = new ProtectionAcknowledge();
        ack.Update(true, ["a"]);
        need(ack is { Quiet: false, CanConfirm: true }, "受報したら、元の音量で確認できる");
        ack.Confirm();
        need(ack is { Quiet: true, CanConfirm: false }, "確認したら小さくなる");
        ack.Update(true, ["a", "b"]);
        need(!ack.Quiet, "別の発報を受けたら元の音量");
        ack.Confirm();
        ack.Update(true, ["b"]);
        need(ack.Quiet, "片方が解除されても小さいまま");
        ack.Update(false, null);
        ack.Update(true, ["b"]);
        need(!ack.Quiet, "受報が切れたら確認は忘れる");

        // 識別子を配らないサーバー
        ack.Update(false, null);
        ack.Update(true, null);
        need(ack.CanConfirm, "識別子がなくても確認できる");
        ack.Confirm();
        need(ack.Quiet, "識別子がなくても小さくなる");

        // data の 16bit だけを小さくする
        byte[] wav = [.. "RIFF"u8, 0, 0, 0, 0, .. "WAVE"u8, .. "data"u8, 4, 0, 0, 0, 0xE8, 0x03, 0x18, 0xFC];
        var quiet = ProtectionAcknowledge.ScaleWav(wav, ProtectionAcknowledge.QuietGain);
        need(BitConverter.ToInt16(quiet, 20) == 200 && BitConverter.ToInt16(quiet, 22) == -200 && BitConverter.ToInt16(wav, 20) == 1000, "警報音を2割にする");
    }

    private static void Keys(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var data = GameData.Load(dir);
        var clock = new GameClock();
        var players = new PlayerRegistry(data, new CentralControl(clock));
        var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
        var radio = new ProtectionRadio(data, players, new CrewRelay(null!, NullLogger<CrewRelay>.Instance), log);
        foreach (var (id, train) in new[] { ("a", "1001"), ("b", "1002") })
        {
            players.Add(id, ShareMode.Shared, "c-" + id);
            players.ApplyReport(id, new ClientReport { TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, TrackCircuits = ["TH70_1RAT"] });
        }

        Dictionary<string, List<string>> Now()
        {
            var keys = new Dictionary<string, List<string>>();
            radio.AddReceiverKeys(players.Snapshot(), keys);
            return keys;
        }

        need(Now().Count == 0, "発報がなければ識別子もない");
        need(radio.Toggle("a"), "前提: 発報できる");
        var first = Now();
        need(first.GetValueOrDefault("b") is [var key] && key != "1001" && key != "a", "受信する人に識別子が届く（列番・接続IDではない）");
        radio.Toggle("a");
        radio.Toggle("a");
        need(Now().GetValueOrDefault("b") is [var again] && again != first["b"][0], "発報し直したら別の識別子");
    }

    /// <summary>車掌の発報・受報。車掌は在線に数えないので、位置は車掌自身の報告から取る。</summary>
    private static void Conductors(string root, Action<bool, string> need)
    {
        var data = GameData.Load(Path.Combine(root, "Gokko.Server", "Data"));
        var clock = new GameClock();
        var players = new PlayerRegistry(data, new CentralControl(clock));
        var relay = new CrewRelay(null!, NullLogger<CrewRelay>.Instance);
        var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
        var radio = new ProtectionRadio(data, players, relay, log);

        // ゾーンごとの軌道回路（駅=偶数、駅間=奇数）。路線の端にかからないように、TH67 を 0 として数える
        var origin = data.Line.ZoneOfStation("TH67");
        var names = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(root, "Gokko.Server", "Data", "LineData.json")), "\"([^\"]+T)\"")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        string At(int zone) => names.First(c => data.Line.ZonesOf([c]) is [var z] && z == origin + zone);
        ClientReport Report(string train, int zone, bool inGame = true) =>
            new() { TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = inGame, TrackCircuits = [At(zone)] };
        void Drive(string id, string train, int zone)
        {
            if (!players.IsJoined(id)) players.Add(id, ShareMode.Shared, "c-" + id);
            players.ApplyReport(id, Report(train, zone));
        }
        void Guard(string id, string train, int zone, bool inGame = true)
        {
            if (!relay.IsConductor(id)) relay.AddConductor(id, "c-" + id);
            var r = Report(train, zone, inGame);
            relay.UpdateConductor(id, r, data.Line.ZonesOf(r.TrackCircuits));
        }
        // 配信と同じ組み立て（StateBroadcaster）
        List<PlayerInfo> All() => players.Snapshot().Concat(relay.Conductors().Where(c => !players.IsJoined(c.ConnectionId)).Select(ProtectionRadio.AsParticipant)).ToList();
        (HashSet<string> Receivers, HashSet<string> Senders) Now(DateTime? at = null) => radio.Evaluate(All(), at);
        // 受報するゾーンの端（0〜12 に1人ずつ置いて調べる）
        (int First, int Last) Range()
        {
            var probes = Enumerable.Range(0, 13).Select(z => new PlayerInfo
                { ConnectionId = $"z{z}", InGame = true, TrainCrewConnected = true, TrackCircuits = [At(z)], LastReportUtc = DateTime.UtcNow });
            var hit = radio.Evaluate(All().Concat(probes).ToList()).Receivers.Where(id => id[0] == 'z').Select(id => int.Parse(id[1..])).ToList();
            return (hit.Min(), hit.Max());
        }

        // 運転士のいない車掌: 発報・解除と、受信範囲（駅間の発報は前後2駅まで）
        Drive("near", "1001", 6);
        Drive("far", "1002", 9);
        need(!radio.Toggle("guard"), "参加していない人が発報できた");
        Guard("guard", "1003", 5);
        need(players.Get("guard") == null, "車掌が在線に入った");
        need(radio.Toggle("guard"), "運転士のいない車掌が発報できない");
        var now = Now();
        need(now.Senders.SetEquals(["guard"]) && now.Receivers.SetEquals(["guard", "near"]), "車掌の発報の受信範囲が違う");
        need(Range() == (2, 8), "駅間で発報した車掌の受信範囲が、前後2駅まででない");
        need(radio.Sources() is [{ Train: "1003列車" }] && radio.ManualView().Count == 1, "車掌の発報が司令の一覧に出ない");
        need(radio.Toggle("guard") && Now().Senders.Count == 0, "車掌が解除できない");

        // 境目をまたいでいるときは、進む向きの先頭側
        Guard("guard", "1003", 4);
        Guard("guard", "1003", 5);
        var both = Report("1003", 6);
        both.TrackCircuits = [At(5), At(6)];
        relay.UpdateConductor("guard", both, data.Line.ZonesOf(both.TrackCircuits));
        radio.Toggle("guard");
        need(Range() == (2, 10), "車掌の発報位置が、進む向きの先頭側でない");
        need(radio.Clear("guard", "司令用管理画面") && !radio.IsSending("guard"), "車掌の発報を強制解除できない");

        // 同じ列番の運転士とは別々に持つ
        Drive("driver", "1003", 5);
        Guard("guard", "1003", 5);
        need(radio.Toggle("guard") && Now().Senders.SetEquals(["guard"]) && Now().Receivers.Contains("driver"), "車掌の発報が自列車の運転士に届かない");
        radio.Toggle("driver");
        need(Now().Senders.SetEquals(["guard", "driver"]), "運転士の操作で車掌の発報が変わった");
        radio.Toggle("driver");
        need(Now().Senders.SetEquals(["guard"]), "運転士の解除で車掌の発報まで消えた");
        players.Remove("driver", leaveGhost: false);

        // 自動運転の車掌との切り替わり: 在線に入った直後（まだ報告が入っていない）も、抜けたあとも続く
        players.Add("guard", ShareMode.Shared, "c-guard");
        need(Now().Senders.SetEquals(["guard"]), "自動運転を始めると車掌の発報が消える");
        players.ApplyReport("guard", Report("1003", 5));
        need(Now().Receivers.Contains("guard"), "自動運転の車掌に受報が届かない");
        players.Remove("guard", leaveGhost: false);
        need(Now().Senders.SetEquals(["guard"]), "自動運転を終えると車掌の発報が消える");

        // 自動解除: 列番の変更・運転画面の外・報告の停止・切断
        Guard("guard", "1005", 5);
        need(Now().Senders.Count == 0, "列番を変えても車掌の発報が残る");
        radio.Toggle("guard");
        Guard("guard", "1005", 5, inGame: false);
        need(Now().Senders.Count == 0 && !radio.Toggle("guard"), "運転画面の外で車掌の発報が残る・発報できる");
        Guard("guard", "1005", 5);
        radio.Toggle("guard");
        need(Now(DateTime.UtcNow.AddSeconds(6)).Senders.Count == 0, "報告が止まっても車掌の発報が残る");
        radio.Toggle("guard");
        relay.RemoveConductor("guard");
        need(Now().Senders.Count == 0, "切断しても車掌の発報が残る");

        // 添乗は発報できない
        relay.AddRider("rider", "c-rider", passenger: false);
        relay.UpdateRider("rider", Report("1001", 6));
        need(!radio.Toggle("rider"), "添乗が発報できた");

        // 運転士の発報は、車掌にも届く
        Guard("guard", "1007", 7);
        need(radio.Toggle("near") && Now().Receivers.Contains("guard"), "運転士のいない車掌に受報が届かない");

        // 運転士と離れているときは、それぞれの位置で受ける（車掌だけが範囲にいる）
        Drive("apart", "1007", 12);
        var keys = new Dictionary<string, List<string>>();
        radio.AddReceiverKeys(All(), keys);
        need(Now().Receivers.SetEquals(["near", "far", "guard"]) && keys.ContainsKey("guard") && !keys.ContainsKey("apart"), "車掌の受報が、車掌自身の位置で決まっていない");
    }
}
