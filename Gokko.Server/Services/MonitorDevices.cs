using System.Security.Cryptography;
using System.Text;
using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 車両モニターの端末（/monitor）の登録と、接続の対応。メモリーだけで持ち、保存しない（サーバーを再起動したら登録し直し）。
/// ・コードは1回限りで2分、端末の合い札は12時間で失効する。コードも合い札もハッシュだけを持つ
/// ・PC（ホスト）は1人1台、端末は1人3台まで。自動のつなぎ直しは、ほかの PC と入れ替えない
/// ・続けて間違えた接続は受け付けない（コードは128ビットの乱数なので、全体の上限は置かない。置くと、第三者が全員の登録を止められる）
/// </summary>
public sealed class MonitorDevices
{
    public const int MaxDevices = 3;
    public const int MaxPendingPerCrew = 3;
    public const int MaxPending = 30;
    public const int MaxAttemptsPerConnection = 5;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(12);

    private sealed class Device
    {
        public required string Id, CrewId, Name;
        public required byte[] TokenHash;
        public required DateTime ExpiresUtc;
        public string? Connection;
    }

    private sealed class ViewGate
    {
        public long SentMs;
        public MonitorView? Waiting; // 間隔が空くのを待っている最後の指定
    }

    private sealed record Code(byte[] Hash, DateTime ExpiresUtc);
    private sealed record Pending(string Id, string CrewId, string Connection, string Name, string Number, DateTime ExpiresUtc);

    public sealed record ApplyOutcome(MonitorApplyResult Result, string? HostConnection = null, MonitorRequest? Request = null);
    public sealed record AnswerOutcome(MonitorResult Result, string? DeviceConnection = null, string? Token = null);
    public sealed record JoinOutcome(MonitorJoinResult Result, string? CrewId = null, string? OldConnection = null, string? HostConnection = null);
    public sealed record CommandOutcome(MonitorResult Result, string? HostConnection = null, string? DeviceId = null);
    /// <summary>画面の指定の扱い。Host があれば今渡す。DelayMs が正なら、その後に <see cref="TakeView"/> で取り出して渡す。</summary>
    public sealed record ViewOutcome(bool Ok, string? Host = null, string? DeviceId = null, int DelayMs = 0);
    /// <summary>接続が切れたときに、知らせる相手。</summary>
    public sealed record Dropped(List<string> HostLost, List<string> Rejected, string? HostConnection = null, string? CancelledRequest = null, string? DeviceCrew = null);
    public sealed record Expired(List<(string Crew, string? Connection)> Devices, List<(string? Host, string Id, string Applicant)> Requests);

    private readonly object _lock = new();
    private readonly Func<DateTime> _now;
    private readonly Func<long> _ticks; // 操作の経過時間を測る時刻（ミリ秒。時計の修正の影響を受けないもの）
    private readonly Dictionary<string, Queue<long>> _commands = new(); // 端末の番号 → 直近1秒に受けた操作の時刻
    private readonly Dictionary<string, Queue<long>> _releases = new(); // 同じく、離す操作（上限は別に数える）
    private readonly Dictionary<string, string> _hostOfCrew = new();   // 社員番号 → PC の接続
    private readonly Dictionary<string, string> _crewOfHost = new();   // PC の接続 → 社員番号
    private readonly Dictionary<string, Code> _codes = new();          // 社員番号 → 出しているコード
    private readonly List<Pending> _pending = [];
    private readonly List<Device> _devices = [];
    private readonly Dictionary<string, int> _attempts = new();        // 接続 → 失敗した回数
    private readonly Dictionary<string, string> _instanceOfHost = new(); // PC の接続 → 起動ごとの識別子
    private readonly Dictionary<string, ViewGate> _views = new();      // 端末の番号 → 画面の指定を渡した時刻と、待たせている指定

    public MonitorDevices() : this(() => DateTime.UtcNow, () => Environment.TickCount64) { }
    public MonitorDevices(Func<DateTime> now) : this(now, () => (long)(now() - DateTime.UnixEpoch).TotalMilliseconds) { }
    private MonitorDevices(Func<DateTime> now, Func<long> ticks) => (_now, _ticks) = (now, ticks);

