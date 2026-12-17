using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>編成の中の1両の空調の設定と室温（Data/CarMonitor.json）。</summary>
public sealed class CarSetting
{
    public AcMode Mode { get; set; }
    public double Target { get; set; } = 26;
    public bool Fan { get; set; }
    public double Temp { get; set; }
}

/// <summary>起こした故障1件（原因は運転士・車掌には出さない）。故障は編成番号と編成の中の何両目かに付く。</summary>
public sealed class FaultRec
{
    public long Id { get; set; }
    public string Train { get; set; } = "";
    public string Unyo { get; set; } = "";
    public string Set { get; set; } = "";
    /// <summary>編成の中の何両目か（1〜）。</summary>
    public int Index { get; set; }
    /// <summary>起こしたときの号車（表示用）。</summary>
    public int Car { get; set; }
    public string Cause { get; set; } = "";
    public int Days { get; set; }
    public FaultStage Stage { get; set; }
    public string StartedGameTime { get; set; } = "";
    public DateTime? ResetAtUtc { get; set; }
    /// <summary>修繕へ回したか（回したあとも、その日のうちはその編成に乗ると故障のまま出る）。</summary>
    public bool Repaired { get; set; }
    [JsonIgnore] public DateTime? AbsentSinceUtc { get; set; }
}

/// <summary>CarMonitor.json の中身。空調の設定のほか、故障・故障の設定・外気温の手の値・くじの結果も入る。</summary>
public sealed class MonitorData
{
    public Dictionary<string, CarSetting> Sets { get; set; } = new();
    public List<FaultRec> Faults { get; set; } = new();
    public long NextFaultId { get; set; } = 1;
    /// <summary>原因ごとの修繕日数（既定から変えたもの）。</summary>
    public Dictionary<string, int> RepairDays { get; set; } = new();
    public bool RandomEnabled { get; set; }
    public double EveryDays { get; set; } = 2.5;
    /// <summary>外気温の手の値（null なら自動）。</summary>
    public double? Outside { get; set; }
    /// <summary>最後に見た日（CarAssign の何日目か）。</summary>
    public int LastDay { get; set; }
    /// <summary>くじを決めた日。</summary>
    public int LotteryDay { get; set; }
    public bool LotteryToday { get; set; }
    public double LotteryTargetMinutes { get; set; }
    public double LotteryAccumMinutes { get; set; }
    public bool LotteryDone { get; set; }
}

/// <summary>
/// 号車ごとの空調の設定と室温（運転士・車掌・添乗のモニター）。1秒ごとに、動いている列車の室温を動かす。
/// 設定は編成番号＋編成の中の何両目かごとに覚える（Data/CarMonitor.json）。編成番号のない車両・割り当てのない列車・
/// ゲームの両数と割り当ての両数が違う列車は、運行番号（なければ列番）ごとの仮の置き場（メモリだけ、その日だけ）。
/// ロックの中からほかのサービスのロックは取らない（CarAssign・PlayerRegistry の値はロックの外で読む）。
/// </summary>
public sealed class CarMonitors : BackgroundService
{
    public const string FileName = "CarMonitor.json";
    private const string TempPrefix = "仮:";
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>東京くらいの月ごとの平均気温（1月から）。</summary>
    private static readonly double[] MonthMean = [5.4, 6.1, 9.4, 14.6, 19.5, 22.7, 26.4, 27.5, 23.8, 18.2, 12.5, 7.6];

    /// <summary>列車1本の、号車の並び（1号車から）。</summary>
    public sealed record Layout(string Train, string? Unyo, IReadOnlyList<Slot> Slots, bool Reversed, IReadOnlyList<int?> Loads);
    /// <summary>1両: 設定の置き場のキー、編成番号（なければ null）、編成の中の何両目か。</summary>
    public sealed record Slot(string Key, string? Set, int Index);

    private readonly PlayerRegistry _players;
    private readonly CarAssign _cars;
    private readonly GameClock _clock;
    private readonly RailData _rail;
    private readonly CrewRelay _relay;
    private readonly string _path;
    private readonly ILogger<CarMonitors> _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, CarSetting> _temp = new();
    private MonitorData _data = new();
    private Dictionary<string, Layout> _layouts = new();
    private DateTime _savedUtc = DateTime.UtcNow;
    private bool _tempDirty;
    private long _lastStep;

