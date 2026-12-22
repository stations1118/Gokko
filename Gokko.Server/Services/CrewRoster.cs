using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Gokko.Server.Services;

/// <summary>
/// 乗務員（ユーザー）と、行路への割り当て（勤怠管理）。Data/Crew.db に保存し、サーバーを再起動しても残す。
/// ・ユーザーは社員番号（8桁）で見分ける。ログインも社員番号で、画面に出すのも社員番号（ID:10103200）。ユーザー名は名簿に載せるだけ
///   社員番号 = 元号（1 令和・9 平成・8 昭和）＋ 入社年度の和暦2桁 ＋ 連番5桁（01000〜99999 から空きをランダムに。所属は入社後に決まるので、番号では分けない）
///   例: 10103200 = 令和元年度（2019年度）入社
/// ・ログインは Discord（DiscordAuth）。Discord のユーザー ID はそのまま持たず、鍵つきのハッシュ（HMAC）だけを保存する。1つの Discord に社員番号1つ
///   新しい人は Discord でログインして申請し、勤怠管理で承認すると名簿に入る（申請の Discord のユーザー名は、承認・却下したら捨てる）
/// ・移行のあいだは、社員番号とパスワードでもログインできる（PasswordUntil まで）。パスワードでログインした人には、Discord との紐づけを勧める。
///   紐づけたら、その人のパスワードは消す。パスワードはサーバーが作って一度だけ見せ、保存するのはハッシュだけ。忘れたら勤怠管理で出し直す
///   （秘密の質問はやめた。前の版で保存した質問と答えのハッシュは、次に保存するときに消える）
/// ・ログインすると合い札（トークン）を渡し、タブレット・クライアントはそれで読みに来る。パスワードを出し直すと、それまでの合い札は使えなくなる
/// ・パスワードを続けて間違えたら、しばらく受け付けない
/// ・行路（Data/Duties.csv）1つに、ユーザーを1人割り当てる。タブレットが読みに来た時刻を覚えておき、「ログイン中」と出す
/// ・タブレットで［出勤］すると、行路のない人に空いている行路をランダムに1つ割り当てる（所属が合うもの・前回と違うもの・ほかの人と列車が重ならないもの）。
///   列番を入れて開いたら、その列車の行路を割り当てる。ほかの人がもう持っていれば、あとから来た人を「臨変」として重ねて持たせる
/// </summary>
public sealed class CrewRoster
{
    public const string FileName = "Crew.json";
    public const string DatabaseFileName = "Crew.db";

    /// <summary>振れる役職。「司令員」は、クライアントで司令として参加できる（列車無線の応答・一斉通告・区間防護）。</summary>
    public const string DispatcherRole = "司令員";
    /// <summary>「信号扱い」は、信号制御盤の鍵（解放の鍵など）を刺して回せる。てこ・ボタンは、盤を開いてログインした人なら誰でも扱える。</summary>
    public const string RelayKeyRole = "信号扱い";
    /// <summary>「運転課課長代理」は、運転課の画面で、催物用の臨時列車の申請を承認できる。</summary>
    public const string PlanningRole = "運転課課長代理";
    /// <summary>「車両部」は、車両部の画面で、車両の割り当て（差し替え・検査を早める・次の日の計画）を扱える。司令が決めたものは変えられない（司令が優先）。</summary>
    public const string RollingStockRole = "車両部";
    /// <summary>
    /// 「管理者」は、管理キーなしで、ログインだけで勤怠管理の乗務員タブ（乗務員の登録・申請の受理・役職の付与など）を扱える。
    /// 管理者の役職を付け外しできるのは、管理キーで入った人と管理者だけ。出勤はしない（司令員がいる・いないには関わらない）。
    /// </summary>
    public const string AdminRole = "管理者";
    public static readonly string[] RoleNames = [DispatcherRole, RelayKeyRole, PlanningRole, RollingStockRole, AdminRole];
    /// <summary>出勤する役職（勤怠管理の「出勤者」に出す）。</summary>
    private static readonly string[] AttendRoleNames = [DispatcherRole, RelayKeyRole];

    /// <summary>所属（乗務区）。社員番号には関係しない。</summary>
    public static readonly string[] Depots = ["道列", "駒列"];

    private static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(20);
    private const int MaxFailures = 5;
    private static readonly TimeSpan LockTime = TimeSpan.FromMinutes(10);
    private const string PasswordChars = "abcdefghjkmnpqrstuvwxyz23456789"; // 見間違えやすい i l o 0 1 を除く

    private readonly object _lock = new();
    private readonly string _dataDir;
    private readonly string _dbPath;
    private readonly string _jsonPath;
    private readonly ILogger<CrewRoster>? _log;
    private bool _loaded; // 起動時に DB（か Crew.json）を読み終えたか
    private List<CrewUser> _users = new();
    // 合い札のハッシュ → 人（引くたびに全員の合い札を探さないための索引）。null なら次に引くときに作り直す。
    // 合い札を出したとき・人を消したときに null にする。外した合い札は、引いたあとで本人の TokenHashes にあるか確かめるので、作り直さなくてよい
    private Dictionary<string, CrewUser>? _byToken;
    private Dictionary<string, string> _assign = new(); // 行路番号 → 社員番号
    private Dictionary<string, DateTime> _attend = new(); // 出勤した人（社員番号 → 出勤した時刻 UTC）
    // 車掌の出勤（社員番号 → 行路と出勤した時刻）。運転士の出勤（_attend・_assign）とは別に持ち、運転士の担当を見る処理には入らない
    private Dictionary<string, ConductorAttend> _conductors = new();
    private Dictionary<string, Dictionary<string, RoleAttend>> _roleAttend = new(); // 役職の出勤（司令員・信号扱い → 社員番号 → 出勤した時刻・駅）。乗務の出勤とは別
    private Dictionary<string, string> _lastDuty = new(); // 社員番号 → 前回割り当てた行路番号（自動割り当てで同じ行路を避ける）
    private HashSet<string> _auto = new(); // 自動で割り当てた行路番号（手で選び直すと消える）
    private List<CrewApplication> _applications = new(); // Discord で申請した新しい人
    private List<ExtraAssign> _extras = new(); // 臨変（すでにほかの人が持っている行路を、あとから重ねて持った人）
    private readonly Dictionary<string, (DateTime Utc, string Train)> _seen = new(StringComparer.OrdinalIgnoreCase);
    // FollowTrain（運転している列車の行路へ切り替える）で使う。保存しない
    private readonly Dictionary<string, string> _followSeen = new(); // 社員番号 → 前に見た、運転している列車の列番（列番が変わったときだけ切り替える）
    private readonly HashSet<string> _followHold = new(); // 行路を選び直した・外した人（次に見た列番は、切り替えずに覚えるだけ）
    private readonly Dictionary<string, DateTime> _lastAction = new(); // 社員番号 → 最後に操作した時刻（UTC。保存しない。再起動したら起動した時刻から数える）
    private readonly DateTime _startUtc = DateTime.UtcNow;

    /// <summary>司令員が何も操作しないまま、この時間がたったら自動で退勤させる（退勤忘れ）。</summary>
    public static readonly TimeSpan DispatcherIdleLimit = TimeSpan.FromMinutes(30);
    /// <summary>司令員がいないときに開放した駅の信号扱いが、これだけ操作しなければ自動で退勤させる（StationRelease。司令員と同じ30分）。</summary>
    public static readonly TimeSpan RelayIdleLimit = TimeSpan.FromMinutes(30);
    /// <summary>出勤した乗務員が、タブレットも開かず運転もしないまま、この時間がたったら自動で退勤させる（行路を外す。退勤忘れ）。</summary>
    public static readonly TimeSpan CrewIdleLimit = TimeSpan.FromMinutes(30);
    private readonly Dictionary<string, DateTime> _crewActive = new(); // 社員番号 → 乗務員が最後にタブレットを開いた・運転していた時刻（UTC。保存しない）
    private readonly Dictionary<string, (int Count, DateTime Until)> _failures = new(StringComparer.OrdinalIgnoreCase);

    public sealed class CrewUser
    {
        /// <summary>社員番号（8桁）。</summary>
        public string Id { get; set; } = "";

        /// <summary>ユーザー名（名簿に載せるだけ。画面には社員番号を出す）。</summary>
        public string Name { get; set; } = "";

        /// <summary>入社年度（西暦）。</summary>
        public int JoinYear { get; set; }

        /// <summary>所属（道列・駒列）。</summary>
        public string Depot { get; set; } = "";

        /// <summary>役職（「司令員」など）。勤怠管理で振る。</summary>
        public List<string> Roles { get; set; } = new();

        public string Salt { get; set; } = "";
        public string PasswordHash { get; set; } = "";

        /// <summary>紐づけた Discord のユーザー ID の HMAC（DiscordAuth.HashId）。紐づけていなければ空。</summary>
        public string DiscordHash { get; set; } = "";
        public List<string> TokenHashes { get; set; } = new();

        /// <summary>
        /// 仮の合い札（TokenHashes のうち、PC のクライアントで合言葉なしにログインしたもの）。
        /// クライアントが合言葉を入れてサーバーに接続したら本物になる（ConfirmToken）。それまでは画面（タブレットなど）では使えない。
        /// </summary>
        public List<string> PendingTokenHashes { get; set; } = new();
        public DateTime CreatedUtc { get; set; }
    }

    /// <summary>Discord で申請した新しい人（勤怠管理で承認すると名簿に入る）。</summary>
    public sealed class CrewApplication
    {
        /// <summary>申請の番号（承認・却下で使う）。</summary>
        public string Key { get; set; } = "";
        public string DiscordHash { get; set; } = "";

        /// <summary>Discord のユーザー名（担当者が本人か確かめる用。承認・却下したら消える）。</summary>
        public string DiscordName { get; set; } = "";
        public string Name { get; set; } = "";
        public int JoinYear { get; set; }
        public string Depot { get; set; } = "";

        /// <summary>もう社員番号を持っている人が入れた社員番号（承認すると、その人に紐づける）。新しい人は空。</summary>
        public string ExistingId { get; set; } = "";
        public DateTime Utc { get; set; }
    }

    /// <summary>臨変: 行路 Duty を、担当者とは別に User も持つ（列番を入れて乗ったら、その列車の行路がもう埋まっていたとき）。</summary>
    public sealed class ExtraAssign
    {
        public string Duty { get; set; } = "";
        public string User { get; set; } = "";
        public DateTime Utc { get; set; }
    }

