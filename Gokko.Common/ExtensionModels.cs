using System.Text.Json.Serialization;

namespace Gokko.Common;

/// <summary>
/// 内線電話の取り決め（列車無線とは別の回線）。駅（信号制御盤）・司令員・運転士（停車中だけ）・車掌がかけ合う。
/// 音声の形式は列車無線と同じ（<see cref="TrainRadioFormat"/>。Opus 16kHz・40ms）。パケットも <see cref="TrainRadioPacket"/> を使い、
/// SessionId に内線の通話の番号を入れる。
/// </summary>
public static class ExtensionProtocol
{
    // ---- PC のクライアント → サーバー（/hub） ----

    /// <summary>番号にかける。引数 string（内線番号）、戻り値 <see cref="ExtensionResult"/>。</summary>
    public const string Dial = "ExtDial";

    /// <summary>着信に出る。引数 long（通話の番号）、戻り値 <see cref="ExtensionResult"/>。</summary>
    public const string Answer = "ExtAnswer";

    /// <summary>切る（呼出中なら取り消す）。引数 long（通話の番号）、戻り値 <see cref="ExtensionResult"/>。</summary>
    public const string Hangup = "ExtHangup";

    /// <summary>保留にする・戻す。引数 long（通話の番号）・bool（保留にするか）、戻り値 <see cref="ExtensionResult"/>。</summary>
    public const string Hold = "ExtHold";

    /// <summary>転送する（相手を、別の番号へ回す。自分は抜ける）。引数 long（通話の番号）・string（内線番号）、戻り値 <see cref="ExtensionResult"/>。</summary>
    public const string Transfer = "ExtTransfer";

    /// <summary>司令員: 全駅を一斉に呼び出す。戻り値 <see cref="ExtensionResult"/>。</summary>
    public const string Page = "ExtPage";

    /// <summary>同じ場所のほかの番号への着信を取る（代理応答）。引数 long（通話の番号）、戻り値 <see cref="ExtensionResult"/>。</summary>
    public const string Pickup = "ExtPickup";

    /// <summary>同じ場所の電話機を一斉に呼び出す。呼び出し中・通話中なら参加する。戻り値 <see cref="ExtensionResult"/>。</summary>
    public const string Intercom = "ExtIntercom";

    /// <summary>駅係員: 駅の携帯電話を持ち出す。引数 string（番号）・string（場所）・string（電話機）、戻り値 <see cref="ExtensionResult"/>。</summary>
    public const string TakeMobile = "ExtTakeMobile";

    /// <summary>開いている電話機を閉じる（携帯電話は返却する）。戻り値 <see cref="ExtensionResult"/>。ブラウザ（/extension）も同じ名前。</summary>
    public const string Return = "ExtReturn";

    /// <summary>音声 40ms 分を送る（応答を待たない）。引数 <see cref="TrainRadioPacket"/>（SessionId は内線の通話の番号）。</summary>
    public const string SendAudio = "ExtSendAudio";

    // ---- サーバー → クライアント ----

    /// <summary>内線の状態。引数 <see cref="ExtensionState"/>。変わった瞬間と、1秒ごと。</summary>
    public const string ReceiveState = "ReceiveExtensionState";

    /// <summary>内線の音声。引数 <see cref="TrainRadioPacket"/>。</summary>
    public const string ReceiveAudio = "ReceiveExtensionAudio";

    // ---- ブラウザ（/extension。信号制御盤の電話機・スマホの携帯電話） ----

    public const string HubPath = "/extension";

    /// <summary>
    /// ブラウザ → サーバー: 参加する。引数 string（ログインの合い札）・string（"station"・"phone"・"handset"）・string（station は駅ID、phone は 番号・場所・電話機 を改行で区切ったもの）、
    /// 戻り値 <see cref="ExtensionResult"/>。
    /// station: その駅の信号扱所の電話機になる（盤の電話）。phone: 番号帳のその番号の電話機になる（司令は除く）。handset: 同じ社員番号で PC から参加している本人の受話器になる。
    /// ほかの操作は PC と同じ名前のメソッド。
    /// </summary>
    public const string Join = "ExtJoin";
}

/// <summary>内線の操作の結果。</summary>
public sealed class ExtensionResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>電話帳の1件（司令・駅・運転士・車掌）。</summary>
public sealed class ExtensionEntry
{
    /// <summary>内線番号（運転士・車掌なら社員番号）。</summary>
    public string Number { get; set; } = "";

    /// <summary>「司令」「津崎駅」「1040A 運転士」など。</summary>
    public string Label { get; set; } = "";

    /// <summary>"dispatcher"・"station"・"driver"・"conductor"。</summary>
    public string Kind { get; set; } = "";

    /// <summary>出られる人がいるか（いなければかけられない）。</summary>
    public bool Present { get; set; }

    /// <summary>駅の携帯電話のときだけ、番号帳の「場所」（電話帳はこの場所に分ける）。ほかは null（<see cref="Label"/> から分ける）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Place { get; set; }

    public override string ToString() => $"{Number}  {Label}";
}

/// <summary>通話に出ている人（音声の宛先を見分ける）。</summary>
public sealed class ExtensionParty
{
    /// <summary>接続 ID（画面には出さない）。</summary>
    public string Id { get; set; } = "";

    /// <summary>「津崎駅」「司令」「1040A 運転士」など。</summary>
    public string Label { get; set; } = "";

    /// <summary>保留にしている。</summary>
    public bool Held { get; set; }
}

/// <summary>自分が関わる内線の通話1件。</summary>
public sealed class ExtensionCall
{
    public long Id { get; set; }

