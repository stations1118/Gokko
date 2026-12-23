namespace Gokko.Client;

/// <summary>
/// 車両モニターに出す、ドアが開いている側。ゲームから読めるのは車両ごとの開・閉だけで左右はないので、次の順に決める。
/// ・このクライアントと車掌が扱った閉・開（DoorOpnLeft など）
/// ・扱っていないのに開いている（シナリオの初めなど）ときは、ホームのある側（自動車掌が開ける側と同じ判定）
/// どちらも分からなければ、両方とも false。
/// </summary>
public sealed class OpenDoorSides
{
    /// <summary>［開］を送ってから、ゲームのドアが動き出すまで待つ時間。そのあいだは「全部閉」を読んでも、開けた側を忘れない。</summary>
    public const int OpenSettleMs = 3000;

    private bool _leftClosing, _rightClosing;
    private long? _openedMs;

    public bool Left { get; private set; }
    public bool Right { get; private set; }

    /// <summary>閉・開を扱った（自分・車掌のどちらでも）。</summary>
    public void Note(string action, long now)
    {
        switch (action)
        {
            case "DoorOpnLeft":
                (Left, _leftClosing) = (true, false);
                if (_rightClosing) Right = _rightClosing = false;
                _openedMs = now;
                break;
            case "DoorOpnRight":
                (Right, _rightClosing) = (true, false);
                if (_leftClosing) Left = _leftClosing = false;
                _openedMs = now;
                break;
            // 片側だけ開いているときは、閉まりきる（全部閉になる）まで開のまま
            case "DoorClsLeft":
                if (Right && !_rightClosing) Left = false;
                else _leftClosing = Left;
                _openedMs = null;
                break;
            case "DoorClsRight":
                if (Left && !_leftClosing) Right = false;
                else _rightClosing = Right;
                _openedMs = null;
                break;
        }
    }

    /// <summary>ゲームの値を読むたびに呼ぶ。platform はホームのある側（"Left"・"Right"。分からなければそれ以外）。</summary>
    public void Update(bool allClose, string? platform, long now)
    {
        if (allClose)
        {
            if (_openedMs is not { } at || now - at >= OpenSettleMs) Clear();
            return;
        }

        _openedMs = null; // 動き出した
        if (!Left && !Right) (Left, Right) = (platform == "Left", platform == "Right");
    }

    /// <summary>
    /// 運転台の車掌スイッチに出す側（ドアが開いているとき）。分からなければ fallback（"Left"・"Right"）の側、それもなければ両側。
    /// fallback にシナリオの開く側を渡すのは、シナリオと同じ番線に入ったと確かめたときだけにする（違う番線では反対側になる）。
    /// </summary>
    public (bool Left, bool Right) Shown(string fallback) =>
        Left || Right ? (Left, Right) : fallback is "Left" or "Right" ? (fallback == "Left", fallback == "Right") : (true, true);

    public void Clear()
    {
        Left = Right = _leftClosing = _rightClosing = false;
        _openedMs = null;
    }
}
