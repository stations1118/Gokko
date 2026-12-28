namespace Gokko.Server.Services;

/// <summary>
/// ロープレ上の時刻。管理画面で「11:00」と設定すると、その時点から実時間と同じ速さで進む。
/// 今後、発車時刻による進路の開通（ダイヤ）の基準に使う。
/// </summary>
public sealed class GameClock(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private TimeSpan? _base;
    private DateTime _setUtc = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
    private long _elapsed; // _setUtc までに進んだ量（ElapsedCore）
    private bool _running;
    private double _speed = 1;
    private int _generation;
    private int _resumed = -1;

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>ロープレ時刻を設定・解除した回数（一時停止・再開・速さでは増えない）。自動車掌の性格の割り当てを決め直す合図に使う。</summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>再起動の前の時刻に戻した（<see cref="Resume"/>）ときの <see cref="Generation"/>。時刻の設定と見分けるのに使う（戻していなければ -1）。</summary>
    public int ResumedGeneration => Volatile.Read(ref _resumed);

    /// <summary>ロープレ時刻を設定・解除したとき（ロックの外で呼ぶ）。車両の割り当てが、日をまたいだかを見るのに使う。</summary>
    public event Action? Changed;

    /// <summary>
    /// 進む速さ（1 = 実時間と同じ）。早回しのシミュレーションのときだけ変える（管理画面の API で。本番は 1 のまま）。
    /// </summary>
    public double Speed
    {
        get { lock (_lock) return _speed; }
    }

    public void SetSpeed(double speed)
    {
        lock (_lock)
        {
            Rebase();
            _speed = Math.Clamp(speed, 0.1, 20);
        }
    }

    public void Set(TimeSpan time, bool running)
    {
        lock (_lock)
        {
            Rebase();
            _base = time;
            _running = running;
            _generation++;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// 再起動の前の時刻に戻す。時刻を設定し直したのではなく続きなので、<see cref="Changed"/> は呼ばない
    /// （0時をまたいで再起動したときに、車両の割り当てが次の日へ進まないように）。
    /// </summary>
    public void Resume(TimeSpan time, bool running, double speed)
    {
        lock (_lock)
        {
            Rebase();
            _base = time;
            _running = running;
            _speed = Math.Clamp(speed, 0.1, 20);
            _resumed = ++_generation;
        }
    }

    /// <summary>時刻を保ったまま、進める・止めるを切り替える。</summary>
    public void SetRunning(bool running)
    {
        lock (_lock)
        {
            if (_base == null) return;
            Rebase();
            _running = running;
        }
    }

    public void Clear()
    {
        lock (_lock) { Rebase(); _base = null; _generation++; }
        Changed?.Invoke();
    }

    public bool IsRunning
    {
        get
        {
            lock (_lock) return _base != null && _running;
        }
    }

    public TimeSpan? Now
    {
        get
        {
            lock (_lock) return NowCore();
        }
    }

    public string? NowText => Now?.ToString(@"hh\:mm\:ss");

    /// <summary>
    /// 実際の時刻（UTC）を、画面に出す時刻の文字（"HH:mm:ss"）にする。ロープレ時刻を設定していれば、そのときのロープレ時刻
    /// （今のロープレ時刻から、進む速さで前後にずらす）。なければ日本時間（この PC の時刻）。
    /// </summary>
    public string TextAt(DateTime utc)
    {
        double speed;
        TimeSpan? now;
        lock (_lock) { now = NowCore(); speed = _speed; }
        if (now is not { } n) return utc.ToLocalTime().ToString("HH:mm:ss");
        var ticks = (n + TimeSpan.FromTicks((long)((utc - UtcNow).Ticks * speed))).Ticks % TimeSpan.TicksPerDay;
        if (ticks < 0) ticks += TimeSpan.TicksPerDay;
        return TimeSpan.FromTicks(ticks).ToString(@"hh\:mm\:ss");
    }

    /// <summary>
    /// 実際の時刻（UTC）を、ロープレ時刻の進みで数えた位置（ticks。0時で回らず、時刻を設定し直しても続く）にする。
    /// 先の時刻をこの形で持っておくと、途中で時計を止める・速さを変えても、<see cref="AtPosition"/> が同じロープレ時刻になる UTC を返す
    /// </summary>
    public long PositionOf(DateTime utc)
    {
        lock (_lock)
        {
            var now = UtcNow;
            return ElapsedCore(now) + (long)((utc - now).Ticks * AheadSpeed);
        }
    }

    /// <summary><see cref="PositionOf"/> の位置に来る実際の時刻（UTC）。止めている間は、今から再開したとして数える。</summary>
    public DateTime AtPosition(long position)
    {
        lock (_lock)
        {
            var now = UtcNow;
            return now.AddTicks((long)((position - ElapsedCore(now)) / AheadSpeed));
        }
    }

    // ロープレ時刻がなければ、実際の時刻のまま数える
    private double AheadSpeed => _base == null ? 1 : _speed;

    private long ElapsedCore(DateTime utc) =>
        _base != null && !_running ? _elapsed : _elapsed + (long)((utc - _setUtc).Ticks * AheadSpeed);

    /// <summary>_lock の中で: 速さ・進む止めるを変える前に、ここまで進んだ分を確定する。</summary>
    private void Rebase()
    {
        var utc = UtcNow;
        _elapsed = ElapsedCore(utc);
        _base = NowCore(utc);
        _setUtc = utc;
    }

    private TimeSpan? NowCore() => NowCore(UtcNow);

    private TimeSpan? NowCore(DateTime utc)
    {
        if (_base is not { } b) return null;
        var t = _running ? b + TimeSpan.FromTicks((long)((utc - _setUtc).Ticks * _speed)) : b;
        var ticks = t.Ticks % TimeSpan.TicksPerDay;
        if (ticks < 0) ticks += TimeSpan.TicksPerDay;
        return TimeSpan.FromTicks(ticks);
    }
}
