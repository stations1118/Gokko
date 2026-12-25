using System.Text.Json;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 車両モニターの端末の操作で、PC 側が持つ判定: 操作権（操作できる端末は1台）と、処理済みの連番。
/// 画面の部品を使わないので、テスト（Gokko.Tests）にも取り込む。
/// </summary>
internal sealed class MonitorControl
{
    /// <summary>操作中の端末が切れたとき、操作権をその端末に残す時間。</summary>
    public const int HoldMs = 10_000;

    private readonly HashSet<string> _connected = new();
    private readonly Dictionary<string, (string Session, long Seq)> _done = new();
    private long? _lostMs; // 操作中の端末が切れた時刻

    public string? Operator { get; private set; }

    /// <summary>PC で端末の操作を止めている。</summary>
    public bool Stopped { get; private set; }

    public bool IsOperator(string deviceId) => !Stopped && Operator == deviceId;

    private void SetOperator(string? deviceId) => Operator = deviceId;

    /// <summary>端末の一覧（番号と、つながっているか）。操作中の端末がないときに参加した端末は、操作権を持つ。</summary>
    public void Devices(IReadOnlyList<(string Id, bool Connected)> devices, long nowMs)
    {
        Tick(nowMs);
        foreach (var id in _done.Keys.Where(id => devices.All(d => d.Id != id)).ToList()) _done.Remove(id);
        _connected.RemoveWhere(id => devices.All(d => d.Id != id));
        if (Operator != null && devices.All(d => d.Id != Operator)) { SetOperator(null); _lostMs = null; } // 外した・期限切れ
        foreach (var (id, connected) in devices)
        {
            if (connected) Connected(id);
            else
            {
                _connected.Remove(id);
                if (id == Operator) _lostMs ??= nowMs;
            }
        }
    }

    public void Connected(string deviceId)
    {
        var joined = _connected.Add(deviceId);
        if (deviceId == Operator) _lostMs = null;
        else if (joined && Operator == null && !Stopped) SetOperator(deviceId);
    }

    /// <summary>切れて <see cref="HoldMs"/> を過ぎたら、操作権を空ける。変わったら true。</summary>
    public bool Tick(long nowMs)
    {
        if (_lostMs is not { } lost || nowMs - lost < HoldMs) return false;
        SetOperator(null);
        _lostMs = null;
        return true;
    }

    /// <summary>［操作を取る］。PC で止めている間は取れない。</summary>
    public bool Take(string deviceId)
    {
        if (Stopped) return false;
        SetOperator(deviceId);
        _lostMs = null;
        return true;
    }

    /// <summary>PC の［操作を止める］・［操作を許可］。</summary>
    public void Stop(bool stop)
    {
        Stopped = stop;
    }

    /// <summary>まだ処理していない操作なら、処理済みにして true。</summary>
    public bool Accept(string deviceId, string session, long seq)
    {
        if (_done.TryGetValue(deviceId, out var last) && last.Session == session && seq <= last.Seq) return false;
        _done[deviceId] = (session, seq);
        return true;
    }

    /// <summary>端末へ状態を送り直すまでの、最短の間隔。端末が画面を続けて切り替えても、これより短くは作らない。</summary>
    public const int MinStateGapMs = 100;

    /// <summary>
    /// 端末へ状態を送る時期か。sentMs は前に送った時刻（0 なら間隔を待たない）、lastMs は実際に送った最後の時刻（0 はまだ送っていない）。
    /// </summary>
    public static bool StateDue(long sentMs, long lastMs, long nowMs, int intervalMs) =>
        (lastMs == 0 || nowMs - lastMs >= MinStateGapMs) && (sentMs == 0 || nowMs - sentMs >= intervalMs);

    /// <summary>
    /// サーバーの /monitor につなぐか。新しいモニターを使っていない PC はつながない（端末の操作を止める・外す手段がないため）。
    /// </summary>
    public static bool LinkWanted(bool online, bool useMonitor, bool replaced, bool onPair, bool requested, bool registered) =>
        online && useMonitor && !replaced && (onPair || requested || registered);
}

