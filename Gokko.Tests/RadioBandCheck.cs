using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 列車無線の共通の帯域は1つ: 共通通話・一斉通告は同時に1つだけ。個別通話は別に何本でもよい。
/// 自動の司令は、呼び出した順に1つずつ応答する（自動運転列車の報告も、人の呼出も同じ並び）。
/// サーバーは起動せず、列車無線（TrainRadio）だけを作って、自動運転列車（仮の参加者）と司令員を入れて確かめる。社員番号は試験用の 10271820。
///
/// 本番 2026-12-17: 特発で止まって司令員の応答を待っていた 3 本が、司令員の自動退勤で自動の司令に切り替わったとたん、3 本同時に報告して話が重なった。
/// </summary>
public static class RadioBandCheck
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"列車無線の共通の帯域: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Check(string root, Action<bool, string> need)
    {
        var temp = Directory.CreateTempSubdirectory("gokko-radio-");   // 乗務員の記録はリポジトリのものを使わない
        try
        {
            var data = GameData.Load(Path.Combine(root, "Gokko.Server", "Data"));
            var players = new PlayerRegistry(data, new CentralControl(new GameClock()));
            var relay = new CrewRelay(null!, NullLogger<CrewRelay>.Instance);
            var clock = new Clock();
            var radio = new TrainRadio(players, relay, new CrewRoster(temp.FullName), new RadioPhones(players, relay), clock);

            // ---- 司令員がいない: 自動の司令が、呼び出した順に1つずつ応答する ----
            radio.AutoAnswer = true;
            var (a, b, c) = (radio.AddVoiceTrain("2090"), radio.AddVoiceTrain("2087C"), radio.AddVoiceTrain("2060C"));
            foreach (var t in new[] { a, b, c }) need(radio.RequestCall(t).Ok, $"{t} が呼び出せる");
            need(radio.StartAutoCall(b) == null, "先に呼び出した列車がいれば、あとの列車には応答しない");
            need(radio.StartAutoCall(a) != null, "いちばん先に呼び出した列車に応答する");
            need(radio.PublicBusy, "自動の司令との通話は、共通の帯域を使う");
            need(radio.StartAutoCall(b) == null && radio.StartAutoCall(c) == null, "話し中のあいだは、ほかの列車に応答しない（同時に話さない）");
            need(radio.IsRequesting(b) && radio.IsRequesting(c), "待っている列車は、呼び出したまま並んでいる");

            clock.Now += TimeSpan.FromMinutes(3);
            need(radio.IsRequesting(b) && radio.IsRequesting(c), "自動の司令の順番を待つあいだは、2 分を過ぎても呼出が消えない（並びを保つ）");

            radio.EndCallOf(a);
            need(!radio.PublicBusy, "終話したら、共通の帯域が空く");
            need(radio.StartAutoCall(c) == null, "空いても、先に並んだ列車が先");
            need(radio.StartAutoCall(b) != null, "空いたら、次の列車に応答する");
            radio.EndCallOf(b);
            need(radio.StartAutoCall(c) != null, "最後の列車にも応答する");
            radio.EndCallOf(c);
            need(radio.StartAutoCall(a) != null, "呼び出していなくても、並んでいる人がいなければ応答する");
            radio.EndCallOf(a);

            // ---- 司令員（人）: 共通の帯域が話し中なら、共通では応答できない。個別ならよい ----
            radio.AutoAnswer = false;
            const string id = "10271820";
            radio.AddDispatcher("d1", id);
            radio.AddDispatcher("d2", id);
            foreach (var t in new[] { a, b }) need(radio.RequestCall(t).Ok, $"司令員がいるとき、{t} が呼び出せる");
            long RequestOf(string train) => radio.Views(fresh: true)["d1"].Requests.First(r => r.Label.StartsWith(train)).Id;

            need(radio.Answer("d1", RequestOf("2090"), false).Ok, "司令員1 が共通で応答できる");
            var busy = radio.Answer("d2", RequestOf("2087C"), false);
            need(!busy.Ok && busy.Message.Contains("共通の帯域は話し中"), $"ほかの共通通話があるときは、共通では応答できない（{busy.Message}）");
            need(radio.IsRequesting(b), "断られた呼出は残る");
            need(radio.Answer("d2", RequestOf("2087C"), true).Ok, "個別でなら応答できる（個別通話は別の帯域）");

            var cast = radio.StartBroadcast("d1");
            need(!cast.Ok, $"通話中の司令員は一斉通告できない（{cast.Message}）");
            radio.AddDispatcher("d3", id);
            need(!radio.StartBroadcast("d3").Ok, "共通通話があるときは、一斉通告を始められない");
            radio.AddVoiceTrain("2075");
            need(!radio.CallTrain("d3", TrainRadio.VoicePrefix + "2075").Ok, "共通通話があるときは、自動運転列車を呼び出せない（呼べば共通通話になるため）");

            var privateCall = radio.CallIdOf(b)!.Value;
            need(!radio.ChangeMode("d2", privateCall, false).Ok, "共通通話があるときは、個別通話を共通に戻せない");
            radio.EndCallOf(a);
            need(radio.ChangeMode("d2", privateCall, false).Ok, "共通の帯域が空けば、共通に戻せる");
            radio.EndCallOf(b);
            need(radio.StartBroadcast("d3").Ok, "空いていれば一斉通告できる");
            need(radio.StartAutoCall(c) == null, "一斉通告のあいだは、自動の司令も応答しない");

            // ---- 応答の番号（応答のチャイム）と、司令員が見られる通話の文字 ----
            radio.EndCallOf("d3");
            players.Add("p1", default);
            need(radio.RequestCall(c).Ok, "呼び出せる");
            var request = RequestOf("2060C");
            need(radio.Answer("d1", request, true).Ok, "司令員1 が個別で応答できる");
            TrainRadioCall Seen(string viewer) => radio.Views(fresh: true)[viewer].Audible.FirstOrDefault(x => x.Dispatcher.Id == "d1")!;
            need(Seen("d1").AnsweredId == 0, "個別で応答した通話には、番号を入れない（応答のチャイムを鳴らさない）");
            radio.ChangeMode("d1", radio.CallIdOf("d1")!.Value, false);
            need(Seen("d1").AnsweredId == 0, "個別で始めた通話を共通に切り替えても、番号は入らない");
            radio.ChangeMode("d1", radio.CallIdOf("d1")!.Value, true);
            need(radio.PostText("d1", "テスト"), "通話に文字を出せる");
            need(Seen("d2").Texts.Any(t => t.Text == "テスト"), "ほかの司令員は、個別通話の文字も見られる");
            need(Seen("p1") == null, "司令員でない人には、ほかの人の個別通話は配らない");
            radio.EndCallOf("d1");
            need(radio.RequestCall(c).Ok, "もう一度呼び出せる");
            request = RequestOf("2060C");
            need(radio.Answer("d1", request, false).Ok, "司令員1 が共通で応答できる");
            need(Seen("d1").AnsweredId == request, "共通で応答した通話には、呼出の番号が入る");
            radio.ChangeMode("d1", radio.CallIdOf("d1")!.Value, true);
            need(Seen("d1").AnsweredId == request, "共通・個別を切り替えても、呼出の番号は変わらない");
            radio.EndCallOf("d1");
            need(radio.CallTrain("d1", c).Ok, "司令員から呼び出せる");
            var auto = Seen("d1").AnsweredId;
            need(auto > 0 && auto != request, "自動運転列車を呼び出してすぐ始まる通話にも、応答の番号が入る");
            radio.EndCallOf("d1");
            need(radio.CallTrain("d1", "p1").Ok, "司令員から乗務員を個別に呼び出せる");
            var offer = radio.Views(fresh: true)["p1"].Incoming!.Id;
            need(radio.AcceptOffer("p1", offer).Ok, "乗務員が個別呼出に応答できる");
            need(Seen("d1").AnsweredId == 0, "個別呼出への応答には、番号を入れない");
            radio.EndCallOf("d1");
            radio.AutoAnswer = true;
            need(radio.RequestCall("p1").Ok && radio.StartAutoCall("p1") != null, "自動の司令が応答する");
            need(radio.Views(fresh: true)["p1"].MyCall!.AnsweredId > 0, "自動の司令の応答にも、呼出の番号が入る");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }
}