    /// <summary>端末へ送る時刻（<see cref="MonitorProtocol.ReceiveBeat"/>）。</summary>
    public long Ticks => _ticks();

    // ---- PC ----

    /// <summary>
    /// PC を加える。同じ社員番号の前の PC があるときは、利用者の要求なら入れ替えて、前の接続を old で返す。
    /// 自動のつなぎ直しは、同じ識別子（同じ起動の PC）でなければ受け付けず false。
    /// </summary>
    public bool AddHost(string connection, string crewId, string instance, bool byUser, out string? old)
    {
        lock (_lock)
        {
            old = null;
            var current = _hostOfCrew.GetValueOrDefault(crewId);
            var same = current != null && (current == connection || _instanceOfHost.GetValueOrDefault(current) == instance);
            if (current != null && !same && !byUser) return false;
            if (_crewOfHost.TryGetValue(connection, out var before) && before != crewId) RemoveHostLocked(connection);
            if (current != null && current != connection)
            {
                _crewOfHost.Remove(current);
                _instanceOfHost.Remove(current);
                if (!same) old = current; // 同じ PC の前の接続には、入れ替えを知らせない
            }

            _hostOfCrew[crewId] = connection;
            _crewOfHost[connection] = crewId;
            _instanceOfHost[connection] = instance;
            return true;
        }
    }

    public string? CrewOfHost(string connection)
    {
        lock (_lock) return _crewOfHost.GetValueOrDefault(connection);
    }

    public string? HostOf(string crewId)
    {
        lock (_lock) return _hostOfCrew.GetValueOrDefault(crewId);
    }

    /// <summary>新しいコードを作る（前のコードは使えなくなる）。PC でなければ null。</summary>
    public string? CreateCode(string hostConnection)
    {
        lock (_lock)
        {
            if (!_crewOfHost.TryGetValue(hostConnection, out var crew)) return null;
            var code = NewSecret(16);
            _codes[crew] = new Code(Hash(code), _now() + CodeLifetime);
            return code;
        }
    }

    public void CancelCode(string hostConnection)
    {
        lock (_lock)
            if (_crewOfHost.TryGetValue(hostConnection, out var crew)) _codes.Remove(crew);
    }

    /// <summary>申請に返事をする。許可したら、端末の合い札を作る。</summary>
    public AnswerOutcome Answer(string hostConnection, string? requestId, bool accept)
    {
        lock (_lock)
        {
            if (!_crewOfHost.TryGetValue(hostConnection, out var crew))
                return new(new MonitorResult { Message = "接続し直してください" });
            var p = _pending.FirstOrDefault(x => x.Id == requestId && x.CrewId == crew);
            if (p == null || p.ExpiresUtc <= _now()) return new(new MonitorResult { Message = "申請の期限が切れました" });
            _pending.Remove(p);
            if (!accept) return new(new MonitorResult { Ok = true }, p.Connection);
            if (CountLocked(crew) >= MaxDevices)
                return new(new MonitorResult { Message = $"端末は{MaxDevices}台までです。一覧から外してください" }, p.Connection);
            var token = NewSecret(32);
            _devices.Add(new Device { Id = NewSecret(9), CrewId = crew, Name = p.Name, TokenHash = Hash(token), ExpiresUtc = _now() + TokenLifetime });
            return new(new MonitorResult { Ok = true }, p.Connection, token);
        }
    }

    public (bool Removed, string? DeviceConnection) Remove(string hostConnection, string? deviceId)
    {
        lock (_lock)
        {
            if (!_crewOfHost.TryGetValue(hostConnection, out var crew)) return (false, null);
            var d = _devices.FirstOrDefault(x => x.Id == deviceId && x.CrewId == crew);
            if (d == null) return (false, null);
            _devices.Remove(d);
            _commands.Remove(d.Id);
            _releases.Remove(d.Id);
            _views.Remove(d.Id);
            return (true, d.Connection);
        }
    }