/// <summary>
/// サーバーの時刻と PC の時刻（Environment.TickCount64）の差を持ち、端末の操作が届くまでの時間を、問い合わせを待たずに判定する。
/// 差は「サーバーの答え − 問い合わせを始めた時刻」。往復の分だけ経過時間を長めに見積もる。端末と PC の時計は使わない。
/// </summary>
internal sealed class ServerClock(Func<long> ticks)
{
    public const int RefreshMs = 30_000;
    /// <summary>答えを使えなかったときに、問い合わせ直すまでの時間。</summary>
    public const int RetryMs = 3_000;
    public const int MaxRoundTripMs = 1000;
    /// <summary>差がこれより古ければ使わない（スリープからの復帰の直後など）。</summary>
    public const int MaxAgeMs = 90_000;
    private const int ResolutionMs = 100; // TickCount64 の分解能などで、経過時間がわずかに負になる分

    private readonly object _lock = new();
    private (long Offset, long AtMs)? _sample;

    /// <summary>接続し直したら、前の接続の差は使わない。</summary>
    public void Reset()
    {
        lock (_lock) _sample = null;
    }

    /// <summary>問い合わせの答えを受ける。askedMs は問い合わせを始めた時刻。往復が長すぎる答えは使わず、false。</summary>
    public bool Sample(long askedMs, long? serverNow)
    {
        var now = ticks();
        if (serverNow is not { } server || now - askedMs > MaxRoundTripMs) return false;
        lock (_lock) _sample = (server - askedMs, now);
        return true;
    }

    /// <summary>
    /// 端末が最後に受け取ったサーバーの時刻（beat）から <see cref="MonitorProtocol.MaxCommandAgeMs"/> 以内か。差がなければ false。
    /// </summary>
    public bool Fresh(long beat)
    {
        var now = ticks();
        lock (_lock)
        {
            if (_sample is not { } s || now - s.AtMs > MaxAgeMs) return false;
            var age = now + s.Offset - beat;
            return age is >= -ResolutionMs and <= MonitorProtocol.MaxCommandAgeMs;
        }
    }
}

/// <summary>
/// 自動のつなぎ直しを、ほかの PC が使っているために断られたときに、続けるかを決める。
/// 異常終了してすぐ起動し直すと、サーバーに前の接続が最大30秒残るので、40秒までは試す。
/// </summary>
internal sealed class HostRetry
{
    public const int LimitMs = 40_000;
    private long? _since;

    public void Reset() => _since = null;

    /// <summary>断られた。もう一度試すなら true。</summary>
    public bool Refused(long nowMs) => nowMs - (_since ??= nowMs) < LimitMs;
}

/// <summary>端末に送る状態の大きさの確認。上限を超える状態は、説明を外し、それでも超えれば「表示できません」の状態にする。</summary>
internal sealed class StateLimit
{
    private bool _logged;

    /// <param name="build">状態の JSON を作る（false なら説明を外す）</param>
    /// <param name="tooBig">「表示できません」の状態を作る</param>
    /// <param name="log">上限を超えたことを書く（最初の1回だけ呼ぶ。引数は超えた長さ）</param>
    public string Fit(Func<bool, string> build, bool hasHelp, Func<string> tooBig, Action<int> log)
    {
        var json = build(true);
        if (json.Length <= MonitorProtocol.MaxStateLength) return json;
        if (hasHelp)
        {
            json = build(false);
            if (json.Length <= MonitorProtocol.MaxStateLength) return json;
        }

        if (!_logged)
        {
            _logged = true;
            log(json.Length);
        }

        return tooBig();
    }
}

/// <summary>
/// 押している間だけのキー（再開閉・乗降促進・ブザー）の押下を、操作元（PC のモニター・端末ごと・スマホ車掌盤）ごとに持つ。
/// どれかが押していれば入、すべて離れたら切。時刻は引数で受ける。
/// </summary>
internal sealed class HeldKeys(Action<string, bool> changed)
{
    /// <summary>再送がこれだけ届かなければ、離したことにする。</summary>
    public const int HoldMs = 1000;

    public const string Pc = "pc", Phone = "phone";
    private const string DevicePrefix = "device:";

    public static string Device(string deviceId) => DevicePrefix + deviceId;

    /// <summary>操作元が端末なら、その端末の番号。</summary>
    public static string? DeviceOf(string source) => source.StartsWith(DevicePrefix, StringComparison.Ordinal) ? source[DevicePrefix.Length..] : null;

    private readonly Dictionary<(string Source, string Name), (string Session, long Press, long SeenMs)> _held = new();
    private readonly Dictionary<(string Source, string Name), (string Session, long Press)> _released = new(); // 「切」が届いた押下の番号

