using Gokko.Common;
using Microsoft.Data.Sqlite;

namespace Gokko.Server.Services;

/// <summary>
/// 運転整理の記録の1件の中の明細（通常ダイヤからの変更1つ）。
/// Kind は種類: track 番線・hold 抑止・stop 臨時停車・臨時通過・打ち切り・openAt 発車時刻・order 出発順序・section 走行順・
/// eventStop 催物用臨停設定・turn 折り返しの変更（後運用の差し替え・直接折返・途中折返し）。cancel 運休（臨時列車のグループの所定の列車の運休。運行番号でつながって運休になった列車も1つずつ）。
/// Action は set（入れる）・change（変える）・clear（外す。所定に戻す）。
/// Train・Station は列番・駅ID（出発順序は Station と、向きを Train の代わりに "上り"・"下り"、走行順は Station〜Station2）。
/// Scheduled は通常ダイヤ（時刻表）での値（番線 "3"・停車 "停車"／"通過"・発車時刻 "21:03:15"。分からない・ないものは null）。
/// Before・After は変える前・後の指示（null は指示なし＝通常ダイヤのまま）。
/// BeforeSource・BeforeOp は、変える前の指示を入れた出所と、それを記録した1件の番号（上書き・取消のときに、どの記録を上書き・取消したか）。
/// </summary>
public sealed record DiaChangeItem(
    string Kind, string Action, string? Train, string? Station, string? Station2, string? Scheduled, string? Before, string? After,
    InstructionSource Source, InstructionMark? BeforeSource, long? BeforeOp, string Text);

/// <summary>運転整理の記録の1件（操作1回）。Id は通し番号。Day は運転日（実際の時刻で 4時区切り）。GameTime は入れたときのロープレ時刻。</summary>
public sealed record DiaChangeOp(long Id, DateTime Utc, string Day, string GameTime, string? Operation, InstructionSource Source, IReadOnlyList<DiaChangeItem> Items);

/// <summary>
/// 運転整理の記録（通常ダイヤからの変更）。のちの通告書（通告番号・文面・タブレットや FAX への配信）の元になる。
/// ・司令用管理画面などの操作1回（API の呼び出し1回）を1件にする。折り返しの変更で番線3つと打ち切りを入れたら、明細4つの1件
/// ・操作の外（自動の処理・駅扱い）は、変更1つを1件にする
/// ・出所（司令員・駅扱い・自動＝処理の名前）は明細ごとに持つ。通告にするかどうかは、あとで出所を見て決める（全部残す）
/// ・指示の上書き・取消も1件として残し、上書き・取消した記録の番号（BeforeOp）を付ける
/// ・片づけ（列車が駅を抜けたので指示を消す・順序から外す）は記録しない（ダイヤの変更ではないため）
/// 記録するだけで、指示の動きは何も変えない。
/// Data/DiaChanges.db（SQLite。WAL で DiaChanges.db-wal・-shm も出る）に保存し、サーバーを再起動しても残す。本番への反映で消さない。
/// 運転日が3か月より古い記録・通告は消す（<see cref="Prune"/>。DiaNotices が起動時と6時間ごとに呼ぶ）。
/// </summary>
public sealed partial class DiaChangeLog
{
    public const string DatabaseFileName = "DiaChanges.db";

    private readonly string _dbPath;
    private readonly RailData _rail;
    private readonly GameClock _clock;
    private readonly ILogger<DiaChangeLog>? _log;
    private readonly object _lock = new();
    private readonly bool _ready;

    // いま入っている指示を記録した1件の番号（種類・列番か駅・駅か向き → 番号）。再起動すると指示も消えるので、メモリだけで持つ
    private readonly Dictionary<(string Kind, string A, string B), long> _liveOps = new();

    // 操作1回（API の呼び出し1回）の中の変更をまとめる入れ物。呼び出しの中の非同期の流れに引き継がれる
    private static readonly AsyncLocal<Batch?> Current = new();

    private sealed class Batch(string? operation)
    {
        public readonly string? Operation = operation;
        public readonly List<DiaChangeItem> Items = new();
    }