    /// <summary>PC の状態を渡してよい端末の接続。そのPCの端末でない・期限切れ・つながっていなければ null。</summary>
    public string? Route(string hostConnection, string? deviceId)
    {
        lock (_lock)
        {
            if (!_crewOfHost.TryGetValue(hostConnection, out var crew)) return null;
            var d = _devices.FirstOrDefault(x => x.Id == deviceId && x.CrewId == crew);
            return d == null || d.ExpiresUtc <= _now() ? null : d.Connection;
        }
    }

    public List<MonitorDeviceInfo> Devices(string crewId)
    {
        lock (_lock)
            return _devices.Where(d => d.CrewId == crewId && d.ExpiresUtc > _now())
                .Select(d => new MonitorDeviceInfo { Id = d.Id, Name = d.Name, Connected = d.Connection != null, ExpiresUtc = d.ExpiresUtc }).ToList();
    }

    // ---- 端末 ----

    public ApplyOutcome Apply(string connection, string? code, string? name)
    {
        lock (_lock)
        {
            if (!MayTryLocked(connection))
                return new(new MonitorApplyResult { Message = "しばらく待ってから、やり直してください" });
            var now = _now();
            string? crew = null;
            if (code is { Length: > 0 and <= MonitorProtocol.MaxCodeLength })
            {
                var hash = Hash(code);
                foreach (var (id, c) in _codes)
                    if (CryptographicOperations.FixedTimeEquals(hash, c.Hash) && c.ExpiresUtc > now) crew = id;
            }

            if (crew == null)
            {
                FailLocked(connection);
                return new(new MonitorApplyResult { Message = "QR コードの期限が切れています。PC で作り直してください" });
            }

            if (!_hostOfCrew.TryGetValue(crew, out var host)) return new(new MonitorApplyResult { Message = "PC とつながっていません" });
            if (CountLocked(crew) >= MaxDevices) return new(new MonitorApplyResult { Message = $"端末は{MaxDevices}台までです。PC の一覧から外してください" });
            _pending.RemoveAll(p => p.ExpiresUtc <= now || p.Connection == connection);
            if (_pending.Count >= MaxPending || _pending.Count(p => p.CrewId == crew) >= MaxPendingPerCrew)
                return new(new MonitorApplyResult { Message = "申請が多すぎます。しばらく待ってください" });

            _codes.Remove(crew); // 1回限り
            var p = new Pending(NewSecret(9), crew, connection, CleanName(name), RandomNumberGenerator.GetInt32(10000).ToString("0000"), now + CodeLifetime);
            _pending.Add(p);
            return new(new MonitorApplyResult { Ok = true, Number = p.Number }, host, new MonitorRequest { Id = p.Id, Name = p.Name, Number = p.Number });
        }
    }

    public JoinOutcome Join(string connection, string? token)
    {
        lock (_lock)
        {
            if (!MayTryLocked(connection)) return new(new MonitorJoinResult { Message = "しばらく待ってから、やり直してください" });
            if (_crewOfHost.ContainsKey(connection)) return new(new MonitorJoinResult { Message = "この接続は使えません" });
            Device? found = null;
            if (token is { Length: > 0 and <= MonitorProtocol.MaxCodeLength })
            {
                var hash = Hash(token);
                foreach (var d in _devices)
                    if (CryptographicOperations.FixedTimeEquals(hash, d.TokenHash)) found = d;
            }

            if (found == null || found.ExpiresUtc <= _now())
            {
                FailLocked(connection);
                return new(new MonitorJoinResult { Discard = true, Message = "この端末の登録は使えません。PC の QR コードを読み直してください" });
            }

            var old = found.Connection == connection ? null : found.Connection;
            foreach (var d in _devices)
                if (d.Connection == connection) d.Connection = null; // 1つの接続は1台分だけ
            found.Connection = connection;
            var host = _hostOfCrew.GetValueOrDefault(found.CrewId);
            return new(new MonitorJoinResult { Ok = true, HostOnline = host != null }, found.CrewId, old, host);
        }
    }