    private sealed class FileShape
    {
        public List<CrewUser> Users { get; set; } = new();
        public Dictionary<string, string> Assignments { get; set; } = new();
        public Dictionary<string, DateTime> Attendance { get; set; } = new();
        public Dictionary<string, string> LastDuties { get; set; } = new();
        public List<string> AutoAssigned { get; set; } = new();
        public List<ExtraAssign> Extras { get; set; } = new();
        public Dictionary<string, Dictionary<string, RoleAttend>> RoleAttendance { get; set; } = new();
        public List<CrewApplication> Applications { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public CrewRoster(string dataDir, ILogger<CrewRoster>? log = null)
    {
        _dataDir = dataDir;
        _jsonPath = Path.Combine(dataDir, FileName);
        _dbPath = Path.Combine(dataDir, DatabaseFileName);
        _log = log;
        try
        {
            // DBがない場合はテーブルを作る。既存データはJSONから初回だけ移行する。
            InitializeDatabase();
            if (WasMigrated())
            {
                LoadDatabase();
                _loaded = true;
            }
            else if (File.Exists(_jsonPath) && JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_jsonPath), Json) is { } f)
            {
                // Crew.json からの初回移行。移行後は json_migrated を残す。
                _users = f.Users.Where(u => !string.IsNullOrWhiteSpace(u.Name)).ToList();

                // 社員番号のなかったころのユーザーには、作った年度・道列で番号を振る（割り当ては、ユーザー名から社員番号に置き換える）
                var oldNames = _users.ToDictionary(u => u, u => u.Name);
                foreach (var u in _users)
                {
                    if (IsEmployeeId(u.Id) && _users.Count(x => x.Id == u.Id) == 1) continue;
                    if (u.JoinYear == 0) u.JoinYear = FiscalYear(u.CreatedUtc == default ? DateTime.UtcNow : u.CreatedUtc);
                    if (!Depots.Contains(u.Depot)) u.Depot = Depots[0];
                    u.Id = "";
                    u.Id = NewEmployeeId(u.JoinYear) ?? "";
                }

                _assign = new Dictionary<string, string>();
                foreach (var (duty, who) in f.Assignments)
                {
                    var u = _users.FirstOrDefault(x => x.Id == who) ?? _users.FirstOrDefault(x => string.Equals(oldNames[x], who, StringComparison.OrdinalIgnoreCase));
                    if (u == null) continue;
                    _assign[duty] = u.Id;
                }

                var ids = _users.Select(u => u.Id).ToHashSet();
                _attend = f.Attendance.Where(x => ids.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
                _lastDuty = f.LastDuties.Where(x => ids.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
                _auto = f.AutoAssigned.Where(_assign.ContainsKey).ToHashSet();
                _extras = f.Extras.Where(x => ids.Contains(x.User) && x.Duty.Length > 0).ToList();
                _roleAttend = f.RoleAttendance.Where(x => AttendRoleNames.Contains(x.Key))
                    .ToDictionary(x => x.Key, x => x.Value.Where(a => _users.Any(u => u.Id == a.Key && u.Roles.Contains(x.Key))).ToDictionary(a => a.Key, a => a.Value));
                _applications = f.Applications.Where(x => x.Key.Length > 0 && x.DiscordHash.Length > 0).ToList();

                _loaded = true;
                Save();
            }
            else
            {
                _loaded = true;
                Save();
            }
        }
        catch (Exception ex)
        {
            // 途中まで読んだもの（名簿だけ・割り当ての途中まで、など）では始めない。空で始め、DB には書かない（Save・ExecuteUpdate が _loaded を見る）。
            // 途中までの名簿のまま書くと、読めなかった人と同じ社員番号を新しく振って上書きする、などが起きるため
            _users = new();
            _assign = new();
            _attend = new();
            _conductors = new();
            _roleAttend = new();
            _lastDuty = new();
            _auto = new();
            _applications = new();
            _extras = new();
            _log?.LogError(ex, "{File} を読めませんでした。空で始め、再起動して読めるまで {File} には書きません", DatabaseFileName, DatabaseFileName);
        }
    }

    private void Save()
    {
        // 起動時に読み込めなかったとき（メモリが空か途中まで）は、全部の書き直しで DB を上書きしない
        if (!_loaded)
        {
            _log?.LogWarning("{File} を読み込めなかったため、全部の書き直しはしません", DatabaseFileName);
            return;
        }

        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            // メモリ上の現行状態をDBへ反映するため、関連テーブルを一度に置き換える。
            // DELETEとINSERTが途中で失敗した場合も、トランザクションで元の状態を保つ。
            Execute(connection, transaction, "DELETE FROM applications");
            Execute(connection, transaction, "DELETE FROM conductor_attendance");
            Execute(connection, transaction, "DELETE FROM role_attendance");
            Execute(connection, transaction, "DELETE FROM extras");
            Execute(connection, transaction, "DELETE FROM auto_assignments");
            Execute(connection, transaction, "DELETE FROM last_duties");
            Execute(connection, transaction, "DELETE FROM attendance");
            Execute(connection, transaction, "DELETE FROM assignments");
            Execute(connection, transaction, "DELETE FROM token_hashes");
            Execute(connection, transaction, "DELETE FROM roles");
            Execute(connection, transaction, "DELETE FROM users");

            foreach (var u in _users)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    INSERT INTO users
                        (id, name, join_year, depot, salt, password_hash, discord_hash, created_utc)
                    VALUES
                        ($id, $name, $join_year, $depot, $salt, $password_hash, $discord_hash, $created_utc)
                    """;
                Add(cmd, "$id", u.Id);
                Add(cmd, "$name", u.Name);
                Add(cmd, "$join_year", u.JoinYear);
                Add(cmd, "$depot", u.Depot);
                Add(cmd, "$salt", u.Salt);
                Add(cmd, "$password_hash", u.PasswordHash);
                Add(cmd, "$discord_hash", u.DiscordHash);
                Add(cmd, "$created_utc", DateTimeText(u.CreatedUtc));
                cmd.ExecuteNonQuery();

                foreach (var role in u.Roles.Distinct(StringComparer.Ordinal))
                {
                    Execute(connection, transaction,
                        "INSERT INTO roles (user_id, role) VALUES ($user_id, $role)",
                        ("$user_id", u.Id), ("$role", role));
                }

                foreach (var hash in u.TokenHashes.Distinct(StringComparer.Ordinal))
                {
                    Execute(connection, transaction,
                        "INSERT INTO token_hashes (user_id, hash, pending) VALUES ($user_id, $hash, $pending)",
                        ("$user_id", u.Id), ("$hash", hash),
                        ("$pending", u.PendingTokenHashes.Contains(hash) ? 1 : 0));
                }
            }

            foreach (var (duty, user) in _assign)
                Execute(connection, transaction,
                    "INSERT INTO assignments (duty, user_id) VALUES ($duty, $user_id)",
                    ("$duty", duty), ("$user_id", user));
            foreach (var (user, at) in _attend)
                Execute(connection, transaction,
                    "INSERT INTO attendance (user_id, utc) VALUES ($user_id, $utc)",
                    ("$user_id", user), ("$utc", DateTimeText(at)));
            foreach (var (user, conductor) in _conductors)
                WriteConductor(connection, transaction, user, conductor);
            foreach (var (user, duty) in _lastDuty)
                Execute(connection, transaction,
                    "INSERT INTO last_duties (user_id, duty) VALUES ($user_id, $duty)",
                    ("$user_id", user), ("$duty", duty));
            foreach (var duty in _auto)
                Execute(connection, transaction,
                    "INSERT INTO auto_assignments (duty) VALUES ($duty) ON CONFLICT(duty) DO NOTHING",
                    ("$duty", duty));
            foreach (var extra in _extras.DistinctBy(x => (x.Duty, x.User))) // 古い Crew.json に重なりがあっても移行を止めない
                Execute(connection, transaction,
                    "INSERT INTO extras (duty, user_id, utc) VALUES ($duty, $user_id, $utc)",
                    ("$duty", extra.Duty), ("$user_id", extra.User), ("$utc", DateTimeText(extra.Utc)));
            foreach (var (role, people) in _roleAttend)
                foreach (var (user, attendance) in people)
                    Execute(connection, transaction,
                        "INSERT INTO role_attendance (role, user_id, utc, station) VALUES ($role, $user_id, $utc, $station)",
                        ("$role", role), ("$user_id", user), ("$utc", DateTimeText(attendance.Utc)), ("$station", attendance.Station));
            foreach (var application in _applications.DistinctBy(x => x.Key))
            {
                Execute(connection, transaction, """
                    INSERT INTO applications
                        (key, discord_hash, discord_name, name, join_year, depot, existing_id, utc)
                    VALUES
                        ($key, $discord_hash, $discord_name, $name, $join_year, $depot, $existing_id, $utc)
                    """,
                    ("$key", application.Key), ("$discord_hash", application.DiscordHash),
                    ("$discord_name", application.DiscordName), ("$name", application.Name),
                    ("$join_year", application.JoinYear), ("$depot", application.Depot),
                    ("$existing_id", application.ExistingId), ("$utc", DateTimeText(application.Utc)));
            }

            Execute(connection, transaction,
                "INSERT INTO meta (key, value) VALUES ('json_migrated', '1') ON CONFLICT(key) DO UPDATE SET value = excluded.value");
            transaction.Commit();
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} に保存できませんでした", DatabaseFileName);
        }
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true // ユーザーを消したら役職・合い札も消す（SQLite の既定に頼らない）
        }.ToString());
        connection.Open();
        // 書き込み待ちが発生した場合に、短い競合だけは待ってから失敗させる。
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private static void Add(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            Add(command, name, value);
        command.ExecuteNonQuery();
    }

    private void ExecuteUpdate(Action<SqliteConnection, SqliteTransaction> update)
    {
        // 起動時に読み込めなかったとき（メモリは空）は、部分の書き込みもしない（読めなかった中身を消したり上書きしたりしないように）
        if (!_loaded)
        {
            _log?.LogWarning("{File} を読み込めなかったため、書き込みません", DatabaseFileName);
            return;
        }

        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            update(connection, transaction);
            transaction.Commit();
        }
        catch (Exception ex)
        {
            // 部分的な更新に失敗したら、メモリの内容で全部書き直して DB をそろえる（ずれたまま再起動で消えないように）
            _log?.LogWarning(ex, "{File} の更新に失敗したため、全部書き直します", DatabaseFileName);
            Save();
        }
    }

    private void UpsertUser(SqliteConnection connection, SqliteTransaction transaction, CrewUser u)
    {
        Execute(connection, transaction, """
            INSERT INTO users
                (id, name, join_year, depot, salt, password_hash, discord_hash, created_utc)
            VALUES
                ($id, $name, $join_year, $depot, $salt, $password_hash, $discord_hash, $created_utc)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                join_year = excluded.join_year,
                depot = excluded.depot,
                salt = excluded.salt,
                password_hash = excluded.password_hash,
                discord_hash = excluded.discord_hash,
                created_utc = excluded.created_utc
            """,
            ("$id", u.Id), ("$name", u.Name), ("$join_year", u.JoinYear), ("$depot", u.Depot),
            ("$salt", u.Salt), ("$password_hash", u.PasswordHash), ("$discord_hash", u.DiscordHash),
            ("$created_utc", DateTimeText(u.CreatedUtc)));
    }

    private void SyncUserRelations(SqliteConnection connection, SqliteTransaction transaction, CrewUser u)
    {
        Execute(connection, transaction, "DELETE FROM roles WHERE user_id = $id", ("$id", u.Id));
        Execute(connection, transaction, "DELETE FROM token_hashes WHERE user_id = $id", ("$id", u.Id));
        foreach (var role in u.Roles.Distinct(StringComparer.Ordinal))
            Execute(connection, transaction,
                "INSERT INTO roles (user_id, role) VALUES ($id, $role)",
                ("$id", u.Id), ("$role", role));
        foreach (var hash in u.TokenHashes.Distinct(StringComparer.Ordinal))
            Execute(connection, transaction,
                "INSERT INTO token_hashes (user_id, hash, pending) VALUES ($id, $hash, $pending)",
                ("$id", u.Id), ("$hash", hash),
                ("$pending", u.PendingTokenHashes.Contains(hash) ? 1 : 0));
    }

    private void SaveUser(CrewUser u)
    {
        ExecuteUpdate((connection, transaction) =>
        {
            UpsertUser(connection, transaction, u);
            SyncUserRelations(connection, transaction, u);
        });
    }

    /// <param name="duties">その人が担当していた行路（自動の印も外す。auto_assignments は users につながっていないため）</param>
    private void DeleteUser(string id, IEnumerable<string> duties)
    {
        ExecuteUpdate((connection, transaction) =>
        {
            foreach (var duty in duties)
                Execute(connection, transaction, "DELETE FROM auto_assignments WHERE duty = $duty", ("$duty", duty));
            // 外部キーでも消えるが、念のため明示して消す（同じ社員番号で作り直した人に、役職や合い札が残らないように）
            foreach (var table in new[] { "roles", "token_hashes", "assignments", "attendance", "last_duties", "extras", "role_attendance", "conductor_attendance" })
                Execute(connection, transaction, $"DELETE FROM {table} WHERE user_id = $id", ("$id", id));
            Execute(connection, transaction, "DELETE FROM users WHERE id = $id", ("$id", id));
        });
    }

    private void RenameUserId(string oldId, string newId, CrewUser u)
    {
        ExecuteUpdate((connection, transaction) =>
        {
            Execute(connection, transaction, "PRAGMA defer_foreign_keys=ON");
            Execute(connection, transaction,
                "UPDATE users SET id = $new_id, name = $name, join_year = $join_year, depot = $depot WHERE id = $old_id",
                ("$new_id", newId), ("$name", u.Name), ("$join_year", u.JoinYear),
                ("$depot", u.Depot), ("$old_id", oldId));
            Execute(connection, transaction, "UPDATE roles SET user_id = $new_id WHERE user_id = $old_id",
                ("$new_id", newId), ("$old_id", oldId));
            Execute(connection, transaction, "UPDATE token_hashes SET user_id = $new_id WHERE user_id = $old_id",
                ("$new_id", newId), ("$old_id", oldId));
            Execute(connection, transaction, "UPDATE assignments SET user_id = $new_id WHERE user_id = $old_id",
                ("$new_id", newId), ("$old_id", oldId));
            Execute(connection, transaction, "UPDATE attendance SET user_id = $new_id WHERE user_id = $old_id",
                ("$new_id", newId), ("$old_id", oldId));
            Execute(connection, transaction, "UPDATE last_duties SET user_id = $new_id WHERE user_id = $old_id",
                ("$new_id", newId), ("$old_id", oldId));
            Execute(connection, transaction, "UPDATE extras SET user_id = $new_id WHERE user_id = $old_id",
                ("$new_id", newId), ("$old_id", oldId));
            Execute(connection, transaction, "UPDATE role_attendance SET user_id = $new_id WHERE user_id = $old_id",
                ("$new_id", newId), ("$old_id", oldId));
            Execute(connection, transaction, "UPDATE conductor_attendance SET user_id = $new_id WHERE user_id = $old_id",
                ("$new_id", newId), ("$old_id", oldId));
        });
    }

    private void DeleteApplication(string key)
    {
        ExecuteUpdate((connection, transaction) =>
            Execute(connection, transaction, "DELETE FROM applications WHERE key = $key", ("$key", key)));
    }

    private void SetAttendance(string id, DateTime? at) =>
        ExecuteUpdate((connection, transaction) => WriteAttendance(connection, transaction, id, at));

    private void SetRoleAttendance(string role, string id, RoleAttend? attendance) =>
        ExecuteUpdate((connection, transaction) => WriteRoleAttendance(connection, transaction, role, id, attendance));

    /// <summary>乗務の出勤を DB に書く（at が null なら外す）。出勤の書き込みはすべてここを通す。</summary>
    private static void WriteAttendance(SqliteConnection connection, SqliteTransaction transaction, string id, DateTime? at)
    {
        Execute(connection, transaction, "DELETE FROM attendance WHERE user_id = $id", ("$id", id));
        if (at.HasValue)
            Execute(connection, transaction,
                "INSERT INTO attendance (user_id, utc) VALUES ($id, $utc)",
                ("$id", id), ("$utc", DateTimeText(at.Value)));
    }

    /// <summary>車掌の出勤を DB に書く（conductor が null なら外す）。</summary>
    private static void WriteConductor(SqliteConnection connection, SqliteTransaction transaction, string id, ConductorAttend? conductor)
    {
        Execute(connection, transaction, "DELETE FROM conductor_attendance WHERE user_id = $id", ("$id", id));
        if (conductor != null)
            Execute(connection, transaction,
                "INSERT INTO conductor_attendance (user_id, duty, utc) VALUES ($id, $duty, $utc)",
                ("$id", id), ("$duty", conductor.Duty), ("$utc", DateTimeText(conductor.Utc)));
    }

    /// <summary>役職の出勤を DB に書く（attendance が null なら外す）。役職の出勤の書き込みはすべてここを通す。</summary>
    private static void WriteRoleAttendance(SqliteConnection connection, SqliteTransaction transaction, string role, string id, RoleAttend? attendance)
    {
        Execute(connection, transaction,
            "DELETE FROM role_attendance WHERE role = $role AND user_id = $id",
            ("$role", role), ("$id", id));
        if (attendance != null)
            Execute(connection, transaction,
                "INSERT INTO role_attendance (role, user_id, utc, station) VALUES ($role, $id, $utc, $station)",
                ("$role", role), ("$id", id),
                ("$utc", DateTimeText(attendance.Utc)), ("$station", attendance.Station));
    }

    /// <summary>
    /// 行路の担当を DB に書く（担当・自動で割り当てた印・前回の行路）。auto が false なら自動の印を外す。
    /// 担当は上書き（メモリでは空いている行路にしか入れないので、DB がそろっていれば上書きは起きない）。
    /// </summary>
    private static void WriteAssignment(SqliteConnection connection, SqliteTransaction transaction, string duty, string user, bool auto)
    {
        Execute(connection, transaction,
            "INSERT INTO assignments (duty, user_id) VALUES ($duty, $id) ON CONFLICT(duty) DO UPDATE SET user_id = excluded.user_id",
            ("$duty", duty), ("$id", user));
        Execute(connection, transaction,
            auto ? "INSERT INTO auto_assignments (duty) VALUES ($duty) ON CONFLICT(duty) DO NOTHING"
                 : "DELETE FROM auto_assignments WHERE duty = $duty",
            ("$duty", duty));
        Execute(connection, transaction,
            "INSERT INTO last_duties (user_id, duty) VALUES ($id, $duty) ON CONFLICT(user_id) DO UPDATE SET duty = excluded.duty",
            ("$id", user), ("$duty", duty));
    }

    private static string DateTimeText(DateTime value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime DateTimeValue(SqliteDataReader reader, int ordinal) =>
        DateTime.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private void InitializeDatabase()
    {
        Directory.CreateDirectory(_dataDir);
        using var connection = OpenConnection();
        // WALで読み取り中の書き込みを妨げにくくし、外部キー制約を有効にする。
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON";
        pragma.ExecuteNonQuery();
        using var command = connection.CreateCommand();
        // usersを軸に、役職・トークン・割り当て・出勤・申請を分けて保存する。
        // usersを削除すると、外部キー制約により関連データも削除される。
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS users (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                join_year INTEGER NOT NULL,
                depot TEXT NOT NULL,
                salt TEXT NOT NULL,
                password_hash TEXT NOT NULL,
                discord_hash TEXT NOT NULL,
                created_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS roles (
                user_id TEXT NOT NULL,
                role TEXT NOT NULL,
                PRIMARY KEY (user_id, role),
                FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS token_hashes (
                user_id TEXT NOT NULL,
                hash TEXT NOT NULL,
                pending INTEGER NOT NULL,
                PRIMARY KEY (hash),
                FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS assignments (
                duty TEXT PRIMARY KEY,
                user_id TEXT NOT NULL,
                FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS attendance (
                user_id TEXT PRIMARY KEY,
                utc TEXT NOT NULL,
                FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS last_duties (
                user_id TEXT PRIMARY KEY,
                duty TEXT NOT NULL,
                FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS auto_assignments (
                duty TEXT PRIMARY KEY
            );
            CREATE TABLE IF NOT EXISTS extras (
                duty TEXT NOT NULL,
                user_id TEXT NOT NULL,
                utc TEXT NOT NULL,
                PRIMARY KEY (duty, user_id),
                FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS role_attendance (
                role TEXT NOT NULL,
                user_id TEXT NOT NULL,
                utc TEXT NOT NULL,
                station TEXT NOT NULL,
                PRIMARY KEY (role, user_id),
                FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
            );
            -- 車掌の出勤。外部キーは付けない（この表を知らない版に戻して社員番号を変えても、更新が失敗しないように）
            CREATE TABLE IF NOT EXISTS conductor_attendance (
                user_id TEXT PRIMARY KEY,
                duty TEXT NOT NULL,
                utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS applications (
                key TEXT PRIMARY KEY,
                discord_hash TEXT NOT NULL,
                discord_name TEXT NOT NULL,
                name TEXT NOT NULL,
                join_year INTEGER NOT NULL,
                depot TEXT NOT NULL,
                existing_id TEXT NOT NULL,
                utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_token_hashes_user ON token_hashes(user_id);
            CREATE INDEX IF NOT EXISTS idx_assignments_user ON assignments(user_id);
            CREATE INDEX IF NOT EXISTS idx_extras_user ON extras(user_id);
            """;
        command.ExecuteNonQuery();
    }

    private bool WasMigrated()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = 'json_migrated'";
        return command.ExecuteScalar()?.ToString() == "1";
    }

