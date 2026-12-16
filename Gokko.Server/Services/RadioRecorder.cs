using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Gokko.Common;
using Microsoft.Extensions.Options;

namespace Gokko.Server.Services;

/// <summary>交信の記録（列車無線の録音）の設定。appsettings の "Gokko:RadioLog"。</summary>
public sealed class RadioLogOptions
{
    /// <summary>
    /// 交信の記録を使うか。今は止めている（既定は false）。false の間は、録らない・音声は聞かせない・残っている録音は消さずに置いておく（一覧を見せるかは ListOnly）。
    /// また使うときは、環境変数 Gokko__RadioLog__Enabled=true（または appsettings）を入れて再起動する。乗務メニューの項目はひとりでに戻る（マニュアルの説明は消してあるので、書き戻す）。
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>止めている間（Enabled = false）も、今までの交信の一覧（時刻・列番・司令員・長さ）だけは見せるか。false なら画面と API を閉じる（404）。</summary>
    public bool ListOnly { get; set; } = true;

    /// <summary>残す日数。これより古い日は消す。</summary>
    public int KeepDays { get; set; } = 30;

    /// <summary>全部でここまで（MB）。超えたら古い交信から消す。</summary>
    public int MaxMegabytes { get; set; } = 1024;

    /// <summary>ディスクの空きがこれ（MB）を切ったら、録るのを止める（ほかのデータを書けなくしないため）。</summary>
    public int MinFreeMegabytes { get; set; } = 5120;

    /// <summary>交信をゴミ箱に入れられる役職（どれか1つあればよい）。空なら、ログインした人なら誰でも。ゴミ箱を見る・戻す・消すのは役職「管理者」だけ。</summary>
    public string[] TrashRoles { get; set; } = [CrewRoster.DispatcherRole, CrewRoster.AdminRole];

    /// <summary>ゴミ箱に入れてから完全に消すまでの時間（時間）。人（運転士・車掌・司令員）が話した交信。</summary>
    public int TrashHumanHours { get; set; } = 7 * 24;

    /// <summary>同じく、自動の司令と自動運転列車だけの交信。</summary>
    public int TrashAutoHours { get; set; } = 24;
}

/// <summary>交信1件の目録（Data/RadioLog/日付/ID.json）。聞き返しの画面（radio-log.html）の一覧に出す。</summary>
public sealed class RadioLogEntry
{
    public string Id { get; set; } = "";
    /// <summary>日付（日本時間。yyyy-MM-dd）。</summary>
    public string Date { get; set; } = "";
    public DateTimeOffset StartUtc { get; set; }
    /// <summary>始まりの日本時間（HH:mm:ss）。</summary>
    public string Start { get; set; } = "";
    /// <summary>始まりのゲーム内時刻（HH:mm:ss）。ゲームの時刻がなければ空。</summary>
    public string GameStart { get; set; } = "";
    /// <summary>「共通」「一斉通告」（一斉通告の交信には、応答した運転士・車掌の声も入る）。</summary>
    public string Kind { get; set; } = "";
    public string Dispatcher { get; set; } = "";
    public string DispatcherName { get; set; } = "";
    /// <summary>共通通話の相手の列番。一斉通告なら空。</summary>
    public string Train { get; set; } = "";
    /// <summary>話した列車の列番（共通通話の相手・一斉通告に応答した列車）。列番で絞り込むのに使う。</summary>
    public List<string> Trains { get; set; } = new();
    public int DurationMs { get; set; }
    /// <summary>この交信の3つのファイルの大きさの合計。</summary>
    public long Bytes { get; set; }
    public List<RadioLogSpeaker> Speakers { get; set; } = new();
    public List<RadioLogUtterance> Utterances { get; set; } = new();
    /// <summary>当時の在線の写しの数。</summary>
    public int TidCount { get; set; }

