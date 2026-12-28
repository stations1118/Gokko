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
        var radio = new ProtectionRadio(data, players, log);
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
}