    public bool IsHeld(string name) => _held.Keys.Any(k => k.Name == name);

    /// <summary>その押下の「切」が、もう届いている。</summary>
    public bool WasReleased(string source, string name, string session, long press) =>
        press > 0 && _released.TryGetValue((source, name), out var r) && r.Session == session && press <= r.Press;

    /// <summary>
    /// 押す・再送。press は押下ごとの番号（番号のない操作元は 0）。「切」が先に届いた押下は受けない。
    /// 再送（repeat）は、押している最中の同じ押下だけを受ける。
    /// </summary>
    public bool Press(string source, string name, long nowMs, string session = "", long press = 0, bool repeat = false)
    {
        var key = (source, name);
        if (WasReleased(source, name, session, press)) return false;
        if (repeat && !(_held.TryGetValue(key, out var h) && h.Session == session && h.Press == press)) return false;
        var first = !IsHeld(name);
        _held[key] = (session, press, nowMs);
        if (first) changed(name, true);
        return true;
    }

    /// <summary>離す。条件なしで受ける。</summary>
    public void Release(string source, string name, string session = "", long press = 0)
    {
        var key = (source, name);
        if (press > 0 && !WasReleased(source, name, session, press)) _released[key] = (session, press);
        Remove(key);
    }

    /// <summary>条件に合う操作元の押下を、すべて離す。</summary>
    public void ReleaseWhere(Func<string, bool> source)
    {
        foreach (var key in _held.Keys.Where(k => source(k.Source)).ToList()) Remove(key);
    }

    /// <summary>再送が途切れた押下を離す。</summary>
    public void Expire(long nowMs)
    {
        foreach (var key in _held.Where(kv => nowMs - kv.Value.SeenMs >= HoldMs).Select(kv => kv.Key).ToList()) Remove(key);
    }

    private void Remove((string Source, string Name) key)
    {
        if (_held.Remove(key) && !IsHeld(key.Name)) changed(key.Name, false);
    }
}

/// <summary>端末から操作できるキーの、PC のいまの状態。Seen は、端末の確認の画面が出ている間に変わっていないかを比べる値。</summary>
internal readonly record struct MonitorKeyState(bool Show, bool Enabled, bool On = false, string Seen = "")
{
    /// <summary>確認の画面の比較に使う値: 列番と、確認に出す内容。</summary>
    public static string SeenOf(string train, string detail) => $"{train}\n{detail}";
}

/// <summary>端末の操作を判定するときの、PC のいまの条件。PC がどの画面を出しているかは含まない。</summary>
internal sealed record MonitorConditions(int Cars, bool Ac, bool TempStep, bool Display, Func<string, MonitorKeyState> Key,
    bool Door = false, bool Moving = false, Func<int, bool>? ScreenItem = null);

/// <summary>端末の操作の許可リストと、引数の型・範囲・押せる条件の判定。一覧にない名前は実行しない。</summary>
internal static class MonitorCommands
{
    public const string TakeControl = "takeControl";
    private const string Refused = "この操作は端末からできません";
    private const string BadArgs = "操作の内容が正しくありません";
    private const string Disabled = "いまは操作できません";
    private const string Changed = "状態が変わったので、実行しませんでした";