    // ---- ゴミ箱に入れたものだけ（Data/RadioLog/.trash/日付/ID.json） ----
    public DateTimeOffset? TrashedUtc { get; set; }
    /// <summary>ゴミ箱に入れた人の社員番号と名前。</summary>
    public string? TrashedBy { get; set; }
    public string? TrashedByName { get; set; }
    /// <summary>完全に消す時刻。</summary>
    public DateTimeOffset? PurgeUtc { get; set; }
    /// <summary>人が話した交信か（完全に消すまでの時間を決める）。</summary>
    public bool? Human { get; set; }
}

public sealed class RadioLogSpeaker
{
    public string Label { get; set; } = "";
    public string Name { get; set; } = "";
    public string Train { get; set; } = "";
    public bool Dispatcher { get; set; }
    /// <summary>自動の司令・自動運転列車の声か。この欄がなかったころの記録は、名札（「館浜司令（自動）」「…（自動運転）」）で見分ける。</summary>
    public bool Auto { get; set; }
}

/// <summary>発話1つ（話した人の番号・交信の始まりからのミリ秒・長さ）。</summary>
public sealed class RadioLogUtterance
{
    public int S { get; set; }
    public int At { get; set; }
    public int Len { get; set; }
}

/// <summary>
/// 列車無線の交信の記録（録音）。共通通話と一斉通告（通告への応答も）だけを録る。個別通話は録らない。
/// ・届いた Opus のパケットを、展開も圧縮し直しもせずにそのまま残す（サーバーの CPU を使わない）。無音はもともと届かない（クライアントのノイズゲート）
/// ・発話: 同じ人の声が 1.5 秒途切れたら区切る。0.5 秒に満たないもの（咳・ゲートのばたつき）は捨てる。発話の中のパケットは 40ms ずつ並べる（届く間隔のゆれを残さない）
/// ・交信: 通話1つ。通話が終わるか、声が 30 秒途切れるか、10 分たったら閉じてファイルに書く（書くのは裏の流れで。無線の中継を待たせない）
/// ・交信の間は 5 秒ごとに在線の写し（/api/tid/state と同じ形）を残す。変わっていなければ残さない
/// ・ファイル: Data/RadioLog/日付/ID.rlog（音声）・ID.json（目録）・ID.tid.json.gz（在線）。
///   音声は [交信の始まりからのミリ秒 int32][話した人の番号 byte][長さ uint16][Opus] のくり返し（リトルエンディアン）
/// ・残す日数・全体の上限を超えたら古いものから消す。ディスクの空きが少なければ録らない
/// </summary>
public sealed class RadioRecorder : BackgroundService
{
    private const int UtteranceGapMs = 1500, MinUtteranceMs = 500, SessionIdleMs = 30_000, MaxSessionMs = 10 * 60_000, TidEveryMs = 5000;

    private static readonly TimeZoneInfo Japan = FindJapan();

