using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 信号制御盤の誘導てこで連結する場面。進路の判断（RouteEngine）と盤（RelayPanels）を本物のまま組み合わせる（盤だけの決まりは CallOnCheck.cs）。
/// 盤は実時間で動き、連結の完了を待つので、40秒ほどかかる。
/// </summary>
public static class CallOnCoupleCheck
{
    private const string Daidoji = "大道寺連動装置", Shinnozaki = "新野崎連動装置", Track = "TH65_12LT", Before = "TH65_44T";

    public static int Run(string root)
    {
        var bad = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var morning = new TimeSpan(7, 55, 0);

        // 大道寺4番線の増結車へ、777 が場内 13LD で番線の手前まで来て止まる
        void Arrive(PanelOpposingCheck.World w, Action<bool, string> need, string partner)
        {
            var home = w.Local("TH65").Data.Routes.First(r => r.Name == "13LD");
            w.At(partner, Track);
            w.At("777", home.Approach[0]);
            w.Run(1);
            w.Op("TH65", "signal", "13", "L"); w.Op("TH65", "dest", home.Dest!);
            w.Run(9);
            need(w.Panel(Daidoji, "13LD"), "前提: 盤で 13LD が開通する");
            w.At("777", home.Circuits.Except(home.Overrun).TakeWhile(c => c != Before).TakeLast(1).Append(Before).ToArray()); w.Run(1);
            w.At("777", Before); w.Run(6);
            need(!w.Panel(Daidoji, "28L") && !w.Auto(Daidoji, "28L"), "てこを倒さないのに、番線へ入る 28L が開いた");
            w.Op("TH65", "cap", "s:12LZ"); w.Op("TH65", "signal", "12LZ", "L"); w.Run(1.5);
            need(!w.Panel(Daidoji, "28L"), "着点を押す前に 28L が開いた");
            w.Op("TH65", "dest", "4"); w.Run(1.5);
            need(w.Panel(Daidoji, "28L"), "誘導てこを倒して着点を押しても 28L が開かない");
        }

        var cases = new (string Name, TimeSpan Time, Action<PanelOpposingCheck.World, Action<bool, string>> Play)[]
        {
            ("集中の大道寺では、今までどおり止まったあと自動で 28L が開く", morning, (w, need) =>
            {
                w.At("連777", Track); w.At("777", "TH65_13LT"); w.Run(3);
                w.At("777", Before); w.Run(8);
                need(w.Auto(Daidoji, "28L"), "自動で 28L が開かない");
            }),
            ("増結車がユーザーの列車: 誘導てこで開き、777 が番線に入ったら連結する", morning, (w, need) =>
            {
                Arrive(w, need, "連777");
                var signal = w.Rail.Routes[(Daidoji, "28L")].Signal;
                need(w.Routes.CallOnSignals().SetEquals([signal]), $"番線の在線で停止にしない信号機が {string.Join("・", w.Routes.CallOnSignals())}");
                need(new SignalCalculator(w.Rail).Calculate(new HashSet<string> { Track }).Any(s => s.Name == signal), "前提: 番線の在線だけなら、28L の信号機は停止になる");
                need(w.Routes.OtherRoutes("777").Any(r => r.RouteName == "28L"), "777 のゲームに 28L が写らない");
                need(w.Routes.OtherRoutes("連777").All(r => r.RouteName != "28L"), "番線にいる増結車のゲームに 28L が写る");
                need(w.Routes.StationRoutes([Track]).Routes.All(r => r.RouteName != "28L"), "自分の列車が4番線にいる駅係員のゲームに 28L が写る");
                need(w.Routes.StationRoutes(["TH65_2RT"]).Routes.Any(r => r.RouteName == "28L"), "ほかの番線にいる駅係員のゲームに 28L が写らない");
                w.At("777", Before, Track); w.Run(1.5);
                need(!w.Panel(Daidoji, "28L") && w.Routes.CallOnSignals().Count == 0, "列車が入っても 28L が停止にならない");
                need(!w.Joined("連777"), "777 が番線に入ったのに、増結車の在線が残る");
            }),
            ("増結車が自動運転列車: 番線に入りきって30秒止まったら連結が完了する", morning, (w, need) =>
            {
                Arrive(w, need, PlayerRegistry.AiPrefix + "連777");
                w.At("777", Before, Track); w.Run(1);
                w.At("777", Track); w.Run(20);
                need(w.Routes.TakeCoupled().Count == 0, "30秒たたないのに連結した");
                w.Run(13);
                need(w.Routes.TakeCoupled().Any(c => c.Train == "777" && c.Partner == "連777"), "番線に止まって30秒たっても連結が完了しない");
            }),
            ("番線に入ったあと盤扱いをやめても、30秒止まったら連結が完了する", morning, (w, need) =>
            {
                Arrive(w, need, PlayerRegistry.AiPrefix + "連777");
                w.At("777", Before, Track); w.Run(1);
                w.At("777", Track); w.Run(2);
                w.Op("TH65", "key", "turn", "N"); w.Run(32);
                need(w.Routes.TakeCoupled().Any(c => c.Train == "777"), "連結が完了しない");
            }),
            ("人間卒業モード: 誘導のボタンを押すまで 28L は開かず、押せば開いて連結する", morning, (w, need) =>
            {
                w.At("連777", Track); w.At("777", "DF1T");
                w.Graduate("TH65", "13LD"); w.Run(9);
                need(w.Panel(Daidoji, "13LD"), "前提: 13LD が開通する");
                w.At("777", "TH65_48T", Before); w.Run(1); w.At("777", Before); w.Run(6);
                need(!w.Panel(Daidoji, "28L") && !w.Auto(Daidoji, "28L"), "ボタンを押さないのに 28L が開いた");
                w.Operate("TH65", "take", "12LZ"); w.Run(1.5);
                need(w.Panel(Daidoji, "28L"), "誘導のボタンを押しても 28L が開かない");
                w.At("777", Before, Track); w.Run(1.5);
                need(!w.Joined("連777"), "777 が番線に入ったのに、増結車の在線が残る");
            }),
            ("連結の組でない列車がいる番線へ入れても、どちらの在線も消えず、連結もしない", morning, (w, need) =>
            {
                Arrive(w, need, "875C");
                w.At("777", Before, Track); w.Run(1.5);
                need(!w.Panel(Daidoji, "28L"), "列車が入っても 28L が停止にならない");
                w.At("777", Track); w.Run(33);
                need(w.Joined("875C") && w.Joined("777") && w.Routes.TakeCoupled().Count == 0, "連結の組でないのに、在線が消えた（または連結した）");
                w.Op("TH65", "signal", "12LZ", "N"); w.Run(1);
                need(!w.Holds("TH65", "28L"), "てこを戻しても進路が解けない");
            }),
            ("盤扱いの間に増結車がいなくなっても、自動では 28L を開けない", morning, (w, need) =>
            {
                Arrive(w, need, "連777");
                w.Op("TH65", "signal", "12LZ", "N"); w.Leave("連777"); w.Run(6);
                need(!w.Panel(Daidoji, "28L") && !w.Auto(Daidoji, "28L"), "てこを戻したのに 28L が開いている（または自動で開いた）");
            }),
            ("新野崎の誘導: 連結相手でない列車がいる番線へは、自動運転列車から見た信号機は停止のまま", morning, (w, need) =>
            {
                w.Local("TH67");
                w.At("回1598S", "TH67_4LT"); w.At(PlayerRegistry.AiPrefix + "777", "TH67_10LT"); w.Run(1);
                w.Op("TH67", "cap", "s:4LZ"); w.Op("TH67", "signal", "4LZ", "L"); w.Run(6);
                need(w.Panel(Shinnozaki, "21L"), "誘導てこを倒しても 21L が開かない");
                need(w.Routes.CouplingIgnored(PlayerRegistry.AiPrefix + "777").Count == 0, "連結相手でない列車の在線が、自動運転列車に見えない");
                need(new SignalCalculator(w.Rail).Calculate(new HashSet<string> { "TH67_4LT" }).Any(s => s.Name == w.Rail.Routes[(Shinnozaki, "21L")].Signal), "番線の在線で 21L の信号機が停止にならない");
            }),
        };
        // 場面はスレッドを止めて待つので、コアの少ない CI ではスレッドプールが埋まり、盤の 0.2 秒ごとの処理が1秒以上遅れる。
        // 盤が番線の列車を知る前にてこを倒すことになるので、場面の数だけスレッドを足しておく
        ThreadPool.GetMinThreads(out var workers, out var io);
        ThreadPool.SetMinThreads(Math.Max(workers, cases.Length + 8), io);
        Parallel.ForEach(cases, c =>
        {
            var temp = Directory.CreateTempSubdirectory("gokko-callon-");
            try
            {
                using var w = new PanelOpposingCheck.World(root, temp.FullName, c.Time);
                c.Play(w, (ok, what) => { if (!ok) bad.Enqueue($"{c.Name}: {what}（{w.Text()}）"); });
            }
            catch (Exception e) { bad.Enqueue($"{c.Name}: {e}"); }
        });
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Console.WriteLine($"誘導てこでの連結: {(bad.IsEmpty ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.IsEmpty ? 0 : 1;
    }
}