    /// <summary>
    /// 端末の画面の指定を PC へ渡す時期。端末でない・期限切れ・PC がいなければ Ok が false。
    /// 前に渡してから <see cref="MonitorProtocol.ViewIntervalMs"/> たっていなければ、最後の指定だけを持って、間隔のあとに渡す。
    /// </summary>
    public ViewOutcome View(string connection, MonitorView view)
    {
        lock (_lock)
        {
            var d = _devices.FirstOrDefault(x => x.Connection == connection);
            if (d == null || d.ExpiresUtc <= _now() || !_hostOfCrew.TryGetValue(d.CrewId, out var host)) return new(false);
            var now = _ticks();
            if (!_views.TryGetValue(d.Id, out var gate)) _views[d.Id] = gate = new ViewGate { SentMs = now - MonitorProtocol.ViewIntervalMs };
            var wait = gate.SentMs + MonitorProtocol.ViewIntervalMs - now;
            if (gate.Waiting != null) // 渡す予定がもうあるので、指定を差し替える
            {
                gate.Waiting = view;
                return new(true);
            }

            if (wait > 0)
            {
                gate.Waiting = view;
                return new(true, DeviceId: d.Id, DelayMs: (int)wait);
            }

            gate.SentMs = now;
            return new(true, host, d.Id);
        }
    }

    /// <summary>待たせていた指定を取り出す。端末がいない・PC がいなければ null。</summary>
    public (string Host, MonitorView View)? TakeView(string deviceId)
    {
        lock (_lock)
        {
            if (!_views.TryGetValue(deviceId, out var gate) || gate.Waiting is not { } view) return null;
            gate.Waiting = null;
            var d = _devices.FirstOrDefault(x => x.Id == deviceId);
            if (d?.Connection == null || d.ExpiresUtc <= _now() || !_hostOfCrew.TryGetValue(d.CrewId, out var host)) return null;
            gate.SentMs = _ticks();
            return (host, view);
        }
    }

    /// <summary>
    /// 端末の操作を渡してよいか。登録済みで参加中の端末から、その端末の PC へだけ。大きさ・1秒あたりの数・経過時間を見る
    /// （内容は見ない。実行してよいかは PC が判定する）。
    /// 離す操作（<see cref="MonitorProtocol.ReleaseCommand"/>）は、経過時間を見ず、数の上限も別にする。
    /// </summary>
    public CommandOutcome Command(string connection, MonitorCommand? command)
    {
        lock (_lock)
        {
            var d = _devices.FirstOrDefault(x => x.Connection == connection);
            if (d == null || d.ExpiresUtc <= _now()) return Refused("この端末の登録は使えません");
            if (!_hostOfCrew.TryGetValue(d.CrewId, out var host)) return Refused("PC とつながっていません");
            if (command is not { Name: { Length: > 0 }, Session: { Length: > 0 }, Args: not null }
                || (long)command.Name.Length + command.Session.Length + command.Args.Length > MonitorProtocol.MaxCommandLength)
                return Refused("操作の内容が正しくありません");
            var now = _ticks();
            var release = command.Name == MonitorProtocol.ReleaseCommand;
            var counts = release ? _releases : _commands;
            if (!counts.TryGetValue(d.Id, out var recent)) counts[d.Id] = recent = new Queue<long>();
            while (recent.Count > 0 && recent.Peek() <= now - 1000) recent.Dequeue();
            if (recent.Count >= (release ? MonitorProtocol.MaxReleasesPerSecond : MonitorProtocol.MaxCommandsPerSecond))
                return Refused("操作が多すぎます。少し待ってください");
            recent.Enqueue(now);
            var age = now - command.Beat;
            if (!release && (age < 0 || age > MonitorProtocol.MaxCommandAgeMs)) return Refused("通信が遅れたため、実行しませんでした");
            return new(new MonitorResult { Ok = true }, host, d.Id);
        }

        static CommandOutcome Refused(string message) => new(new MonitorResult { Message = message });
    }