    private static TimeZoneInfo FindJapan()
    {
        foreach (var id in new[] { "Asia/Tokyo", "Tokyo Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { }
        return TimeZoneInfo.CreateCustomTimeZone("JST", TimeSpan.FromHours(9), "JST", "JST");
    }

    private sealed class Open
    {
        public int Speaker;
        public int StartMs;
        public DateTimeOffset LastAt;
        public readonly List<byte[]> Packets = new();
    }

    private sealed class Session
    {
        public long CallId;
        public DateTimeOffset StartUtc;
        public string GameStart = "";
        public string Kind = "";
        public string Dispatcher = "", DispatcherName = "", Train = "";
        public readonly Dictionary<string, int> SpeakerOf = new(); // 接続ID → 話した人の番号
        public readonly List<RadioLogSpeaker> Speakers = new();
        public readonly MemoryStream Audio = new();
        public readonly List<RadioLogUtterance> Utterances = new();
        public readonly Dictionary<string, Open> Opens = new();
        public DateTimeOffset LastAt;
        public readonly List<(int Ms, string Json)> Tid = new();
        public string LastTid = "";
        public int NextTidMs;
    }

    private readonly RadioLogOptions _options;
    private readonly string _dir;
    private readonly TrainRadio _radio;
    private readonly GameClock _gameClock;
    private readonly RouteEngine _engine;
    private readonly RelayPanels _panels;
    private readonly TimeProvider _clock;
    private readonly JsonSerializerOptions _json;
    private readonly ILogger<RadioRecorder> _logger;

    private readonly object _gate = new();
    private readonly Dictionary<long, Session> _sessions = new();
    private readonly SortedDictionary<string, List<RadioLogEntry>> _index = new(StringComparer.Ordinal); // 日付 → 交信（古い順）
    private readonly List<RadioLogEntry> _trash = new(); // ゴミ箱（入れた順）
    private readonly string _trashDir;
    private bool _lowDisk;

    private static readonly string[] Exts = [".rlog", ".json", ".tid.json.gz"];

    public RadioRecorder(string dataDir, ServerOptions options, TrainRadio radio, GameClock gameClock, RouteEngine engine, RelayPanels panels,
        TimeProvider clock, IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json, ILogger<RadioRecorder> logger)
    {
        _options = options.RadioLog;
        _dir = Path.Combine(dataDir, "RadioLog");
        _trashDir = Path.Combine(_dir, ".trash"); // 日付の形でないので、目録・古い日の掃除には入らない
        _radio = radio;
        _gameClock = gameClock;
        _engine = engine;
        _panels = panels;
        _clock = clock;
        _json = json.Value.SerializerOptions;
        _logger = logger;
        if (_options.Enabled || _options.ListOnly) LoadIndex();
    }

    public RadioLogOptions Options => _options;

    /// <summary>ディスクの空きが少なくて、録るのを止めているか。</summary>
    public bool LowDisk => _lowDisk;

    // ---- 録る（ハブから。パケットごとに呼ばれるので軽く） ----

    /// <summary>
    /// 中継した音声を記録に足す。recordable は <see cref="TrainRadio.Route(string, TrainRadioPacket, out bool)"/> の toMonitors
    /// （共通通話・一斉通告で、送ってよい音声だったとき true）。senderId は Route が上書きしたあとの話した人。
    /// </summary>
    public void Add(bool recordable, long callId, string senderId, byte[] opus)
    {
        if (!recordable || !_options.Enabled || _lowDisk || opus is not { Length: > 0 and <= TrainRadioFormat.MaxPacketBytes }) return;
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(callId, out var s))
            {
                s = new Session { CallId = callId, StartUtc = now, LastAt = now, GameStart = _gameClock.NowText ?? "" };
                _sessions[callId] = s;
            }

            if (!s.SpeakerOf.TryGetValue(senderId, out var speaker))
            {
                // 初めて話した人だけ、名前と通話の中身を聞く（パケットごとには聞かない）
                if (_radio.SpeechInfo(callId, senderId) is not { } info)
                {
                    if (s.Speakers.Count == 0) _sessions.Remove(callId);
                    return;
                }

                if (s.Speakers.Count == 0)
                {
                    s.Kind = info.Kind == "共通" ? "共通" : "一斉通告";
                    s.Dispatcher = info.DispatcherLabel;
                    s.DispatcherName = info.DispatcherName;
                    s.Train = info.CallerTrain;
                }

                speaker = s.Speakers.Count;
                if (speaker > byte.MaxValue) return;
                s.SpeakerOf[senderId] = speaker;
                s.Speakers.Add(new RadioLogSpeaker { Label = info.SpeakerLabel, Name = info.SpeakerName, Train = info.SpeakerTrain, Dispatcher = info.SpeakerIsDispatcher, Auto = info.SpeakerIsAuto });
            }

            var ms = (int)(now - s.StartUtc).TotalMilliseconds;
            if (s.Opens.TryGetValue(senderId, out var open) && (now - open.LastAt).TotalMilliseconds > UtteranceGapMs)
            {
                Close(s, open);
                s.Opens.Remove(senderId);
                open = null;
            }

            if (open == null)
            {
                // 前の発話の終わりより前には置かない（届く間隔のゆれで重ならないように）
                var lastEnd = s.Utterances.Where(u => u.S == speaker).Select(u => u.At + u.Len).DefaultIfEmpty(0).Max();
                open = new Open { Speaker = speaker, StartMs = Math.Max(ms, lastEnd) };
                s.Opens[senderId] = open;
            }

            if (open.Packets.Count < MaxSessionMs / TrainRadioFormat.FrameMilliseconds) open.Packets.Add(opus);
            open.LastAt = now;
            s.LastAt = now;
        }
    }

