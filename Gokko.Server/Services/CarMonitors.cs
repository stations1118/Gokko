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

/// <summary>編成の行先表示（種別・行先）。Train は、これを入れたときの列番（列番が変わったらダイヤの値に入れ直す）。</summary>
public sealed class TrainDisp
{
    public string Train { get; set; } = "";
    public string Type { get; set; } = "";
    public string Dest { get; set; } = "";
}

/// <summary>CarMonitor.json の中身。空調の設定と、気候設定（外気温の決め方・天候）が入る。</summary>
public sealed class MonitorData
{
    public Dictionary<string, CarSetting> Sets { get; set; } = new();
    /// <summary>編成番号ごとの行先表示（種別・行先）。</summary>
    public Dictionary<string, TrainDisp> Disp { get; set; } = new();
    /// <summary>外気温の手の値（null なら自動）。</summary>
    public double? Outside { get; set; }
    /// <summary>気温を使う都道府県（null なら使わない。手の値があればそちらが先）。</summary>
    public string? Prefecture { get; set; }
    /// <summary>画面に出す天候（null なら出さない）。</summary>
    public string? Weather { get; set; }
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
    public sealed record Layout(string Train, string? Unyo, IReadOnlyList<Slot> Slots, bool Reversed, IReadOnlyList<int?> Loads,
        double? Km = null, string DiaType = "", string DiaDest = "");
    /// <summary>1両: 設定の置き場のキー、編成番号（なければ null）、編成の中の何両目か、温度補正（0.5度ずつ）ができる形式か。</summary>
    public sealed record Slot(string Key, string? Set, int Index, bool TempStep = false);

    /// <summary>温度補正（0.5度ずつ）ができる形式。ほかの形式は、大まかな運転モードだけ選べる。</summary>
    private static readonly HashSet<string> TempStepModels = ["4321", "5300", "5320", "5500", "5600", "4000R", "50000"];

    /// <summary>温度補正ができる形式か（"5320形" "5320" → 5320。4000形と 4000R形は分ける）。</summary>
    public static bool CanTempStep(string? model) => TempStepModels.Contains((model ?? "").Trim().Replace("形", "").Replace("系", ""));

    private readonly PrefectureTemps? _temps;
    private readonly PlayerRegistry _players;
    private readonly CarAssign _cars;
    private readonly GameClock _clock;
    private readonly RailData _rail;
    private readonly CrewRelay _relay;
    private readonly string _path;
    private readonly ILogger<CarMonitors> _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, CarSetting> _temp = new();
    private readonly Dictionary<string, TrainDisp> _tempDisp = new();
    private readonly Dictionary<string, double> _km = new();
    private MonitorData _data = new();
    private Dictionary<string, Layout> _layouts = new();
    private readonly TimeProvider _time;
    private long _savedAt;      // 最後に保存した（しようとした）とき
    private bool _tempDirty;    // 室温などが変わった（1分ごとに保存）
    private bool _commandDirty; // 操作で設定が変わった（SaveInterval ごとにまとめて保存）
    private bool _stopped;      // サーバーを止めるときの保存が済んだ（このあとの操作は、すぐ保存する）
    private long _lastStep;
    private int _dayChanges;

    /// <summary>操作で変わった設定を保存する間隔の下限。</summary>
    public static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TempSaveInterval = TimeSpan.FromSeconds(60);

    /// <summary>1つの接続が続けてできる操作の回数と、1秒ごとに戻る回数（設定温度のキーの連打では届かない）。</summary>
    public const int CommandBurst = 20;
    public const int CommandsPerSecond = 5;
    private const string TooMany = "操作が多すぎます。少し待ってから操作してください";
    private const string NotCrew = "乗務中の運転士・車掌だけが操作できます";
    private readonly Dictionary<string, (double Left, long At)> _budgets = new(); // 接続ID → 残りの回数（これ自体をロックする）

    public CarMonitors(PlayerRegistry players, CarAssign cars, GameClock clock, RailData rail, CrewRelay relay, string dataDir, ILogger<CarMonitors> log, TimeProvider? time = null, PrefectureTemps? temps = null)
    {
        _temps = temps;
        _time = time ?? TimeProvider.System;
        _savedAt = _time.GetTimestamp();
        _players = players;
        _cars = cars;
        _clock = clock;
        _rail = rail;
        _relay = relay;
        _path = Path.Combine(dataDir, FileName);
        _log = log;
        LoadKm(dataDir);
        Load();
    }

