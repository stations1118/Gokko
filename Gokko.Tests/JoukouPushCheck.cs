using System.Text.Json;
using Gokko.Client;

namespace Gokko.Tests;

/// <summary>
/// 乗降促進のボタンの送り方（Gokko.Client の JoukouPush.cs）。ゲームは呼ばず、Alternate のゲームの代わりに押下の回数で鳴動を数える。
/// 決まり: 鳴らした乗降促進は必ず止まる。Alternate では止める押下を二重に送らない。Alternate 以外では押している間だけの送り方を変えない。
/// </summary>
public static class JoukouPushCheck
{
    /// <summary>ClientConfig と同じ持ち方（DPAPI に依存する ClientConfig はここに取り込めない）。</summary>
    private sealed class Saved
    {
        public JoukouSetting Joukou { get; set; } = new();
    }

    private sealed class Game
    {
        public bool Alternate, InGame = true, Paused;
        public long Now;
        public readonly List<string> Sent = [];
        public int Presses;
        private bool _down;
        public readonly JoukouPush Push;

        public Game(bool alternate)
        {
            Alternate = alternate;
            Push = new JoukouPush(on =>
            {
                if (on && !_down) Presses++;
                _down = on;
                Sent.Add($"{Now}:{(on ? 1 : 0)}");
                return true;
            }, () => Alternate);
        }

        /// <summary>Alternate のゲームで鳴っているか（押下の回数が奇数）。</summary>
        public bool Ringing => Presses % 2 == 1;
        public string Log => string.Join(" ", Sent);
        public void Set(bool on) => Push.Set(on, Now);
        public void Run(int ms, Action? each = null)
        {
            for (var end = Now + ms; Now < end; Now += 20) { Push.Tick(InGame, Paused, Now); each?.Invoke(); }
        }
    }

