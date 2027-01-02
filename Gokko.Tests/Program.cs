using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gokko.Tests;

// 走らせて確かめる試験。
// サーバーを手元で起動し、ダイヤ運転・自動運転列車アリにして、ロープレ時刻を早回しで進める。走っている間、画面と同じ API から
// 列車の様子を読み続け、「決まり」を破ったら記録して、最後に失敗（終了コード 1）にする。
//
// 使い方（リポジトリのいちばん上のフォルダで）:
//   dotnet run --project Gokko.Tests                         … 既定の時間帯を全部
//   dotnet run --project Gokko.Tests -- --slices 17:30 --minutes 30 --speed 8
//
// 決まり（見張るもの）は Rules.cs。破ってもよいと分かっているもの（まだ直していない既知のもの）は known.txt に書く。
public static class Program
{
    /// <summary>
    /// 場面を shards 組に分けて、shard 番目（1から）の組を返す。GitHub で組ごとに別のマシンで同時に走らせるため。
    /// 長い場面から順に、いま長さ（分）の合計がいちばん短い組へ入れる（どの組もほぼ同じ時間で終わる）。並びは元の順のまま。
    /// 場面の並びと長さだけで決まるので、どのマシンで分けても同じ組になる。
    /// </summary>
    public static List<Scenario> Shard(List<Scenario> scenarios, int shard, int shards)
    {
        var total = new int[shards];
        var mine = new HashSet<int>();
        foreach (var (s, i) in scenarios.Select((s, i) => (s, i)).OrderByDescending(x => x.s.Minutes).ThenBy(x => x.i))
        {
            var to = Array.IndexOf(total, total.Min());
            total[to] += s.Minutes;
            if (to == shard - 1) mine.Add(i);
        }
        return scenarios.Where((_, i) => mine.Contains(i)).ToList();
    }

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        // データの突き合わせだけ（サーバーは起動しない。数秒）
        // クライアントの自動運転の決まり（ClientCheck.cs）・信号制御盤の鎖錠の決まり（RelayCheck.cs）・残した在線の進路（GhostCheck.cs）・進路に入る向き（RouteEntryCheck.cs）・接近案内の並び（ArrivalsCheck.cs）・
        // 車両モニターの端末の登録（MonitorDevicesCheck.cs）・端末の操作（MonitorControlCheck.cs）・ドアが開いている側（OpenDoorSidesCheck.cs）・車掌の守る速度（CrewSpeedCapCheck.cs）・号車ごとの空調と行先表示（CarMonitorsCheck.cs）・車両の検査と休車（CarInspectCheck.cs）・お客様向けの編成（PassengerCarsCheck.cs）・ウィンドウの縦横比（AspectResizeCheck.cs）・駅係員のウィンドウの大きさ（StationDeviceSizeCheck.cs）も一緒に見る（数秒）
        if (args.Contains("--relay")) return Math.Max(RelayCheck.Run(FindRoot()), Math.Max(GhostCheck.Run(FindRoot()), RouteEntryCheck.Run(FindRoot())));   // 信号制御盤と、盤の進路へ入る列車だけ（盤を直している間に使う）
        if (args.Contains("--section-direction")) return SectionDirectionCheck.Run(FindRoot()); // 単線区間の方向だけ
        if (args.Contains("--platform-stop")) return PlatformStopCheck.Run(FindRoot(), args.Contains("--list")); // 番線の停止位置だけ
        if (args.Contains("--point-locks")) return PointLockCheck.Run(FindRoot()); // 転てつ器の鎖錠だけ
        if (args.Contains("--opposing")) return new[] { SectionDirectionCheck.Run(FindRoot()), PanelOpposingCheck.Run(FindRoot()), OpposingRouteCheck.Run(FindRoot()) }.Max(); // 向かい合う出発・競合する進路だけ
        if (args.Contains("--far")) return FarTrainCheck.Run(FindRoot()); // 先の列車への指示だけ
        if (args.Contains("--runon")) return RunOnCheck.Run(FindRoot()); // 赤山町に着いた列車の引き継ぎだけ
        if (args.Contains("--takeover")) return TakeoverCheck.Run(FindRoot()); // 自動運転の列車とユーザーの引き継ぎだけ
        if (args.Contains("--yard-takeover")) return YardTakeoverCheck.Run(FindRoot()); // 引上線に残った在線の引き継ぎだけ
        if (args.Contains("--yard-shunt")) return YardShuntCheck.Run(FindRoot()); // 引上げ線への出現・特発臨の構内入換だけ
        if (args.Contains("--handover")) return Math.Max(HandoverTalkCheck.Run(FindRoot()), HandoverDeskCheck.Run(FindRoot())); // 引き継ぎの会話と交代だけ
        if (args.Contains("--data")) return new[] { ClientCheck.Run(), PointLockCheck.Run(FindRoot()), PlatformStopCheck.Run(FindRoot()), AiTrainMotionCheck.Run(FindRoot()), SpeedRestrictionCheck.Run(FindRoot()), AutoConductorStopsCheck.Run(FindRoot()), JoukouPushCheck.Run(), RelayCheck.Run(FindRoot()), GhostCheck.Run(FindRoot()), RunOnCheck.Run(FindRoot()), TakeoverCheck.Run(FindRoot()), YardTakeoverCheck.Run(FindRoot()), YardShuntCheck.Run(FindRoot()), RouteEntryCheck.Run(FindRoot()), ArrivalsCheck.Run(FindRoot()), TokuhatsuRecordCheck.Run(FindRoot()), RadioBandCheck.Run(FindRoot()), RadioOrderCheck.Run(), ProtectionCheck.Run(FindRoot()), StationDeviceCheck.Run(FindRoot()), DutyEditCheck.Run(FindRoot()), MonitorDevicesCheck.Run(), MonitorControlCheck.Run(), OpenDoorSidesCheck.Run(), CrewSpeedCapCheck.Run(), CarMonitorsCheck.Run(FindRoot()), CarInspectCheck.Run(FindRoot()), PassengerCarsCheck.Run(FindRoot()), AspectResizeCheck.Run(), StationDeviceSizeCheck.Run(), FarTrainCheck.Run(FindRoot()), BoxDiagramCheck.Run(FindRoot()), ConductorAttendCheck.Run(FindRoot()), ResponseCacheCheck.Run(), HandoverTalkCheck.Run(FindRoot()), HandoverDeskCheck.Run(FindRoot()), JamAlertCheck.Run(FindRoot()), PanelOpposingCheck.Run(FindRoot()), SectionDirectionCheck.Run(FindRoot()), CallOnCoupleCheck.Run(FindRoot()), StationReleaseCheck.Run(FindRoot()), PendingOrderCheck.Run(FindRoot()), WaitingTrainCheck.Run(FindRoot()), SkippedTrainCheck.Run(FindRoot()), OpposingRouteCheck.Run(FindRoot()), OudiaCheck.Run(FindRoot()), PhoneBookCheck.Run(FindRoot()), RunCurveCheck.Run(), DataCheck.Run(FindRoot()) }.Max();
        if (args.Contains("--client")) return ClientCheck.Run(); // クライアントの自動運転の決まりだけ
        if (args.Contains("--phones")) return PhoneBookCheck.Run(FindRoot()); // 内線の番号帳と、番号ごとの電話だけ
        if (args.Contains("--conductor-stops")) return AutoConductorStopsCheck.Run(FindRoot()); // 自動車掌の止まる駅と開く側だけ
        if (args.Contains("--ai-motion")) return AiTrainMotionCheck.Run(FindRoot()); // 駅係員に映す自動運転列車だけ
        if (args.Contains("--speed-restriction")) return SpeedRestrictionCheck.Run(FindRoot()); // 速度規制だけ
        if (args.Contains("--joukou")) return JoukouPushCheck.Run(); // 乗降促進のボタンだけ
        if (args.Contains("--opposing-routes")) return OpposingRouteCheck.Run(FindRoot()); // 反対向きの進路の鎖錠と、ダイヤの待避だけ
        if (args.Contains("--skipped")) return SkippedTrainCheck.Run(FindRoot()); // 差し替えで飛ばした列車・打ち切った列車の続きだけ
        if (args.Contains("--waiting")) return WaitingTrainCheck.Run(FindRoot()); // 出現待ち・折り返し・組の進路だけ
        if (args.Contains("--pending-order")) return PendingOrderCheck.Run(FindRoot()); // 出現前の列車を入れた走行順だけ
        if (args.Contains("--order-forecast")) return OrderForecastCheck.Run(FindRoot()); // 走行順を並べ替えたあとの見込みの線だけ
        if (args.Contains("--cars")) return CarInspectCheck.Run(FindRoot()); // 車両の検査と休車だけ
        if (args.Contains("--jam")) return JamAlertCheck.Run(FindRoot()); // 詰まりの警告だけ
        if (args.Contains("--through")) return ThroughWithDepartCheck.Run(FindRoot()); // 大道寺の下り出発と江ノ原信号場の通過だけ
        if (args.Contains("--oudia")) return OudiaCheck.Run(FindRoot(), args.SkipWhile(a => a != "--oudia").Skip(1).ToArray()); // OuDiaSecond との変換だけ（.oud2 を渡すと、そのファイルの違いを出す）
        if (args.Contains("--callon")) return CallOnCoupleCheck.Run(FindRoot()); // 誘導てこと連結だけ
        if (args.Contains("--opposing")) return PanelOpposingCheck.Run(FindRoot()); // 単線の片方だけを盤で扱うときの出発だけ
        if (args.Contains("--station-release")) return StationReleaseCheck.Run(FindRoot()); // 人間卒業モードの区間の自動退勤だけ
        if (args.Contains("--cache")) return ResponseCacheCheck.Run(); // API の応答のキャッシュだけ
        if (args.Contains("--radio")) return Math.Max(RadioBandCheck.Run(FindRoot()), RadioOrderCheck.Run()); // 列車無線の帯域と「抑止」の読み方だけ
        if (args.Contains("--protection")) return ProtectionCheck.Run(FindRoot()); // 防護無線の確認（警報音を小さくする）だけ
        if (args.Contains("--station-devices")) return StationDeviceCheck.Run(FindRoot()); // 駅の非常停止ボタンとトランシーバーだけ
        // 今ある食い違いを、data-known.txt に書く形（タブ区切り）で出す（わざとと決めたものを写すため）
        if (args.Contains("--data-list"))
        {
            foreach (var f in DataCheck.Check(FindRoot()).Where(f => f.Kind == "食い違い"))
                Console.WriteLine($"{f.Rule}	{f.Station}	{f.Name}");
            return 0;
        }