    /// <summary>参加中の端末の接続（PC がつながっているものだけ）。時刻を送る先。</summary>
    public List<string> BeatTargets()
    {
        lock (_lock)
        {
            var now = _now();
            return _devices.Where(d => d.Connection != null && d.ExpiresUtc > now && _hostOfCrew.ContainsKey(d.CrewId))
                .Select(d => d.Connection!).ToList();
        }
    }

    // ---- 切断・期限 ----

    public Dropped Disconnect(string connection)
    {
        lock (_lock)
        {
            _attempts.Remove(connection);
            if (_crewOfHost.ContainsKey(connection)) return RemoveHostLocked(connection);

            var dropped = new Dropped([], []);
            if (_pending.FirstOrDefault(p => p.Connection == connection) is { } p)
            {
                _pending.Remove(p);
                dropped = dropped with { HostConnection = _hostOfCrew.GetValueOrDefault(p.CrewId), CancelledRequest = p.Id };
            }

            if (_devices.FirstOrDefault(d => d.Connection == connection) is { } device)
            {
                device.Connection = null;
                dropped = dropped with { DeviceCrew = device.CrewId };
            }

            return dropped;
        }
    }

    /// <summary>期限の切れたコード・申請・端末を消して、知らせる相手を返す。</summary>
    public Expired Sweep()
    {
        lock (_lock)
        {
            var now = _now();
            foreach (var key in _codes.Where(kv => kv.Value.ExpiresUtc <= now).Select(kv => kv.Key).ToList()) _codes.Remove(key);
            var requests = _pending.Where(p => p.ExpiresUtc <= now).Select(p => (_hostOfCrew.GetValueOrDefault(p.CrewId), p.Id, p.Connection)).ToList();
            _pending.RemoveAll(p => p.ExpiresUtc <= now);
            var devices = _devices.Where(d => d.ExpiresUtc <= now).Select(d => (d.CrewId, d.Connection)).ToList();
            foreach (var d in _devices.Where(d => d.ExpiresUtc <= now))
            {
                _commands.Remove(d.Id);
                _releases.Remove(d.Id);
                _views.Remove(d.Id);
            }
            _devices.RemoveAll(d => d.ExpiresUtc <= now);
            return new(devices, requests);
        }
    }

    private Dropped RemoveHostLocked(string connection)
    {
        _instanceOfHost.Remove(connection);
        if (!_crewOfHost.Remove(connection, out var crew)) return new([], []);
        if (_hostOfCrew.GetValueOrDefault(crew) != connection) return new([], []);
        _hostOfCrew.Remove(crew);
        _codes.Remove(crew);
        var rejected = _pending.Where(p => p.CrewId == crew).Select(p => p.Connection).ToList();
        _pending.RemoveAll(p => p.CrewId == crew);
        return new(_devices.Where(d => d.CrewId == crew && d.Connection != null).Select(d => d.Connection!).ToList(), rejected);
    }

    private int CountLocked(string crew) => _devices.Count(d => d.CrewId == crew && d.ExpiresUtc > _now());

    private bool MayTryLocked(string connection) => _attempts.GetValueOrDefault(connection) < MaxAttemptsPerConnection;

    private void FailLocked(string connection) => _attempts[connection] = _attempts.GetValueOrDefault(connection) + 1;

    /// <summary>端末の名前: 制御文字などを除いて、30文字まで。</summary>
    public static string CleanName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)
            && char.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator)).ToArray()).Trim();
        if (clean.Length > MonitorProtocol.MaxNameLength)
            clean = clean[..(char.IsHighSurrogate(clean[MonitorProtocol.MaxNameLength - 1]) ? MonitorProtocol.MaxNameLength - 1 : MonitorProtocol.MaxNameLength)];
        return clean.Length == 0 ? "端末" : clean;
    }

    private static string NewSecret(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Hash(string s) => SHA256.HashData(Encoding.UTF8.GetBytes(s));
}
