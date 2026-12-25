using System.Text;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Hubs;
using Gokko.Server.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 号車ごとの空調と行先表示（CarMonitors）。サーバーは起動せず、参加者の報告・時刻・1秒ごとの処理を自分で進める（数秒）。--data で見る。
///  ・操作できるのは、在線を共有して運転画面にいる運転士と、運転士が許可した車掌だけ
///  ・列番が変わったら行先表示をダイヤの値に入れ直す。同じ列番の間は、操作した値のまま
///  ・ゲームの車両の並びから、1号車の向きを決める
///  ・壊れた JSON は .bad に残して初めから始める。前の版が書いた JSON はそのまま読む
///  ・日が変わったら、編成番号のない列車の設定だけを捨てる
///  ・気候設定（気温の決め方・天候）は保存される。都道府県の気温が取れないときは自動の気温にする
///  ・操作の回数は接続ごとに上限がある。操作は間隔を置いてまとめて保存し、サーバーを止めるときは必ず保存する
/// </summary>
public static class CarMonitorsCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        foreach (var check in new Action<string, Action<bool, string>>[] { Operators, Display, Direction, BrokenJson, NewDay, Limit, Saving, TempStep, Climate, PrefectureData })
        {
            try { check(dir, Need); }
            catch (Exception e) { bad.Add($"{check.Method.Name}: {e}"); }
        }
        Console.WriteLine($"号車ごとの空調と行先表示: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    /// <summary>気候設定: 決め方の切り替え、範囲外を断る、読み直しても残る。</summary>
    private static void Climate(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        w.Clock.Set(new TimeSpan(14, 0, 0), false);
        var auto = w.Monitors.OutsideNow();
        need(w.Monitors.Climate() is { Mode: CarMonitors.ModeAuto, Weather: null }, "初めの気候設定が自動でない");
        need(w.Monitors.SetOutside("manual", -2.04, null) == "" && w.Monitors.OutsideNow() == -2, "手動の気温にならない");
        foreach (var t in new double?[] { null, double.NaN, -30.1, 45.1 }) need(w.Monitors.SetOutside("manual", t, null) != "", $"手動の気温 {t} を受け付けた");
        need(w.Monitors.SetOutside("prefecture", null, "東京") != "" && w.Monitors.SetOutside(null, 1, null) != "" && w.Monitors.OutsideNow() == -2, "おかしい設定を受け付けた");
        need(w.Monitors.SetWeather("雪") == "" && w.Monitors.SetWeather("霧") != "", "天候の選択がおかしい");
        need(w.Reload().Climate() is { Mode: CarMonitors.ModeManual, Temp: -2, Weather: "雪" }, "気候設定が保存されていない");

        need(w.Monitors.SetOutside("prefecture", null, "東京都") == "" && w.Monitors.PrefectureNow() == null && w.Monitors.OutsideNow() == auto, "気温が取れていないとき、自動の気温にならない");
        var web = new FakeWeb(OpenMeteo(12));
        var temps = new PrefectureTemps(NullLogger<PrefectureTemps>.Instance, web, w.Time);
        temps.RefreshAsync().Wait();
        var m = w.Reload(temps);
        need(m.PrefectureNow() == ("東京都", 26.0) && m.OutsideNow() == 26, $"東京都の14時の気温が 26 でない: {m.OutsideNow()}"); // 13番目の地点（12）＋14時
        need(m.SetOutside("auto", 5, "東京都") == "" && m.OutsideNow() == auto && m.SetWeather("") == "" && m.Climate() == (CarMonitors.ModeAuto, null, null, null), "自動に戻らない");
    }

    /// <summary>都道府県の気温: 間をつなぐ、おかしい答えを使わない、取り直す間隔。</summary>
    private static void PrefectureData(string dir, Action<bool, string> need)
    {
        need(PrefectureTemps.Places.Count == 47 && PrefectureTemps.Places.Select(p => (p.Lat, p.Lon)).Distinct().Count() == 47 && PrefectureTemps.Places.Select(p => p.Name).Distinct().Count() == 47, "都道府県が47でない");
        // 並びは北から南（隣り合う地点は離れすぎない）。同じ名前の別の土地の座標が入るのを捕まえる
        foreach (var (a, b) in PrefectureTemps.Places.Zip(PrefectureTemps.Places.Skip(1)))
            need(b.Name == "沖縄県" || Math.Abs(a.Lat - b.Lat) < 3.5 && Math.Abs(a.Lon - b.Lon) < 3.5, $"{a.Name} と {b.Name} の座標が離れすぎている");

        var time = new FakeTime();
        var web = new FakeWeb(OpenMeteo(0));
        var temps = new PrefectureTemps(NullLogger<PrefectureTemps>.Instance, web, time);
        need(temps.At("北海道", default) == null, "取る前に気温がある");
        temps.RefreshAsync().Wait();
        temps.RefreshAsync().Wait();
        need(web.Count == 1, $"1時間たつ前に取り直した（{web.Count}回）");
        need(temps.At("北海道", new TimeSpan(9, 30, 0)) == 9.5 && temps.At("北海道", new TimeSpan(23, 30, 0)) == 11.5 && temps.At("北海道", new TimeSpan(25, 0, 0)) == 1, "時刻の間の気温がおかしい");

        foreach (var broken in new[] { "", "{}", "[]", OpenMeteo(0).Replace("23", "null"), OpenMeteo(0).Replace("23", "999") })
        {
            time.Advance(PrefectureTemps.Interval);
            web.Body = broken;
            temps.RefreshAsync().Wait();
            need(temps.At("北海道", new TimeSpan(9, 0, 0)) == 9, "おかしい答えで、前の気温が消えた");
        }
        var count = web.Count;
        temps.RefreshAsync().Wait();
        need(web.Count == count, "失敗のすぐあとに取り直した");
        time.Advance(PrefectureTemps.Retry);
        temps.RefreshAsync().Wait();
        need(web.Count == count + 1, "失敗から1分たっても取り直さない");

        // 1地点だけ欠けた答え: その地点は前の値、ほかは新しい値
        time.Advance(PrefectureTemps.Interval);
        web.Body = OpenMeteo(12);
        web.Body = web.Body.Remove(web.Body.IndexOf("23", StringComparison.Ordinal), 2).Insert(web.Body.IndexOf("23", StringComparison.Ordinal), "null");
        temps.RefreshAsync().Wait();
        need(temps.At("北海道", new TimeSpan(23, 0, 0)) == 23 && temps.At("東京都", default) == 12, "1地点だけ欠けた答えの扱いがおかしい");

        // つながらない間は前の値を使い、1日たったらやめる。つながれば戻る
        web.Down = true;
        time.Advance(PrefectureTemps.Keep - TimeSpan.FromMinutes(1));
        temps.RefreshAsync().Wait();
        need(temps.At("東京都", default) == 12, "つながらないとき、1日たつ前に気温が消えた");
        time.Advance(TimeSpan.FromMinutes(2));
        temps.RefreshAsync().Wait();
        need(temps.At("東京都", default) == null, "1日より古い気温を使っている");
        web.Down = false;
        time.Advance(PrefectureTemps.Retry);
        temps.RefreshAsync().Wait();
        need(temps.At("東京都", default) == 12, "つながったあと、気温が戻らない");
    }

    /// <summary>47地点の答え。どの地点も、h時の気温が h（add 番目の地点だけ h＋add）。</summary>
    private static string OpenMeteo(int add) => "[" + string.Join(",", Enumerable.Range(0, 47).Select(i =>
        "{\"hourly\":{\"temperature_2m\":[" + string.Join(",", Enumerable.Range(0, 24).Select(h => i == add ? h + add : h)) + "]}}")) + "]";

    private sealed class FakeWeb(string body) : HttpMessageHandler
    {
        public string Body = body;
        public int Count;
        public bool Down;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            if (Down) throw new HttpRequestException("つながらない");
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(Body) });
        }
    }

    private static readonly AcCommand Off = new() { Action = AcAction.Mode, Mode = AcMode.Off };

    private static void Operators(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        var train = w.Train.Number;
        var toHakama = new DisplayCommand { Dest = "館浜" };
        bool Can(string id) => w.Monitors.SetAc(id, Off) == "" && w.Monitors.SetDisplay(id, toHakama) == "";
        // 断った理由も見る（回数の上限などで断ったものを、合格にしない）
        bool Refused(string reason) => reason is "乗務中の運転士・車掌だけが操作できます" or "列車に乗っていません";
        bool Cannot(string id) => Refused(w.Monitors.SetAc(id, Off)) && Refused(w.Monitors.SetDisplay(id, toHakama));

        w.Drive("driver", train, crewId: "1");
        w.Monitors.Tick();
        need(Can("driver"), "乗務中の運転士が操作できない");

        w.Players.Add("alone", ShareMode.CrossingOnly);
        w.Report("alone", train);
        need(Cannot("alone"), "在線を共有していない運転士が操作できる");
        w.Players.Add("menu", ShareMode.Shared);
        w.Report("menu", train, inGame: false);
        need(Cannot("menu"), "運転画面にいない運転士が操作できる");
        need(Cannot("nobody"), "参加していない接続が操作できる");

        // 車掌: 申し込み → 許可 → 運転士が抜ける
        w.Relay.AddConductor("conductor", "2");
        w.Relay.UpdateConductor("conductor", new ClientReport { TrainNumber = train });
        need(Cannot("conductor"), "乗務の中継に入っていない車掌が操作できる");
        w.Join("crew-c", CrewRole.Conductor, train, "2");
        need(Cannot("conductor"), "運転士を待っている車掌が操作できる");
        w.Join("crew-d", CrewRole.Driver, train, "1");
        need(w.Hub.Request != null && Cannot("conductor"), "許可を待っている車掌が操作できる");
        w.Relay.AnswerAsync("crew-d", new ConductorAnswer { RequestId = w.Hub.Request?.RequestId ?? "", Accept = true }).Wait();
        need(Can("conductor"), "許可された車掌が操作できない");
        w.Relay.UpdateConductor("conductor", new ClientReport { TrainNumber = w.Other.Number });
        need(Cannot("conductor"), "許可された列番と違う列番で、車掌が操作できる");
        w.Relay.UpdateConductor("conductor", new ClientReport { TrainNumber = train });
        w.Relay.LeaveAsync("crew-d").Wait();
        need(Cannot("conductor"), "運転士が中継から抜けたあと、車掌が操作できる");

        // 断られた車掌
        w.Relay.AddConductor("declined", "5");
        w.Relay.UpdateConductor("declined", new ClientReport { TrainNumber = train });
        w.Join("crew-c", CrewRole.Conductor, "", "2");
        w.Join("crew-d", CrewRole.Driver, train, "1");
        w.Join("crew-e", CrewRole.Conductor, train, "5");
        w.Relay.AnswerAsync("crew-d", new ConductorAnswer { RequestId = w.Hub.Request?.RequestId ?? "", Accept = false }).Wait();
        need(w.Hub.Request?.CrewId == "5" && Cannot("declined"), "断られた車掌が操作できる");

        // 表記だけが違う列番（全角）で、自分が運転士と車掌になって許可しても、本物の列車は操作できない
        var wide = string.Concat(train.Select(ch => ch is > ' ' and <= '~' ? (char)(ch + 0xFEE0) : ch));
        w.Join("fake-d", CrewRole.Driver, wide, "6");
        w.Join("fake-c", CrewRole.Conductor, wide, "6");
        w.Relay.AnswerAsync("fake-d", new ConductorAnswer { RequestId = w.Hub.Request?.RequestId ?? "", Accept = true }).Wait();
        w.Relay.AddConductor("fake", "6");
        w.Relay.UpdateConductor("fake", new ClientReport { TrainNumber = wide });
        need(w.Relay.IsApprovedConductor("6", wide) && Cannot("fake"), "表記だけが違う列番で自分に許可した車掌が操作できる");

        // 自動運転の車掌（同じ列番に運転士がいない）は、中継の許可がなくても運転士と同じ
        w.Players.Remove("driver", leaveGhost: false);
        w.Relay.AddConductor("auto", "3");
        w.Relay.UpdateConductor("auto", new ClientReport { TrainNumber = train });
        w.Drive("auto", train);
        need(Can("auto"), "自動運転の車掌が操作できない");

        w.Relay.AddRider("rider", "4", passenger: false);
        w.Relay.UpdateRider("rider", new ClientReport { TrainNumber = train });
        need(Cannot("rider"), "添乗が操作できる");
    }

    private static void Display(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        w.Assign();
        foreach (var numbered in new[] { true, false })
        {
            if (!numbered) w.Cars.SetManual(w.Train.Unyo, "");
            var name = numbered ? "編成番号のある列車" : "編成番号のない列車";
            w.Drive("driver", w.Train.Number);
            w.Monitors.Tick();
            var view = w.View(w.Train);
            need(view.Cars.All(c => c.Set != null == numbered), $"前提: {name}になっていない");
            need(view.Type == w.Train.Type && view.Dest == Dest(w.Train), $"{name}: 初めの行先表示がダイヤの値でない（{view.Type} {view.Dest}）");
            var set = new DisplayCommand { Type = "試運転", Dest = "三番街" };
            need(w.Monitors.SetDisplay("driver", set) == "", $"{name}: 行先表示を変えられない");
            w.Monitors.Tick();
            view = w.View(w.Train);
            need(view.Type == "試運転" && view.Dest == "三番街", $"{name}: 同じ列番なのに、操作した行先表示が消えた");

            w.Drive("driver", w.Other.Number);
            w.Monitors.Tick();
            view = w.View(w.Other);
            need(view.Type == w.Other.Type && view.Dest == Dest(w.Other), $"{name}: 列番が変わっても、行先表示がダイヤの値に戻らない（{view.Type} {view.Dest}）");
        }
    }

    private static void Direction(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        w.Assign();
        float[] loads = [10, 20, 30, 40, 50, 60];
        foreach (var reversed in new[] { false, true })
        {
            w.Drive("driver", w.Train.Number, reversed ? World.Models.Reverse().ToArray() : World.Models, loads);
            w.Monitors.Tick();
            var view = w.View(w.Train);
            need(view.Reversed == reversed, $"形式の並びが{(reversed ? "逆" : "そのまま")}なのに、Reversed が {view.Reversed}");
            need(view.Cars.Select(c => c.Set).SequenceEqual(["試1F", "試1F", "試2F", "試2F", "試2F", "試2F"]), "1号車からの編成番号の並びが違う");
            need(view.Cars[0].Load == (reversed ? 60 : 10) && view.Cars[5].Load == (reversed ? 10 : 60), $"乗車率が号車に合っていない（Reversed {reversed}）");
        }

        // 1号車だけの操作は、向きによらず編成の1両目に入る
        w.Monitors.SetAc("driver", new AcCommand { Cars = [1], Action = AcAction.Mode, Mode = AcMode.CoolForce });
        need(w.View(w.Train).Cars.Select(c => c.Mode == AcMode.CoolForce).SequenceEqual([true, false, false, false, false, false]), "1号車だけの操作が、ほかの号車に入った");
        need(w.Monitors.Data.Sets["試1F/1"].Mode == AcMode.CoolForce, "1号車の設定が、編成の1両目に入っていない");

        // 形式の並びで決められないとき（全部同じ形式）は、列番の奇数・偶数で決める
        foreach (var d in new[] { w.Down, w.Up })
        {
            w.Drive("driver", d.Number, Enumerable.Repeat("4300", 4).ToArray());
            w.Monitors.Tick();
            need(w.View(d).Reversed == (d == w.Up), $"{d.Number}: 列番から決めた向きが違う");
        }
    }

    private static void BrokenJson(string dir, Action<bool, string> need)
    {
        using (var w = new World(dir, "{ \"Sets\": { 壊れた"))
        {
            need(File.Exists(w.File + ".bad") && File.ReadAllText(w.File + ".bad").Contains("壊れた"), "壊れた JSON が .bad に残っていない");
            w.Drive("driver", w.Train.Number);
            w.Monitors.Tick();
            need(w.Monitors.SetAc("driver", Off) == "", "壊れた JSON のあと、操作できない");
        }

        using (var w = new World(dir, """{ "Sets": null, "Disp": { "試1F": null } }"""))
        {
            w.Assign();
            w.Drive("driver", w.Train.Number);
            w.Monitors.Tick();
            need(w.Monitors.SetAc("driver", Off) == "", "項目が null の JSON で、操作できない");
        }

        // 前の版が書いた形
        using (var w = new World(dir, """
            {
              "Sets": { "試1F/1": { "Mode": "HeatAuto", "Target": 21.5, "Fan": true, "Temp": 19.25 } },
              "Disp": { "試1F": { "Train": "1", "Type": "急行", "Dest": "館浜" } },
              "Outside": 12.5, "LastDay": 3, "LotteryDay": 0, "LotteryToday": false, "LotteryTargetMinutes": 0, "LotteryAccumMinutes": 0, "LotteryDone": false
            }
            """))
        {
            var d = w.Monitors.Data;
            need(d.Sets["試1F/1"] is { Mode: AcMode.HeatAuto, Target: 21.5, Fan: true, Temp: 19.25 } && d.Disp["試1F"] is { Train: "1", Type: "急行", Dest: "館浜" }
                 && d is { Outside: 12.5, LastDay: 3 }, "前の版が書いた JSON の値が読めていない");
            need(!File.Exists(w.File + ".bad"), "前の版が書いた JSON を壊れていると扱った");
        }
    }

    private static void NewDay(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        w.Clock.Set(new TimeSpan(20, 0, 0), false);
        w.Drive("driver", w.Train.Number);
        w.Monitors.Tick();
        void Change()
        {
            w.Monitors.SetAc("driver", Off);
            w.Monitors.SetDisplay("driver", new DisplayCommand { Type = "試運転" });
            w.Monitors.Tick();
        }
        bool Kept() => w.View(w.Train) is var v && v.Type == "試運転" && v.Cars.All(c => c.Mode == AcMode.Off);
        bool Reset() => w.View(w.Train) is var v && v.Type == w.Train.Type && v.Cars.All(c => c.Mode != AcMode.Off);

        Change();
        need(Kept(), "前提: 編成番号のない列車の設定を変えられない");
        w.Monitors.Data.Sets["試2F/1"] = new CarSetting { Mode = AcMode.CoolForce };
        w.Clock.Set(new TimeSpan(21, 0, 0), false);
        w.Monitors.Tick();
        need(Kept(), "同じ日のうちに、編成番号のない列車の設定が消えた");
        w.Clock.Set(new TimeSpan(6, 0, 0), false);
        w.Monitors.Tick();
        need(Reset(), "ロープレ時刻が次の日になっても、編成番号のない列車の設定が残っている");
        need(w.Monitors.Data.Sets["試2F/1"].Mode == AcMode.CoolForce, "日が変わって、編成番号のある車両の設定が消えた");

        Change();
        w.Cars.NextDay();
        w.Monitors.Tick();
        need(Reset(), "［次の日へ］のあと、編成番号のない列車の設定が残っている");
        Change();
        w.Cars.ResetDays();
        w.Monitors.Tick();
        need(Reset(), "［1日目からやり直す］のあと、編成番号のない列車の設定が残っている");
    }

    private static void Limit(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        w.Drive("a", w.Train.Number);
        w.Drive("b", w.Train.Number);
        w.Monitors.Tick();
        // 空調と行先表示を交互に送る（回数は共通）
        int Accepted(string id, int times) => Enumerable.Range(0, times)
            .Count(i => (i % 2 == 0 ? w.Monitors.SetAc(id, Off) : w.Monitors.SetDisplay(id, new DisplayCommand { Dest = "館浜" })) == "");
        need(Accepted("a", CarMonitors.CommandBurst + 10) == CarMonitors.CommandBurst, "続けて操作できる回数が、上限と違う");
        need(Accepted("b", 1) == 1, "ほかの接続の操作まで断った");
        w.Time.Advance(TimeSpan.FromSeconds(1));
        w.Monitors.Tick();
        need(Accepted("a", 30) == CarMonitors.CommandsPerSecond, "1秒たって戻る回数が違う");
        w.Time.Advance(TimeSpan.FromSeconds(60));
        w.Monitors.Tick();
        need(Accepted("a", CarMonitors.CommandBurst + 10) == CarMonitors.CommandBurst, "しばらく待ったあとの回数が、上限と違う");
    }

    private static void Saving(string dir, Action<bool, string> need)
    {
        using var w = new World(dir);
        w.Assign();
        w.Drive("driver", w.Train.Number);
        w.Monitors.Tick();
        AcMode? Saved() => File.Exists(w.File) ? w.Reload().Data.Sets.GetValueOrDefault("試1F/1")?.Mode : null;
        void Mode(AcMode mode) => need(w.Monitors.SetAc("driver", new AcCommand { Action = AcAction.Mode, Mode = mode }) == "", "前提: 操作できない");

        Mode(AcMode.Off);
        w.Monitors.Tick();
        need(Saved() == null, "操作のたびに保存している");
        w.Time.Advance(CarMonitors.SaveInterval);
        w.Monitors.Tick();
        need(Saved() == AcMode.Off, "間隔が過ぎても、操作が保存されない");
        Mode(AcMode.CoolForce);
        w.Monitors.Tick();
        need(Saved() == AcMode.Off, "間隔が過ぎる前に、次の操作を保存した");
        w.Monitors.SetDisplay("driver", new DisplayCommand { Dest = "三番街" });
        w.Monitors.StopAsync(CancellationToken.None).Wait();
        need(w.Reload().Data.Disp.GetValueOrDefault("試1F")?.Dest == "三番街", "サーバーを止めるときに、行先表示の操作が保存されない");
        need(Saved() == AcMode.CoolForce, "サーバーを止めるときに、保存していない操作が保存されない");
        Mode(AcMode.Vent);
        need(Saved() == AcMode.Vent, "サーバーを止めるときの保存のあとに届いた操作が、保存されない");
    }

    private static void TempStep(string dir, Action<bool, string> need)
    {
        foreach (var model in new[] { "4321形", "5300形", "5320形", "5500形", "5600形", "4000R形", "50000形", "5500", "5600" })
            need(CarMonitors.CanTempStep(model), $"{model} で温度補正ができない");
        foreach (var model in new[] { "3000形", "3020形", "3300形", "4000形", "4300形", "4500形", "4600形", "4800形", "", null })
            need(!CarMonitors.CanTempStep(model), $"「{model}」で温度補正ができる");
    }

    private static string Dest(DiaTrain d) => d.Dest.Length > 0 ? d.Dest : d.Stops.LastOrDefault()?.Name ?? "";

    /// <summary>時刻表はリポジトリのもの、編成の表は試験用のもので作った、サーバーの一部。</summary>
    private sealed class World : IDisposable
    {
        /// <summary>「試1F+試2F」の、1号車からの形式。</summary>
        public static readonly string[] Models = ["4500", "4500", "4300", "4300", "4300", "4300"];

        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("gokko-car-monitors-");
        private readonly RailData _rail;
        public readonly FakeTime Time = new();
        public readonly GameClock Clock = new();
        public readonly PlayerRegistry Players;
        public readonly CarAssign Cars;
        public readonly FakeHub Hub = new();
        public readonly CrewRelay Relay;
        public readonly CarMonitors Monitors;

        /// <summary>同じ運行番号の2本（種別・行先の両方か片方が違う）。</summary>
        public readonly DiaTrain Train, Other;
        /// <summary>下り（奇数）と上り（偶数）の列車。</summary>
        public readonly DiaTrain Down, Up;

        public string File => Path.Combine(_temp.FullName, CarMonitors.FileName);

        public World(string dir, string? json = null)
        {
            System.IO.File.WriteAllText(Path.Combine(_temp.FullName, CarAssign.SetsFile), "表,編成番号,形式,両数,入れる分類\n試2連,試1F,4500形,2,\n試4連,試2F,4300形,4,\n", new UTF8Encoding(true));
            if (json != null) System.IO.File.WriteAllText(File, json, new UTF8Encoding(false));
            var data = GameData.Load(dir);
            _rail = RailData.Load(dir, data.Line);
            Players = new PlayerRegistry(data, new CentralControl(Clock));
            Cars = new CarAssign(Clock, _rail, _temp.FullName);
            Relay = new CrewRelay(Hub, NullLogger<CrewRelay>.Instance);
            Monitors = Reload();
            var dia = _rail.Dia.Values.Where(d => d.Unyo != null && !RailData.IsTrial(d)).OrderBy(d => d.Number, StringComparer.Ordinal).ToList();
            var pair = dia.GroupBy(d => d.Unyo!).Select(g => (A: g.First(), B: g.FirstOrDefault(d => (d.Type, Dest(d)) != (g.First().Type, Dest(g.First()))))).First(x => x.B != null);
            (Train, Other) = (pair.A, pair.B!);
            Down = dia.First(d => Unyo.IsDown(d.Number) == true);
            Up = dia.First(d => Unyo.IsDown(d.Number) == false);
        }

        /// <summary>保存したファイルから作り直す。</summary>
        public CarMonitors Reload(PrefectureTemps? temps = null) => new(Players, Cars, Clock, _rail, Relay, _temp.FullName, NullLogger<CarMonitors>.Instance, Time, temps);

        /// <summary>Train に、編成番号のある車両（2両＋4両）を割り当てる。</summary>
        public void Assign()
        {
            if (Cars.SetManual(Train.Unyo, "試1F+試2F") is { } refused) throw new InvalidOperationException($"編成を割り当てられない: {refused}");
        }

        public TrainMonitorState View(DiaTrain d) => Monitors.ViewOf(d.Number) ?? throw new InvalidOperationException($"{d.Number} のモニターがない");

        public void Drive(string id, string train, string[]? models = null, float[]? loads = null, string crewId = "")
        {
            if (!Players.IsJoined(id)) Players.Add(id, ShareMode.Shared, crewId);
            Report(id, train, true, models, loads);
        }

        public void Report(string id, string train, bool inGame = true, string[]? models = null, float[]? loads = null) => Players.ApplyReport(id, new ClientReport
        {
            TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = inGame, CarModels = models ?? Models, CarLoads = loads ?? []
        });

        public void Join(string id, CrewRole role, string train, string crewId) =>
            Relay.JoinAsync(id, new CrewJoinRequest { Role = role, TrainNumber = train, AllowConductor = true }, crewId, "").Wait();

        public void Dispose()
        {
            Monitors.Dispose();
            try { _temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }

    /// <summary>自分で進める時刻。</summary>
    private sealed class FakeTime : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerDay;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(_ticks);
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    /// <summary>乗務の中継のハブの代わり。運転士に届いた、車掌の申し込みだけを取っておく。</summary>
    internal sealed class FakeHub : IHubContext<CrewHub>, IHubClients, IGroupManager, IClientProxy
    {
        public ConductorRequest? Request { get; private set; }

        public IHubClients Clients => this;
        public IGroupManager Groups => this;
        public IClientProxy All => this;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
        public IClientProxy Client(string connectionId) => this;
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => this;
        public IClientProxy Group(string groupName) => this;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => this;
        public IClientProxy User(string userId) => this;
        public IClientProxy Users(IReadOnlyList<string> userIds) => this;
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            if (method == CrewProtocol.ReceiveConductorRequest) Request = args[0] as ConductorRequest;
            return Task.CompletedTask;
        }
    }
}