        var opt = Options.Parse(args);
        if (opt == null) return 2;
        if (ClientCheck.Run() != 0 || RelayCheck.Run(FindRoot()) != 0 || GhostCheck.Run(FindRoot()) != 0 || RunOnCheck.Run(FindRoot()) != 0 || RouteEntryCheck.Run(FindRoot()) != 0) return 1;

        var root = FindRoot();
        CleanOldTemp();
        var serverDir = opt.ServerDir ?? BuildServer(root);
        if (serverDir == null) return 2;
        var known = Known.Load(Path.Combine(root, "Gokko.Tests", "known.txt"));
        var outDir = Path.GetFullPath(opt.OutDir ?? Path.Combine(root, "Gokko.Tests", "out"));
        Directory.CreateDirectory(outDir);

        // 走らせる場面: 時間帯を指定したら、その時間帯をダイヤどおりに。指定がなければ、既定の場面を全部（Scenarios.cs）
        var scenarios = opt.Slices != null ? opt.Slices.Select(s => Scenario.Plain(s, opt.Minutes)).ToList() : Scenario.All(opt.Minutes);
        if (opt.Only != null) scenarios = scenarios.Where(s => s.Name.Contains(opt.Only) || s.Slice == opt.Only).ToList();
        if (opt.SelfTest) scenarios = [Scenario.Plain("17:30", Math.Max(opt.Minutes, 30))];
        if (opt.Shard is var (shard, shards) && shards > 1) scenarios = Shard(scenarios, shard, shards);
        if (scenarios.Count == 0) { Console.WriteLine("走らせる場面がありません"); return 2; }