    /// <summary>発話を閉じる。短すぎなければ、交信の音声に書き足す。</summary>
    private static void Close(Session s, Open open)
    {
        var len = open.Packets.Count * TrainRadioFormat.FrameMilliseconds;
        if (len < MinUtteranceMs) return;
        Span<byte> head = stackalloc byte[7];
        for (var i = 0; i < open.Packets.Count; i++)
        {
            var p = open.Packets[i];
            BitConverter.TryWriteBytes(head[..4], open.StartMs + i * TrainRadioFormat.FrameMilliseconds);
            head[4] = (byte)open.Speaker;
            BitConverter.TryWriteBytes(head[5..7], (ushort)p.Length);
            s.Audio.Write(head);
            s.Audio.Write(p);
        }

        s.Utterances.Add(new RadioLogUtterance { S = open.Speaker, At = open.StartMs, Len = len });
    }

    // ---- 裏の流れ: 発話・交信を閉じる、在線の写し、ファイルに書く、古いものを消す ----

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("列車無線の交信の記録は止めています（Gokko:RadioLog:Enabled）");
            return;
        }

        await Task.Run(Prune, stoppingToken);
        var lastPrune = _clock.GetUtcNow();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    Tick(false);
                    if (_clock.GetUtcNow() - lastPrune > TimeSpan.FromHours(1))
                    {
                        lastPrune = _clock.GetUtcNow();
                        Prune();
                    }
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "交信の記録で失敗しました");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        Tick(true); // 止めるときは、録りかけの交信も書く
    }

    private void Tick(bool all)
    {
        var now = _clock.GetUtcNow();
        var done = new List<Session>();
        List<Session> wantTid;
        lock (_gate)
        {
            foreach (var s in _sessions.Values.ToList())
            {
                foreach (var (id, open) in s.Opens.ToList())
                    if (all || (now - open.LastAt).TotalMilliseconds > UtteranceGapMs)
                    {
                        Close(s, open);
                        s.Opens.Remove(id);
                    }

                var age = (now - s.StartUtc).TotalMilliseconds;
                if (all || age > MaxSessionMs || (s.Opens.Count == 0 && ((now - s.LastAt).TotalMilliseconds > SessionIdleMs || !_radio.IsPublicCall(s.CallId))))
                {
                    foreach (var open in s.Opens.Values) Close(s, open);
                    s.Opens.Clear();
                    _sessions.Remove(s.CallId);
                    done.Add(s);
                }
            }

            // 在線の写しは、話している交信（と話し終えたばかりの交信）だけ
            wantTid = _sessions.Values.Where(s => (now - s.StartUtc).TotalMilliseconds >= s.NextTidMs && (now - s.LastAt).TotalMilliseconds < TidEveryMs).ToList();
        }

        if (wantTid.Count > 0 && TidJson() is { } tid)
            lock (_gate)
                foreach (var s in wantTid)
                {
                    var ms = (int)(now - s.StartUtc).TotalMilliseconds;
                    s.NextTidMs = ms + TidEveryMs;
                    if (tid == s.LastTid) continue;
                    s.LastTid = tid;
                    s.Tid.Add((ms, tid));
                }

        foreach (var s in done) Write(s);
    }

    /// <summary>今の在線（在線位置の画面の /api/tid/state から、出発順序の表を除いたもの）。</summary>
    private string? TidJson()
    {
        try
        {
            return JsonSerializer.Serialize(new
            {
                tid = _engine.View(RouteEngine.ViewTid),
                panels = _panels.TidView(_engine.PanelRouteInfo),
                sections = _engine.View(RouteEngine.ViewSections)
            }, _json);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "在線の写しを作れませんでした");
            return null;
        }
    }

    private void Write(Session s)
    {
        if (s.Utterances.Count == 0) return;
        try
        {
            if (FreeBytes() is { } free && free < (long)_options.MinFreeMegabytes * 1024 * 1024)
            {
                if (!_lowDisk) _logger.LogWarning("ディスクの空きが少ないので、交信の記録を止めます（空き {Free} MB）", free / 1024 / 1024);
                _lowDisk = true;
                return;
            }

            var jst = TimeZoneInfo.ConvertTime(s.StartUtc, Japan);
            var date = jst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var id = jst.ToString("HHmmss", CultureInfo.InvariantCulture) + "-" + s.CallId.ToString(CultureInfo.InvariantCulture);
            var dir = Path.Combine(_dir, date);
            Directory.CreateDirectory(dir);

            var audio = Path.Combine(dir, id + ".rlog");
            File.WriteAllBytes(audio, s.Audio.ToArray());

            var tidPath = Path.Combine(dir, id + ".tid.json.gz");
            using (var file = File.Create(tidPath))
            using (var gz = new GZipStream(file, CompressionLevel.Optimal))
            using (var w = new StreamWriter(gz, new UTF8Encoding(false)))
            {
                w.Write('[');
                for (var i = 0; i < s.Tid.Count; i++)
                {
                    if (i > 0) w.Write(',');
                    w.Write("{\"ms\":");
                    w.Write(s.Tid[i].Ms.ToString(CultureInfo.InvariantCulture));
                    w.Write(",\"s\":");
                    w.Write(s.Tid[i].Json);
                    w.Write('}');
                }

                w.Write(']');
            }

            var utterances = s.Utterances.OrderBy(u => u.At).ToList();
            var entry = new RadioLogEntry
            {
                Id = id, Date = date, StartUtc = s.StartUtc, Start = jst.ToString("HH:mm:ss", CultureInfo.InvariantCulture), GameStart = s.GameStart,
                Kind = s.Kind, Dispatcher = s.Dispatcher, DispatcherName = s.DispatcherName, Train = s.Train,
                Trains = s.Speakers.Where(x => !x.Dispatcher && x.Train.Length > 0).Select(x => x.Train).Distinct().ToList(),
                DurationMs = utterances.Max(u => u.At + u.Len), Speakers = s.Speakers, Utterances = utterances, TidCount = s.Tid.Count
            };
            var meta = Path.Combine(dir, id + ".json");
            File.WriteAllText(meta, JsonSerializer.Serialize(entry, _json));
            entry.Bytes = new FileInfo(audio).Length + new FileInfo(tidPath).Length + new FileInfo(meta).Length;
            File.WriteAllText(meta, JsonSerializer.Serialize(entry, _json)); // 大きさを入れて書き直す（数バイトしか変わらない）

            lock (_gate)
            {
                if (!_index.TryGetValue(date, out var list)) _index[date] = list = new List<RadioLogEntry>();
                list.Add(entry);
            }

            _logger.LogInformation("交信の記録 {Date}/{Id} {Kind} {Train} {Seconds:0.0}秒 {Bytes}バイト", date, id, s.Kind, s.Train, entry.DurationMs / 1000.0, entry.Bytes);
            if (TotalBytes() > (long)_options.MaxMegabytes * 1024 * 1024) Prune();
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "交信の記録を書けませんでした");
        }
    }

    private long? FreeBytes()
    {
        try
        {
            Directory.CreateDirectory(_dir);
            return new DriveInfo(Path.GetFullPath(_dir)).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    // ---- 目録 ----

    private void LoadIndex()
    {
        try
        {
            if (!Directory.Exists(_dir)) return;
            foreach (var dir in Directory.GetDirectories(_dir))
            {
                var date = Path.GetFileName(dir);
                if (!IsDate(date)) continue;
                _index[date] = ReadDir(dir, date).OrderBy(e => e.StartUtc).ToList();
            }

            if (Directory.Exists(_trashDir))
                foreach (var dir in Directory.GetDirectories(_trashDir))
                {
                    var date = Path.GetFileName(dir);
                    if (!IsDate(date)) continue;
                    _trash.AddRange(ReadDir(dir, date).Where(e => e.TrashedUtc != null));
                }

            _trash.Sort((a, b) => Nullable.Compare(a.TrashedUtc, b.TrashedUtc));
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "交信の記録の目録を読めませんでした");
        }
    }

    private List<RadioLogEntry> ReadDir(string dir, string date)
    {
        var list = new List<RadioLogEntry>();
        foreach (var file in Directory.GetFiles(dir, "*.json"))
            try
            {
                if (JsonSerializer.Deserialize<RadioLogEntry>(File.ReadAllText(file), _json) is { } e && IsId(e.Id))
                {
                    if (e.Date.Length == 0) e.Date = date;
                    if (e.Date == date) list.Add(e);
                }
            }
            catch
            {
                // 壊れた目録は飛ばす
            }

        return list;
    }

    private long TotalBytes()
    {
        lock (_gate) return _index.Values.Sum(l => l.Sum(e => e.Bytes)) + _trash.Sum(e => e.Bytes);
    }

    private string OldestDate() =>
        TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), Japan).Date.AddDays(-Math.Max(1, _options.KeepDays) + 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// 残す日数より古い日と、全体の上限を超えた分（古い交信から）を消す。ゴミ箱は、消す時刻を過ぎたものを消す
    /// （残す日数とは別。上限を超えたときは、ゴミ箱の古いものから先に消す）。
    /// </summary>
    private void Prune()
    {
        var now = _clock.GetUtcNow();
        var oldest = OldestDate();
        var max = (long)_options.MaxMegabytes * 1024 * 1024;
        var remove = new List<RadioLogEntry>();
        var removeTrash = new List<RadioLogEntry>();
        var removeDays = new List<string>();
        lock (_gate)
        {
            foreach (var date in _index.Keys.Where(d => string.CompareOrdinal(d, oldest) < 0).ToList())
            {
                removeDays.Add(date);
                _index.Remove(date);
            }

            removeTrash.AddRange(_trash.Where(e => e.PurgeUtc is not { } t || t <= now));
            _trash.RemoveAll(removeTrash.Contains);

            var total = _index.Values.Sum(l => l.Sum(e => e.Bytes)) + _trash.Sum(e => e.Bytes);
            while (total > max && _trash.Count > 0)
            {
                total -= _trash[0].Bytes;
                removeTrash.Add(_trash[0]);
                _trash.RemoveAt(0);
            }

            foreach (var (date, list) in _index.ToList())
            {
                while (total > max && list.Count > 0)
                {
                    total -= list[0].Bytes;
                    remove.Add(list[0]);
                    list.RemoveAt(0);
                }

                if (list.Count == 0) _index.Remove(date);
                if (total <= max) break;
            }
        }

        // 目録にない古い日のフォルダも消す（目録が壊れていた分）
        try
        {
            if (Directory.Exists(_dir))
                foreach (var dir in Directory.GetDirectories(_dir))
                {
                    var date = Path.GetFileName(dir);
                    if (IsDate(date) && string.CompareOrdinal(date, oldest) < 0 && !removeDays.Contains(date)) removeDays.Add(date);
                }
        }
        catch
        {
        }

        foreach (var date in removeDays)
            try { Directory.Delete(Path.Combine(_dir, date), true); } catch (Exception e) { _logger.LogWarning(e, "古い交信の記録 {Date} を消せませんでした", date); }
        foreach (var e in remove) DeleteFiles(_dir, e);
        foreach (var e in removeTrash) DeleteFiles(_trashDir, e);
        if (removeDays.Count > 0 || remove.Count > 0)
            _logger.LogInformation("古い交信の記録を消しました（{Days}日分・{Count}件）", removeDays.Count, remove.Count);
        if (removeTrash.Count > 0)
            _logger.LogInformation("ゴミ箱の交信の記録を完全に消しました（{Count}件）", removeTrash.Count);

        // 空きが戻っていたら、また録る
        if (_lowDisk && FreeBytes() is { } free && free >= (long)_options.MinFreeMegabytes * 1024 * 1024) _lowDisk = false;
    }

    public static bool IsDate(string s) => s.Length == 10 && DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public static bool IsId(string s) => s.Length is > 0 and <= 40 && s.All(c => char.IsAsciiDigit(c) || c == '-');

    /// <summary>日ごとの件数と長さ（新しい日から）。</summary>
    public List<object> Days()
    {
        lock (_gate)
            return _index.Reverse().Where(kv => kv.Value.Count > 0).Select(kv => (object)new { date = kv.Key, count = kv.Value.Count, seconds = kv.Value.Sum(e => e.DurationMs) / 1000 }).ToList();
    }

    public long UsedBytes() => TotalBytes();

    /// <summary>その日の交信（古い順）。</summary>
    public List<RadioLogEntry> List(string date)
    {
        lock (_gate) return _index.TryGetValue(date, out var list) ? list.ToList() : new List<RadioLogEntry>();
    }

    /// <summary>交信のファイルの場所（目録にあるものだけ）。ext は ".rlog" か ".tid.json.gz"。trash ならゴミ箱の中から。</summary>
    public string? FileOf(string date, string id, string ext, bool trash = false)
    {
        if (!IsDate(date) || !IsId(id)) return null;
        lock (_gate)
            if (trash ? !_trash.Any(e => e.Date == date && e.Id == id) : !_index.TryGetValue(date, out var list) || list.All(e => e.Id != id)) return null;
        var path = Path.Combine(trash ? _trashDir : _dir, date, id + ext);
        return File.Exists(path) ? path : null;
    }

    // ---- ゴミ箱（入れる: 役職 TrashRoles の人。見る・戻す・消す: 管理者だけ。決めるのはエンドポイント） ----

    /// <summary>
    /// 人（運転士・車掌・司令員）が絡む交信か。話した人に、自動の司令・自動運転列車でない人がいるか、通話の司令が人の司令員なら true。
    /// 自動の司令と自動運転列車だけのやり取りなら false（ゴミ箱で早く消す）。
    /// </summary>
    public static bool IsHuman(RadioLogEntry e) =>
        e.Speakers.Any(s => !IsAuto(s)) || (e.Dispatcher.Length > 0 && e.Dispatcher != TrainRadio.AutoDispatcherLabel);

    private static bool IsAuto(RadioLogSpeaker s) =>
        s.Auto || s.Label == TrainRadio.AutoDispatcherLabel || s.Label.EndsWith("（自動運転）", StringComparison.Ordinal);

    /// <summary>ゴミ箱の中身（新しく入れたものから）。</summary>
    public List<RadioLogEntry> TrashList()
    {
        lock (_gate) return Enumerable.Reverse(_trash).ToList();
    }

    public int TrashCount()
    {
        lock (_gate) return _trash.Count;
    }

    /// <summary>交信をゴミ箱に入れる（ファイルを .trash/日付/ へ移して、一覧から外す）。うまくいかなければ理由を返す。</summary>
    public string? Trash(string date, string id, string crewId, string crewName)
    {
        if (!IsDate(date) || !IsId(id)) return "交信の指定が正しくありません";
        lock (_gate)
        {
            if (!_index.TryGetValue(date, out var list) || list.Find(x => x.Id == id) is not { } e) return "その交信はもうありません";
            var now = _clock.GetUtcNow();
            var human = IsHuman(e);
            try
            {
                MoveFiles(Path.Combine(_dir, date), Path.Combine(_trashDir, date), id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "交信の記録 {Date}/{Id} をゴミ箱に入れられませんでした", date, id);
                return "ゴミ箱に入れられませんでした";
            }

            list.Remove(e);
            if (list.Count == 0) _index.Remove(date);
            e.TrashedUtc = now;
            e.TrashedBy = crewId;
            e.TrashedByName = crewName;
            e.Human = human;
            e.PurgeUtc = now.AddHours(Math.Max(1, human ? _options.TrashHumanHours : _options.TrashAutoHours));
            WriteMeta(_trashDir, e);
            _trash.Add(e);
            _logger.LogInformation("交信の記録 {Date}/{Id} をゴミ箱に入れました（{Purge:yyyy-MM-dd HH:mm} UTC に完全に消します）", date, id, e.PurgeUtc);
            return null;
        }
    }

    /// <summary>ゴミ箱から元に戻す。</summary>
    public string? Restore(string date, string id)
    {
        if (!IsDate(date) || !IsId(id)) return "交信の指定が正しくありません";
        lock (_gate)
        {
            if (_trash.Find(x => x.Date == date && x.Id == id) is not { } e) return "その交信はゴミ箱にありません";
            if (string.CompareOrdinal(date, OldestDate()) < 0) return $"残す日数（{_options.KeepDays}日）を過ぎた日の交信なので、戻せません";
            try
            {
                MoveFiles(Path.Combine(_trashDir, date), Path.Combine(_dir, date), id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "交信の記録 {Date}/{Id} を戻せませんでした", date, id);
                return "戻せませんでした";
            }

            _trash.Remove(e);
            e.TrashedUtc = null;
            e.TrashedBy = null;
            e.TrashedByName = null;
            e.PurgeUtc = null;
            e.Human = null;
            WriteMeta(_dir, e);
            if (!_index.TryGetValue(date, out var list)) _index[date] = list = new List<RadioLogEntry>();
            list.Add(e);
            list.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
            TryDeleteEmpty(Path.Combine(_trashDir, date));
            return null;
        }
    }

    /// <summary>ゴミ箱から完全に消す。</summary>
    public string? Purge(string date, string id)
    {
        if (!IsDate(date) || !IsId(id)) return "交信の指定が正しくありません";
        RadioLogEntry? e;
        lock (_gate)
        {
            e = _trash.Find(x => x.Date == date && x.Id == id);
            if (e == null) return "その交信はゴミ箱にありません";
            _trash.Remove(e);
        }

        DeleteFiles(_trashDir, e);
        return null;
    }

    private static void MoveFiles(string from, string to, string id)
    {
        Directory.CreateDirectory(to);
        var moved = new List<string>();
        try
        {
            foreach (var ext in Exts)
            {
                var src = Path.Combine(from, id + ext);
                if (!File.Exists(src)) continue;
                File.Move(src, Path.Combine(to, id + ext), true);
                moved.Add(ext);
            }
        }
        catch
        {
            // 途中で失敗したら、移した分を戻す（片方に分かれたままにしない）
            foreach (var ext in moved)
                try { File.Move(Path.Combine(to, id + ext), Path.Combine(from, id + ext), true); } catch { }
            throw;
        }
    }

    private void WriteMeta(string root, RadioLogEntry e)
    {
        try
        {
            File.WriteAllText(Path.Combine(root, e.Date, e.Id + ".json"), JsonSerializer.Serialize(e, _json));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "交信の記録 {Date}/{Id} の目録を書けませんでした", e.Date, e.Id);
        }
    }

    private void DeleteFiles(string root, RadioLogEntry e)
    {
        foreach (var ext in Exts)
            try { File.Delete(Path.Combine(root, e.Date, e.Id + ext)); } catch { }
        // 空になった日のフォルダは、ゴミ箱の側だけ消す（録音の側は、書いている途中の交信とぶつからないよう残す）
        if (root == _trashDir) TryDeleteEmpty(Path.Combine(root, e.Date));
    }

    private static void TryDeleteEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch
        {
        }
    }
}
