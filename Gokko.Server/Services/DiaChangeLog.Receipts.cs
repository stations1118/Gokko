using Microsoft.Data.Sqlite;

namespace Gokko.Server.Services;

/// <summary>運転通告券の受領（だれが・いつ［受領］を押したか）。DiaTickets が読み書きする。</summary>
public sealed record DiaTicketReceipt(string Number, string CrewId, string CrewName, string? Train, DateTime Utc, string GameTime);

/// <summary>
/// 運転整理の記録の DB（DiaChanges.db）の、運転通告券の受領の表（D4）。通告の表（notices）とは分けて持ち、
/// 通告が消えたら（3か月より古い運転日）受領も消す（<see cref="PruneReceipts"/>）。
/// </summary>
public sealed partial class DiaChangeLog
{
    private bool _receiptTable;

    // 受領の表は、はじめて使うときに作る（通告の表を作る段は D3 のもの）。_lock の中で呼ぶ
    private void EnsureReceiptTable(SqliteConnection c)
    {
        if (_receiptTable) return;
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS notice_receipts (
                number TEXT NOT NULL,
                crew_id TEXT NOT NULL,
                crew_name TEXT NOT NULL,
                train TEXT,
                at_utc TEXT NOT NULL,
                game_time TEXT NOT NULL,
                PRIMARY KEY (number, crew_id)
            );
            """;
        cmd.ExecuteNonQuery();
        _receiptTable = true;
    }

    /// <summary>
    /// 受領を残す。同じ人がもう受領していれば、前のもの（最初に押した時刻）を返す。保存できなければ null。
    /// </summary>
    public DiaTicketReceipt? SaveReceipt(DiaTicketReceipt r)
    {
        if (!_ready) return null;
        try
        {
            lock (_lock)
            {
                using var c = Open();
                EnsureReceiptTable(c);
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = """
                        INSERT OR IGNORE INTO notice_receipts (number, crew_id, crew_name, train, at_utc, game_time)
                        VALUES ($no, $id, $name, $train, $at, $game)
                        """;
                    cmd.Parameters.AddWithValue("$no", r.Number);
                    cmd.Parameters.AddWithValue("$id", r.CrewId);
                    cmd.Parameters.AddWithValue("$name", r.CrewName);
                    cmd.Parameters.AddWithValue("$train", (object?)r.Train ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$at", r.Utc.ToString("O"));
                    cmd.Parameters.AddWithValue("$game", r.GameTime);
                    cmd.ExecuteNonQuery();
                }
                return ReadReceipts(c, "WHERE number = $no AND crew_id = $id", ("$no", r.Number), ("$id", r.CrewId)).FirstOrDefault();
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} に通告 {Number} の受領を書けませんでした", DatabaseFileName, r.Number);
            return null;
        }
    }

    /// <summary>その運転日の通告の受領（通告の番号の順、押した順）。</summary>
    public List<DiaTicketReceipt> ReceiptsOfDay(string day)
    {
        if (!_ready) return new();
        try
        {
            lock (_lock)
            {
                using var c = Open();
                EnsureReceiptTable(c);
                return ReadReceipts(c, "WHERE number IN (SELECT number FROM notices WHERE day = $day)", ("$day", day));
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} の受領を読めませんでした", DatabaseFileName);
            return new();
        }
    }

    /// <summary>通告が消えた（3か月より古い運転日）受領を消す。消した件数。</summary>
    public int PruneReceipts()
    {
        if (!_ready) return 0;
        try
        {
            lock (_lock)
            {
                using var c = Open();
                EnsureReceiptTable(c);
                using var cmd = c.CreateCommand();
                cmd.CommandText = "DELETE FROM notice_receipts WHERE number NOT IN (SELECT number FROM notices)";
                return cmd.ExecuteNonQuery();
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} の古い受領を消せませんでした", DatabaseFileName);
            return 0;
        }
    }

    private static List<DiaTicketReceipt> ReadReceipts(SqliteConnection c, string where, params (string Name, string Value)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT number, crew_id, crew_name, train, at_utc, game_time FROM notice_receipts " + where + " ORDER BY number, at_utc";
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<DiaTicketReceipt>();
        while (r.Read())
            list.Add(new DiaTicketReceipt(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                DateTime.Parse(r.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind), r.GetString(5)));
        return list;
    }
}