        Console.WriteLine($"走らせて確かめる試験: {scenarios.Count}つの場面、{opt.Speed}倍速、同時に {opt.Parallel}本");
        foreach (var s in scenarios) Console.WriteLine($"  ・{s.Slice} から {s.Minutes}分 {s.Name}（{s.About}）");
        var gate = new SemaphoreSlim(opt.Parallel);
        var port = opt.Port;
        var runs = scenarios.Select(async (scenario, i) =>
        {
            await gate.WaitAsync();
            try { return await new Run(scenario, opt, serverDir, outDir, port + i).GoAsync(); }
            finally { gate.Release(); }
        }).ToList();
        var results = await Task.WhenAll(runs);

        // まとめ
        var failed = 0;
        Console.WriteLine();
        foreach (var r in results)
        {
            // 既知の不具合を再現する場面は、破った決まりを全部「分かっている」にする
            var issue = r.Scenario.KnownIssue;
            // 場面が起きると見込んでいる破り（Scenario.Expected。わざと遅らせた列車を消す など）も「分かっている」にする
            bool Expected(Violation v) => r.Scenario.Expected?.Any(e => e.Rule == v.Rule && (e.Train == "*" || e.Train == v.Train)) == true;
            var fresh = issue != null ? new List<Violation>() : r.Violations.Where(v => !known.Covers(v) && !Expected(v)).ToList();
            var old = r.Violations.Count - fresh.Count;
            // 列車が1本も出なかった場面は、決まりを何も見ていないので落とす（サーバー・時計・自動運転列車が動いていない）
            var noTrains = r.TrainsSeen == 0;
            Console.WriteLine($"== {r.Scenario.Slice} から {r.Scenario.Minutes}分 {r.Scenario.Name}: 列車 {r.TrainsSeen}本、破った決まり {fresh.Count}件" + (old > 0 ? $"（ほかに、分かっているもの {old}件）" : "")
                              + (r.Error != null ? $"　※ {r.Error}" : "") + (noTrains ? "　※ 列車が1本も出ませんでした（決まりを見ていません）" : ""));
            foreach (var v in fresh) Console.WriteLine($"  ✗ [{v.Rule}] {v.GameTime} {v.Train} {v.Text}");
            foreach (var v in r.Violations.Where(v => issue != null || known.Covers(v) || Expected(v)))
                Console.WriteLine($"  （{(Expected(v) && issue == null && !known.Covers(v) ? "場面の見込みどおり" : "分かっている")}）[{v.Rule}] {v.GameTime} {v.Train} {v.Text}");
            foreach (var c in r.Counts) Console.WriteLine($"  （数）{c}");
            if (issue != null)
                Console.WriteLine(r.Violations.Count > 0 ? $"  ※ 既知の不具合の場面です: {issue}"
                    : "  ※ 既知の不具合の場面ですが、今回は決まりを破りませんでした。直ったなら、Scenarios.cs のこの場面の KnownIssue を外してください");
            if (fresh.Count > 0 || r.Error != null || noTrains) failed++;
        }
        // 自分でビルドしたサーバーは消す（--server で渡されたものは残す）
        if (opt.ServerDir == null) TryDeleteDir(serverDir);
        Console.WriteLine();
        if (opt.SelfTest)
        {
            var caught = results.Any(r => r.Violations.Any(v => v.Rule == "詰まり"));
            Console.WriteLine(caught ? "確かめ 合格: わざと入れた抑止を「詰まり」として捕まえました" : "確かめ 不合格: わざと入れた抑止を捕まえられませんでした（試験が効いていません）");
            return caught ? 0 : 1;
        }
        Console.WriteLine(failed == 0 ? "合格: 決まりを破った所はありません" : $"不合格: {failed}つの場面で決まりを破りました。記録は {outDir} にあります");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>リポジトリのいちばん上（Gokko.Server のあるフォルダ）。</summary>
    private static string FindRoot()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Gokko.Server"))) dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }

