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

    /// <summary>操作権の移動・［操作を止める］の切り替えのたびに増える。時刻の問い合わせの前後で比べる。</summary>
    public long Generation { get; private set; }

    private void SetOperator(string? deviceId)
    {
        if (Operator != deviceId) Generation++;
        Operator = deviceId;
    }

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
        if (Stopped != stop) Generation++;
        Stopped = stop;
    }

    /// <summary>まだ処理していない操作なら、処理済みにして true。</summary>
    public bool Accept(string deviceId, string session, long seq)
    {
        if (_done.TryGetValue(deviceId, out var last) && last.Session == session && seq <= last.Seq) return false;
        _done[deviceId] = (session, seq);
        return true;
    }

    /// <summary>
    /// 操作が届くまでの時間が上限以内か。beat は端末が最後に受け取ったサーバーの時刻、serverNow はいま問い合わせたサーバーの時刻、
    /// roundTripMs はその問い合わせの往復（答えが返るまでの時間を足して、長いほうに見積もる）。端末と PC の時計は使わない。
    /// </summary>
    public static bool Fresh(long beat, long serverNow, long roundTripMs) =>
        serverNow >= beat && serverNow - beat + roundTripMs <= MonitorProtocol.MaxCommandAgeMs;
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
internal readonly record struct MonitorKeyState(bool Show, bool Enabled, bool On = false, string Seen = "");

/// <summary>端末の操作を判定するときの、PC のいまの条件。PC がどの画面を出しているかは含まない。</summary>
internal sealed record MonitorConditions(int Cars, bool Ac, bool TempStep, bool Display, Func<string, MonitorKeyState> Key,
    bool Door = false, bool Moving = false);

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
            case "depart":
                var depart = now.Key(name);
                return Operable(depart.Show && depart.Enabled);
            case "shunt" or "shuntCancel" or "ignoreAppear" or "restore": return Confirmed(name);
            default: return Refused;
        }
    }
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