    /// <summary>
    /// 自分から見た状態。"incoming"（着信中。自分の回線が鳴っている）・"outgoing"（呼出中。相手が出るのを待っている）・
    /// "talking"（通話中）・"held"（自分が保留にしている）。
    /// </summary>
    public string Status { get; set; } = "";

    /// <summary>一斉呼出（司令から全駅へ）。</summary>
    public bool IsPage { get; set; }

    /// <summary>内線（同じ場所の一斉呼び出し）。保留・転送はできない。</summary>
    public bool IsIntercom { get; set; }

    /// <summary>相手の名前（「津崎駅」「司令」「全駅 一斉」など）。</summary>
    public string Peer { get; set; } = "";

    /// <summary>相手の内線番号（わかるときだけ）。</summary>
    public string PeerNumber { get; set; } = "";

    /// <summary>相手が保留にしている（保留音を流す）。</summary>
    public bool PeerHeld { get; set; }

    /// <summary>転送されてきた（「○○から転送」）。なければ空。</summary>
    public string TransferredBy { get; set; } = "";

    /// <summary>通話に出ている人（自分も含む）。</summary>
    public List<ExtensionParty> Parties { get; set; } = new();

    /// <summary>この状態になってからの秒数（通話時間の表示）。</summary>
    public int Seconds { get; set; }
}

/// <summary>同じ場所のほかの番号への着信（呼び出し音は鳴らさず、表示だけする）。</summary>
public sealed class ExtensionNearby
{
    public long CallId { get; set; }

    /// <summary>鳴っている番号と、その電話機の名前（「西改札」など。場所は同じなので付けない）。</summary>
    public string Number { get; set; } = "";
    public string Label { get; set; } = "";

    /// <summary>かけてきた相手。</summary>
    public string Peer { get; set; } = "";
    public string PeerNumber { get; set; } = "";

    public int Seconds { get; set; }
}

/// <summary>同じ場所で始まっている内線（自分が参加していないもの）。</summary>
public sealed class ExtensionIntercom
{
    public long CallId { get; set; }

    /// <summary>呼び出した電話機の名前（「信号扱所」など）。</summary>
    public string Caller { get; set; } = "";

    /// <summary>声を流してよい相手の接続 ID。</summary>
    public List<string> Speakers { get; set; } = new();

    /// <summary>いま、この電話機のスピーカーに声が流れてくる（だれも参加しておらず、自分が通話中でない）。</summary>
    public bool Hear { get; set; }

    /// <summary>参加した人がいる（会話になっている）。</summary>
    public bool Answered { get; set; }

    /// <summary>出ている人数（呼び出した人も含む）。</summary>
    public int Count { get; set; }
}

/// <summary>固定電話のショートカット1件。出られる人がいるかは <see cref="ExtensionState.Directory"/> の同じ番号を見る。</summary>
public sealed class ExtensionShortcut
{
    public string Number { get; set; } = "";
    public string Label { get; set; } = "";

    /// <summary>"dispatcher"・"station"。</summary>
    public string Kind { get; set; } = "";
}

/// <summary>内線の状態（その電話機から見たもの）。</summary>
public sealed class ExtensionState
{
    public long Revision { get; set; }

    /// <summary>自分の接続 ID（届いた音声が自分のものか見分ける）。スマホの受話器なら、結んでいる PC の接続 ID。</summary>
    public string SelfId { get; set; } = "";

    /// <summary>自分の回線の名前（「司令」「津崎駅」「1040A 運転士」）。</summary>
    public string Label { get; set; } = "";

    /// <summary>自分の内線番号（運転士・車掌なら社員番号）。</summary>
    public string Number { get; set; } = "";

    /// <summary>"dispatcher"・"station"・"driver"・"conductor"。使えないときは空。</summary>
    public string Kind { get; set; } = "";

    /// <summary>かけたり出たりできるか。false のときは <see cref="Reason"/> にわけ（「走行中は使えません」など）。</summary>
    public bool CanUse { get; set; }

    public string Reason { get; set; } = "";

    /// <summary>スマホを受話器にしている（このあいだ PC のマイクは使わない。音声はスマホへ届く）。</summary>
    public bool HandsetLinked { get; set; }

    /// <summary>自分が関わる通話（着信・呼出・通話・保留）。</summary>
    public List<ExtensionCall> Calls { get; set; } = new();

    /// <summary>電話帳（番号帳で電話帳に出すと決めた電話機。ワンタッチのボタンは初めの32件）。</summary>
    public List<ExtensionEntry> Directory { get; set; } = new();

    /// <summary>乗務員の一覧（いま参加している運転士・車掌。番号は社員番号。列番の順）。ワンタッチには載せない。</summary>
    public List<ExtensionEntry> Crew { get; set; } = new();

    /// <summary>電話機のある場所（番号帳の「場所」。乗務員の携帯電話は空）。</summary>
    public string Place { get; set; } = "";

    /// <summary>内線（同じ場所の一斉呼び出し）を使える電話機か。</summary>
    public bool CanIntercom { get; set; }

    /// <summary>同じ場所のほかの番号への着信（古い順）。</summary>
    public List<ExtensionNearby> Nearby { get; set; } = new();

    /// <summary>同じ場所で始まっている内線。なければ・自分が参加していれば null。</summary>
    public ExtensionIntercom? Intercom { get; set; }

    /// <summary>固定電話のショートカット（電話機の番号で決まる。最大23件）。</summary>
    public List<ExtensionShortcut> Shortcuts { get; set; } = new();
}