    /// <summary>試験の作業の置き場（TEMP の下）。</summary>
    public static string TempRoot => Path.Combine(Path.GetTempPath(), "gokko-tests");

    /// <summary>前の試験が残した作業のフォルダ（途中で止めた・消せなかったもの）のうち、1日より古いものを消す。走っている最中のほかの試験のものは消さない。</summary>
    private static void CleanOldTemp()
    {
        if (!Directory.Exists(TempRoot)) return;
        foreach (var dir in Directory.GetDirectories(TempRoot))
        {
            var name = Path.GetFileName(dir);
            if (!name.StartsWith("run-", StringComparison.Ordinal) && !name.StartsWith("server-", StringComparison.Ordinal)) continue;
            if (Directory.GetLastWriteTimeUtc(dir) > DateTime.UtcNow.AddDays(-1)) continue;
            TryDeleteDir(dir);
        }
    }

    /// <summary>フォルダを消す。サーバーを止めた直後はファイルがつかまれていることがあるので、少し待って何回か試す。消せなくても止めない。</summary>
    public static void TryDeleteDir(string dir)
    {
        for (var i = 0; i < 5 && Directory.Exists(dir); i++)
        {
            try { Directory.Delete(dir, true); return; }
            catch (Exception) when (i < 4) { Thread.Sleep(500); }
            catch (Exception) { Console.WriteLine($"  （作業のフォルダを消せませんでした: {dir}）"); }
        }
    }

