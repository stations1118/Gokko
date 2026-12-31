using System.IO.Compression;
using System.Text.Json;
using Gokko.Client;
using Gokko.Common;
using Gokko.Server.Services;
using TrainCrew;

namespace Gokko.Tests;

/// <summary>
/// ランカーブの記録。AutoDriver・StopDistance・RunRecorder をそのまま動かして確かめる（ゲームもサーバーも要らない）。--data で見る。
///
/// 決まり:
/// ・自動運転の1駅間（ブザーで発車して次の駅に止まる）が1件の記録になり、目指す速度・理由・ATS が残る（変わった行だけ）
/// ・理由の分からない ATS の P で低速のままのときは、そのことが理由に残る
/// ・人の運転の記録には、目指す速度などを書かない
/// ・これらの項目がない古い記録も、サーバーが受け取れる
/// </summary>
public static class RunCurveCheck
{
    public static int Run()
    {
        var bad = new List<string>();
        void Expect(bool ok, string what) { if (!ok) bad.Add(what); }

        // 2000m の駅間。手前の 300〜1200m は、理由の分からない P（自動運転は惰行で速度が落ちていく）
        var auto = Drive("auto", pos => pos >= 300 && pos < 1200 ? "P" : "無表示");
        Expect(auto.Count == 1, $"自動運転の1駅間が記録される（{auto.Count}件）");
        if (auto.Count == 1)
        {
            var c = auto[0];
            var whys = c.Points.Where(p => p.Why != null).Select(p => p.Why!).ToList();
            Expect(c.Mode == "auto" && c.To == "江ノ原" && Math.Abs(c.StopRemaining) <= 30, $"次の駅に止まった記録（{c.Mode} {c.To} {c.StopRemaining}m）");
            Expect(c.Points[0] is { Why: not null, Target: not null, Ats: "無表示", AtsSpeed: not null }, "最初の行に理由・目指す速度・ATS が入る");
            Expect(whys.Contains("制限") && whys.Contains("ATS P（理由不明）") && whys.Contains("停止位置で停車"), $"理由が残る（{string.Join("→", whys)}）");
            Expect(c.Points.Any(p => p.Ats == "P") && c.Points.Any(p => p.Target == -1), "ATS の表示と、止まりにいっている間（-1）が残る");
            Expect(c.Points.Count(p => p.Ats != null) <= 4, "ATS の表示は変わった行だけに書く");

            var json = JsonSerializer.Serialize(c);
            Expect(json.Split("\"Why\"").Length - 1 == whys.Count, "理由がない行には、項目そのものを書かない");
            var back = JsonSerializer.Deserialize<RunCurve>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Expect(back.Points.Select(p => p.Why).SequenceEqual(c.Points.Select(p => p.Why)), "書いて読み直しても理由が変わらない");
        }

        var manual = Drive("manual", _ => "無表示");
        Expect(manual.Count == 1, $"人の運転も記録される（{manual.Count}件）");
        if (manual.Count == 1)
        {
            var text = JsonSerializer.Serialize(manual[0]);
            Expect(!text.Contains("\"Target\"") && !text.Contains("\"Why\"") && !text.Contains("\"Ats\"") && !text.Contains("\"AtsSpeed\""), "人の運転の記録には足さない");
        }

        // 制限を超えて減速するときは、先の停止信号ではなく、超えた制限が理由になる
        {
            var (s, raw) = Game([Station("新野崎", 0, TimeSpan.FromHours(16)), Station("江ノ原", 2000, TimeSpan.FromHours(16.1))], 500, 66, 0, 0, TimeSpan.FromHours(16), "無表示");
            List<SignalInfo> signals = [new() { name = "下り閉塞", phase = "R", distance = 300 }];
            var driver = new AutoDriver();
            var stop = new StopDistance(null).Update(new StopDistanceInput(500, 66, 6,
                raw.stationList.Select(x => new GameStop(x.Name, x.StopPosName, true, x.TotalLength)).ToList(), [], []));
            var notch = driver.Step(s, raw, signals, stop, false, false, 0);
            Expect(notch.Brake > 0 && driver.TargetReason == "制限" && driver.TargetSpeed is > 60 and < 65, $"制限超過の理由と目指す速度（{driver.TargetReason} {driver.TargetSpeed} B{notch.Brake}）");
            driver.Step(s, raw, signals, stop, false, true, 100);
            Expect(driver is { TargetSpeed: 0, TargetReason: "車掌の非常ブレーキ" }, $"止めている理由（{driver.TargetReason}）");
        }

        // 足した項目のある記録を、サーバーが受け取って日ごとのファイルから読み直せる
        if (auto.Count == 1)
        {
            var runs = new RunCurves();
            Expect(runs.Add("check-new", Gzip(JsonSerializer.Serialize(auto[0]))), "足した項目のある記録を受け取る");
            var read = runs.ReadDays(1).LastOrDefault(x => x.Crew == "check-new").Curve;
            Expect(read != null && read.Points.Select(p => p.Why).SequenceEqual(auto[0].Points.Select(p => p.Why)), "サーバーのファイルにも理由が残る");
        }

        // 項目を足す前の形の記録を、サーバーが受け取れる
        var old = """{"Mode":"auto","Train":"581C","From":"新野崎","To":"江ノ原","Points":[{"T":0,"X":0,"V":1.2,"P":5,"B":0,"L":65,"Signal":""}]}""";
        Expect(new RunCurves().Add("check-old", Gzip(old)), "古い形の記録を受け取る");
        var oldCurve = JsonSerializer.Deserialize<RunCurve>(old)!;
        Expect(oldCurve.Points[0] is { Why: null, Target: null, Ats: null, AtsSpeed: null, P: 5 }, "古い形の記録は、足した項目が null で読める");

        Console.WriteLine($"ランカーブの記録: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    /// <summary>
    /// 0m の駅でブザーが鳴り、2000m の駅に止まって3秒たつまで走らせて、できた記録を返す。mode が "manual" でも走らせ方は同じ（記録の違いだけを見る）。
    /// </summary>
    private static List<RunCurve> Drive(string mode, Func<double, string> ats)
    {
        var start = TimeSpan.FromHours(16);
        const double length = 2000;
        List<Station> list = [Station("新野崎", 0, start), Station("江ノ原", length, start + TimeSpan.FromSeconds(150))];
        var auto = new AutoDriver();
        var sd = new StopDistance(null);
        var recorder = new RunRecorder();
        var done = new List<RunCurve>();
        recorder.Completed += done.Add;
        double pos = 0, v = 0;
        int power = 0, brake = 5, still = 0;
        double[] decel = [0, 0.5, 1.0, 1.65, 2.27, 2.8, 3.4, 3.8, 4.5];
        for (var i = 0; i < 6000 && still < 30; i++)
        {
            var now = start + TimeSpan.FromSeconds(i * 0.1);
            var (s, raw) = Game(list, pos, v, power, brake, now, ats(pos));
            var stop = sd.Update(new StopDistanceInput(pos, v, 6, list.Select(x => new GameStop(x.Name, x.StopPosName, true, x.TotalLength)).ToList(), [], []));
            (power, brake) = auto.Step(s, raw, [], stop, i == 0, false, i * 100L);
            recorder.Step(mode, s, raw, stop, [], [], "581C", auto.Gain, auto.StopOffset, 1000 + i * 100L,
                auto: mode == "auto" ? (auto.TargetSpeed, auto.TargetReason) : null);
            var a = brake > 0 ? -decel[Math.Clamp(brake, 0, 8)] : power * 0.5 - 0.1;
            v = Math.Max(0, v + a * 0.1);
            pos += v / 3.6 * 0.1;
            still = pos > 100 && v == 0 ? still + 1 : 0;
        }
        return done;
    }

    private static Station Station(string name, double at, TimeSpan time) =>
        new() { Name = name, StopPosName = name + "駅下り", stopType = StopType.StopForPassenger, TotalLength = (float)at, ArvTime = time, DepTime = time + TimeSpan.FromSeconds(30) };

    /// <summary>ゲームの値（中継用と生のもの）。制限は 65。次の駅は一覧の2つ目。</summary>
    private static (TciState, TrainState) Game(List<Station> list, double pos, double v, int power, int brake, TimeSpan now, string ats)
    {
        var next = list[1];
        var nextDist = (float)(next.TotalLength - pos);
        var cars = Enumerable.Range(0, 6).Select(_ => new CarState { CarModel = "5320", DoorClose = true }).ToList();
        var raw = new TrainState
        {
            Speed = (float)v, AllClose = true, CarStates = cars, NowTime = now, diaName = "581C", TotalLength = (float)pos, stationList = list, nowStaIndex = 1,
            nextStaName = next.Name, nextStaDistance = nextDist, speedLimit = 65, nextSpeedLimit = -1, nextSpeedLimitDistance = -1, ATS_Speed = "", ATS_State = ats
        };
        return (new TciState(true, true, power, brake, 1, (float)v, true, "581C", nextDist, next.Name, false, "", 65, -1, -1, -1, ats, false), raw);
    }

    private static byte[] Gzip(string json)
    {
        using var buffer = new MemoryStream();
        using (var gz = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(System.Text.Encoding.UTF8.GetBytes(json));
        return buffer.ToArray();
    }
}
