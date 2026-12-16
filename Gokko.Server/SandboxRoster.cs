using Gokko.Server.Services;
using Microsoft.Data.Sqlite;

namespace Gokko.Server;

/// <summary>
/// サンドボックスに切り替えるときに、本番の名簿の一部だけを写す（Discord のログインを本番と共通にするため）。
/// 写すのは社員番号・名前・入社年度・所属・Discord の紐づけ（HMAC）・役職だけ。
/// パスワード・ログインの合い札・行路の割り当て・出勤・申請は写さない。サンドボックスから本番へは書き戻さない。
///
/// サーバーの exe を、サーバーとしてではなく次の形で動かす（deploy/sandbox/gokko-switch が使う）:
///   Gokko.Server --export-roster 本番のCrew.dbの写し 書き出すファイル   … 本番の exe で
///   Gokko.Server --import-roster 書き出したファイル サンドボックスのData … 試す機能の exe で
/// 2つに分けるのは、試している最中のコードに、本番のパスワードや合い札の控えを見せないため。
/// </summary>
public static class SandboxRoster
{
    /// <summary>引数が名簿の写しなら、それをして終了コードを返す。ふつうの起動なら null。</summary>
    public static int? Run(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("--export-roster" or "--import-roster")) return null;
        if (args.Length != 3)
        {
            Console.Error.WriteLine("使い方: --export-roster 元のCrew.db 書き出すファイル ／ --import-roster 書き出したファイル Dataフォルダ");
            return 2;
        }

        try
        {
            var count = args[0] == "--export-roster" ? Export(args[1], args[2]) : Import(args[1], args[2]);
            Console.WriteLine($"名簿: {count}人");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"名簿を写せませんでした: {ex.Message}");
            return 1;
        }
    }

    internal static int Export(string source, string target)
    {
        if (!File.Exists(source)) throw new FileNotFoundException("元の名簿がありません");
        if (File.Exists(target)) File.Delete(target);
        using var db = Open(target, SqliteOpenMode.ReadWriteCreate);
        Exec(db, null, "ATTACH DATABASE $path AS src", ("$path", source));
        Exec(db, null, "CREATE TABLE users AS SELECT id, name, join_year, depot, discord_hash, created_utc FROM src.users");
        Exec(db, null, "CREATE TABLE roles AS SELECT user_id, role FROM src.roles");
        Exec(db, null, "DETACH DATABASE src");
        return Count(db, "users");
    }

    internal static int Import(string source, string dataDir)
    {
        if (!File.Exists(source)) throw new FileNotFoundException("書き出した名簿がありません");
        _ = new CrewRoster(dataDir); // 表を作る（試す機能が表の形を変えていれば、その形になる）
        using var db = Open(Path.Combine(dataDir, CrewRoster.DatabaseFileName), SqliteOpenMode.ReadWrite);
        Exec(db, null, "ATTACH DATABASE $path AS src", ("$path", source));
        if (Count(db, "src.users") == 0) throw new InvalidDataException("書き出した名簿が空です");
        Exec(db, null, "PRAGMA foreign_keys = ON");
        using (var tx = db.BeginTransaction())
        {
            // 本番にいなくなった人・紐づけが変わった人は、サンドボックスのログインも消す（関わる表は外部キーで一緒に消える）
            Exec(db, tx, "DELETE FROM users WHERE NOT EXISTS (SELECT 1 FROM src.users s WHERE s.id = users.id AND s.discord_hash = users.discord_hash)");
            // すでにいる人は、サンドボックスでのログイン・行路の割り当てを残したまま、名前などだけ本番に合わせる
            Exec(db, tx, """
                INSERT INTO users (id, name, join_year, depot, salt, password_hash, discord_hash, created_utc)
                SELECT id, name, join_year, depot, '', '', discord_hash, created_utc FROM src.users WHERE true
                ON CONFLICT(id) DO UPDATE SET name = excluded.name, join_year = excluded.join_year, depot = excluded.depot
                """);
            Exec(db, tx, "DELETE FROM roles");
            Exec(db, tx, "INSERT INTO roles (user_id, role) SELECT user_id, role FROM src.roles WHERE user_id IN (SELECT id FROM users)");
            Exec(db, tx, "DELETE FROM applications");
            tx.Commit();
        }

        Exec(db, null, "DETACH DATABASE src");
        return Count(db, "users");
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static void Exec(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        using var c = db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = sql;
        foreach (var (name, value) in values) c.Parameters.AddWithValue(name, value);
        c.ExecuteNonQuery();
    }

    private static int Count(SqliteConnection db, string table)
    {
        using var c = db.CreateCommand();
        c.CommandText = $"SELECT COUNT(*) FROM {table}";
        return Convert.ToInt32(c.ExecuteScalar());
    }
}