    /// <summary>押下ごとの番号。なければ 0。</summary>
    public static long Press(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty("press", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var press)
            ? press
            : 0;

    /// <summary>実行できないときの理由。実行してよければ null。</summary>
    public static string? Check(string name, JsonElement args, bool isOperator, MonitorConditions now)
    {
        string? Str(string key) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool? Flag(string key) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean()
                : null;
        int? Num(string key) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
                ? i
                : null;
        string? Operable(bool condition, bool valid = true) =>
            !isOperator ? "表示のみの端末は操作できません" : !valid ? BadArgs : condition ? null : Disabled;
        string? Confirmed(string key)
        {
            var state = now.Key(key);
            return Operable(state.Show && state.Enabled) ?? (Str("seen") == state.Seen ? null : Changed);
        }

        switch (name)
        {
            case "door": // 左右のある名前だけ（DoorOpn・DoorCls は受けない）
                if (Str("name") is not { } door || !PhoneInput.DriverDoors.Contains(door)) return Operable(true, false);
                return Operable(now.Door) ?? (now.Moving && door.StartsWith("DoorOpn", StringComparison.Ordinal) ? "走行中は、ドアを開けられません" : null);
            case "hold":
                return Operable(now.Door, Str("name") is { } held && PhoneInput.Momentary.Contains(held) && Flag("repeat") != null
                    && Press(args) > 0);
            case "acTarget": return Operable(now.Ac, Flag("individual") != null);
            case "acCar": return Operable(now.Ac, Num("car") is { } car && car >= 0 && car < now.Cars);
            case "acOp":
                if (Str("action") is not { } action || !Enum.GetNames<AcAction>().Contains(action)) return Operable(true, false);
                var act = Enum.Parse<AcAction>(action);
                if (act == AcAction.Mode) return Operable(now.Ac, Str("mode") is { } mode && Enum.GetNames<AcMode>().Contains(mode));
                return Operable(now.Ac && (act is not (AcAction.Up or AcAction.Down or AcAction.Standard) || now.TempStep));
            case "dispCell":
                return Operable(now.Display, Flag("dest") is { } dest && Str("value") is { } value
                    && (dest ? TrainDisplay.Dests.Any(d => d.Name == value) : TrainDisplay.Types.Contains(value)));
            case "dispGo": return Operable(now.Display);
            case "trainKey": return Operable(true, Str("key") is { Length: 1 } k && TrainNumberInput.IsKey(k));
            case "trainPrefix": return Operable(true, Str("key") is { } p && TrainNumberInput.Prefixes.Contains(p));
            case "trainClear" or "trainBack" or "trainSet": return Operable(true);
            case "track": // 駅と番線の中身は、PC の画面と同じ関数で確かめる
                return Operable(true, Str("station") is { Length: > 0 and <= 64 } && Str("track") is { Length: > 0 and <= 64 });
            case "routeToggle":
                if (Str("key") is not ("permit" or "auto" or "keep") || Flag("on") is not { } on) return Operable(true, false);
                var key = Str("key")!;
                if (key == "keep" && Confirmed(key) is { } why) return why;
                var box = now.Key(key);
                return Operable(box.Show && box.Enabled && box.On != on);
            case "screenSet": // 端末から変えられる項目だけ
                if (Num("index") is not { } index || Flag("on") == null) return Operable(true, false);
                return Operable(true) ?? (now.ScreenItem?.Invoke(index) == true ? null : Refused);
            case "depart":
                var depart = now.Key(name);
                return Operable(depart.Show && depart.Enabled);
            case "shunt" or "shuntCancel" or "ignoreAppear" or "restore": return Confirmed(name);
            default: return Refused;
        }
    }
}

/// <summary>特発の表示と復帰は、自分の列車が止まっているときだけ。</summary>
internal static class IncidentRule
{
    /// <summary>上の段の速度が 0km/h になる速さ。</summary>
    public const float StoppedKmh = 0.5f;

    /// <summary>この秒数を過ぎても新しい値が届かなければ、速度は分からないとみる。</summary>
    public const double StaleSeconds = 2;

    /// <summary>止まっていると分かっているか。速度が取れない（ゲームにつながっていない・運転画面の外・値が古い）ときは false。</summary>
    public static bool Stopped(bool connected, bool inGame, double ageSeconds, float speed) =>
        connected && inGame && ageSeconds <= StaleSeconds && Math.Abs(speed) < StoppedKmh;
}

/// <summary>列番のキーでの入力（PC の入力欄と、端末ごとの入力で同じ決まりを使う）。</summary>
internal static class TrainNumberInput
{
    /// <summary>種別の英字（ダイヤの列番に出てくるもの）。</summary>
    public static readonly string[] Letters = ["A", "B", "C", "D", "K", "S", "T", "X", "Y", "Z"];

    /// <summary>列番の頭に付ける字（この順に並べる）。</summary>
    public static readonly string[] Prefixes = ["臨", "回", "試"];

    public static bool IsKey(string key) => key.Length == 1 && ("0123456789".Contains(key) || Letters.Contains(key));

    /// <summary>頭の字（臨・回・試）を付ける・外す。付けるときは 臨→回→試 の順に並べる。</summary>
    public static string TogglePrefix(string text, string prefix)
    {
        var present = new List<string>();
        while (text.Length > 0 && Prefixes.Contains(text[..1]))
        {
            present.Add(text[..1]);
            text = text[1..];
        }

        if (!present.Remove(prefix)) present.Add(prefix);
        return string.Concat(Prefixes.Where(present.Contains)) + text;
    }
}