    /// <summary>サーバーをビルドして、出力先のフォルダを返す（失敗したら null）。</summary>
    private static string? BuildServer(string root)
    {
        var outDir = Path.Combine(Program.TempRoot, "server-" + Guid.NewGuid().ToString("N")[..8]);
        Console.WriteLine("サーバーをビルドしています…");
        var p = Process.Start(new ProcessStartInfo("dotnet", $"build \"{Path.Combine(root, "Gokko.Server")}\" -c Release -nologo -v q -o \"{outDir}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        })!;
        var text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode == 0) return outDir;
        Console.WriteLine("サーバーのビルドに失敗しました");
        Console.WriteLine(text);
        TryDeleteDir(outDir);
        return null;
    }
}

public sealed record Options(List<string>? Slices, int Minutes, double Speed, int Parallel, int Port, string? ServerDir, string? OutDir, bool SelfTest, string? Only, (int Shard, int Shards)? Shard = null)
{
    public static Options? Parse(string[] args)
    {
        List<string>? slices = null;
        string? only = null;
        int minutes = 60, parallel = 5, port = 5210;
        double speed = 8;
        string? server = null, outDir = null;
        var selfTest = false;
        (int, int)? shard = null;
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i])
            {
                case "--slices": slices = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(); break;
                case "--minutes": minutes = int.Parse(Next()); break;
                case "--speed": speed = double.Parse(Next()); break;
                case "--parallel": parallel = Math.Max(1, int.Parse(Next())); break;
                case "--port": port = int.Parse(Next()); break;
                case "--server": server = Next(); break;
                case "--out": outDir = Next(); break;
                // 試験そのものの確かめ: 走っている列車を1本わざと抑止して、「詰まり」を捕まえられるかを見る（捕まえたら合格）
                case "--selftest": selfTest = true; break;
                // 名前にこの言葉を含む場面（または、この時刻から始まる場面）だけ走らせる
                case "--only": only = Next(); break;
                // 場面を組に分けて、その1組だけ走らせる（「2/4」なら、4組に分けた2組目）。GitHub で組ごとに同時に走らせるため
                case "--shard":
                    if (Next().Split('/') is [var a, var b] && int.TryParse(a, out var k) && int.TryParse(b, out var n) && n >= 1 && k >= 1 && k <= n) { shard = (k, n); break; }
                    Console.WriteLine("--shard は「2/4」の形で書いてください（4組に分けた2組目）");
                    return null;
                default:
                    Console.WriteLine("使い方: dotnet run --project Gokko.Tests -- [--data] [--only 抑止] [--shard 2/4] [--slices 07:30,17:30] [--minutes 60] [--speed 8] [--parallel 3] [--server ビルド済みのフォルダ] [--out 記録の置き場]");
                    return null;
            }
        }
        return new Options(slices, minutes, speed, parallel, port, server, outDir, selfTest, only, shard);
    }
}

/// <summary>破った決まり1件。</summary>
public sealed record Violation(string Rule, string GameTime, string Train, string Text);

public sealed record RunResult(Scenario Scenario, int TrainsSeen, List<Violation> Violations, string? Error, List<string> Counts);

/// <summary>1つの場面を走らせる（サーバー1つ）。</summary>
public sealed class Run(Scenario scenario, Options opt, string serverDir, string outDir, int port)
{
    private const string Key = "sim-test-key"; // 手元で起動する試験用のサーバーだけで使う管理キー
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly StringBuilder _serverLog = new();

    public async Task<RunResult> GoAsync()
    {
        var name = scenario.Folder;
        var slice = scenario.Slice;
        var ops = new List<string>();
        var work = Path.Combine(Program.TempRoot, $"run-{name}-{Guid.NewGuid().ToString("N")[..6]}");
        CopyDir(serverDir, work);
        // 前の記録・名簿は持ち込まない
        foreach (var f in Directory.GetFiles(Path.Combine(work, "Data"), "Crew.*")) File.Delete(f);
        if (Directory.Exists(Path.Combine(work, "logs"))) Directory.Delete(Path.Combine(work, "logs"), true);
        scenario.PrepareData?.Invoke(Path.Combine(work, "Data"));

        var url = $"http://127.0.0.1:{port}";
        var psi = new ProcessStartInfo("dotnet", $"Gokko.Server.dll --urls {url} --Gokko:AdminKey={Key} --Gokko:Random:Enabled=false")
        {
            WorkingDirectory = work, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        using var server = Process.Start(psi)!;
        server.OutputDataReceived += (_, e) => { if (e.Data != null) lock (_serverLog) _serverLog.AppendLine(e.Data); };
        server.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_serverLog) _serverLog.AppendLine(e.Data); };
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();
        _http.DefaultRequestHeaders.Add("X-Admin-Key", Key);

