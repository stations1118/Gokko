namespace Gokko.Common;

/// <summary>
/// スマホの車掌盤（conductor.html。ブラウザの SignalR・JSON）の接続口（/conductor-phone）。
/// ログインの合い札で参加し、同じ社員番号で PC のクライアントから車掌として乗っている人の操作盤のリモコンになる。
/// サーバーは中継だけ（計算・保存はしない）: スマホの押した・離したを PC へ、PC の操作盤の状態をスマホへ渡す。
/// </summary>
public static class ConductorPhoneProtocol
{
    public const string HubPath = "/conductor-phone";

    // ---- スマホ → サーバー ----

    /// <summary>参加する。引数はログインの合い札、戻り値 <see cref="PhoneJoinResult"/>。</summary>
    public const string Join = "Join";

    /// <summary>押した・離した。引数 <see cref="PhoneInput"/>、戻り値 bool（PC に届けられたか）。</summary>
    public const string Press = "Press";

    /// <summary>往復の時間を測る（何もせずに返す）。</summary>
    public const string Ping = "Ping";

    // ---- サーバー → スマホ ----

    /// <summary>PC の操作盤の状態。引数 <see cref="ConductorPanelState"/>。</summary>
    public const string ReceiveState = "ReceiveState";

    /// <summary>同じ社員番号のほかのスマホが参加したので、このスマホは外した。引数なし。</summary>
    public const string ReceiveReplaced = "ReceiveReplaced";
}

/// <summary>
/// スマホの車掌盤で押した・離した。Name は操作盤のキーの割り当てと同じ名前（<see cref="Names"/>）。
/// 押している間だけのもの（再開閉・乗降促進・ブザー）は、押している間 0.3 秒ごとに Down=true を送り直す
/// （届かなくなったら PC が離したことにする。スマホとの通信が切れても鳴り続けないように）。
/// </summary>
public sealed class PhoneInput
{
    /// <summary>押してよい名前。鍵・開・閉・非常・NFB は押したとき（Down=true）だけ効く。</summary>
    public static readonly IReadOnlySet<string> Names = new HashSet<string>
    {
        "LeftKey", "LeftOpen", "LeftClose", "LeftReOpen", "RightKey", "RightOpen", "RightClose", "RightReOpen",
        "ToggleEB", "Joukou", "Buzzer", "door34sw", "doorCutSw",
        // 運転士の画面（ツーマンの運転士。運転台の車掌スイッチと同じに、自分のゲームと車掌・添乗のゲームのドアを扱う）
        "DoorOpnLeft", "DoorClsLeft", "DoorOpnRight", "DoorClsRight",
        // 運転士の画面: 自動ツーマンの入・切（押すたびに入れ替える）
        "AutoTwoman"
    };

    /// <summary>運転士の画面のドアの名前（ゲームのボタン名のまま）。</summary>
    public static readonly IReadOnlySet<string> DriverDoors = new HashSet<string> { "DoorOpnLeft", "DoorClsLeft", "DoorOpnRight", "DoorClsRight" };

    /// <summary>押している間だけのもの。</summary>
    public static readonly IReadOnlySet<string> Momentary = new HashSet<string> { "LeftReOpen", "RightReOpen", "Joukou", "Buzzer" };

    public string Name { get; set; } = "";
    public bool Down { get; set; }
}

/// <summary>
/// PC の車掌用操作盤の状態と、スマホに出す値（PC のクライアントが計算したもの）。スマホは並べるだけ。
/// 停目までの残りは、車掌モードの自動運転と同じ計算（StopDistance。入る番線を軌道回路・場内信号機で見分け、信号機から確定）。
/// ゲームの「次の駅までの距離」「開く側」はシナリオの番線の値で、番線変更でずれるので使わない。
/// </summary>
public sealed class ConductorPanelState
{
    /// <summary>車両ごとのドアが開いているか（ゲームの CarState.DoorClose の逆。前の車両から。左右・3/4・締切は来ない）。</summary>
    public bool[] CarOpen { get; set; } = [];

    /// <summary>PC で乗っている役（"Conductor" は車掌の画面、"Driver" は運転士の画面を出す）。</summary>
    public string Role { get; set; } = "Conductor";

    /// <summary>列番（乗務に入っていなければ ""）。</summary>
    public string Train { get; set; } = "";

    /// <summary>操作盤の上の行（運転士・中継の状態）と、それが良い状態か。</summary>
    public string Link { get; set; } = "";
    public bool LinkOk { get; set; }

    /// <summary>操作盤の下の行（最後に扱ったもの・扱えなかった理由）。</summary>
    public string Message { get; set; } = "";

    public bool Emergency { get; set; }
    public bool LeftKey { get; set; }
    public bool RightKey { get; set; }
    public bool LeftOpen { get; set; }
    public bool RightOpen { get; set; }

    /// <summary>走行中で、開がロックされている。</summary>
    public bool OpenLocked { get; set; }

    public bool ReOpen { get; set; }
    public bool Joukou { get; set; }
    public bool Buzzer { get; set; }

    /// <summary>NFB（3/4閉・羽衣橋）が入か。</summary>
    public bool Door34 { get; set; }
    public bool DoorCut { get; set; }

    /// <summary>自動運転（車掌モード）が入っているか。</summary>
    public bool Auto { get; set; }

    /// <summary>運転士: 自動ツーマン（車掌がいない列車で、クライアントがドアを扱う）が入っているか。</summary>
    public bool AutoTwoman { get; set; }

    /// <summary>運転士: 自動車掌の今の様子（「乗降中（あと 12 秒）」「車掌が乗っているので休んでいます」など）。</summary>
    public string AutoTwomanNote { get; set; } = "";

    /// <summary>ゲームの運転画面にいるか。</summary>
    public bool InGame { get; set; }

    /// <summary>自分のゲームで全部のドアが閉まっているか（分からなければ null）。</summary>
    public bool? AllClose { get; set; }

    public float Speed { get; set; }

    /// <summary>次に止まる駅（ダイヤの駅名）と、実際に入る番線（番線のない駅は ""）。止まる駅がなければ ""。</summary>
    public string StopStation { get; set; } = "";
    public string StopTrack { get; set; } = "";

    /// <summary>両数の停目までの残り（m。行き過ぎていれば負）。止まる駅がなければ null。</summary>
    public double? StopRemaining { get; set; }

    /// <summary>0m の停目までの残り（m）。分からなければ null。</summary>
    public double? ZeroRemaining { get; set; }

    /// <summary>止まる両数の停目が、0m の停目から何 m 手前か。</summary>
    public double StopOffset { get; set; }

    /// <summary>残りが信号機から確定したものか（false は、ゲームの距離から出した「おおよそ」）。</summary>
    public bool StopConfirmed { get; set; }

    /// <summary>両数。</summary>
    public int Cars { get; set; }

    /// <summary>
    /// 今の駅で開く側（"Left" / "Right"。分からなければ ""）。駅×番線×上下の開く側の表から引く（自動ツーマンモードと共用。表ができるまでは ""）。
    /// </summary>
    public string OpenSide { get; set; } = "";

    /// <summary>運転士がいるか（中継の顔ぶれ）と、運転士の操作が最後に届いてからの時間（ms。まだなら -1）。</summary>
    public bool HasDriver { get; set; }
    public long DriverAgeMs { get; set; } = -1;

    /// <summary>PC と中継の往復の時間（ms。分からなければ -1）。</summary>
    public int RttMs { get; set; } = -1;
}