    public static int Run()
    {
        var bad = new List<string>();
        void Expect(bool ok, string what) { if (!ok) bad.Add(what); }

        // 押している間だけ鳴る動作: 入・切をそのまま送る
        var g = new Game(false);
        g.Set(true); g.Run(2000); g.Set(false); g.Run(500);
        Expect(g.Log == "0:1 2000:0", $"押している間だけ: 入・切をそのまま送る（{g.Log}）");

        // Alternate: 鳴らし始めと止めるときに1回ずつ押して離す。止めるのを何度伝えても1回だけ
        g = new Game(true);
        g.Set(true); g.Run(2000);
        Expect(g.Log == "0:1 100:0" && g.Ringing, $"Alternate: 1回押して離すと鳴り続ける（{g.Log}）");
        g.Set(false); g.Set(false); g.Run(1000); g.Set(false); g.Run(1000);
        Expect(g.Log == "0:1 100:0 2000:1 2100:0" && !g.Ringing && g.Push.Idle, $"Alternate: もう1回押して止め、二重に押さない（{g.Log}）");
        g = new Game(true);
        g.Set(false); g.Run(500);
        Expect(g.Presses == 0, "Alternate: 鳴らしていなければ止める押下を送らない");

        // Alternate: 押下の途中で止めても、離してから押し直して止まる
        g = new Game(true);
        g.Set(true); g.Run(40); g.Set(false); g.Run(1000);
        Expect(g.Log == "0:1 100:0 200:1 300:0", $"Alternate: すぐ止める（{g.Log}）");

        // 鳴っている途中で設定を変えても、鳴らし始めたときの動作で止める。次からは新しい動作
        g = new Game(true);
        g.Set(true); g.Run(1000); g.Alternate = false; g.Set(false); g.Run(1000);
        Expect(g.Presses == 2, "途中で設定を変えても、Alternate で鳴らした分は止める");
        g.Sent.Clear();
        g.Set(true); g.Run(1000); g.Alternate = true; g.Set(false); g.Run(1000);
        Expect(g.Log == "2000:1 3000:0", $"次からは新しい動作で送る（{g.Log}）");

        // ポーズ中は押さず、再開してから止める
        g = new Game(true);
        g.Set(true); g.Run(1000); g.Paused = true; g.Run(100); g.Set(false); g.Run(1000);
        Expect(g.Presses == 1, "ポーズ中は押さない");
        g.Paused = false; g.Run(1000);
        Expect(g.Presses == 2, "再開したら止める");

        // シナリオを終えたら忘れ、次のシナリオで余分に押さない
        g = new Game(true);
        g.Set(true); g.Run(1000); g.InGame = false; g.Run(100); g.Set(false); g.Run(100); g.InGame = true; g.Run(1000);
        Expect(g.Presses == 1 && g.Push.Idle, "シナリオを終えたあとは、止める押下を送らない");

        // 自動車掌: 終わり方によらず、鳴らした分だけ止まる
        foreach (var alternate in new[] { true, false })
        foreach (var how in new[] { "時間どおり", "運転士の合図で閉める", "運転士の合図で待つ", "運転士が扱う", "走り出す", "切る" })
        {
            g = new Game(alternate);
            bool on = false, closed = true;
            var ac = new AutoConductor { Hold = (name, v) => { if (name == "JoukouSokusin") { on = v; g.Set(v); } }, Press = name => closed = name.StartsWith("DoorCls") };
            float speed = 30;
            void Step() => ac.Step(new AutoConductorInput(true, speed, closed, TimeSpan.FromHours(10) + TimeSpan.FromMilliseconds(g.Now), "西赤山|西赤山駅上り", "西赤山", "停車",
                TimeSpan.FromHours(10), false, "Left", true, true, 0), g.Now);
            g.Run(200, Step);
            speed = 0;
            for (var i = 0; i < 6000 && !on; i++) g.Run(20, Step);
            Expect(on && g.Presses == 1, $"自動車掌が乗降促進を鳴らす（{how}・Alternate={alternate}）");
            g.Run(500, Step);
            switch (how)
            {
                case "運転士の合図で閉める": ac.Signal(DriverSignal.Close, g.Now); break;
                case "運転士の合図で待つ": ac.Signal(DriverSignal.WaitOrResume, g.Now); break;
                case "運転士が扱う": ac.DriverTookOver(); break;
                case "走り出す": speed = 10; break;
                case "切る": ac.Stop(); break;
            }
            g.Run(how == "時間どおり" ? 5000 : 1000, how == "切る" ? null : Step);
            if (how != "切る") ac.Stop();
            g.Run(500);
            Expect(!on && g.Push.Idle && g.Presses == (alternate ? 2 : 1) && g.Sent[^1].EndsWith(":0"), $"自動車掌の乗降促進が止まる（{how}・Alternate={alternate}: {g.Log}）");
        }

        // 設定: 既定は両方とも短押し・長押し。通勤車・特急車を形式で使い分け、保存して読み直しても残る
        var set = new JoukouSetting();
        Expect(!set.IsAlternate(["5300"]) && !set.IsAlternate(["50000"]) && !set.IsAlternate([]), "設定: 既定は短押し・長押し");
        foreach (var (commuter, limited) in new[] { (false, true), (true, false), (true, true) })
        {
            var json = JsonSerializer.Serialize(new Saved { Joukou = new() { CommuterAlternate = commuter, LimitedExpressAlternate = limited } });
            var read = JsonSerializer.Deserialize<Saved>(json)!.Joukou;
            Expect(read.IsAlternate(["5300", "4600"]) == commuter && read.IsAlternate(["50000", "50000"]) == limited, $"設定: 保存して読み直しても残る（通勤車 {commuter}・特急車 {limited}）");
        }
        Expect(JsonSerializer.Deserialize<Saved>("{}")!.Joukou is { CommuterAlternate: false, LimitedExpressAlternate: false }, "設定: 前の版の設定ファイルでは短押し・長押し");

        foreach (var b in bad) Console.WriteLine($"乗降促進: {b}");
        Console.WriteLine(bad.Count == 0 ? "乗降促進: 合格" : $"乗降促進: {bad.Count} 件の違反");
        return bad.Count == 0 ? 0 : 1;
    }
}