    /// <summary>設定の記録を読み書きするときのロック。</summary>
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
            // 項目が null のファイルでも動くようにする
            _data.Sets = (_data.Sets ?? new()).Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value);
            _data.Disp = (_data.Disp ?? new()).Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value);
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
        _savedAt = _time.GetTimestamp(); // 失敗しても、次の間隔まで待ってからやり直す
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_data, Json), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
            _tempDirty = _commandDirty = false;
        }
        catch (Exception ex) { _log.LogWarning(ex, "{File} に保存できませんでした", FileName); }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await base.StopAsync(cancellationToken); }
        finally
        {
            lock (_lock)
            {
                _stopped = true;
                Save();
            }
        }
    }

    /// <summary>操作で設定が変わった（<see cref="Lock"/> の中で呼ぶ）。保存は <see cref="Flush"/> でまとめてする。</summary>
    private void CommandChanged()
    {
        _commandDirty = true;
        if (_stopped) Save();
    }

    /// <summary>保存していない変更があり、間隔が過ぎていれば保存する。</summary>
    private void Flush()
    {
        lock (_lock)
        {
            var elapsed = _time.GetElapsedTime(_savedAt);
            if (_commandDirty && elapsed >= SaveInterval || _tempDirty && elapsed >= TempSaveInterval) Save();
        }
    }

    // ---- 外気温 ----

    /// <summary>今の外気温。手の値があればそれ、都道府県を選んでいればその代表地点の今日の気温（ロープレ時刻のもの）、
    /// どちらもないか気温が取れていなければ、月ごとの平均に、ロープレ時刻の1日の揺れ（14時ごろ最高・±4）を足す。</summary>
    public double OutsideNow()
    {
        double? manual;
        lock (_lock) manual = _data.Outside;
        if (manual is { } m) return m;
        if (PrefectureNow() is { } p) return p.Temp;
        var month = DateTime.UtcNow.AddHours(9).Month;
        var mean = MonthMean[month - 1];
        return _clock.Now is { } t ? mean + 4 * Math.Cos((t.TotalHours - 14) / 24 * 2 * Math.PI) : mean;
    }

    /// <summary>使っている都道府県と、その気温。都道府県を使っていない・気温が取れていなければ null。</summary>
    public (string Name, double Temp)? PrefectureNow()
    {
        string? name;
        lock (_lock) name = _data.Outside == null ? _data.Prefecture : null;
        return name != null && PrefectureTemp(name) is { } t ? (name, t) : null;
    }

    /// <summary>その都道府県の、今のロープレ時刻（設定していなければ日本時間）の気温。</summary>
    public double? PrefectureTemp(string name) => _temps?.At(name, _clock.Now ?? DateTime.UtcNow.AddHours(9).TimeOfDay);

    /// <summary>都道府県の気温が古くなっていれば取り直す。待つのは3秒まで（遅ければ、続きは裏で取る）。</summary>
    public Task RefreshPrefecturesAsync() => _temps == null ? Task.CompletedTask : Task.WhenAny(_temps.RefreshAsync(), Task.Delay(TimeSpan.FromSeconds(3)));

    // ---- 気候設定（司令用管理画面） ----

    public const string ModeAuto = "auto", ModeManual = "manual", ModePrefecture = "prefecture";
    public const double OutsideMin = -30, OutsideMax = 45;
    public static readonly IReadOnlyList<string> Weathers = ["晴れ", "曇り", "雨", "雪"];

    /// <summary>今の気候設定（決め方、手の値、都道府県、天候）。</summary>
    public (string Mode, double? Temp, string? Prefecture, string? Weather) Climate()
    {
        lock (_lock) return (_data.Outside != null ? ModeManual : _data.Prefecture != null ? ModePrefecture : ModeAuto, _data.Outside, _data.Prefecture, _data.Weather);
    }

    /// <summary>外気温の決め方を変える。戻り値は、空なら成功、ほかは断った訳。</summary>
    public string SetOutside(string? mode, double? temp, string? prefecture)
    {
        switch (mode)
        {
            case ModeAuto: (temp, prefecture) = (null, null); break;
            case ModeManual:
                if (temp is not (>= OutsideMin and <= OutsideMax)) return $"気温は {OutsideMin}〜{OutsideMax}℃で入力してください";
                (temp, prefecture) = (Math.Round(temp.Value, 1), null);
                break;
            case ModePrefecture:
                if (PrefectureTemps.Places.All(p => p.Name != prefecture)) return "都道府県を選んでください";
                temp = null;
                break;
            default: return "気温の決め方が分かりません";
        }
        lock (_lock)
        {
            (_data.Outside, _data.Prefecture) = (temp, prefecture);
            Save();
        }
        return "";
    }

    /// <summary>画面に出す天候を変える（空なら出さない）。戻り値は、空なら成功、ほかは断った訳。</summary>
    public string SetWeather(string? weather)
    {
        if (string.IsNullOrEmpty(weather)) weather = null;
        else if (!Weathers.Contains(weather)) return "天候は 晴れ・曇り・雨・雪 から選んでください";
        lock (_lock)
        {
            _data.Weather = weather;
            Save();
        }
        return "";
    }

    // ---- 標高による外気温の差（平地を基準に、山を登るほど寒い） ----

    /// <summary>平地とみなす端のキロ程（大道寺）。ここまでは差なし。</summary>
    private const double FlatKm = 16.1;
    /// <summary>山の上の端のキロ程（赤山町）。ここで差が最大になり、その先（三郷側）も同じ。</summary>
    private const double HighKm = 28.0;
    /// <summary>山の上の端での、平地との差（度）。</summary>
    private const double HighDiff = -2.0;

    /// <summary>平地との外気温の差（度）。大道寺までは 0、赤山町まで直線で下げて -2.0、その先は -2.0。キロ程が分からなければ 0。</summary>
    public static double AltitudeDiff(double? km) =>
        km is not { } k || k <= FlatKm ? 0 : k >= HighKm ? HighDiff : HighDiff * (k - FlatKm) / (HighKm - FlatKm);

    /// <summary>駅のキロ程の表を読む（Data/StationKm.csv。駅,館浜からのキロ程(km),出し方。先頭行は見出し）。なければ差は付けない。</summary>
    private void LoadKm(string dataDir)
    {
        try
        {
            var path = Path.Combine(dataDir, "StationKm.csv");
            if (!File.Exists(path)) return;
            foreach (var line in File.ReadLines(path, Encoding.UTF8).Skip(1))
            {
                var c = line.Split(',');
                if (c.Length >= 2 && c[0].Trim().Length > 0 && double.TryParse(c[1], System.Globalization.CultureInfo.InvariantCulture, out var km))
                    _km[c[0].Trim()] = km;
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "StationKm.csv を読めませんでした（標高による外気温の差は付けません）"); }
    }

    /// <summary>駅のゾーン（偶数）のキロ程。駅間（奇数）は前後の駅の真ん中。</summary>
    private double? ZoneKm(int zone)
    {
        double? Station(int z)
        {
            if (_rail.Line.StationAtZone(z) is not { } id) return null;
            var name = _rail.Line.StationName(id);
            if (name.StartsWith("江ノ原", StringComparison.Ordinal)) name = "江ノ原"; // 江ノ原信号場
            return _km.TryGetValue(name, out var km) ? km : null;
        }

        if (zone % 2 == 0) return Station(zone);
        var a = Station(zone - 1);
        var b = Station(zone + 1);
        return a is { } x && b is { } y ? (x + y) / 2 : a ?? b;
    }

    /// <summary>列車のキロ程（館浜から）。踏んでいる軌道回路のゾーン（駅・駅間）から求める。粗さは駅1つ分くらい。なければ今いるホームの駅。分からなければ null。</summary>
    private double? KmOf(PlayerInfo p)
    {
        var kms = p.Zones.Select(ZoneKm).Where(k => k != null).Select(k => k!.Value).ToList();
        if (kms.Count > 0) return kms.Average();
        return p.PlatformStation.Length > 0 && _km.TryGetValue(p.PlatformStation, out var km) ? km : null;
    }

    /// <summary>その列車のいる場所の外気温（平地の外気温＋標高の差）。</summary>
    private static double OutsideAt(Layout layout, double flat) => flat + AltitudeDiff(layout.Km);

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
    private static bool IsDown(string train) => Gokko.Common.Unyo.IsDown(train) ?? true;

    /// <summary>列車の号車の並びを作る（CarAssign を読むので、ロックの外で呼ぶ）。</summary>
    private Layout? BuildLayout(PlayerInfo p)
    {
        var train = Key(p.TrainNumber);
        if (train.Length == 0) return null;
        var dia = _rail.DiaOf(train);
        var unyo = dia?.Unyo ?? Gokko.Common.Unyo.FromTrain(train);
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

        int ReversedIndex(int i) => reversed ? count - 1 - i : i;

        // 形式: 割り当ての形式があればそれ、なければゲームの形式（向きをそろえてから読む）
        for (var i = 0; i < count; i++)
        {
            var model = matched ? slots[i].Model : game.Length == count ? game[ReversedIndex(i)] : null;
            list[i] = list[i] with { TempStep = CanTempStep(model) };
        }

        var loads = new int?[count];
        for (var i = 0; i < count; i++)
        {
            var g = reversed ? count - 1 - i : i;
            if (g < p.CarLoads.Length && p.CarLoads.Length == count) loads[i] = (int)Math.Round(Math.Clamp(p.CarLoads[g], 0, 400));
        }

        return new Layout(train, unyo, list, reversed, loads, KmOf(p), dia?.Type ?? "", dia == null ? "" : dia.Dest.Length > 0 ? dia.Dest : dia.Stops.LastOrDefault()?.Name ?? "");
    }

    private CarSetting Get(string key, double outside)
    {
        var dict = key.StartsWith(TempPrefix, StringComparison.Ordinal) ? _temp : _data.Sets;
        if (dict.TryGetValue(key, out var s)) return s;
        s = outside >= 22 ? new CarSetting { Mode = AcMode.CoolAuto, Target = 26 }
            : outside <= 15 ? new CarSetting { Mode = AcMode.HeatAuto, Target = 20 }
            : new CarSetting { Mode = AcMode.Vent, Target = 26 };
        s.Temp = Settle(s, null, outside);
        dict[key] = s;
        if (dict == _data.Sets) _tempDirty = true;
        return s;
    }

    /// <summary>室温の落ち着き先。</summary>
    private static double Settle(CarSetting s, int? load, double outside)
    {
        var n = outside + 1 + (load ?? 0) / 100.0 * 2;
        var r = s.Mode switch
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
        while (await timer.WaitForNextTickAsync(stoppingToken)) Tick();
    }

    /// <summary>1秒ごとの処理（室温・行先表示・保存）。</summary>
    public void Tick()
    {
        try { Step(); }
        catch (Exception ex) { _log.LogError(ex, "空調の室温の処理でエラー"); }
        Flush();
        PurgeBudgets();
    }

    private void Step()
    {
        // 日が変わったら、号車の並びを作り直す前に仮の置き場を捨てる
        var dayChanges = _cars.DayChanges;
        if (dayChanges != _dayChanges)
        {
            _dayChanges = dayChanges;
            OnNewDay();
        }

        var now = _time.GetTimestamp();
        var dt = _lastStep == 0 ? 1 : Math.Clamp(_time.GetElapsedTime(_lastStep, now).TotalSeconds, 0, 10);
        _lastStep = now;
        var layouts = new Dictionary<string, Layout>();
        foreach (var g in _players.Snapshot().Where(IsHumanDriver).GroupBy(p => Key(p.TrainNumber)))
        {
            var p = g.FirstOrDefault(x => x.CarModels.Length > 0) ?? g.First();
            if (BuildLayout(p) is { } layout) layouts[layout.Train] = layout;
        }

        if (Climate().Mode == ModePrefecture) _ = _temps?.RefreshAsync(); // 1秒ごとの処理は待たせない
        var outside = OutsideNow();
        lock (_lock)
        {
            _layouts = layouts;
            foreach (var layout in layouts.Values)
            {
                var here = OutsideAt(layout, outside); // 列車のいる場所の外気温（標高の差を足す）
                SyncDisp(layout);
                for (var i = 0; i < layout.Slots.Count; i++)
                {
                    var slot = layout.Slots[i];
                    var s = Get(slot.Key, here);
                    var target = Settle(s, layout.Loads[i], here);
                    var tau = s.Mode == AcMode.Off ? 360.0 : 240.0;
                    s.Temp += (target - s.Temp) * (1 - Math.Exp(-dt / tau));
                    if (slot.Set != null) _tempDirty = true;
                }
            }
        }
    }

    /// <summary>人の運転士が運転中の列車か（在線共有・運転画面の中・にぎやかしでない）。</summary>
    public static bool IsHumanDriver(PlayerInfo p) =>
        !PlayerRegistry.IsVirtual(p.ConnectionId) && p.Mode == ShareMode.Shared && p.InGame && p.TrainNumber.Length > 0;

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
        lock (_lock)
        {
            _temp.Clear();
            _tempDisp.Clear();
        }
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
                    Set = slot.Set, Mode = s.Mode, Target = s.Target, NoTempStep = !slot.TempStep, Fan = s.Fan, Temp = Math.Round(s.Temp, 1),
                    Load = layout.Loads[i]
                });
            }

            if (DispKeys(layout).FirstOrDefault() is { } dk && DispDict(dk).TryGetValue(dk, out var d))
            {
                state.Type = d.Type;
                state.Dest = d.Dest;
            }

            return state;
        }
    }

    // ---- 行先表示（種別・行先） ----

    private Dictionary<string, TrainDisp> DispDict(string key) => key.StartsWith(TempPrefix, StringComparison.Ordinal) ? _tempDisp : _data.Disp;

    /// <summary>列車の行先表示の置き場のキー（編成番号ごと。編成番号のない車両があれば、運行番号ごとの仮の置き場も）。連結の列車は、全部に同じ値を入れる。</summary>
    private static List<string> DispKeys(Layout layout)
    {
        var keys = layout.Slots.Where(s => s.Set != null).Select(s => s.Set!).Distinct().ToList();
        if (keys.Count == 0 || layout.Slots.Any(s => s.Set == null)) keys.Add($"{TempPrefix}{layout.Unyo ?? layout.Train}");
        return keys;
    }

    /// <summary>置き場に覚えている列番と、いまの列番が違ったら、ダイヤの種別・行先に入れ直す（<see cref="Lock"/> の中で呼ぶ）。</summary>
    private void SyncDisp(Layout layout)
    {
        foreach (var key in DispKeys(layout))
        {
            var dict = DispDict(key);
            if (dict.TryGetValue(key, out var d) && d.Train == layout.Train) continue;
            dict[key] = new TrainDisp { Train = layout.Train, Type = layout.DiaType, Dest = layout.DiaDest };
            if (dict == _data.Disp) _tempDirty = true;
        }
    }

    /// <summary>行先表示の操作（運転士・車掌だけ。種別だけ・行先だけも変えられる）。戻り値は、空なら成功、ほかは断った訳。</summary>
    public string SetDisplay(string connectionId, DisplayCommand? cmd)
    {
        if (cmd == null) return "操作が空です";
        if (!Spend(connectionId)) return TooMany;
        if (cmd.Type != null && !TrainDisplay.Types.Contains(cmd.Type)) return "種別が分かりません";
        if (cmd.Dest != null && !TrainDisplay.Dests.Any(d => d.Name == cmd.Dest)) return "行先が分かりません";
        if (TrainOf(connectionId) is not { } who) return "列車に乗っていません";
        if (!who.Crew) return NotCrew;
        lock (_lock)
        {
            if (!_layouts.TryGetValue(who.Train, out var layout)) return "列車の情報がまだありません";
            SyncDisp(layout);
            var persist = false;
            foreach (var key in DispKeys(layout))
            {
                var d = DispDict(key)[key];
                if (cmd.Type != null) d.Type = cmd.Type;
                if (cmd.Dest != null) d.Dest = cmd.Dest;
                persist |= !key.StartsWith(TempPrefix, StringComparison.Ordinal);
            }

            if (persist) CommandChanged();
            return "";
        }
    }

    // ---- 操作 ----

    /// <summary>
    /// 接続の列車と、操作できる乗務員か。乗務員は、在線を共有して運転画面にいる運転士（自動運転の車掌も）と、運転士が許可した車掌だけ。
    /// 列番を入れただけの人（在線を共有していない運転士・許可待ちの車掌）と添乗は、乗務員でない。
    /// </summary>
    public (string Train, bool Crew)? TrainOf(string connectionId)
    {
        var p = _players.Get(connectionId);
        if (p != null && IsHumanDriver(p)) return (Key(p.TrainNumber), true);
        if (_relay.Conductors().FirstOrDefault(c => c.ConnectionId == connectionId) is { } c && c.TrainNumber.Length > 0)
            return (Key(c.TrainNumber), Approved(c));
        if (_relay.Riders().FirstOrDefault(c => c.ConnectionId == connectionId) is { } r && r.TrainNumber.Length > 0) return (Key(r.TrainNumber), false);
        return p is { TrainNumber.Length: > 0 } ? (Key(p.TrainNumber), false) : null;
    }

    /// <summary>
    /// その列車を実際に運転している運転士が許可した車掌か。中継（/crew）は列番の文字をそのまま比べるので、大文字・小文字などの表記だけが違う列番で
    /// 運転士と車掌の両方になって自分で許可した人を、ここで除く。
    /// </summary>
    private bool Approved(ConductorInfo c) =>
        _relay.DriverOfApproved(c.CrewId, c.TrainNumber) is { Length: > 0 } driver
        && _players.SnapshotWithoutVirtualTrains().Any(p => p.CrewId == driver && IsHumanDriver(p) && Key(p.TrainNumber) == Key(c.TrainNumber));

    /// <summary>操作の回数を1つ使う（空調と行先表示で共通）。残っていなければ false。</summary>
    private bool Spend(string connectionId)
    {
        lock (_budgets)
        {
            var now = _time.GetTimestamp();
            var left = _budgets.TryGetValue(connectionId, out var b)
                ? Math.Min(CommandBurst, b.Left + _time.GetElapsedTime(b.At, now).TotalSeconds * CommandsPerSecond)
                : CommandBurst;
            var ok = left >= 1;
            _budgets[connectionId] = (ok ? left - 1 : left, now);
            return ok;
        }
    }

    /// <summary>しばらく操作のない接続の記録を消す（回数が上限まで戻っているので、消しても結果は同じ）。</summary>
    private void PurgeBudgets()
    {
        lock (_budgets)
            foreach (var id in _budgets.Where(kv => _time.GetElapsedTime(kv.Value.At).TotalSeconds * CommandsPerSecond >= CommandBurst).Select(kv => kv.Key).ToList())
                _budgets.Remove(id);
    }

    /// <summary>空調の操作（運転士・車掌だけ）。戻り値は、空なら成功、ほかは断った訳。</summary>
    public string SetAc(string connectionId, AcCommand? cmd)
    {
        if (cmd == null) return "操作が空です";
        if (!Spend(connectionId)) return TooMany;
        if (TrainOf(connectionId) is not { } who) return "列車に乗っていません";
        if (!who.Crew) return NotCrew;
        double outside = OutsideNow();
        lock (_lock)
        {
            if (!_layouts.TryGetValue(who.Train, out var layout)) return "列車の情報がまだありません";
            var idx = (cmd.Cars ?? Enumerable.Range(1, layout.Slots.Count).ToArray()).Where(c => c >= 1 && c <= layout.Slots.Count).Distinct().Select(c => c - 1).ToList();
            if (idx.Count == 0) return "";
            var here = OutsideAt(layout, outside);
            var targets = idx.Select(i => Get(layout.Slots[i].Key, here)).ToList();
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
                case AcAction.Standard:
                    // 温度補正は、できる形式の車両だけ（連結のときは、できる側だけ変わる）
                    targets = idx.Where(i => layout.Slots[i].TempStep).Select(i => Get(layout.Slots[i].Key, here)).ToList();
                    if (targets.Count == 0) return "この形式は温度補正ができません";
                    if (cmd.Action == AcAction.Standard)
                    {
                        foreach (var s in targets.Where(s => s.Mode is AcMode.CoolAuto or AcMode.HeatAuto)) s.Target = StandardOf(s.Mode);
                        break;
                    }

                    foreach (var s in targets.Where(s => s.Mode is AcMode.CoolAuto or AcMode.HeatAuto))
                        s.Target = Math.Clamp(s.Target + (cmd.Action == AcAction.Up ? 0.5 : -0.5), 16, 30);
                    break;
                default:
                    return "操作が分かりません";
            }

            if (idx.Any(i => layout.Slots[i].Set != null)) CommandChanged();
            return "";
        }
    }

    private static double StandardOf(AcMode mode) => mode == AcMode.HeatAuto ? 20 : 26;
}