    public DiaChangeLog(string dataDir, RailData rail, GameClock clock, ILogger<DiaChangeLog>? log = null)
    {
        _rail = rail;
        _clock = clock;
        _log = log;
        _dbPath = Path.Combine(dataDir, DatabaseFileName);
        try
        {
            Directory.CreateDirectory(dataDir);
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS ops (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    at_utc TEXT NOT NULL,
                    day TEXT NOT NULL,
                    game_time TEXT NOT NULL,
                    operation TEXT,
                    source_kind TEXT NOT NULL,
                    source_name TEXT NOT NULL,
                    source_label TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ops_day ON ops(day);
                CREATE TABLE IF NOT EXISTS items (
                    op_id INTEGER NOT NULL REFERENCES ops(id) ON DELETE CASCADE,
                    seq INTEGER NOT NULL,
                    kind TEXT NOT NULL,
                    action TEXT NOT NULL,
                    train TEXT,
                    station TEXT,
                    station2 TEXT,
                    scheduled TEXT,
                    before_value TEXT,
                    after_value TEXT,
                    source_kind TEXT NOT NULL,
                    source_name TEXT NOT NULL,
                    source_label TEXT NOT NULL,
                    before_source_kind TEXT,
                    before_source_name TEXT,
                    before_source_at TEXT,
                    before_op INTEGER,
                    text TEXT NOT NULL,
                    PRIMARY KEY (op_id, seq)
                );
                CREATE INDEX IF NOT EXISTS items_train ON items(train);
                CREATE INDEX IF NOT EXISTS items_station ON items(station);
                """;
            cmd.ExecuteNonQuery();
            CreateNoticeTable(c);
            _ready = true;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} を開けませんでした。運転整理の記録は残しません", DatabaseFileName);
        }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true
        }.ToString());
        c.Open();
        using var p = c.CreateCommand();
        p.CommandText = "PRAGMA busy_timeout=5000";
        p.ExecuteNonQuery();
        return c;
    }

    /// <summary>
    /// 操作1回の始まり。返したものを Dispose するまでに入った変更を、まとめて1件にする（Program.cs が API の呼び出しごとに使う）。
    /// operation は操作の名前（API の道 "route/turn" など）。
    /// </summary>
    public IDisposable Begin(string? operation)
    {
        var outer = Current.Value;
        var batch = new Batch(operation);
        Current.Value = batch;
        return new End(this, batch, outer);
    }

    private sealed class End(DiaChangeLog log, Batch batch, Batch? outer) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            Current.Value = outer;
            List<DiaChangeItem> items;
            lock (batch) items = batch.Items.ToList();
            if (items.Count > 0) log.Save(batch.Operation, items);
        }
    }

    /// <summary>
    /// 明細を1つ足す。操作の中ならその操作の1件に入れ、外なら1件として保存する。
    /// 運休（第2波）など、CentralControl を通らない変更もここから足す（Kind に新しい種類を付ける）。
    /// </summary>
    public void Add(DiaChangeItem item)
    {
        if (Current.Value is { } batch)
        {
            lock (batch) batch.Items.Add(item);
            return;
        }
        Save(item.Source.Kind == InstructionSourceKind.Auto ? item.Source.Name : null, [item]);
    }

    // ---- 受け口（Program.cs でつなぐ） ----

    /// <summary>CentralControl.Altered を受ける。</summary>
    public void OnInstruction(InstructionChange c)
    {
        var action = c.Before == null ? "set" : c.After == null ? "clear" : "change";
        string? train = null, station, station2 = null, scheduled = null;
        string text;
        switch (c.What)
        {
            case "order":
                station = c.A;
                train = c.B == nameof(Dir.Up) ? Dir.Up.Label() : Dir.Down.Label();
                text = $"{Name(station)} {train}出発順序: {c.Before ?? "ダイヤどおり"} → {c.After ?? "ダイヤどおりに戻す"}";
                break;
            case "section":
                station = c.A;
                station2 = c.B;
                text = $"{Name(station)}〜{Name(station2)} 走行順: {c.Before ?? "ダイヤどおり"} → {c.After ?? "ダイヤどおりに戻す"}";
                break;
            default:
                train = c.A;
                station = c.B;
                scheduled = Scheduled(c.What, train, station);
                text = $"{train} {Name(station)} {Describe(c.What, scheduled, c.Before, c.After)}";
                break;
        }

        var key = (c.What, c.A, c.B);
        Add(new DiaChangeItem(c.What, action, train, station, station2, scheduled, c.Before, c.After, c.Source, c.Prev, LiveOp(key), text), key, c.After != null);
    }

    /// <summary>TurnChanges.Altered を受ける（後運用の差し替え・直接折返・途中折返しと、その取消）。</summary>
    public void OnTurn(InstructionSource source, string train, string? station, string message)
    {
        var undo = message.Contains("取消");
        var key = ("turn", train, "");
        Add(new DiaChangeItem("turn", undo ? "clear" : "set", train, station, null, null, null, null, source, null, LiveOp(key), message), key, !undo);
    }

    /// <summary>EventStops.Altered を受ける（催物用臨停設定の追加・削除。入れるのは司令員）。</summary>
    public void OnEventStop(bool added, EventStopRule rule)
    {
        var key = ("eventStop", rule.Id.ToString(), "");
        var value = EventStops.Describe(rule);
        Add(new DiaChangeItem("eventStop", added ? "set" : "clear", null, rule.Station, null, null, added ? null : value, added ? value : null,
            InstructionSource.Dispatcher, null, LiveOp(key), $"催物用臨停設定: {(added ? "追加" : "削除")} {value}"), key, added);
    }

    /// <summary>
    /// TempTrains.CancelsChanged を受ける（臨時列車のグループの運休を、司令用管理画面で適用・取消した。入れるのは司令員。出所は InstructionSource.Untenka で、通告にはしない）。列車ごとに明細1つ。
    /// value は運休の中身の文（「全区間運休」など）。運行番号でつながって運休になった列車は、文に元の列車を書く。
    /// </summary>
    public void OnCancel(bool on, string group, string train, string? station, string value, string? by)
    {
        var key = ("cancel", train, "");
        // 差し替えで運休になった列車は、文に訳（…に回したため）が入っている
        var why = by != null && !value.Contains("回したため") ? $"（{by} の運休で、運行番号でつながる後の列車）" : "";
        var what = value.EndsWith("（差し替え）") ? "差し替え" : "運休";
        var text = on ? $"{train} {what}: 所定 → {value}{why}（臨時列車「{group}」）" : $"{train} {what}: {value} → 所定に戻す（臨時列車「{group}」の取消）";
        Add(new DiaChangeItem("cancel", on ? "set" : "clear", train, station, null, null, on ? null : value, on ? value : null,
            InstructionSource.Untenka, null, LiveOp(key), text), key, on);
    }

    private long? LiveOp((string, string, string) key)
    {
        lock (_lock) return _liveOps.TryGetValue(key, out var id) ? id : null;
    }

    // 明細を足し、保存のあとで、いま入っている指示の記録の番号を付け直す（入れた・変えたなら付け、外したなら消す）
    private void Add(DiaChangeItem item, (string, string, string) key, bool live)
    {
        // DB を開けなかったときは保存しない（Save が始めに戻る）ので、待ちに入れない（入れると消えずに増え続ける）
        if (!_ready) return;
        lock (_lock) _pending[item] = (key, live);
        Add(item);
    }

    // 保存を待っている明細の、指示のキー（保存して番号が決まったら _liveOps に移す）
    private readonly Dictionary<DiaChangeItem, ((string, string, string) Key, bool Live)> _pending = new(ReferenceEqualityComparer.Instance);

    private string Name(string? station) => station == null ? "" : _rail.Line.StationName(station);

    /// <summary>通常ダイヤ（時刻表の所定）での値。臨時列車は、その列車の時刻表。</summary>
    private string? Scheduled(string what, string train, string station)
    {
        var no = RailData.NormalizeTrain(train);
        var dia = _rail.BaseDia.GetValueOrDefault(no) ?? _rail.DiaOf(no);
        if (dia == null) return null;
        switch (what)
        {
            case "track":
                return dia.Stations.TryGetValue(station, out var st) && st.Track is { } t ? t.ToString() : null;
            case "stop":
                var s = dia.Stops.FirstOrDefault(x => x.StationId == station);
                return s?.Stop switch { "停" => "停車", "通" => "通過", "運停" => "運転停車", _ => null };
            case "openAt":
                var d = dia.Stops.FirstOrDefault(x => x.StationId == station);
                return d?.Dep ?? d?.Arr;
            default:
                return null;
        }
    }

    private static string StopText(string v) => v switch { "停車" => "臨時停車", "通過" => "臨時通過", _ => v };

    private static string Describe(string what, string? sched, string? before, string? after)
    {
        var back = sched == null ? "所定に戻す" : $"所定（{sched}）に戻す";
        var from = sched == null ? "所定" : $"所定 {sched}";
        return what switch
        {
            "track" => $"番線: {(before != null ? before : from)} → {after ?? back}",
            "hold" => $"抑止: {before ?? "なし"} → {after ?? "解除"}",
            "stop" => $"停車・通過: {(before != null ? StopText(before) : from)} → {(after != null ? StopText(after) : back)}",
            "openAt" => $"発車時刻: {before ?? from} → {after ?? back}",
            _ => $"{what}: {before ?? "なし"} → {after ?? "なし"}"
        };
    }

    // ---- 保存・読み出し ----

    /// <summary>運転日（実際の時刻で 4時区切り）。</summary>
    public static string DayOf(DateTime utc) => utc.ToLocalTime().AddHours(-4).ToString("yyyy-MM-dd");

    /// <summary>記録の1件を保存した（番号と明細）。通告の下書き（DiaNoticeDrafts）が受ける。ロックの外で呼ぶ。</summary>
    public event Action<long, IReadOnlyList<DiaChangeItem>>? Saved;

    private void Save(string? operation, List<DiaChangeItem> items)
    {
        if (!_ready || items.Count == 0) return;
        var now = DateTime.UtcNow;
        var head = items[0].Source;
        long saved;
        try
        {
            lock (_lock)
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                long id;
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO ops (at_utc, day, game_time, operation, source_kind, source_name, source_label)
                        VALUES ($at, $day, $game, $op, $sk, $sn, $sl);
                        SELECT last_insert_rowid();
                        """;
                    cmd.Parameters.AddWithValue("$at", now.ToString("O"));
                    cmd.Parameters.AddWithValue("$day", DayOf(now));
                    cmd.Parameters.AddWithValue("$game", _clock.TextAt(now));
                    cmd.Parameters.AddWithValue("$op", (object?)operation ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$sk", head.KindKey);
                    cmd.Parameters.AddWithValue("$sn", head.Name);
                    cmd.Parameters.AddWithValue("$sl", head.Label);
                    id = (long)cmd.ExecuteScalar()!;
                }

                for (var i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    using var cmd = c.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO items (op_id, seq, kind, action, train, station, station2, scheduled, before_value, after_value,
                            source_kind, source_name, source_label, before_source_kind, before_source_name, before_source_at, before_op, text)
                        VALUES ($id, $seq, $kind, $action, $train, $st, $st2, $sched, $before, $after,
                            $sk, $sn, $sl, $bsk, $bsn, $bsa, $bop, $text)
                        """;
                    object V(object? v) => v ?? DBNull.Value;
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$seq", i + 1);
                    cmd.Parameters.AddWithValue("$kind", it.Kind);
                    cmd.Parameters.AddWithValue("$action", it.Action);
                    cmd.Parameters.AddWithValue("$train", V(it.Train));
                    cmd.Parameters.AddWithValue("$st", V(it.Station));
                    cmd.Parameters.AddWithValue("$st2", V(it.Station2));
                    cmd.Parameters.AddWithValue("$sched", V(it.Scheduled));
                    cmd.Parameters.AddWithValue("$before", V(it.Before));
                    cmd.Parameters.AddWithValue("$after", V(it.After));
                    cmd.Parameters.AddWithValue("$sk", it.Source.KindKey);
                    cmd.Parameters.AddWithValue("$sn", it.Source.Name);
                    cmd.Parameters.AddWithValue("$sl", it.Source.Label);
                    cmd.Parameters.AddWithValue("$bsk", V(it.BeforeSource?.Source.KindKey));
                    cmd.Parameters.AddWithValue("$bsn", V(it.BeforeSource?.Source.Name));
                    cmd.Parameters.AddWithValue("$bsa", V(it.BeforeSource?.Utc.ToString("O")));
                    cmd.Parameters.AddWithValue("$bop", V(it.BeforeOp));
                    cmd.Parameters.AddWithValue("$text", it.Text);
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
                saved = id;

                foreach (var it in items)
                {
                    if (!_pending.Remove(it, out var p)) continue;
                    if (p.Live) _liveOps[p.Key] = id;
                    else _liveOps.Remove(p.Key);
                }
            }
        }
        catch (Exception ex)
        {
            lock (_lock) foreach (var it in items) _pending.Remove(it);
            _log?.LogWarning(ex, "{File} に運転整理の記録を書けませんでした", DatabaseFileName);
            return;
        }

        Saved?.Invoke(saved, items);
    }

    /// <summary>その運転日の記録（古い順）。day は "yyyy-MM-dd"。</summary>
    public List<DiaChangeOp> OfDay(string day)
    {
        var list = new List<DiaChangeOp>();
        if (!_ready) return list;
        lock (_lock)
        {
            using var c = Open();
            var ops = new Dictionary<long, (DateTime Utc, string Day, string Game, string? Op, InstructionSource Src, List<DiaChangeItem> Items)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT id, at_utc, day, game_time, operation, source_kind, source_name FROM ops WHERE day = $day ORDER BY id";
                cmd.Parameters.AddWithValue("$day", day);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    ops[r.GetInt64(0)] = (DateTime.Parse(r.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind), r.GetString(2), r.GetString(3),
                        r.IsDBNull(4) ? null : r.GetString(4), SourceOf(r.GetString(5), r.GetString(6)), new List<DiaChangeItem>());
            }

            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT i.op_id, i.kind, i.action, i.train, i.station, i.station2, i.scheduled, i.before_value, i.after_value,
                        i.source_kind, i.source_name, i.before_source_kind, i.before_source_name, i.before_source_at, i.before_op, i.text
                    FROM items i JOIN ops o ON o.id = i.op_id WHERE o.day = $day ORDER BY i.op_id, i.seq
                    """;
                cmd.Parameters.AddWithValue("$day", day);
                using var r = cmd.ExecuteReader();
                string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
                while (r.Read())
                {
                    if (!ops.TryGetValue(r.GetInt64(0), out var op)) continue;
                    InstructionMark? before = S(11) is { } bk
                        ? new InstructionMark(SourceOf(bk, S(12) ?? ""), DateTime.Parse(S(13)!, null, System.Globalization.DateTimeStyles.RoundtripKind))
                        : null;
                    op.Items.Add(new DiaChangeItem(r.GetString(1), r.GetString(2), S(3), S(4), S(5), S(6), S(7), S(8),
                        SourceOf(r.GetString(9), r.GetString(10)), before, r.IsDBNull(14) ? null : r.GetInt64(14), r.GetString(15)));
                }
            }

            foreach (var (id, op) in ops) list.Add(new DiaChangeOp(id, op.Utc, op.Day, op.Game, op.Op, op.Src, op.Items));
        }
        return list;
    }

    /// <summary>記録のある運転日（新しい順）。</summary>
    public List<string> Days()
    {
        var list = new List<string>();
        if (!_ready) return list;
        lock (_lock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT day FROM ops ORDER BY day DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
        }
        return list;
    }

    private static InstructionSource SourceOf(string kind, string name) => kind switch
    {
        "dispatcher" => new InstructionSource(InstructionSourceKind.Dispatcher, name),
        "station" => new InstructionSource(InstructionSourceKind.Station, name),
        _ => InstructionSource.Auto(name)
    };

    /// <summary>画面・API に返す形（確かめ用の一覧。通告書の形は、のちの段階で決める）。</summary>
    public static object View(DiaChangeOp op) => new
    {
        id = op.Id, at = op.Utc, day = op.Day, gameTime = op.GameTime, operation = op.Operation,
        source = new { kind = op.Source.KindKey, name = op.Source.Name, label = op.Source.Label },
        items = op.Items.Select(i => new
        {
            kind = i.Kind, action = i.Action, train = i.Train, station = i.Station, station2 = i.Station2,
            scheduled = i.Scheduled, before = i.Before, after = i.After,
            source = new { kind = i.Source.KindKey, name = i.Source.Name, label = i.Source.Label },
            beforeSource = i.BeforeSource?.View(), beforeOp = i.BeforeOp, text = i.Text
        })
    };
}
