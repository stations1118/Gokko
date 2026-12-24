using Gokko.Common;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 出現待ちの列車がほかの列車を止めない・自動運転の列車の折り返しの停車・司令員の組の進路（12/24 の不具合）。
/// サーバーは起動せず、参加者の一覧・進路の判断・自動運転の列車の周期だけを動かす。
/// </summary>
public static class WaitingTrainCheck
{
    private const string User = "user", Other = "other", Daidoji = "大道寺連動装置";

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var check in new Action<string, Action<bool, string>>[] { Returned, Behind, Waiting, DispatchPair, TurnbackLate, TurnbackOnTime, TurnbackExpress, TurnbackSiding })
            try { check(root, Need); }
            catch (Exception e) { bad.Add($"{check.Method.Name}: {e}"); }
        Console.WriteLine($"出現待ち・折り返し・組の進路: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static RunOnCheck.World Start(string root, string at)
    {
        var w = new RunOnCheck.World(root);
        w.Clock.Set(TimeSpan.Parse(at), false);
        w.Players.Add(Other, ShareMode.Shared);
        return w;
    }

    private static List<string> Open(RunOnCheck.World w, string conn) => (w.Routes.GetOutput(conn)?.Routes ?? []).Select(r => r.RouteName).ToList();

    /// <summary>後ろの 1215A が大道寺の場内を取ったあと、先の 1383C が4番線に現れる（復帰）。1383C を受け付けて、1215A の進路を取り消す。</summary>
    private static void Returned(string root, Action<bool, string> need)
    {
        using var w = Start(root, "13:04:30");
        w.Report("1215A", ["DF1T"], 40, conn: Other);
        for (var i = 0; i < 3; i++) w.Turn();
        var before = Open(w, Other);
        need(before.Contains("12L"), $"前提: 1215A が大道寺の場内 12L を取る（{string.Join(" ", before)}）");

        w.Report("1215A", ["DF1T"], 0, conn: Other); // 場内の手前で止まった
        w.Report("1383C", ["TH65_12LT"]);
        for (var i = 0; i < 3; i++) w.Turn();
        need(w.Routes.HasRun(User), "先に出る 1383C が出現待ちのまま");
        need(!Open(w, Other).Contains("12L"), "後ろの 1215A の場内 12L が残っている");
        need(Open(w, User).Contains("6L"), $"1383C の出発が開かない（{w.Routes.GetOutput(User)?.Message}）");
    }

    /// <summary>ダイヤで後の列車が現れたときは、順序を変えず、出現待ちのまま。鎖錠中の在線は、信号の計算に入れたまま（番線に実際にいるかもしれない）。</summary>
    private static void Behind(string root, Action<bool, string> need)
    {
        using var w = Start(root, "13:00:30");
        w.Report("1383C", ["DF1T"], 40, conn: Other);
        for (var i = 0; i < 3; i++) w.Turn();
        need(Open(w, Other).Contains("12L"), "前提: 1383C が大道寺の場内 12L を取る");

        w.Report("1215A", ["TH65_12LT"]);
        for (var i = 0; i < 3; i++) w.Turn();
        need(!w.Routes.HasRun(User), "ダイヤで後の 1215A が、先の 1383C より先に受け付けられた");
        need(Open(w, Other).Contains("12L"), "先の 1383C の場内が取り消された");
        need(!PlayerRegistry.NotYetOnTrack(w.Players.Get(User)!), "鎖錠中の出現待ちの在線が、信号から外れた");
    }

    /// <summary>交代前で待つ人の在線は、ほかの列車の信号に入れない（館浜3番の 1382C と 1383C）。走っていれば入れる。</summary>
    private static void Waiting(string root, Action<bool, string> need)
    {
        using var w = Start(root, "13:30:00");
        w.Report("1383C", ["TH76_27T"], 40, conn: Other);
        w.Turn();
        w.Report("1382C", ["TH76_5LCT"]);
        w.Turn();
        need(w.Players.Get(User)?.AppearReason?.StartsWith(PlayerRegistry.HandoverPrefix, StringComparison.Ordinal) == true,
            $"前提: 1382C は交代前で待つ（{w.Players.Get(User)?.AppearReason}）");
        need(PlayerRegistry.NotYetOnTrack(w.Players.Get(User)!), "交代前の人の在線が、信号に入っている");
        w.Report("1382C", ["TH76_5LCT"], 20);
        w.Turn();
        need(!PlayerRegistry.NotYetOnTrack(w.Players.Get(User)!), "走っている出現待ちの列車の在線が、信号から外れた");
    }

    /// <summary>司令員が新野崎の 25LD を取る・取り消すと、組の 22L（第2入換）も一緒に取る・取り消す。</summary>
    private static void DispatchPair(string root, Action<bool, string> need)
    {
        using var w = Start(root, "14:18:00");
        var (ok, message) = w.Routes.DispatchRoute("新野崎連動装置", "25LD", true);
        need(ok, $"前提: 25LD を取れる（{message}）");
        need(w.Routes.DispatchRouteList().Count == 2, "25LD を取っても、22L が取られない");
        w.Routes.DispatchRoute("新野崎連動装置", "25LD", false);
        need(w.Routes.DispatchRouteList().Count == 0, "25LD を取り消しても、22L が残る");
    }

    /// <summary>遅れて館浜に着いた自動運転の列車は、折り返しても、90〜180秒は発車しない。</summary>
    private static void TurnbackLate(string root, Action<bool, string> need) =>
        Turnback(root, need, "1399C", "1498C", "14:05:00", null, heldAt: "14:06:05", goAt: "14:08:01");

    /// <summary>定刻に着いた 1881C は、選んだ時間が長くても、ダイヤの折り返し（110秒）で発車する。</summary>
    private static void TurnbackOnTime(string root, Action<bool, string> need) =>
        Turnback(root, need, "1881C", "1880C", "18:26:10", 180, heldAt: "18:27:20", goAt: "18:28:05");

    /// <summary>館浜に着いた特急は、車内点検があるので、選んだ時間が短くても180秒は止まる。</summary>
    private static void TurnbackExpress(string root, Action<bool, string> need) =>
        Turnback(root, need, "1815A", "回1914A", "19:27:00", 90, heldAt: "19:29:20", goAt: "19:30:05");

    /// <summary>
    /// 引上線で折り返す列車（新野崎の 1264 → 1365）は、引上線に止まってから選んだ時間がたつまで番線へ動かない。
    /// 番線に入ったあとは重ねて止めない。
    /// </summary>
    private static void TurnbackSiding(string root, Action<bool, string> need)
    {
        using var w = Start(root, "12:50:30");
        w.Ai.PickTurnbackSeconds = (_, _) => 120;
        var (ok, message) = w.Ai.Add("1264", 0, "新野崎");
        need(ok, $"前提: 1264 を新野崎に出す（{message}）");

        w.Clock.SetSpeed(4); w.Clock.SetRunning(true); // 入換の移動を早送りする
        using var stop = new CancellationTokenSource();
        w.Ai.StartAsync(stop.Token).Wait();
        void Live(double seconds, Func<bool> done)
        {
            for (var until = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < until && !done(); Thread.Sleep(50)) w.Turn();
        }
        AiTrains.View? Turned() => w.Ai.List().FirstOrDefault(t => t.Train == "1365");
        bool Working() => Turned()?.Status.Contains("折り返し作業中") == true;

        Live(120, Working);
        need(Working(), $"前提: 引上線で折り返し作業に入る（{string.Join("・", w.Ai.List().Select(t => t.Train + " " + t.Status))}）");
        var stopped = w.Clock.Now!.Value;
        w.Clock.Set(stopped + TimeSpan.FromSeconds(90), true);
        Live(3, () => !Working());
        need(Working() && Turned() is { SpeedKmh: 0 }, $"1365: 引上線で 90 秒の時点で動いた（{Turned()?.Status}）");

        // 発車時刻を過ぎた時刻にする。作業が終われば入換で番線に入り、番線では乗降の停車だけで出る
        w.Clock.Set(TimeSpan.Parse("13:16:30"), true);
        Live(5, () => Turned()?.SpeedKmh > 0);
        need(Turned() is { SpeedKmh: > 0 }, $"1365: 折り返し作業のあと番線へ動かない（{Turned()?.Status}）");
        Live(150, () => Turned() is { SpeedKmh: 0 });
        need(Turned() is { SpeedKmh: 0 }, $"前提: 番線に入って止まる（{Turned()?.Status}）");
        Live(45, () => Turned()?.SpeedKmh > 0);
        need(Turned() is { SpeedKmh: > 0 }, $"1365: 番線で重ねて待っている（{Turned()?.Status}）");
        w.Ai.StopAsync(default).Wait();
    }

    /// <summary>
    /// arriving を at に館浜へ出して next に折り返させ、heldAt から20秒はまだ発車せず、goAt には発車することを見る。
    /// pick は停車時間の乱数の代わりの値（null なら乱数のまま）。
    /// </summary>
    private static void Turnback(string root, Action<bool, string> need, string arriving, string next, string at, int? pick, string heldAt, string goAt)
    {
        using var w = Start(root, at);
        if (pick is { } seconds) w.Ai.PickTurnbackSeconds = (_, _) => seconds;
        var (ok, message) = w.Ai.Add(arriving, 0, "館浜");
        need(ok, $"前提: {arriving} を館浜に出す（{message}）");

        using var stop = new CancellationTokenSource();
        w.Ai.StartAsync(stop.Token).Wait();
        void Live(double seconds, Func<bool> done)
        {
            for (var until = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < until && !done(); Thread.Sleep(50)) w.Turn();
        }
        AiTrains.View? Turned() => w.Ai.List().FirstOrDefault(t => t.Train == next);

        Live(30, () => Turned() != null);
        need(Turned() != null, $"前提: {next} に折り返す（{string.Join("・", w.Ai.List().Select(t => t.Train + " " + t.Status))}）");
        w.Clock.Set(TimeSpan.Parse(heldAt), true);
        Live(19, () => Turned()?.SpeedKmh > 0);
        need(Turned() is { SpeedKmh: 0 }, $"{next}: {heldAt} より前に発車した（{Turned()?.Status}）");
        w.Clock.Set(TimeSpan.Parse(goAt), true);
        Live(20, () => Turned()?.SpeedKmh > 0);
        need(Turned() is { SpeedKmh: > 0 }, $"{next}: {goAt} に発車しない（{Turned()?.Status}）");
        w.Ai.StopAsync(default).Wait();
    }
}