        var rules = new Rules { LoopTracks = LoopTracks(work), Speed = opt.Speed, DepTimes = DepTimes(work) };
        string? error = null;
        try
        {
            if (!await WaitUpAsync(url)) throw new InvalidOperationException("サーバーが起動しませんでした");
            await PostAsync(url, "mode", new { dia = true });
            await PostAsync(url, "clock", new { time = slice + ":00", running = true });
            await PostAsync(url, "clock", new { speed = opt.Speed });
            await PostAsync(url, "ai-trains/mode", new { on = true });

            // 場面の長さ・操作の時刻は、サーバーのロープレ時刻で数える（実際の時間×速さで数えると、サーバーの時計とずれる）。
            // 進んだ分は、在線位置の答えの gameTime から足していく。10分より大きく飛んだ分（場面がロープレ時刻を設定し直した）は足さない
            var gameSeconds = scenario.Minutes * 60.0;
            var limitSeconds = gameSeconds / opt.Speed * 2 + 60; // ロープレ時刻が進まないときの打ち切り（実際の時間）
            double elapsed = 0;
            var lastDaySec = Rules.TryParseTime(slice, out var startSec) ? startSec : -1; // 設定した始めの時刻から数える
            var started = Stopwatch.StartNew();
            var injected = !opt.SelfTest;
            await using var driver = new Driver(_http, url, text => { lock (ops) ops.Add(text); }, DoubleTrackStations(work), rules.NoteOperation,
                kind => ReadLogs(work, kind), () => rules.Departures);
            var steps = new Queue<Step>(scenario.Steps.OrderBy(x => x.At));
            while (elapsed < gameSeconds)
            {
                await Task.Delay(1000);
                if (server.HasExited) throw new InvalidOperationException("サーバーが止まりました");
                if (started.Elapsed.TotalSeconds > limitSeconds)
                    throw new InvalidOperationException($"ロープレ時刻が進みません（実際の時間で {limitSeconds:0}秒たっても {elapsed / 60:0.0}分しか進んでいません）");
                if (!injected && started.Elapsed.TotalSeconds > 20) injected = await InjectHoldAsync(url);
                // 場面の操作: 始めてからのロープレ時刻の分になったら入れる
                while (steps.Count > 0 && elapsed / 60 >= steps.Peek().At)
                {
                    var step = steps.Dequeue();
                    lock (ops) ops.Add($"[{step.At}分] {step.Text}");
                    // 場面の確かめ（操作の中で投げた例外）に失敗しても、最後まで走らせて決まりを見続ける（詰まりなども捕まえるため）
                    try { await step.Do(driver); }
                    catch (Exception stepError)
                    {
                        error ??= $"[{step.At}分] {step.Text}: {stepError.Message}";
                        lock (ops) ops.Add($"  ✗ {stepError.Message}");
                    }
                }
                // 在線位置（ロープレ時刻）を読み始めてから、自動運転列車の一覧の答えが返るまでの実際の時間（決まり「早発」の、出たのを見た時刻の上の端に足す）
                var readClock = Stopwatch.StartNew();
                var tid = await _http.GetFromJsonAsync<JsonElement>($"{url}/api/tid/state");
                if (tid.TryGetProperty("gameTime", out var gt) && gt.ValueKind == JsonValueKind.String && Rules.TryParseTime(gt.GetString() ?? "", out var daySec))
                {
                    if (lastDaySec >= 0)
                    {
                        var delta = daySec - lastDaySec;
                        if (delta < -12 * 3600) delta += 86400; // 0時をまたいだ
                        if (delta is >= 0 and <= 600) elapsed += delta;
                    }
                    lastDaySec = daySec;
                }
                var ai = await _http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/ai-trains");
                var aiLag = readClock.Elapsed.TotalSeconds;
                var dia = await _http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/diagram");
                rules.Observe(tid, ai, dia, aiLag);
                // 司令員が出勤している（していた）場面だけ、列車別設定も読んで、司令員が入れていない指示の変化を見る
                var onDuty = Rules.DispatcherCount(await _http.GetFromJsonAsync<JsonElement>($"{url}/api/tid/crew/role-attendance")) > 0;
                rules.ObserveJams(dia, onDuty);
                rules.ObservePassLoop(await _http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/routes"));
                if (onDuty || rules.WatchesDispatch)
                {
                    rules.ObserveDispatch(onDuty, await _http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/routes"), dia);
                    rules.ObserveEvents(await _http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/state"));
                }
                rules.ObserveAutoDispatch(await _http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/auto-dispatch"));
            }
            rules.Finish();
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            try { if (!server.HasExited) server.Kill(true); } catch { }
            server.WaitForExit(5000);
        }

        string log;
        lock (_serverLog) log = _serverLog.ToString();
        rules.CheckServerLog(log);
        // 進路の記録・出来事の記録のファイル（「司令員不在」の手当て・ダイヤどおりの場面で順を外した数）
        rules.CheckRecords(ReadLogs(work, "routes"), ReadLogs(work, "incidents"), plain: scenario.Steps.Count == 0 && !opt.SelfTest);
        rules.ExcuseUnstuck();

        // 記録を残す（破った決まりがあったときに、あとから調べられるように）
        var keep = Path.Combine(outDir, name);
        if (Directory.Exists(keep)) Directory.Delete(keep, true);
        Directory.CreateDirectory(keep);
        File.WriteAllText(Path.Combine(keep, "server.log"), log);
        File.WriteAllLines(Path.Combine(keep, "violations.txt"), rules.Violations.Select(v => $"[{v.Rule}] {v.GameTime} {v.Train} {v.Text}")
            .Concat(rules.Excused.Select(v => $"（破りにしない: 司令員不在で詰まりをほどいた）[{v.Rule}] {v.GameTime} {v.Train} {v.Text}"))
            .Concat(rules.Counts.Select(c => $"（数）{c}"))
            .Concat(error != null ? [$"（場面の確かめに失敗・走らせられなかった）{error}"] : Array.Empty<string>())
            .Concat(rules.TrainsSeen == 0 ? ["（列車が1本も出ませんでした。決まりを見ていません）"] : Array.Empty<string>()));
        File.WriteAllLines(Path.Combine(keep, "operations.txt"), ops); // 入れた操作（どの列車に何をしたか）
        var logs = Path.Combine(work, "logs");
        if (Directory.Exists(logs))
            foreach (var f in Directory.GetFiles(logs)) File.Copy(f, Path.Combine(keep, Path.GetFileName(f)), true);
        Program.TryDeleteDir(work);

        Console.WriteLine($"  {slice} から {scenario.Minutes}分 {scenario.Name} … 終わり（列車 {rules.TrainsSeen}本・破った決まり {rules.Violations.Count}件）");
        foreach (var o in ops) Console.WriteLine($"      {o}");
        foreach (var v in rules.Excused) Console.WriteLine($"      （破りにしない: 司令員不在で詰まりをほどいた）[{v.Rule}] {v.GameTime} {v.Train} {v.Text}");
        return new RunResult(scenario, rules.TrainsSeen, rules.Violations, error, rules.Counts);
    }

    /// <summary>サーバーの記録のファイル（logs/種類-yyyyMMdd.log。routes＝進路の記録、incidents＝出来事の記録）を、日付の順につないで読む。サーバーが書いている途中でも読む。</summary>
    private static string ReadLogs(string work, string kind)
    {
        var dir = Path.Combine(work, "logs");
        if (!Directory.Exists(dir)) return "";
        var sb = new StringBuilder();
        foreach (var f in Directory.GetFiles(dir, $"{kind}-*.log").Order(StringComparer.Ordinal))
        {
            try
            {
                using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                sb.Append(reader.ReadToEnd());
            }
            catch (IOException) { /* 読めないファイルは飛ばす */ }
        }
        return sb.ToString();
    }

    /// <summary>試験そのものの確かめ用: 走っている列車を1本、2つ先の駅で抑止する（外さない）。入れられたら true。</summary>
    private async Task<bool> InjectHoldAsync(string url)
    {
        var routes = await _http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/routes");
        foreach (var t in routes.GetProperty("trains").EnumerateArray())
        {
            var stations = t.GetProperty("stations").EnumerateArray().ToList();
            if (stations.Count < 4) continue;
            var train = t.GetProperty("train").GetString();
            var station = stations[1].GetProperty("stationId").GetString();
            await PostAsync(url, "route/hold", new { train, station, hold = true });
            Console.WriteLine($"  （確かめ）{train} を {stations[1].GetProperty("name").GetString()} で抑止しました。「詰まり」が出れば、試験は効いています");
            return true;
        }
        return false;
    }

    /// <summary>複線の駅（サーバーのデータ Stations.json から）。</summary>
    /// <summary>待避線（RouteRules.json の passingStations）。駅 → 下り・上りの待避線の番線。</summary>
    private static Dictionary<string, (int Down, int Up)> LoopTracks(string serverDir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(serverDir, "Data", "RouteRules.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return doc.RootElement.GetProperty("passingStations").EnumerateArray()
            .ToDictionary(p => p.GetProperty("station").GetString() ?? "", p => (p.GetProperty("下り").GetInt32(), p.GetProperty("上り").GetInt32()));
    }

    /// <summary>
    /// ダイヤ（Timetable.json）の止まる駅（停・運停）の発車時刻。列番 → 駅名（在線位置の駅名。LineData.json の stations）→ その日の秒。
    /// 発車時刻がなければ着の時刻（自動運転列車と同じ）。終着の駅は入れない。決まり「早発」が使う。
    /// </summary>
    private static Dictionary<string, Dictionary<string, double>> DepTimes(string serverDir)
    {
        var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        using var line = JsonDocument.Parse(File.ReadAllText(Path.Combine(serverDir, "Data", "LineData.json")), opts);
        var names = line.RootElement.GetProperty("stations").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? p.Name);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(serverDir, "Data", "Timetable.json")), opts);
        var map = new Dictionary<string, Dictionary<string, double>>();
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        foreach (var t in doc.RootElement.GetProperty("trains").EnumerateArray())
        {
            var stops = t.GetProperty("stops").EnumerateArray().ToList();
            var deps = new Dictionary<string, double>();
            foreach (var s in stops.Take(stops.Count - 1))
            {
                if (S(s, "stop") is not ("停" or "運停") || S(s, "st") is not { } st || !names.TryGetValue(st, out var name)) continue;
                if ((S(s, "dep") ?? S(s, "arr")) is { } time && Rules.TryParseTime(time, out var sec)) deps[name] = sec;
            }
            if (deps.Count > 0 && S(t, "number") is { } number) map[number] = deps;
        }
        return map;
    }

    private static HashSet<string> DoubleTrackStations(string serverDir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(serverDir, "Data", "Stations.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return doc.RootElement.EnumerateArray()
            .Where(s => s.TryGetProperty("track", out var t) && t.GetString() == "複線")
            .Select(s => s.GetProperty("id").GetString() ?? "").ToHashSet();
    }

    private async Task<bool> WaitUpAsync(string url)
    {
        for (var i = 0; i < 60; i++)
        {
            try { if ((await _http.GetAsync($"{url}/api/clock")).IsSuccessStatusCode) return true; }
            catch { }
            await Task.Delay(500);
        }
        return false;
    }

    private async Task PostAsync(string url, string path, object body)
    {
        var res = await _http.PostAsJsonAsync($"{url}/api/admin/{path}", body);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"{path} が {(int)res.StatusCode} を返しました");
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to), true);
    }
}

/// <summary>破ってもよいと分かっているもの（known.txt）。1行に「決まりの名前 TAB 列番か * TAB 本文に含まれる言葉」。# から後ろは説明。</summary>
public sealed class Known
{
    private readonly List<(string Rule, string Train, string Part)> _items = new();

    public static Known Load(string path)
    {
        var k = new Known();
        if (!File.Exists(path)) return k;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = Regex.Replace(raw, "#.*$", "").Trim();
            if (line.Length == 0) continue;
            var p = line.Split('\t', StringSplitOptions.TrimEntries);
            k._items.Add((p[0], p.Length > 1 ? p[1] : "*", p.Length > 2 ? p[2] : ""));
        }
        return k;
    }

    public bool Covers(Violation v) =>
        _items.Any(x => x.Rule == v.Rule && (x.Train == "*" || x.Train == v.Train) && (x.Part.Length == 0 || v.Text.Contains(x.Part)));
}