    private void LoadDatabase()
    {
        using var connection = OpenConnection();

        // SQLiteから起動時のメモリ状態へ復元する。以後の更新はロック内で高速に行う。
        _users.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT id, name, join_year, depot, salt, password_hash, discord_hash, created_utc
                FROM users
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                _users.Add(new CrewUser
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    JoinYear = reader.GetInt32(2),
                    Depot = reader.GetString(3),
                    Salt = reader.GetString(4),
                    PasswordHash = reader.GetString(5),
                    DiscordHash = reader.GetString(6),
                    CreatedUtc = DateTimeValue(reader, 7)
                });
            }
        }

        foreach (var u in _users)
        {
            using var roles = connection.CreateCommand();
            roles.CommandText = "SELECT role FROM roles WHERE user_id = $id";
            Add(roles, "$id", u.Id);
            using (var reader = roles.ExecuteReader())
                while (reader.Read()) u.Roles.Add(reader.GetString(0));

            using var tokens = connection.CreateCommand();
            tokens.CommandText = "SELECT hash, pending FROM token_hashes WHERE user_id = $id ORDER BY rowid";
            Add(tokens, "$id", u.Id);
            using (var reader = tokens.ExecuteReader())
            {
                while (reader.Read())
                {
                    var hash = reader.GetString(0);
                    u.TokenHashes.Add(hash);
                    if (reader.GetInt32(1) != 0) u.PendingTokenHashes.Add(hash);
                }
            }
        }

        _assign.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT duty, user_id FROM assignments";
            using var reader = command.ExecuteReader();
            while (reader.Read()) _assign[reader.GetString(0)] = reader.GetString(1);
        }
        _attend.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT user_id, utc FROM attendance";
            using var reader = command.ExecuteReader();
            while (reader.Read()) _attend[reader.GetString(0)] = DateTimeValue(reader, 1);
        }
        _lastDuty.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT user_id, duty FROM last_duties";
            using var reader = command.ExecuteReader();
            while (reader.Read()) _lastDuty[reader.GetString(0)] = reader.GetString(1);
        }
        _auto.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT duty FROM auto_assignments";
            using var reader = command.ExecuteReader();
            while (reader.Read()) _auto.Add(reader.GetString(0));
        }
        _extras.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT duty, user_id, utc FROM extras";
            using var reader = command.ExecuteReader();
            while (reader.Read()) _extras.Add(new ExtraAssign
            {
                Duty = reader.GetString(0),
                User = reader.GetString(1),
                Utc = DateTimeValue(reader, 2)
            });
        }
        _conductors.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT user_id, duty, utc FROM conductor_attendance";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var user = reader.GetString(0);
                // この表を知らない版で消した人の行と、その版で運転士になった人の行は読まない（運転士を優先する）
                if (_users.Any(u => u.Id == user) && !_attend.ContainsKey(user) && !_assign.ContainsValue(user) && !_extras.Any(x => x.User == user))
                    _conductors[user] = new ConductorAttend(reader.GetString(1), DateTimeValue(reader, 2));
            }
        }
        _roleAttend.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT role, user_id, utc, station FROM role_attendance";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var role = reader.GetString(0);
                if (!AttendRoleNames.Contains(role)) continue; // 出勤しない役職（運転課課長代理など）は読まない
                if (!_roleAttend.TryGetValue(role, out var people))
                    _roleAttend[role] = people = new Dictionary<string, RoleAttend>();
                people[reader.GetString(1)] = new RoleAttend
                {
                    Utc = DateTimeValue(reader, 2),
                    Station = reader.GetString(3)
                };
            }
        }
        _applications.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT key, discord_hash, discord_name, name, join_year, depot, existing_id, utc
                FROM applications
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                _applications.Add(new CrewApplication
                {
                    Key = reader.GetString(0),
                    DiscordHash = reader.GetString(1),
                    DiscordName = reader.GetString(2),
                    Name = reader.GetString(3),
                    JoinYear = reader.GetInt32(4),
                    Depot = reader.GetString(5),
                    ExistingId = reader.GetString(6),
                    Utc = DateTimeValue(reader, 7)
                });
            }
        }
    }

    /// <summary>社員番号の人の名前（名簿のユーザー名）。いない・名前が空なら null。</summary>
    public string? NameOf(string? id)
    {
        lock (_lock) return Find(id)?.Name is { Length: > 0 } n ? n.Trim() : null;
    }

    /// <summary>社員番号（「ID:」付き・全角でもよい）か、ユーザー名で探す。</summary>
    private CrewUser? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var id = NormalizeId(key);
        return _users.FirstOrDefault(u => u.Id == id)
               ?? _users.FirstOrDefault(u => string.Equals(u.Name, key.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    // ---- 社員番号 ----

    private static readonly TimeZoneInfo Jst = FindJst();

    private static TimeZoneInfo FindJst()
    {
        foreach (var id in new[] { "Tokyo Standard Time", "Asia/Tokyo" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch
            {
                // 次の名前で探す
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("JST", TimeSpan.FromHours(9), "JST", "JST");
    }

    /// <summary>その日の年度（4月はじまり、日本時間）。</summary>
    public static int FiscalYear(DateTime utc)
    {
        var t = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Jst);
        return t.Month >= 4 ? t.Year : t.Year - 1;
    }

    /// <summary>選べる入社年度（昭和40年度〜今年度。定年65歳でも、15歳で入った人までまだ在籍している範囲）。</summary>
    public static (int From, int To) JoinYears => (1965, FiscalYear(DateTime.UtcNow));

    /// <summary>入力された社員番号をならす（全角→半角、「ID:」・空白・ハイフンを除く）。</summary>
    public static string NormalizeId(string? s)
    {
        var t = (s ?? "").Normalize(NormalizationForm.FormKC).Trim();
        if (t.StartsWith("ID", StringComparison.OrdinalIgnoreCase)) t = t[2..].TrimStart(':', ' ');
        return t.Replace("-", "").Replace(" ", "");
    }

    public static bool IsEmployeeId(string? s) => s is { Length: 8 } && s.All(char.IsAsciiDigit) && s[0] != '0';

    /// <summary>社員番号の上3桁（元号＋和暦の年）。令和元年度 = 101、平成元年度 = 901、昭和63年度 = 863（2019年度は令和元年度、1989年度は平成元年度とする）。</summary>
    private static string EraPrefix(int year) => year >= 2019 ? $"1{year - 2018:D2}" : year >= 1989 ? $"9{year - 1988:D2}" : $"8{year - 1925:D2}";

    /// <summary>新しい社員番号（その年度の範囲から、空いている番号をランダムに）。空きがなければ null。</summary>
    private string? NewEmployeeId(int year)
    {
        var prefix = EraPrefix(year);
        const int lo = 1000;
        for (var i = 0; i < 5000; i++)
        {
            var id = prefix + (lo + RandomNumberGenerator.GetInt32(100000 - lo)).ToString("D5");
            if (_users.All(u => u.Id != id)) return id;
        }

        return null;
    }

    private static string? CheckProfile(int year, string? depot)
    {
        var (from, to) = JoinYears;
        if (year < from || year > to) return $"入社年度は {from}〜{to} の間で選んでください";
        if (!Depots.Contains(depot)) return "道列か駒列を選んでください";
        return null;
    }

    /// <summary>名簿の1人分（画面に出す分）。</summary>
    public sealed record CrewInfo(string Id, string Name, int JoinYear, string Depot, bool Discord, bool HasPassword, DateTime Created, IReadOnlyList<string> Roles);

    private static CrewInfo Info(CrewUser u) => new(u.Id, u.Name, u.JoinYear, u.Depot, u.DiscordHash.Length > 0, u.PasswordHash.Length > 0, u.CreatedUtc, u.Roles.ToList());

    /// <summary>パスワードでログインできる最後の日時（設定の Gokko:Discord:PasswordUntil）。null なら期限なし。</summary>
    public DateTimeOffset? PasswordUntil { get; set; }

    public bool PasswordClosed => PasswordUntil is { } t && DateTimeOffset.UtcNow >= t;

    // ---- パスワードのハッシュ ----

    private static string NewPassword()
    {
        var s = new StringBuilder();
        for (var i = 0; i < 8; i++)
        {
            if (i == 4) s.Append('-');
            s.Append(PasswordChars[RandomNumberGenerator.GetInt32(PasswordChars.Length)]);
        }

        return s.ToString(); // 例: k7mq-3xwp
    }

    private static string Hash(string text, string salt) =>
        Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(text), Convert.FromBase64String(salt), 100_000, HashAlgorithmName.SHA256, 32));

    private static bool SameHash(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));

    private static string NormalizePassword(string? p) => (p ?? "").Trim().ToLowerInvariant().Replace(" ", "");

    private static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    /// <summary>新しいパスワードを決め、これまでの合い札を捨てる。新しいパスワードを返す。</summary>
    private static string ResetPassword(CrewUser u)
    {
        var pw = NewPassword();
        u.Salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        u.PasswordHash = Hash(pw.Replace("-", ""), u.Salt);
        u.TokenHashes.Clear();
        u.PendingTokenHashes.Clear();
        return pw;
    }

    /// <param name="provisional">仮の合い札にする（PC のクライアントで、合言葉なしにログインしたとき）</param>
    private string IssueToken(CrewUser u, bool provisional = false)
    {
        _byToken = null;
        var t = NewToken();
        u.TokenHashes.Add(TokenHash(t));
        if (provisional) u.PendingTokenHashes.Add(TokenHash(t));
        while (u.TokenHashes.Count > 5) u.TokenHashes.RemoveAt(0); // 5台まで
        u.PendingTokenHashes.RemoveAll(h => !u.TokenHashes.Contains(h));
        return t;
    }

    private string? Locked(string key) =>
        _failures.TryGetValue(key, out var f) && f.Count >= MaxFailures && DateTime.UtcNow < f.Until
            ? $"続けて間違えたため、{Math.Ceiling((f.Until - DateTime.UtcNow).TotalMinutes)}分ほど受け付けません"
            : null;

    private void Fail(string key)
    {
        if (key.Length > 64) key = key[..64]; // 長い入力を、そのまま表の見出しにしない
        // 締め出しの時間が過ぎたものは捨てる（ない社員番号での失敗も入るので、捨てないと表が増え続ける）
        if (_failures.Count >= 64)
        {
            var now = DateTime.UtcNow;
            foreach (var k in _failures.Where(x => x.Value.Until <= now).Select(x => x.Key).ToList()) _failures.Remove(k);
        }

        var f = _failures.GetValueOrDefault(key);
        if (f.Count >= MaxFailures && DateTime.UtcNow >= f.Until) f = default;
        _failures[key] = (f.Count + 1, DateTime.UtcNow + LockTime);
    }

    private static string? CheckName(string n) =>
        n.Length == 0 ? "ユーザー名を入れてください"
        : n.Length > 20 ? "ユーザー名は20文字までです"
        : IsEmployeeId(NormalizeId(n)) ? "社員番号と同じ形のユーザー名は使えません"
        : null;

    // ---- 登録・ログイン・出し直し ----

    /// <summary>新しいユーザーを作る（名簿にはまだ入れない）。id を指定したら、その社員番号にする。</summary>
    private (CrewUser? User, string? Error) Create(string? name, int year, string? depot, string? id)
    {
        var n = (name ?? "").Trim();
        if (CheckName(n) is { } e1) return (null, e1);
        if (CheckProfile(year, depot) is { } e2) return (null, e2);
        if (_users.Any(u => string.Equals(u.Name, n, StringComparison.OrdinalIgnoreCase))) return (null, $"{n} はもう使われています");
        string? newId;
        if (string.IsNullOrWhiteSpace(id))
        {
            newId = NewEmployeeId(year);
            if (newId == null) return (null, "この年度の社員番号に空きがありません");
        }
        else
        {
            newId = NormalizeId(id);
            if (!IsEmployeeId(newId)) return (null, "社員番号は、0 で始まらない8桁の数字にしてください");
            if (_users.Any(u => u.Id == newId)) return (null, $"ID:{newId} はもう使われています");
        }

        return (new CrewUser { Id = newId, Name = n, JoinYear = year, Depot = depot!, CreatedUtc = DateTime.UtcNow }, null);
    }

    /// <summary>勤怠管理の画面でユーザーを作る。id を空にすると自動で振る。社員番号とパスワードを返す（移行のあいだだけ使える。本人が Discord と紐づける）。</summary>
    public (string? Id, string? Password, string? Error) AddUser(string? name, int year, string? depot, string? id)
    {
        lock (_lock)
        {
            var (u, error) = Create(name, year, depot, id);
            if (u == null) return (null, null, error);
            var pw = ResetPassword(u);
            _users.Add(u);
            SaveUser(u);
            return (u.Id, pw, null);
        }
    }

    /// <summary>ログイン（社員番号とパスワード。移行のあいだだけ）。社員番号と合い札を返す。</summary>
    /// <param name="provisional">仮の合い札にする（PC のクライアントから。合言葉を入れて接続したら本物になる）</param>
    public (string? Id, string? Token, string? Error) Login(string? id, string? password, bool provisional = false)
    {
        if (PasswordClosed) return (null, null, "パスワードでのログインは終わりました。Discord でログインしてください");
        lock (_lock)
        {
            var key = "login:" + NormalizeId(id);
            if (key.Length > 64) key = key[..64]; // Fail と同じ見出しにする
            if (Locked(key) is { } l) return (null, null, l);
            var u = Find(id);
            if (u != null && u.PasswordHash.Length == 0 && u.DiscordHash.Length > 0) return (null, null, "この社員番号は Discord と紐づけてあります。Discord でログインしてください");
            if (u == null || u.PasswordHash.Length == 0 || !SameHash(Hash(NormalizePassword(password).Replace("-", ""), u.Salt), u.PasswordHash))
            {
                Fail(key);
                return (null, null, "社員番号かパスワードがちがいます");
            }

            _failures.Remove(key);
            var token = IssueToken(u, provisional);
            SaveUser(u);
            return (u.Id, token, null);
        }
    }

    // ---- Discord ----

    /// <summary>Discord でログインする（紐づけてある人）。合い札を返す。</summary>
    public (string? Id, string? Token) LoginByDiscord(string hash, bool provisional = false)
    {
        lock (_lock)
        {
            if (hash.Length == 0 || _users.FirstOrDefault(u => u.DiscordHash == hash) is not { } u) return (null, null);
            var token = IssueToken(u, provisional);
            SaveUser(u);
            return (u.Id, token);
        }
    }

    /// <summary>
    /// ログインしている本人に Discord を紐づける。紐づけたら、その人のパスワードは消す（合い札はそのまま）。
    /// ほかの人に紐づいている Discord なら断る。うまくいかなければ理由を返す。
    /// </summary>
    public string? LinkDiscord(string id, string hash)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return "ユーザーがいません";
            if (_users.Any(x => x != u && x.DiscordHash == hash)) return "この Discord アカウントは、ほかの社員番号に紐づいています";
            u.DiscordHash = hash;
            u.Salt = "";
            u.PasswordHash = "";
            _failures.Remove("login:" + u.Id);
            _applications.RemoveAll(a => a.DiscordHash == hash); // 申請していたら、もう要らない
            ExecuteUpdate((connection, transaction) =>
            {
                UpsertUser(connection, transaction, u);
                Execute(connection, transaction, "DELETE FROM applications WHERE discord_hash = $hash", ("$hash", hash));
            });
            return null;
        }
    }

    /// <summary>勤怠管理から Discord の紐づけを外す（Discord を作り直した人など。外したら、本人は Discord で申請し直す）。</summary>
    public string? UnlinkDiscord(string? id)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return "その人はいません";
            u.DiscordHash = "";
            u.TokenHashes.Clear();
            u.PendingTokenHashes.Clear();
            SaveUser(u);
            return null;
        }
    }

    /// <summary>その Discord の申請（承認待ち）があるか。</summary>
    public bool HasApplication(string hash)
    {
        lock (_lock) return _applications.Any(a => a.DiscordHash == hash);
    }

    /// <summary>
    /// Discord でログインした、まだ名簿にいない人の申請。existingId に社員番号を入れたら、承認でその人に紐づける（パスワードを失くした人など）。
    /// うまくいかなければ理由を返す。
    /// </summary>
    public string? Apply(string hash, string discordName, string? name, int year, string? depot, string? existingId)
    {
        var n = (name ?? "").Trim();
        lock (_lock)
        {
            if (_users.Any(u => u.DiscordHash == hash)) return "この Discord アカウントは、もう社員番号に紐づいています。Discord でログインしてください";
            var ex = "";
            if (!string.IsNullOrWhiteSpace(existingId))
            {
                if (Find(existingId) is not { } eu || eu.Id != NormalizeId(existingId)) return "その社員番号はありません";
                if (eu.DiscordHash.Length > 0) return "その社員番号は、もう Discord と紐づいています";
                ex = eu.Id;
            }
            else
            {
                if (CheckName(n) is { } e1) return e1;
                if (CheckProfile(year, depot) is { } e2) return e2;
                if (_users.Any(u => string.Equals(u.Name, n, StringComparison.OrdinalIgnoreCase))) return $"{n} はもう使われています";
            }

            if (_applications.Count >= 50 && _applications.All(a => a.DiscordHash != hash)) return "申請が多すぎます。しばらくしてからにしてください";
            _applications.RemoveAll(a => a.DiscordHash == hash); // 出し直したら、前の申請と入れ替える
            var application = new CrewApplication
            {
                Key = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), DiscordHash = hash,
                DiscordName = discordName.Length > 40 ? discordName[..40] : discordName,
                Name = ex.Length > 0 ? "" : n, JoinYear = ex.Length > 0 ? 0 : year, Depot = ex.Length > 0 ? "" : depot!, ExistingId = ex, Utc = DateTime.UtcNow
            };
            _applications.Add(application);
            ExecuteUpdate((connection, transaction) =>
            {
                Execute(connection, transaction, "DELETE FROM applications WHERE discord_hash = $hash", ("$hash", hash));
                Execute(connection, transaction, """
                    INSERT INTO applications
                        (key, discord_hash, discord_name, name, join_year, depot, existing_id, utc)
                    VALUES
                        ($key, $discord_hash, $discord_name, $name, $join_year, $depot, $existing_id, $utc)
                    """,
                    ("$key", application.Key), ("$discord_hash", application.DiscordHash),
                    ("$discord_name", application.DiscordName), ("$name", application.Name),
                    ("$join_year", application.JoinYear), ("$depot", application.Depot),
                    ("$existing_id", application.ExistingId), ("$utc", DateTimeText(application.Utc)));
            });
            return null;
        }
    }

    public sealed record ApplicationInfo(string Key, string DiscordName, string Name, int JoinYear, string Depot, string ExistingId, string ExistingName, DateTime Utc);

    /// <summary>申請の一覧（古い順）。</summary>
    public List<ApplicationInfo> Applications()
    {
        lock (_lock)
            return _applications.OrderBy(a => a.Utc)
                .Select(a => new ApplicationInfo(a.Key, a.DiscordName, a.Name, a.JoinYear, a.Depot, a.ExistingId, Find(a.ExistingId)?.Name ?? "", a.Utc)).ToList();
    }

    /// <summary>申請を承認する（新しい人は名簿に入れる。社員番号を入れた人は、その人に紐づける）。社員番号を返す。</summary>
    public (string? Id, string? Error) Approve(string? key)
    {
        lock (_lock)
        {
            if (_applications.FirstOrDefault(a => a.Key == key) is not { } a) return (null, "その申請はありません");
            if (_users.Any(u => u.DiscordHash == a.DiscordHash))
            {
                _applications.Remove(a);
                DeleteApplication(a.Key);
                return (null, "この Discord は、もうほかの社員番号に紐づいています");
            }
            CrewUser u;
            if (a.ExistingId.Length > 0)
            {
                if (Find(a.ExistingId) is not { } eu) return (null, $"ID:{a.ExistingId} はもういません");
                if (eu.DiscordHash.Length > 0) return (null, $"ID:{eu.Id} は、もう Discord と紐づいています（先に紐づけを外してください）");
                u = eu;
                u.Salt = "";
                u.PasswordHash = "";
            }
            else
            {
                var (nu, error) = Create(a.Name, a.JoinYear, a.Depot, null);
                if (nu == null) return (null, error);
                u = nu;
                _users.Add(u);
            }

            u.DiscordHash = a.DiscordHash;
            _applications.Remove(a);
            ExecuteUpdate((connection, transaction) =>
            {
                UpsertUser(connection, transaction, u);
                Execute(connection, transaction, "DELETE FROM applications WHERE key = $key", ("$key", a.Key));
            });
            return (u.Id, null);
        }
    }

    /// <summary>申請を断る（消す）。</summary>
    public bool Reject(string? key)
    {
        lock (_lock)
        {
            if (_applications.RemoveAll(a => a.Key == key) == 0) return false;
            DeleteApplication(key ?? "");
            return true;
        }
    }

    // ---- スマホでログインする QR コード（乗務メニューの［スマホでログイン］。パスワードなしで、同じ人としてログインする） ----

    private static readonly TimeSpan QrLife = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, (string User, DateTime Until)> _qr = new(StringComparer.Ordinal); // 使い捨ての番号 → 社員番号（サーバーの中だけ）

    /// <summary>ログインしている本人に、スマホでログインする使い捨ての番号を出す（5分・1回だけ使える）。</summary>
    public (string Code, DateTime UntilUtc) IssueQrCode(string id)
    {
        lock (_lock)
        {
            foreach (var k in _qr.Where(x => x.Value.Until <= DateTime.UtcNow || x.Value.User == id).Select(x => x.Key).ToList()) _qr.Remove(k); // 古いもの・前に出したもの
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var until = DateTime.UtcNow + QrLife;
            _qr[code] = (id, until);
            return (code, until);
        }
    }

    /// <summary>QR コードの番号でログインする（1回使うと消える）。社員番号と合い札を返す。</summary>
    public (string? Id, string? Token, string? Error) LoginByQrCode(string? code)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(code) || !_qr.Remove(code, out var q) || q.Until <= DateTime.UtcNow)
                return (null, null, "この QR コードは使えません（5分で切れ、1回しか使えません）。もう一度出してください");
            if (Find(q.User) is not { } u) return (null, null, "ユーザーがいません");
            var token = IssueToken(u);
            SaveUser(u);
            return (u.Id, token, null);
        }
    }

    // 乗務メニューから画面を開くときの引き継ぎ札（画面#handoff=札）。30秒で切れ、1回だけ使える。
    // 札を合い札に替えると、メニューと同じ合い札を返す（新しい合い札は作らない。1人5台までの枠を減らさないため）
    private static readonly TimeSpan HandoffLife = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, (string Token, DateTime Until)> _handoff = new(StringComparer.Ordinal); // 札 → 合い札（サーバーの中だけ）

    /// <summary>引き継ぎ札を出す（ログインしている本人の合い札から）。合い札が使えなければ null。</summary>
    public string? IssueHandoff(string? token)
    {
        if (UserOfToken(token) == null) return null;
        lock (_lock)
        {
            foreach (var k in _handoff.Where(x => x.Value.Until <= DateTime.UtcNow).Select(x => x.Key).ToList()) _handoff.Remove(k);
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            _handoff[code] = (token!, DateTime.UtcNow + HandoffLife);
            return code;
        }
    }

    /// <summary>引き継ぎ札を合い札に替える（1回使うと消える）。社員番号と合い札を返す。</summary>
    public (string? Id, string? Token) RedeemHandoff(string? code)
    {
        (string Token, DateTime Until) h;
        lock (_lock)
            if (string.IsNullOrEmpty(code) || !_handoff.Remove(code, out h) || h.Until <= DateTime.UtcNow) return (null, null);
        return UserOfToken(h.Token) is { } id ? (id, h.Token) : (null, null);
    }

    /// <summary>合い札のハッシュの持ち主（_lock の中で呼ぶ）。仮の合い札でも返す。</summary>
    private CrewUser? UserOfTokenHashLocked(string hash)
    {
        if (_byToken == null)
        {
            _byToken = new Dictionary<string, CrewUser>(StringComparer.Ordinal);
            foreach (var u in _users)
                foreach (var h in u.TokenHashes)
                    _byToken.TryAdd(h, u); // 名簿の先の人を優先（もとの FirstOrDefault と同じ）
        }
        return _byToken.TryGetValue(hash, out var found) && found.TokenHashes.Contains(hash) ? found : null;
    }

    /// <summary>合い札から、ログインしている人の社員番号。使えない合い札・仮の合い札なら null。</summary>
    public string? UserOfToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var h = TokenHash(token);
        lock (_lock) return UserOfTokenHashLocked(h) is { } u && !u.PendingTokenHashes.Contains(h) ? u.Id : null;
    }

    /// <summary>
    /// PC のクライアントの合い札から、社員番号（仮の合い札でもよい）。クライアントの起動時（/crew/me）と、
    /// 合言葉を確かめたあとの参加（GameHub・CrewHub の Join）だけで使う。
    /// </summary>
    public string? UserOfClientToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var h = TokenHash(token);
        lock (_lock) return UserOfTokenHashLocked(h)?.Id;
    }

    /// <summary>仮の合い札を本物にする（クライアントが合言葉を入れて参加できたとき）。</summary>
    public void ConfirmToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        var h = TokenHash(token);
        lock (_lock)
        {
            var changed = false;
            CrewUser? changedUser = null;
            foreach (var u in _users)
            {
                if (u.PendingTokenHashes.Remove(h))
                {
                    changed = true;
                    changedUser = u;
                }
            }
            if (changed)
            {
                SaveUser(changedUser!);
            }
        }
    }

    /// <summary>ログアウト（その合い札を捨てる）。</summary>
    public void Logout(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        var h = TokenHash(token);
        lock (_lock)
        {
            var changedUser = _users.FirstOrDefault(u => u.TokenHashes.Remove(h));
            if (changedUser != null)
            {
                changedUser.PendingTokenHashes.Remove(h);
                SaveUser(changedUser);
            }
        }
    }

    /// <summary>
    /// 勤怠管理の画面から名簿を書き換える（社員番号・ユーザー名・入社年度・所属）。
    /// 社員番号を変えても、行路の割り当てとログイン（合い札）はそのまま引き継ぐ。うまくいかなければ理由を返す。
    /// </summary>
    public string? Update(string? id, string? newId, string? name, int year, string? depot)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return "その人はいません";
            var n = (name ?? "").Trim();
            if (CheckName(n) is { } e1) return e1;
            if (CheckProfile(year, depot) is { } e2) return e2;
            if (_users.Any(x => x != u && string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase))) return $"{n} はもう使われています";
            var nid = string.IsNullOrWhiteSpace(newId) ? u.Id : NormalizeId(newId);
            if (!IsEmployeeId(nid)) return "社員番号は、0 で始まらない8桁の数字にしてください";
            if (_users.Any(x => x != u && x.Id == nid)) return $"ID:{nid} はもう使われています";

            var oldId = u.Id;
            if (nid != u.Id)
            {
                foreach (var d in _assign.Where(x => x.Value == u.Id).Select(x => x.Key).ToList()) _assign[d] = nid;
                if (_seen.Remove(u.Id, out var seen)) _seen[nid] = seen;
                if (_crewActive.Remove(u.Id, out var active)) _crewActive[nid] = active;
                if (_attend.Remove(u.Id, out var at)) _attend[nid] = at;
                if (_conductors.Remove(u.Id, out var conductor)) _conductors[nid] = conductor;
                if (_lastDuty.Remove(u.Id, out var ld)) _lastDuty[nid] = ld;
                if (_lastAction.Remove(u.Id, out var la)) _lastAction[nid] = la; // 最後の操作（出勤中の司令員が、番号を変えただけで自動退勤にならないように）
                if (_followSeen.Remove(u.Id, out var fs)) _followSeen[nid] = fs;
                if (_followHold.Remove(u.Id)) _followHold.Add(nid);
                foreach (var x in _extras.Where(x => x.User == u.Id)) x.User = nid;
                foreach (var people in _roleAttend.Values)
                    if (people.Remove(u.Id, out var roleAttendance))
                        people[nid] = roleAttendance;
                _failures.Remove("login:" + u.Id);
                u.Id = nid;
            }

            u.Name = n;
            u.JoinYear = year;
            u.Depot = depot!;
            if (nid != oldId) RenameUserId(oldId, nid, u);
            else SaveUser(u);
            return null;
        }
    }

    /// <summary>
    /// 本人が自分のユーザー名を変える（乗務メニューの「プロフィールの変更」）。決まりは勤怠管理と同じ（空はだめ・20文字まで・社員番号の形はだめ・ほかの人と同じ名前はだめ）。
    /// ユーザー名でも人を探す（Find）ので、ほかの人と同じ名前は許さない。変えたら、サーバーの記録に前の名前と新しい名前を残す。うまくいかなければ理由を返す。
    /// </summary>
    public string? RenameSelf(string? id, string? name)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u || u.Id != NormalizeId(id!)) return "ユーザーがいません";
            var n = (name ?? "").Trim();
            if (CheckName(n) is { } err) return err;
            if (u.Name == n) return null;
            if (_users.Any(x => x != u && string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase))) return $"{n} はもう使われています";
            var old = u.Name;
            u.Name = n;
            SaveUser(u);
            _log?.LogInformation("ID:{Id} がユーザー名を変えました（{Old} → {New}）", u.Id, old, n);
            return null;
        }
    }

    /// <summary>勤怠管理の画面からパスワードを出し直す（移行のあいだだけ使える。それまでの合い札は使えなくなる）。</summary>
    public (string? Password, string? Error) ResetByAdmin(string? id)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return (null, "その人はいません");
            var pw = ResetPassword(u);
            _failures.Remove("login:" + u.Id);
            SaveUser(u);
            return (pw, null);
        }
    }

    // ---- 一覧・割り当て ----

    /// <summary>登録されている人の社員番号（社員番号かユーザー名で探す）。なければ null。</summary>
    public string? User(string? key)
    {
        lock (_lock) return Find(key)?.Id;
    }

    /// <summary>その人の名簿（社員番号かユーザー名で探す）。</summary>
    public CrewInfo? InfoOf(string? key)
    {
        lock (_lock) return Find(key) is { } u ? Info(u) : null;
    }

    /// <summary>その人にその役職があるか。</summary>
    public bool HasRole(string? id, string role)
    {
        lock (_lock) return Find(id) is { } u && u.Roles.Contains(role);
    }

    /// <summary>役職を振る・外す（勤怠管理の画面から）。うまくいかなければ理由を返す。</summary>
    public string? SetRole(string? id, string? role, bool on)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return "その人はいません";
            if (!RoleNames.Contains(role)) return "その役職はありません";
            if (on == u.Roles.Contains(role!)) return null;
            if (on) u.Roles.Add(role!); else u.Roles.Remove(role!);
            if (!on && _roleAttend.TryGetValue(role!, out var att)) att.Remove(u.Id); // 役職を外したら、その役職の出勤も外す
            ExecuteUpdate((connection, transaction) =>
            {
                UpsertUser(connection, transaction, u);
                SyncUserRelations(connection, transaction, u);
                if (!on) WriteRoleAttendance(connection, transaction, role!, u.Id, null);
            });
            return null;
        }
    }

    /// <summary>名簿（社員番号の順）。</summary>
    public List<CrewInfo> Users()
    {
        lock (_lock) return _users.OrderBy(u => u.Id, StringComparer.Ordinal).Select(Info).ToList();
    }

    /// <summary>ユーザーを消す（割り当てていた行路は、担当なしに戻す）。</summary>
    public bool RemoveUser(string? id)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return false;
            _users.Remove(u);
            _byToken = null;
            var mine = _assign.Where(x => x.Value == u.Id).Select(x => x.Key).ToList();
            foreach (var d in mine) { _assign.Remove(d); _auto.Remove(d); }
            _seen.Remove(u.Id);
            _attend.Remove(u.Id);
            _conductors.Remove(u.Id);
            _lastDuty.Remove(u.Id);
            foreach (var att in _roleAttend.Values) att.Remove(u.Id);
            _extras.RemoveAll(x => x.User == u.Id);
            DeleteUser(u.Id, mine);
            return true;
        }
    }

    /// <summary>行路に人を割り当てる（user は社員番号。空なら担当なし）。うまくいかなければ理由を返す。</summary>
    public string? Assign(string duty, string? user)
    {
        lock (_lock)
        {
            string? resolvedUser = null;
            if (_assign.TryGetValue(duty, out var before)) _followHold.Add(before); // 外された人も、いまの列車の行路に戻さない
            if (string.IsNullOrWhiteSpace(user))
            {
                _assign.Remove(duty);
            }
            else
            {
                if (Find(user) is not { } u) return $"{user} という社員番号の人はいません";
                if (_conductors.TryGetValue(u.Id, out var c)) return $"その人は行路 {c.Duty} の車掌として出勤しています。退勤してから割り当ててください";
                resolvedUser = u.Id;
                _followHold.Add(u.Id);
                _assign[duty] = u.Id;
                _lastDuty[u.Id] = duty;
                _extras.RemoveAll(x => x.Duty == duty && x.User == u.Id); // 担当になったら臨変ではなくなる
            }

            _auto.Remove(duty); // 手で選んだら、自動の印を外す
            _log?.LogInformation("勤怠管理: 行路 {Duty} の担当を {Before} から {After} にしました", duty, before ?? "なし", resolvedUser ?? "なし");

            ExecuteUpdate((connection, transaction) =>
            {
                Execute(connection, transaction, "DELETE FROM assignments WHERE duty = $duty", ("$duty", duty));
                Execute(connection, transaction, "DELETE FROM auto_assignments WHERE duty = $duty", ("$duty", duty));
                if (resolvedUser != null)
                {
                    WriteAssignment(connection, transaction, duty, resolvedUser, auto: false);
                    Execute(connection, transaction, "DELETE FROM extras WHERE duty = $duty AND user_id = $user",
                        ("$duty", duty), ("$user", resolvedUser));
                }
            });
        }

        return null;
    }

    /// <summary>行路の担当者の社員番号（いなければ null）。</summary>
    public string? AssignedTo(string duty)
    {
        lock (_lock) return _assign.GetValueOrDefault(duty);
    }

    /// <summary>すべての割り当て（行路番号 → 社員番号。行路番号の順）。</summary>
    public List<(string Duty, string User)> Assignments()
    {
        lock (_lock) return _assign.OrderBy(x => x.Key, DutyRoster.IdOrder).Select(x => (x.Key, x.Value)).ToList();
    }

    /// <summary>その人（社員番号）が担当する行路の番号（行路番号の順。臨変で持っている行路はうしろに）。</summary>
    public List<string> DutiesOf(string id)
    {
        lock (_lock) return DutiesOfLocked(id);
    }

    // ---- 出勤・自動割り当て・臨変 ----

    /// <summary>出勤しているか（出勤した時刻 UTC。していなければ null）。</summary>
    public DateTime? AttendedAt(string id)
    {
        lock (_lock) return _attend.TryGetValue(id, out var t) ? t : null;
    }

    /// <summary>出勤している人が持っている行路の番号（担当と臨変。並びは決まっていない・重なりあり）。</summary>
    public List<string> AttendedDuties()
    {
        lock (_lock)
            return _assign.Where(x => _attend.ContainsKey(x.Value)).Select(x => x.Key)
                .Concat(_extras.Where(x => _attend.ContainsKey(x.User)).Select(x => x.Duty)).ToList();
    }

    /// <summary>出勤している人（社員番号 → 出勤した時刻 UTC。社員番号の順）。</summary>
    public Dictionary<string, DateTime> Attended()
    {
        lock (_lock)
            return _users.Where(u => _attend.ContainsKey(u.Id)).OrderBy(u => u.Id, StringComparer.Ordinal).ToDictionary(u => u.Id, u => _attend[u.Id]);
    }

    /// <summary>その行路を自動で割り当てたか。</summary>
    public bool IsAuto(string duty)
    {
        lock (_lock) return _auto.Contains(duty);
    }

    /// <summary>その人が臨変で持っている行路。</summary>
    public List<string> ExtrasOf(string id)
    {
        lock (_lock) return _extras.Where(x => x.User == id).Select(x => x.Duty).ToList();
    }

    /// <summary>すべての臨変（行路番号の順）。</summary>
    public List<(string Duty, string User)> Extras()
    {
        lock (_lock) return _extras.OrderBy(x => x.Duty, DutyRoster.IdOrder).ThenBy(x => x.Utc).Select(x => (x.Duty, x.User)).ToList();
    }

    /// <summary>臨変を外す。</summary>
    public void RemoveExtra(string duty, string user)
    {
        lock (_lock)
        {
            if (_extras.RemoveAll(x => x.Duty == duty && x.User == NormalizeId(user)) > 0)
            {
                _followHold.Add(NormalizeId(user));
                ExecuteUpdate((connection, transaction) =>
                    Execute(connection, transaction,
                        "DELETE FROM extras WHERE duty = $duty AND user_id = $user",
                        ("$duty", duty), ("$user", NormalizeId(user))));
            }
        }
    }

    /// <summary>出勤を付ける・外す（勤怠管理の画面から）。外すのは退勤と同じ（行路・臨変も外す）。うまくいかなければ理由を返す。</summary>
    public string? SetAttend(string? id, bool on)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return "その人はいません";
            if (!on) { LeaveLocked(u); return null; }
            if (ConductorBlock(u.Id) is { } block) return block;
            _attend.TryAdd(u.Id, DateTime.UtcNow);
            SetAttendance(u.Id, _attend[u.Id]);
            return null;
        }
    }

    /// <summary>
    /// 退勤（タブレットの［退勤］）。出勤を外し、担当していた行路と臨変も外す（外した行路は未割当になり、ほかの人に割り当てられる）。
    /// 外した行路番号を返す。
    /// </summary>
    public (List<string>? Released, string? Error) Leave(string id)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return (null, "ユーザーがいません");
            var released = LeaveLocked(u);
            _log?.LogInformation("乗務員 ID:{Id} が退勤しました（外した行路 {Duties}）", u.Id, released.Count > 0 ? string.Join("・", released) : "なし");
            return (released, null);
        }
    }

    /// <summary>退勤の中身（ロックの中で呼ぶ）。出勤（運転士・車掌）・担当の行路・臨変を外す。外した行路番号を返す。</summary>
    private List<string> LeaveLocked(CrewUser u)
    {
        var released = DutiesOfLocked(u.Id);
        if (_conductors.Remove(u.Id, out var conductor)) released.Add(conductor.Duty);
        var owned = _assign.Where(x => x.Value == u.Id).Select(x => x.Key).ToList(); // 臨変の行路は、本来の担当者のものなので外さない
        foreach (var d in owned) { _assign.Remove(d); _auto.Remove(d); }
        _extras.RemoveAll(x => x.User == u.Id);
        _followHold.Add(u.Id); // 退勤したあと、運転したままの列車の行路を取り直さない
        _attend.Remove(u.Id);
        _crewActive.Remove(u.Id);
        ExecuteUpdate((connection, transaction) =>
        {
            WriteAttendance(connection, transaction, u.Id, null);
            WriteConductor(connection, transaction, u.Id, null);
            Execute(connection, transaction, "DELETE FROM extras WHERE user_id = $id", ("$id", u.Id));
            Execute(connection, transaction, "DELETE FROM assignments WHERE user_id = $id", ("$id", u.Id));
            foreach (var duty in owned)
                Execute(connection, transaction, "DELETE FROM auto_assignments WHERE duty = $duty", ("$duty", duty));
        });
        return released;
    }

    /// <summary>
    /// 全員の出勤を外す（運転会のおわりに）。外すのは、乗務（運転士・車掌）の出勤と、行路の割り当て（臨変も）だけ。
    /// 出勤していた人は退勤と同じに外し、出勤していない人に残っている割り当ても外す。
    /// 司令員・信号扱いなど、役職の出勤は外さない。外した出勤の人数を返す。
    /// </summary>
    public int ClearAttendance()
    {
        lock (_lock)
        {
            var n = _attend.Count + _conductors.Count;
            foreach (var uid in _attend.Keys.Concat(_conductors.Keys).ToList())
                if (Find(uid) is { } u) LeaveLocked(u);
            foreach (var uid in _assign.Values.Concat(_extras.Select(x => x.User)).Distinct().ToList())
                _followHold.Add(uid); // 外された人も、運転したままの列車の行路を取り直さない（Assign で外したときと同じ）
            _attend.Clear();
            _conductors.Clear();
            _assign.Clear();
            _auto.Clear();
            _extras.Clear();
            _crewActive.Clear();
            ExecuteUpdate((connection, transaction) =>
            {
                Execute(connection, transaction, "DELETE FROM attendance");
                Execute(connection, transaction, "DELETE FROM conductor_attendance");
                Execute(connection, transaction, "DELETE FROM assignments");
                Execute(connection, transaction, "DELETE FROM auto_assignments");
                Execute(connection, transaction, "DELETE FROM extras");
            });
            return n;
        }
    }

    /// <summary>乗務員がタブレットを開いた（乗務員の自動退勤の数え直し）。</summary>
    public void CrewActive(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (_lock) _crewActive[id] = DateTime.UtcNow;
    }

    /// <summary>自動で退勤させた乗務員（社員番号と、外した行路）を知らせる。ロックの外で呼ぶ。</summary>
    public event Action<string, List<string>>? CrewAutoLeft;

    /// <summary>
    /// 乗務員の自動退勤（サーバーが1分ごとに呼ぶ）。driving はいまゲームで運転している乗務員の社員番号（運転していれば数え直す）。
    /// 出勤・タブレットを開いた・運転していた・サーバーの起動のうち遅いほうから CrewIdleLimit たった人を退勤させ、行路を外す。
    /// 車掌の出勤も同じ。riding はいま車掌として列車に乗っている人（車掌の出勤だけを数え直す。運転士の出勤は数え直さない）。
    /// </summary>
    public void ExpireIdleCrew(IEnumerable<string> driving, IEnumerable<string>? riding = null)
    {
        var gone = new List<(string Id, List<string> Released)>();
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            foreach (var id in driving) _crewActive[id] = now;
            foreach (var id in riding ?? [])
                if (_conductors.ContainsKey(id)) _crewActive[id] = now;
            foreach (var (uid, at) in _attend.Select(x => (x.Key, x.Value)).Concat(_conductors.Select(x => (x.Key, x.Value.Utc))).ToList())
            {
                var last = new[] { at, _startUtc, _crewActive.GetValueOrDefault(uid) }.Max();
                if (now - last < CrewIdleLimit || Find(uid) is not { } u) continue;
                gone.Add((u.Id, LeaveLocked(u)));
                _log?.LogInformation("乗務員 ID:{Id} を自動で退勤させました（{Minutes}分操作なし）", u.Id, (int)CrewIdleLimit.TotalMinutes);
            }
        }
        if (gone.Count > 0 && CrewAutoLeft is { } h)
            foreach (var (id, released) in gone) h(id, released);
    }

    // ---- 司令員・信号扱いの出勤（乗務の出勤・行路とは別。その役職の画面を開く前に、タブレット・乗務メニューで出勤する） ----

    /// <summary>役職の出勤1件（出勤した時刻と、信号扱いなら扱う駅の ID）。</summary>
    public sealed class RoleAttend
    {
        public DateTime Utc { get; set; }
        public string Station { get; set; } = "";
    }

    /// <summary>
    /// 役職の出勤を付ける・外す。その役職がない人は出勤できない。うまくいかなければ理由を返す。
    /// 信号扱いは駅ごと（station が要る。同じ駅に何人でもよい。ほかの駅に出勤していれば、その駅に移る）。駅があるかは呼ぶ側で確かめる。
    /// </summary>
    public string? SetRoleAttend(string? id, string? role, bool on, string? station = null)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return "その人はいません";
            if (role == null || !AttendRoleNames.Contains(role)) return "その役職はありません";
            if (!_roleAttend.TryGetValue(role, out var att)) _roleAttend[role] = att = new();
            if (!on)
            {
                if (!att.Remove(u.Id)) return null;
                SetRoleAttendance(role, u.Id, null);
                return null;
            }

            if (!u.Roles.Contains(role)) return $"{role}の役職がありません";
            var st = (station ?? "").Trim();
            if (role == RelayKeyRole)
            {
                if (st.Length == 0) return "扱う駅を選んでください";
            }
            else st = "";

            _lastAction[u.Id] = DateTime.UtcNow;
            if (att.TryGetValue(u.Id, out var cur) && cur.Station == st) return null;
            att[u.Id] = new RoleAttend { Utc = cur?.Utc ?? DateTime.UtcNow, Station = st };
            SetRoleAttendance(role, u.Id, att[u.Id]);
            return null;
        }
    }

    /// <summary>役職ごとの出勤者（役職の並び → 出勤した順）。</summary>
    public List<(string Role, List<(string Id, string Name, DateTime Utc, string Station)> People)> RoleAttendees()
    {
        lock (_lock)
        {
            ExpireIdleDispatchers();
            return AttendRoleNames.Select(r => (r, _roleAttend.TryGetValue(r, out var att)
                ? att.OrderBy(x => x.Value.Utc).Select(x => (x.Key, Find(x.Key)?.Name ?? "", x.Value.Utc, x.Value.Station)).ToList()
                : new List<(string, string, DateTime, string)>())).ToList();
        }
    }

    /// <summary>操作した（司令員の自動退勤の数え直し）。画面の GET・クライアントの定期の報告は数えない（呼ぶ側で除く）。</summary>
    public void Touch(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (_lock) _lastAction[id] = DateTime.UtcNow;
    }

    /// <summary>
    /// 役職の出勤者が最後に操作した時刻（出勤・最後の操作・サーバーの起動のうち遅いほう）。出勤していなければ null。
    /// 駅扱いの開放（StationRelease）で、信号扱いの放置（RelayIdleLimit）を見る。
    /// </summary>
    public DateTime? RoleLastAction(string role, string id)
    {
        lock (_lock)
            return _roleAttend.TryGetValue(role, out var att) && att.TryGetValue(id, out var a)
                ? new[] { a.Utc, _startUtc, _lastAction.GetValueOrDefault(id) }.Max() : null;
    }

    /// <summary>その人が最後に操作した時刻（最後の操作とサーバーの起動のうち遅いほう）。人間卒業モードの申請の放置を見る（StationRelease）。</summary>
    public DateTime LastActionOf(string id)
    {
        lock (_lock) return _lastAction.TryGetValue(id, out var t) && t > _startUtc ? t : _startUtc;
    }

    /// <summary>
    /// 司令員が出勤しているか。出勤していなければ、詰まりはサーバーが自動でほどく（接続待ちを切るなど）。
    /// 出勤していても、DispatcherIdleLimit のあいだ何も操作がなければ、ここで自動で退勤させる。
    /// </summary>
    public bool DispatcherOnDuty()
    {
        lock (_lock)
        {
            ExpireIdleDispatchers();
            return _roleAttend.TryGetValue(DispatcherRole, out var att) && att.Count > 0;
        }
    }

    /// <summary>自動で退勤させた司令員（社員番号）を知らせる。ロックの外で呼ぶ。</summary>
    public event Action<string>? DispatcherAutoLeft;

    /// <summary>出勤・最後の操作・サーバーの起動のうち遅いほうから DispatcherIdleLimit たった司令員を退勤させる（_lock の中で呼ぶ）。</summary>
    private void ExpireIdleDispatchers()
    {
        if (!_roleAttend.TryGetValue(DispatcherRole, out var att) || att.Count == 0) return;
        var now = DateTime.UtcNow;
        var gone = att.Where(x =>
        {
            var last = new[] { x.Value.Utc, _startUtc, _lastAction.GetValueOrDefault(x.Key) }.Max();
            return now - last >= DispatcherIdleLimit;
        }).Select(x => x.Key).ToList();
        if (gone.Count == 0) return;
        foreach (var id in gone)
        {
            att.Remove(id);
            _log?.LogInformation("司令員 ID:{Id} を自動で退勤させました（{Minutes}分操作なし）", id, (int)DispatcherIdleLimit.TotalMinutes);
        }
        // DB からも消す（再起動で出勤中に戻らないように）。_lock の中なので、ほかの更新と順番は入れ替わらない
        ExecuteUpdate((connection, transaction) =>
        {
            foreach (var id in gone)
                WriteRoleAttendance(connection, transaction, DispatcherRole, id, null);
        });
        if (DispatcherAutoLeft is { } h) ThreadPool.QueueUserWorkItem(_ => { foreach (var id in gone) h(id); });
    }

    /// <summary>行路の割り当てと臨変をすべて外す（運行番号から行路を作り直したとき）。外した数を返す。出勤はそのまま。</summary>
    public int ClearAssignments()
    {
        lock (_lock)
        {
            var n = _assign.Count + _extras.Count + _conductors.Count;
            _conductors.Clear(); // 車掌の出勤も、行路番号の中身が変わるので外す
            _assign.Clear();
            _auto.Clear();
            _extras.Clear();
            ExecuteUpdate((connection, transaction) =>
            {
                Execute(connection, transaction, "DELETE FROM assignments");
                Execute(connection, transaction, "DELETE FROM auto_assignments");
                Execute(connection, transaction, "DELETE FROM extras");
                Execute(connection, transaction, "DELETE FROM conductor_attendance");
            });
            return n;
        }
    }

    /// <summary>行路番号を変えたとき（勤怠管理の「行路を組む」）: 割り当て・臨変・前回の行路を新しい行路番号へ移す。</summary>
    public void RenameDuty(string from, string to)
    {
        lock (_lock)
        {
            if (_assign.Remove(from, out var user)) _assign[to] = user;
            if (_auto.Remove(from)) _auto.Add(to);
            foreach (var k in _conductors.Where(x => x.Value.Duty == from).Select(x => x.Key).ToList()) _conductors[k] = _conductors[k] with { Duty = to };
            foreach (var x in _extras.Where(x => x.Duty == from)) x.Duty = to;
            foreach (var k in _lastDuty.Where(x => x.Value == from).Select(x => x.Key).ToList()) _lastDuty[k] = to;
            Save(); // たまにしかしない操作で、移し先がもうある場合などの食い違いを避けるため、全部書き直す
        }
    }

    /// <summary>
    /// 運転している列車の列番が、自分の行路にないものに変わったとき（赤山町の乗り継ぎ・差し替えなど）: その列車の行路に切り替える。
    /// もとの行路（臨変も）は外す。切り替え先をほかの人が持っていれば臨変で持つ（重なってもよい）。切り替えた行路番号を返す（何もしなければ null）。
    /// </summary>
    public string? FollowTrain(string id, string train, DutyRoster roster)
    {
        var key = RailData.NormalizeTrain(train);
        if (key.Length == 0 || roster.DutyOfTrain(key) is not { } duty) return null;
        lock (_lock)
        {
            if (Find(id) is not { } u) return null;
            // 切り替えるのは、運転している列車の列番が変わったときだけ。同じ列番のまま毎回見ていると、
            // 退勤・出勤簿で選び直し・勤怠管理で付け替えた行路が、運転したままの前の列車の行路に戻ってしまう
            if (_followHold.Remove(u.Id)) { _followSeen[u.Id] = key; return null; }
            if (_followSeen.TryGetValue(u.Id, out var seen) && seen == key) return null;
            _followSeen[u.Id] = key;
            // 出勤していない人（退勤した・自動退勤した人。ゲームを抜けたあとに残った在線もここに来る）には切り替えない。
            // 出勤のない割り当ては自動退勤でも外れず、その行路をほかの人が選べなくなる
            if (!_attend.ContainsKey(u.Id)) return null;
            var mine = DutiesOfLocked(u.Id).Select(roster.DutyById).OfType<Duty>().ToList();
            if (mine.Any(d => d.Items.Any(x => x.Kind != "休憩" && x.Train == key))) return null;
            _log?.LogInformation("乗務員 ID:{Id} の行路を、運転している {Train} の行路 {Duty} に切り替えました（もとは {From}）",
                u.Id, key, duty.Id, mine.Count > 0 ? string.Join("・", mine.Select(d => d.Id)) : "なし");
            var owned = _assign.Where(x => x.Value == u.Id).Select(x => x.Key).ToList(); // 臨変の行路の自動の印は、本来の担当者のもの
            foreach (var d in owned) { _assign.Remove(d); _auto.Remove(d); }
            _extras.RemoveAll(x => x.User == u.Id);
            var now = DateTime.UtcNow;
            if (_assign.TryGetValue(duty.Id, out var other) && other != u.Id)
                _extras.Add(new ExtraAssign { Duty = duty.Id, User = u.Id, Utc = now });
            else
            {
                _assign[duty.Id] = u.Id;
                _auto.Add(duty.Id);
            }

            _lastDuty[u.Id] = duty.Id;
            ExecuteUpdate((connection, transaction) =>
            {
                Execute(connection, transaction, "DELETE FROM assignments WHERE user_id = $id", ("$id", u.Id));
                Execute(connection, transaction, "DELETE FROM extras WHERE user_id = $id", ("$id", u.Id));
                foreach (var oldDuty in owned)
                    Execute(connection, transaction, "DELETE FROM auto_assignments WHERE duty = $duty", ("$duty", oldDuty));
                if (_assign.TryGetValue(duty.Id, out var other) && other != u.Id)
                {
                    Execute(connection, transaction,
                        "INSERT INTO extras (duty, user_id, utc) VALUES ($duty, $id, $utc)",
                        ("$duty", duty.Id), ("$id", u.Id), ("$utc", DateTimeText(now)));
                    Execute(connection, transaction,
                        "INSERT INTO last_duties (user_id, duty) VALUES ($id, $duty) ON CONFLICT(user_id) DO UPDATE SET duty = excluded.duty",
                        ("$id", u.Id), ("$duty", duty.Id));
                }
                else
                    WriteAssignment(connection, transaction, duty.Id, u.Id, auto: true);
            });
            return duty.Id;
        }
    }

    /// <summary>行路番号から、その行路の所属（道・駒）。どちらも入っていなければ null。</summary>
    private static string? DepotOfDuty(string duty) => Depots.Select(d => d[..1]).FirstOrDefault(duty.Contains);

    /// <summary>行路の行のうち、列車の重なりに数えるもの（休憩と便乗は数えない。便乗は乗るだけなので、何人でも同じ列車に乗れる）。</summary>
    private static bool IsDriving(DutyItem x) => x.Kind != "休憩" && x.Kind != "便乗";

    /// <summary>
    /// いま誰か（担当・臨変）が乗務する行（列番ごと。自動割り当て・出勤簿で、同じ列車を2人に持たせないため。便乗は除く）。
    /// 交代（同じ列車を途中駅で分けて受け持つ）があるので、列番だけでなく乗る区間で比べる（<see cref="Clashes"/>）。
    /// </summary>
    private ILookup<string, DutyItem> TakenTrains(DutyRoster roster) =>
        _assign.Keys.Concat(_extras.Select(x => x.Duty)).Distinct().Select(roster.DutyById).OfType<Duty>()
            .SelectMany(d => d.Items.Where(IsDriving)).ToLookup(x => x.Train);

    /// <summary>行 x が、ほかの人の乗務する行と、同じ列車の同じ区間で重なるか。</summary>
    private static bool Clashes(DutyRoster roster, DutyItem x, ILookup<string, DutyItem> taken) =>
        IsDriving(x) && taken[x.Train].Any(t => roster.Overlaps(x, t));

    /// <summary>
    /// u に空いている行路を1つランダムに割り当てる（ロックの中で呼ぶ）。選べなければ null。
    /// ・誰も持っていない行路で、ほかの人が持っている行路と列車が重ならないもの
    /// ・所属（道列 → 「道」の入った行路）が合うものから。所属の字がない行路（試1 など）は、合うものがないときだけ
    /// ・前回と同じ行路は、ほかに選べるものがないときだけ
    /// </summary>
    private string? PickFor(CrewUser u, DutyRoster roster)
    {
        var taken = TakenTrains(roster);
        var free = roster.Duties.Where(d => !_assign.ContainsKey(d.Id) && !_extras.Any(x => x.Duty == d.Id)
                                            && !d.Items.Any(x => Clashes(roster, x, taken))).ToList();
        var mine = u.Depot.Length > 0 ? u.Depot[..1] : "";
        var tiers = new[]
        {
            free.Where(d => DepotOfDuty(d.Id) == mine).ToList(),
            free.Where(d => DepotOfDuty(d.Id) == null).ToList()
        };
        var last = _lastDuty.GetValueOrDefault(u.Id);
        foreach (var tier in tiers)
        {
            if (tier.Count == 0) continue;
            var pool = tier.Where(d => d.Id != last).ToList();
            if (pool.Count == 0) pool = tier;
            var pick = pool[RandomNumberGenerator.GetInt32(pool.Count)].Id;
            _followHold.Add(u.Id);
            _assign[pick] = u.Id;
            _auto.Add(pick);
            _lastDuty[u.Id] = pick;
            return pick;
        }

        return null;
    }

    public sealed record AttendResult(string Id, List<string> Duties, string? Assigned, string Message);

    /// <summary>
    /// 出勤（タブレットの［出勤］）。出勤を付け、まだ行路がなければ空いている行路をランダムに1つ割り当てる（所属を見る）。
    /// </summary>
    public (AttendResult? Ok, string? Error) Attend(string id, DutyRoster roster)
    {
        lock (_lock)
        {
            if (Find(id) is not { } u) return (null, "ユーザーがいません");
            if (ConductorBlock(u.Id) is { } block) return (null, block);
            _attend.TryAdd(u.Id, DateTime.UtcNow);
            _crewActive[u.Id] = DateTime.UtcNow;
            string? picked = null;
            var has = HasDuty(u.Id, roster);
            if (!has) picked = PickFor(u, roster);
            ExecuteUpdate((connection, transaction) =>
            {
                WriteAttendance(connection, transaction, u.Id, _attend.TryGetValue(u.Id, out var attendance) ? attendance : null);
                if (picked != null) WriteAssignment(connection, transaction, picked, u.Id, auto: true);
            });
            var duties = DutiesOfLocked(u.Id);
            _log?.LogInformation("乗務員 ID:{Id} が出勤しました（行路 {Duties}{Auto}）", u.Id, duties.Count > 0 ? string.Join("・", duties) : "なし", picked != null ? "・自動で割り当て" : "");
            var msg = picked != null ? $"出勤しました。行路 {picked} が割り当てられました"
                : has ? $"出勤しました（行路 {string.Join("・", duties)}）"
                : "出勤しました。空いている行路がないため、行路はまだ割り当てられていません（勤怠管理の担当者に頼むか、列番を入れて開いてください）";
            return (new AttendResult(u.Id, duties, picked, msg), null);
        }
    }

    /// <summary>出勤簿で選べる行路（誰も持っておらず、ほかの人が持っている行路と列車が重ならないもの）の番号。</summary>
    public HashSet<string> PickableDuties(DutyRoster roster)
    {
        lock (_lock)
        {
            var taken = TakenTrains(roster);
            return roster.Duties.Where(d => !_assign.ContainsKey(d.Id) && !_extras.Any(x => x.Duty == d.Id)
                                            && !d.Items.Any(x => Clashes(roster, x, taken)))
                .Select(d => d.Id).ToHashSet();
        }
    }

    /// <summary>
    /// 出勤簿で行路を選んで出勤する。出勤を付け、その行路を担当にする（手で選んだので「自」は付けない）。
    /// 選べるのは、誰も持っていない行路で、ほかの人が持っている行路と列車が重ならないもの（所属は問わない）。
    /// すでに行路を持っている人は選べない（退勤してから選び直す）。同時に2人が選んだときは、先に届いたほうが取る。
    /// </summary>
    public (AttendResult? Ok, string? Error) AttendWithDuty(string id, string? dutyId, DutyRoster roster)
    {
        if (roster.DutyById(dutyId ?? "") is not { } duty) return (null, $"行路 {dutyId} はいまの行路表にありません");
        lock (_lock)
        {
            if (Find(id) is not { } u) return (null, "ユーザーがいません");
            if (ConductorBlock(u.Id) is { } block) return (null, block);
            if (HasDuty(u.Id, roster))
                return (null, $"すでに行路 {string.Join("・", DutiesOfLocked(u.Id))} を持っています。選び直すときは、いったん退勤してください");
            if (_assign.ContainsKey(duty.Id) || _extras.Any(x => x.Duty == duty.Id))
                return (null, $"行路 {duty.Id} は、ほかの人が先に選びました。ほかの行路を選んでください");
            var taken = TakenTrains(roster);
            if (duty.Items.FirstOrDefault(x => Clashes(roster, x, taken)) is { } clash)
                return (null, $"行路 {duty.Id} の {clash.Train} は、ほかの人の行路と重なっています。ほかの行路を選んでください");

            _attend.TryAdd(u.Id, DateTime.UtcNow);
            _crewActive[u.Id] = DateTime.UtcNow;
            _followHold.Add(u.Id); // 選んだ行路を、運転したままの前の列車の行路に戻さない
            _log?.LogInformation("乗務員 ID:{Id} が行路 {Duty} を選んで出勤しました", u.Id, duty.Id);
            _assign[duty.Id] = u.Id;
            _auto.Remove(duty.Id);
            _lastDuty[u.Id] = duty.Id;
            ExecuteUpdate((connection, transaction) =>
            {
                WriteAttendance(connection, transaction, u.Id, _attend[u.Id]);
                WriteAssignment(connection, transaction, duty.Id, u.Id, auto: false);
            });
            return (new AttendResult(u.Id, DutiesOfLocked(u.Id), duty.Id, $"出勤しました。行路 {duty.Id} を担当します"), null);
        }
    }

    // ---- 車掌の出勤（出勤簿で行路の車掌の枠を選ぶ。列車の車掌の操作の権限は付かない。乗るときは今までどおり運転士の許可が要る） ----

    /// <summary>車掌の出勤1件（行路と、出勤した時刻）。</summary>
    public sealed record ConductorAttend(string Duty, DateTime Utc);

    private string? ConductorBlock(string id) =>
        _conductors.TryGetValue(id, out var c) ? $"行路 {c.Duty} の車掌として出勤しています。先に退勤してください" : null;

    /// <summary>車掌として出勤している行路（出勤していなければ null）。</summary>
    public string? ConductorDutyOf(string id)
    {
        lock (_lock) return _conductors.TryGetValue(id, out var c) ? c.Duty : null;
    }

    /// <summary>車掌として出勤している人（社員番号と出勤の中身。出勤した順）。</summary>
    public List<(string User, ConductorAttend Attend)> Conductors()
    {
        lock (_lock) return _conductors.OrderBy(x => x.Value.Utc).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => (x.Key, x.Value)).ToList();
    }

    /// <summary>ほかの車掌が乗務する行（列番ごと）。</summary>
    private ILookup<string, DutyItem> ConductorTrains(DutyRoster roster) =>
        _conductors.Values.Select(x => x.Duty).Distinct().Select(roster.DutyById).OfType<Duty>()
            .SelectMany(d => d.Items.Where(IsDriving)).ToLookup(x => x.Train);

    /// <summary>車掌の枠を選べる行路（車掌がおらず、ほかの車掌の行路と列車が重ならないもの。運転士の有無は問わない）の番号。</summary>
    public HashSet<string> PickableConductorDuties(DutyRoster roster)
    {
        lock (_lock)
        {
            var taken = ConductorTrains(roster);
            var used = _conductors.Values.Select(x => x.Duty).ToHashSet();
            return roster.Duties.Where(d => !used.Contains(d.Id) && !d.Items.Any(x => Clashes(roster, x, taken)))
                .Select(d => d.Id).ToHashSet();
        }
    }

    /// <summary>
    /// 出勤簿で行路を選んで、車掌として出勤する。運転士の担当・出勤は変えない（運転士が先でも後でもよい）。
    /// 1つの行路の車掌は1人まで（同時に選んだときは先着）。運転士として出勤中・行路を持っている人は選べない。
    /// </summary>
    public (AttendResult? Ok, string? Error) AttendAsConductor(string id, string? dutyId, DutyRoster roster)
    {
        if (roster.DutyById(dutyId ?? "") is not { } duty) return (null, $"行路 {dutyId} はいまの行路表にありません");
        lock (_lock)
        {
            if (Find(id) is not { } u) return (null, "ユーザーがいません");
            if (_attend.ContainsKey(u.Id) || HasDuty(u.Id, roster))
                return (null, "運転士として出勤しているか、行路を持っています。車掌で出勤するときは、いったん退勤してください");
            if (_conductors.TryGetValue(u.Id, out var mine) && roster.DutyById(mine.Duty) != null)
                return (null, ConductorBlock(u.Id));
            if (_conductors.Any(x => x.Key != u.Id && x.Value.Duty == duty.Id))
                return (null, $"行路 {duty.Id} の車掌は、ほかの人が先に選びました。ほかの行路を選んでください");
            var taken = ConductorTrains(roster);
            if (duty.Items.FirstOrDefault(x => Clashes(roster, x, taken)) is { } clash)
                return (null, $"行路 {duty.Id} の {clash.Train} は、ほかの車掌の行路と重なっています。ほかの行路を選んでください");

            var conductor = new ConductorAttend(duty.Id, DateTime.UtcNow);
            _conductors[u.Id] = conductor;
            _crewActive[u.Id] = conductor.Utc;
            _log?.LogInformation("乗務員 ID:{Id} が行路 {Duty} の車掌として出勤しました", u.Id, duty.Id);
            ExecuteUpdate((connection, transaction) => WriteConductor(connection, transaction, u.Id, conductor));
            return (new AttendResult(u.Id, [], duty.Id, $"行路 {duty.Id} の車掌として出勤しました"), null);
        }
    }

    /// <summary>
    /// 列番を入れて開いたとき: まだ行路がなければ、その列車を受け持つ行路を割り当てる（出勤も付ける）。
    /// 空いている行路（ほかの人と列車が重ならないもの。所属が合うものから）があればそれ。なければ、その列車の最初の行路を臨変で持つ。
    /// すでに行路があれば何もしない（Assigned は null）。
    /// </summary>
    public (AttendResult? Ok, string? Error) TakeTrain(string id, string train, DutyRoster roster)
    {
        var key = RailData.NormalizeTrain(train);
        var candidates = roster.Duties.Where(d => d.Items.Any(x => x.Kind != "休憩" && x.Train == key)).ToList();
        lock (_lock)
        {
            if (Find(id) is not { } u) return (null, "ユーザーがいません");
            if (_conductors.ContainsKey(u.Id)) // 車掌の人は、列番を入れて開いても運転士にしない（見るだけ）
                return (new AttendResult(u.Id, DutiesOfLocked(u.Id), null, ""), null);
            var has = HasDuty(u.Id, roster);
            if (has || candidates.Count == 0)
            {
                return (new AttendResult(u.Id, DutiesOfLocked(u.Id), null,
                    has ? "" : $"{key} を受け持つ行路は、行路表にありません"), null);
            }

            _attend.TryAdd(u.Id, DateTime.UtcNow);
            _crewActive[u.Id] = DateTime.UtcNow;
            var taken = TakenTrains(roster);
            var mine = u.Depot.Length > 0 ? u.Depot[..1] : "";
            var free = candidates.Where(d => !_assign.ContainsKey(d.Id) && !_extras.Any(x => x.Duty == d.Id)
                                             && !d.Items.Any(x => Clashes(roster, x, taken)))
                .OrderBy(d => DepotOfDuty(d.Id) == mine ? 0 : DepotOfDuty(d.Id) == null ? 1 : 2).ToList();
            string msg, picked;
            if (free.Count > 0)
            {
                picked = free[0].Id;
                _assign[picked] = u.Id;
                _auto.Add(picked);
                _lastDuty[u.Id] = picked;
                msg = $"{key} の行路 {picked} が割り当てられました";
            }
            else
            {
                // もうほかの人が持っている（列車が重なる）: あとから来たこの人を臨変にする
                // （その列車の行路のうち、人が持っている行路を重ねて持つ。所属が合うものから）
                picked = candidates.OrderBy(d => _assign.ContainsKey(d.Id) ? 0 : 1)
                    .ThenBy(d => DepotOfDuty(d.Id) == mine ? 0 : DepotOfDuty(d.Id) == null ? 1 : 2).First().Id;
                _extras.Add(new ExtraAssign { Duty = picked, User = u.Id, Utc = DateTime.UtcNow });
                msg = $"{key} の行路 {picked} はほかの人が持っているため、臨変として割り当てました";
            }
            _log?.LogInformation("乗務員 ID:{Id}: {Message}", u.Id, msg);

            ExecuteUpdate((connection, transaction) =>
            {
                WriteAttendance(connection, transaction, u.Id, _attend.TryGetValue(u.Id, out var attendance) ? attendance : null);
                if (free.Count > 0)
                    WriteAssignment(connection, transaction, picked, u.Id, auto: true);
                else
                {
                    Execute(connection, transaction,
                        "INSERT INTO extras (duty, user_id, utc) VALUES ($duty, $id, $utc)",
                        ("$duty", picked), ("$id", u.Id), ("$utc", DateTimeText(_extras[^1].Utc)));
                }
            });
            return (new AttendResult(u.Id, DutiesOfLocked(u.Id), picked, msg), null);
        }
    }

    /// <summary>勤怠管理の［出勤者に自動で割り当てる］: 出勤していて、まだ行路がない人に、出勤した順に1つずつ割り当てる。</summary>
    public List<(string User, string? Duty)> AutoAssignAttended(DutyRoster roster)
    {
        lock (_lock)
        {
            var result = new List<(string, string?)>();
            foreach (var (uid, _) in _attend.OrderBy(x => x.Value))
            {
                if (Find(uid) is not { } u) continue;
                if (HasDuty(u.Id, roster)) continue;
                result.Add((u.Id, PickFor(u, roster)));
            }

            if (result.Count > 0)
                ExecuteUpdate((connection, transaction) =>
                {
                    foreach (var (uid, duty) in result)
                    {
                        if (duty == null) continue;
                        WriteAssignment(connection, transaction, duty, uid, auto: true);
                    }
                });
            return result;
        }
    }

    /// <summary>いまの行路表にある行路を持っているか（担当か臨変。ロックの中で呼ぶ）。</summary>
    private bool HasDuty(string id, DutyRoster roster) =>
        _assign.Any(x => x.Value == id && roster.DutyById(x.Key) != null) || _extras.Any(x => x.User == id && roster.DutyById(x.Duty) != null);

    private List<string> DutiesOfLocked(string id) =>
        _assign.Where(x => x.Value == id).Select(x => x.Key).OrderBy(x => x, DutyRoster.IdOrder)
            .Concat(_extras.Where(x => x.User == id).Select(x => x.Duty)).Distinct().ToList();

    /// <summary>タブレットが読みに来た（ログイン中の目安）。</summary>
    public void Seen(string id, string train)
    {
        lock (_lock) _seen[id] = (DateTime.UtcNow, train);
    }

    /// <summary>今タブレットでログインしているか（最後に読みに来てから20秒以内）と、見ている列車。</summary>
    public (bool Online, string? Train, DateTime? LastUtc) Presence(string id)
    {
        lock (_lock)
        {
            if (!_seen.TryGetValue(id, out var s)) return (false, null, null);
            return (DateTime.UtcNow - s.Utc < OnlineWindow, s.Train, s.Utc);
        }
    }
}