    public CarMonitors(PlayerRegistry players, CarAssign cars, GameClock clock, RailData rail, CrewRelay relay, string dataDir, ILogger<CarMonitors> log)
    {
        _players = players;
        _cars = cars;
        _clock = clock;
        _rail = rail;
        _relay = relay;
        _path = Path.Combine(dataDir, FileName);
        _log = log;
        Load();
    }

    /// <summary>設定・故障の記録を読み書きするときのロック（TrainFaults も同じロックを使う）。</summary>
    public object Lock => _lock;

    /// <summary>記録の中身（<see cref="Lock"/> の中で読み書きし、変えたら <see cref="Save"/>）。</summary>
    public MonitorData Data => _data;

    // ---- 記録 ----

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            _data = JsonSerializer.Deserialize<MonitorData>(File.ReadAllText(_path, Encoding.UTF8), Json) ?? new MonitorData();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "{File} を読めませんでした（初めから始めます。元のファイルは .bad に残します）", FileName);
            try { File.Move(_path, _path + ".bad", overwrite: true); } catch { }
            _data = new MonitorData();
        }
    }

    /// <summary>書き出す（<see cref="Lock"/> の中で呼ぶ）。</summary>
    public void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_data, Json), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
            _savedUtc = DateTime.UtcNow;
            _tempDirty = false;
        }
        catch (Exception ex) { _log.LogWarning(ex, "{File} に保存できませんでした", FileName); }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        lock (_lock) Save();
    }

    // ---- 外気温 ----

    /// <summary>今の外気温。手の値があればそれ、なければ月ごとの平均に、ロープレ時刻の1日の揺れ（14時ごろ最高・±4）を足す。</summary>
    public double OutsideNow()
    {
        double? manual;
        lock (_lock) manual = _data.Outside;
        if (manual is { } m) return m;
        var month = DateTime.UtcNow.AddHours(9).Month;
        var mean = MonthMean[month - 1];
        return _clock.Now is { } t ? mean + 4 * Math.Cos((t.TotalHours - 14) / 24 * 2 * Math.PI) : mean;
    }

    // ---- 列車の号車の並び ----

    private static string Key(string? train) => RailData.NormalizeTrain(train);

    /// <summary>モデル名の数字の頭（"5320形" "5320" → 5320、"4000R形" → 4000）。</summary>
    private static string Head(string? model)
    {
        var s = (model ?? "").Trim();
        var n = 0;
        while (n < s.Length && char.IsAsciiDigit(s[n])) n++;
        return s[..n];
    }

    /// <summary>下り（奇数の列番）なら true。数字がなければ true。</summary>
    private static bool IsDown(string train)
    {
        var digits = new string(train.Where(char.IsAsciiDigit).ToArray());
        return digits.Length == 0 || (digits[^1] - '0') % 2 == 1;
    }

    /// <summary>列車の号車の並びを作る（CarAssign を読むので、ロックの外で呼ぶ）。</summary>
    private Layout? BuildLayout(PlayerInfo p)
    {
        var train = Key(p.TrainNumber);
        if (train.Length == 0) return null;
        var unyo = _rail.DiaOf(train)?.Unyo ?? Gokko.Common.Unyo.FromTrain(train);
        var assign = _cars.OfTrain(train, unyo);
        var slots = new List<(string? Set, int Index, string Model)>();
        if (assign != null)
            foreach (var part in assign.Parts)
                for (var k = 1; k <= part.Cars; k++) slots.Add((part.Set, k, part.Model));
        var game = p.CarModels;
        var count = game.Length > 0 ? game.Length : slots.Count;
        if (count == 0) return null;
        var matched = slots.Count == count;
        var temp = unyo ?? train;
        var list = new List<Slot>(count);
        for (var i = 0; i < count; i++)
        {
            if (matched && slots[i].Set != null) list.Add(new Slot($"{slots[i].Set}/{slots[i].Index}", slots[i].Set, slots[i].Index));
            else list.Add(new Slot($"{TempPrefix}{temp}/{i + 1}", null, 0));
        }

        // 向き: ゲームの並びが 1号車からの順そのままなら false、逆なら true
        bool reversed;
        if (matched && game.Length > 0)
        {
            var fwd = Enumerable.Range(0, count).All(i => Head(game[i]) == Head(slots[i].Model));
            var bwd = Enumerable.Range(0, count).All(i => Head(game[i]) == Head(slots[count - 1 - i].Model));
            reversed = fwd != bwd ? bwd : !IsDown(train);
        }
        else reversed = !IsDown(train);

        var loads = new int?[count];
        for (var i = 0; i < count; i++)
        {
            var g = reversed ? count - 1 - i : i;
            if (g < p.CarLoads.Length && p.CarLoads.Length == count) loads[i] = (int)Math.Round(Math.Clamp(p.CarLoads[g], 0, 400));
        }

        return new Layout(train, unyo, list, reversed, loads);
    }

    private CarSetting Get(string key, double outside)
    {
        var dict = key.StartsWith(TempPrefix, StringComparison.Ordinal) ? _temp : _data.Sets;
        if (dict.TryGetValue(key, out var s)) return s;
        s = outside >= 22 ? new CarSetting { Mode = AcMode.CoolAuto, Target = 26 }
            : outside <= 15 ? new CarSetting { Mode = AcMode.HeatAuto, Target = 20 }
            : new CarSetting { Mode = AcMode.Vent, Target = 26 };
        s.Temp = Settle(s, null, false, outside);
        dict[key] = s;
        if (dict == _data.Sets) _tempDirty = true;
        return s;
    }

    /// <summary>室温の落ち着き先。</summary>
    private static double Settle(CarSetting s, int? load, bool fault, double outside)
    {
        var n = outside + 1 + (load ?? 0) / 100.0 * 2;
        var r = fault ? n + 1 : s.Mode switch
        {
            AcMode.Off => n,
            AcMode.Vent => n - 1,
            AcMode.CoolAuto => Math.Min(n, Math.Max(s.Target, n - 14)),
            AcMode.CoolForce => Math.Min(n, Math.Max(18, n - 14)),
            AcMode.HeatAuto => Math.Max(n, Math.Min(s.Target, n + 18)),
            _ => n
        };
        return s.Fan ? r - 0.3 : r;
    }

    // ---- 1秒ごと ----

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { Step(); }
            catch (Exception ex) { _log.LogError(ex, "空調の室温の処理でエラー"); }
        }
    }

    private void Step()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var dt = _lastStep == 0 ? 1 : Math.Clamp(System.Diagnostics.Stopwatch.GetElapsedTime(_lastStep, now).TotalSeconds, 0, 10);
        _lastStep = now;
        var layouts = new Dictionary<string, Layout>();
        foreach (var g in _players.Snapshot().Where(IsHumanDriver).GroupBy(p => Key(p.TrainNumber)))
        {
            var p = g.FirstOrDefault(x => x.CarModels.Length > 0) ?? g.First();
            if (BuildLayout(p) is { } layout) layouts[layout.Train] = layout;
        }

        var outside = OutsideNow();
        lock (_lock)
        {
            _layouts = layouts;
            foreach (var layout in layouts.Values)
                for (var i = 0; i < layout.Slots.Count; i++)
                {
                    var slot = layout.Slots[i];
                    var s = Get(slot.Key, outside);
                    var fault = IsFaulty(slot);
                    var target = Settle(s, layout.Loads[i], fault, outside);
                    var tau = fault || s.Mode == AcMode.Off ? 360.0 : 240.0;
                    s.Temp += (target - s.Temp) * (1 - Math.Exp(-dt / tau));
                    if (slot.Set != null) _tempDirty = true;
                }

            if (_tempDirty && DateTime.UtcNow - _savedUtc > TimeSpan.FromSeconds(60)) Save();
        }
    }

    /// <summary>人の運転士が運転中の列車か（在線共有・運転画面の中・にぎやかしでない）。</summary>
    public static bool IsHumanDriver(PlayerInfo p) =>
        !PlayerRegistry.IsVirtual(p.ConnectionId) && p.Mode == ShareMode.Shared && p.InGame && p.TrainNumber.Length > 0;

    private bool IsFaulty(Slot slot) => slot.Set != null && _data.Faults.Any(f => f.Set == slot.Set && f.Index == slot.Index);

    /// <summary>人が運転している列車の号車の並び（今の分。<see cref="Lock"/> の外で呼ぶ）。</summary>
    public List<Layout> HumanLayouts()
    {
        lock (_lock) return _layouts.Values.ToList();
    }

    public Layout? LayoutOf(string? train)
    {
        lock (_lock) return _layouts.GetValueOrDefault(Key(train));
    }

    /// <summary>新しい日になった: 仮の置き場を捨てる。</summary>
    public void OnNewDay()
    {
        lock (_lock) _temp.Clear();
    }

    // ---- 配信 ----

    /// <summary>列車（列番）のモニター。まだ号車の並びがなければ null。</summary>
    public TrainMonitorState? ViewOf(string? train)
    {
        lock (_lock)
        {
            if (!_layouts.TryGetValue(Key(train), out var layout)) return null;
            var state = new TrainMonitorState { Reversed = layout.Reversed };
            for (var i = 0; i < layout.Slots.Count; i++)
            {
                var slot = layout.Slots[i];
                var key = slot.Key;
                var dict = key.StartsWith(TempPrefix, StringComparison.Ordinal) ? _temp : _data.Sets;
                if (!dict.TryGetValue(key, out var s)) return null; // 次の1秒で作られる
                state.Cars.Add(new CarMonitor
                {
                    Set = slot.Set, Mode = s.Mode, Target = s.Target, Fan = s.Fan, Temp = Math.Round(s.Temp, 1),
                    Load = layout.Loads[i], Fault = IsFaulty(slot)
                });
            }

            foreach (var f in _data.Faults)
            {
                var car = layout.Slots.ToList().FindIndex(x => x.Set == f.Set && x.Index == f.Index);
                if (car < 0) continue;
                state.Faults.Add(new TrainFaultView { Id = f.Id, Kind = "空調装置故障", Car = car + 1, StartedGameTime = f.StartedGameTime, Stage = f.Stage });
            }

            return state;
        }
    }

    // ---- 操作 ----

    /// <summary>接続の列車（運転士・車掌なら乗務員。添乗は乗務員でない）。</summary>
    public (string Train, bool Crew)? TrainOf(string connectionId)
    {
        if (_players.Get(connectionId) is { } p && p.TrainNumber.Length > 0) return (Key(p.TrainNumber), true);
        if (_relay.Conductors().FirstOrDefault(c => c.ConnectionId == connectionId) is { } c && c.TrainNumber.Length > 0) return (Key(c.TrainNumber), true);
        if (_relay.Riders().FirstOrDefault(c => c.ConnectionId == connectionId) is { } r && r.TrainNumber.Length > 0) return (Key(r.TrainNumber), false);
        return null;
    }

    /// <summary>空調の操作（運転士・車掌だけ）。戻り値は、空なら成功、ほかは断った訳。</summary>
    public string SetAc(string connectionId, AcCommand? cmd)
    {
        if (cmd == null) return "操作が空です";
        if (TrainOf(connectionId) is not { } who) return "列車に乗っていません";
        if (!who.Crew) return "乗務員だけが操作できます";
        double outside = OutsideNow();
        lock (_lock)
        {
            if (!_layouts.TryGetValue(who.Train, out var layout)) return "列車の情報がまだありません";
            var idx = (cmd.Cars ?? Enumerable.Range(1, layout.Slots.Count).ToArray()).Where(c => c >= 1 && c <= layout.Slots.Count).Distinct().Select(c => c - 1).ToList();
            if (idx.Count == 0) return "";
            var targets = idx.Select(i => Get(layout.Slots[i].Key, outside)).ToList();
            switch (cmd.Action)
            {
                case AcAction.Mode:
                    if (!Enum.IsDefined(cmd.Mode)) return "運転モードが分かりません";
                    foreach (var s in targets) { s.Mode = cmd.Mode; s.Target = StandardOf(cmd.Mode); }
                    break;
                case AcAction.Fan:
                    var on = targets.Any(s => !s.Fan);
                    foreach (var s in targets) s.Fan = on;
                    break;
                case AcAction.Up:
                case AcAction.Down:
                    foreach (var s in targets.Where(s => s.Mode is AcMode.CoolAuto or AcMode.HeatAuto))
                        s.Target = Math.Clamp(s.Target + (cmd.Action == AcAction.Up ? 0.5 : -0.5), 16, 30);
                    break;
                case AcAction.Standard:
                    foreach (var s in targets.Where(s => s.Mode is AcMode.CoolAuto or AcMode.HeatAuto)) s.Target = StandardOf(s.Mode);
                    break;
                default:
                    return "操作が分かりません";
            }

            if (idx.Any(i => layout.Slots[i].Set != null)) Save();
            return "";
        }
    }

    private static double StandardOf(AcMode mode) => mode == AcMode.HeatAuto ? 20 : 26;
}
