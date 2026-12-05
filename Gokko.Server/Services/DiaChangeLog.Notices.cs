using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Gokko.Server.Services;

/// <summary>
/// 運転整理の記録の DB（DiaChanges.db）の、発行した通告の表と、古いものを消す処理。
/// 通告の中身（文面・宛先）は JSON で1列に入れ、探すのに使うもの（番号・運転日・列車・宛先の駅・取消）は列にも持つ。
/// </summary>
public sealed partial class DiaChangeLog
{
    /// <summary>記録・通告を残す長さ（運転日で数える）。</summary>
    public const int KeepMonths = 3;

    private static readonly JsonSerializerOptions NoticeJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void CreateNoticeTable(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS notices (
                number TEXT PRIMARY KEY,
                day TEXT NOT NULL,
                seq INTEGER NOT NULL,
                at_utc TEXT NOT NULL,
                kind TEXT NOT NULL,
                train TEXT,
                stations TEXT NOT NULL,
                cancelled_by TEXT,
                body TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS notices_day ON notices(day, seq);
            CREATE INDEX IF NOT EXISTS notices_train ON notices(train);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>その運転日の、いちばん大きい通し番（なければ 0）。</summary>
    public int LastNoticeSeq(string day)
    {
        if (!_ready) return 0;
        lock (_lock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM notices WHERE day = $day";
            cmd.Parameters.AddWithValue("$day", day);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    /// <summary>
    /// 発行した通告を保存し、取り消した通告に「取消」の印（取り消した通告の番号）を付ける。1つのトランザクションで。
    /// 保存できなければ false（DB を開けないときも）。
    /// </summary>
    public bool SaveNotice(DiaNotice n)
    {
        if (!_ready) return false;
        try
        {
            lock (_lock)
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO notices (number, day, seq, at_utc, kind, train, stations, cancelled_by, body)
                        VALUES ($no, $day, $seq, $at, $kind, $train, $st, NULL, $body)
                        """;
                    cmd.Parameters.AddWithValue("$no", n.Number);
                    cmd.Parameters.AddWithValue("$day", n.Day);
                    cmd.Parameters.AddWithValue("$seq", n.Seq);
                    cmd.Parameters.AddWithValue("$at", n.Utc.ToString("O"));
                    cmd.Parameters.AddWithValue("$kind", n.Kind);
                    cmd.Parameters.AddWithValue("$train", (object?)n.Train ?? DBNull.Value);
                    // 駅で探すときに LIKE '%,駅,%' で引けるように、両端にも「,」を付ける
                    cmd.Parameters.AddWithValue("$st", "," + string.Join(",", n.Stations) + ",");
                    cmd.Parameters.AddWithValue("$body", JsonSerializer.Serialize(n with { CancelledBy = null }, NoticeJson));
                    cmd.ExecuteNonQuery();
                }

                foreach (var old in n.Cancels)
                {
                    using var cmd = c.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE notices SET cancelled_by = $by WHERE number = $no AND cancelled_by IS NULL";
                    cmd.Parameters.AddWithValue("$by", n.Number);
                    cmd.Parameters.AddWithValue("$no", old);
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            return true;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} に通告 {Number} を書けませんでした", DatabaseFileName, n.Number);
            return false;
        }
    }

    /// <summary>
    /// その運転日の通告（通し番の順）。train を渡すとその列車あてだけ、station を渡すとその駅あて（運転通告書の出る駅）だけ。
    /// </summary>
    public List<DiaNotice> NoticesOfDay(string day, string? train = null, string? station = null)
    {
        var list = new List<DiaNotice>();
        if (!_ready) return list;
        lock (_lock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT body, cancelled_by FROM notices WHERE day = $day"
                + (train != null ? " AND train = $train" : "")
                + (station != null ? " AND stations LIKE $st" : "")
                + " ORDER BY seq";
            cmd.Parameters.AddWithValue("$day", day);
            if (train != null) cmd.Parameters.AddWithValue("$train", train);
            if (station != null) cmd.Parameters.AddWithValue("$st", "%," + station + ",%");
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (ReadNotice(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)) is { } n) list.Add(n);
        }
        return list;
    }

    /// <summary>番号で通告を1つ読む。なければ null。</summary>
    public DiaNotice? Notice(string number)
    {
        if (!_ready) return null;
        lock (_lock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT body, cancelled_by FROM notices WHERE number = $no";
            cmd.Parameters.AddWithValue("$no", number);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadNotice(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)) : null;
        }
    }

    /// <summary>通告のある運転日（新しい順）。</summary>
    public List<string> NoticeDays()
    {
        var list = new List<string>();
        if (!_ready) return list;
        lock (_lock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT day FROM notices ORDER BY day DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
        }
        return list;
    }

    private DiaNotice? ReadNotice(string body, string? cancelledBy)
    {
        try
        {
            return JsonSerializer.Deserialize<DiaNotice>(body, NoticeJson) is { } n ? n with { CancelledBy = cancelledBy } : null;
        }
        catch (JsonException ex)
        {
            _log?.LogWarning(ex, "{File} の通告を読めませんでした", DatabaseFileName);
            return null;
        }
    }

    /// <summary>運転日 day（yyyy-MM-dd）より <see cref="KeepMonths"/> か月前の運転日（これより前の運転日を消す）。</summary>
    public static string PruneBefore(string day) =>
        DateTime.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).AddMonths(-KeepMonths).ToString("yyyy-MM-dd");

    /// <summary>
    /// 運転日が3か月より古い記録（ops・items）と通告を消す。消した件数（記録・通告）を返す。
    /// 3か月分は残すので、本番でも DiaChanges.db* のファイルそのものは消さない。
    /// </summary>
    public (int Ops, int Notices) Prune(DateTime nowUtc)
    {
        if (!_ready) return (0, 0);
        var before = PruneBefore(DayOf(nowUtc));
        try
        {
            lock (_lock)
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                int Run(string sql)
                {
                    using var cmd = c.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sql;
                    cmd.Parameters.AddWithValue("$before", before);
                    return cmd.ExecuteNonQuery();
                }
                // 明細（items）は ops の ON DELETE CASCADE で消える（接続で外部キーを有効にしている）。念のため先に消す
                Run("DELETE FROM items WHERE op_id IN (SELECT id FROM ops WHERE day < $before)");
                var ops = Run("DELETE FROM ops WHERE day < $before");
                var notices = Run("DELETE FROM notices WHERE day < $before");
                tx.Commit();
                return (ops, notices);
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} の古い記録を消せませんでした", DatabaseFileName);
            return (0, 0);
        }
    }
}
