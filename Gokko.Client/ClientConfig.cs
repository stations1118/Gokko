using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 画面で入力した値。%APPDATA%\GokkoClient\client.json に保存し、次回の起動時に読み込む。
/// 合言葉もそのまま保存される（運転会の合言葉程度のものを想定）。
/// 乗務員のパスワードとログインの合い札は、記憶するときだけ DPAPI で暗号化して保存する（CrewPasswordProtected・CrewTokenProtected）。
/// クライアントの exe を入れ替えても、この場所は消えない。
/// </summary>
public sealed class ClientConfig
{
    /// <summary>乗車率の入力単位。75 が 75% なら false、0.75 が 75% の環境では true。</summary>
    public bool OccupancyRateIsRatio { get; set; }

    public string Password { get; set; } = "";
    public string TrainNumber { get; set; } = "";

    /// <summary>最後にログインした社員番号（次のログインで最初から入れておく）。</summary>
    public string CrewId { get; set; } = "";

    /// <summary>ログインを記憶するか（ログイン画面のチェック。合い札と、移行のあいだはパスワードも）。</summary>
    public bool RememberPassword { get; set; } = true;

    /// <summary>
    /// 記憶したパスワード（DPAPI の CurrentUser で暗号化して Base64 にしたもの。平文では置かない）。
    /// 同じ PC の同じ Windows ユーザーでしか戻せない。空なら記憶していない。
    /// </summary>
    public string CrewPasswordProtected { get; set; } = "";

    /// <summary>
    /// 記憶したログインの合い札（Discord でログインしたときなど。パスワードと同じく DPAPI で暗号化）。
    /// 次の起動で「ID:… で続ける」に使う。空なら記憶していない。
    /// </summary>
    public string CrewTokenProtected { get; set; } = "";

    private static readonly byte[] PasswordEntropy = Encoding.UTF8.GetBytes("Gokko.Client.CrewPassword");
    private static readonly byte[] TokenEntropy = Encoding.UTF8.GetBytes("Gokko.Client.CrewToken");

    /// <summary>記憶したパスワードを戻す。記憶していない・戻せない（別の Windows ユーザーなど）ときは空。</summary>
    public string LoadCrewPassword() => Unprotect(CrewPasswordProtected, PasswordEntropy);

    /// <summary>パスワードを暗号化して記憶する（空なら消す）。保存（Save）は呼ぶ側で行う。</summary>
    public void StoreCrewPassword(string password) => CrewPasswordProtected = Protect(password, PasswordEntropy);

    /// <summary>記憶した合い札を戻す（なければ空）。</summary>
    public string LoadCrewToken() => Unprotect(CrewTokenProtected, TokenEntropy);

    /// <summary>合い札を暗号化して記憶する（空なら消す）。保存（Save）は呼ぶ側で行う。</summary>
    public void StoreCrewToken(string token) => CrewTokenProtected = Protect(token, TokenEntropy);

    private static string Unprotect(string stored, byte[] entropy)
    {
        if (stored.Length == 0) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), entropy, DataProtectionScope.CurrentUser));
        }
        catch
        {
            return "";
        }
    }

    private static string Protect(string value, byte[] entropy)
    {
        if (string.IsNullOrEmpty(value)) return "";
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), entropy, DataProtectionScope.CurrentUser));
        }
        catch
        {
            return ""; // 暗号化できなければ記憶しない（平文では置かない）
        }
    }

    /// <summary>接続のモード。まだ選んでいなければ null（初めて接続するときに選ぶ）。</summary>
    public ShareMode? Mode { get; set; }

    /// <summary>乗務の役割（運転士・車掌）。車掌は在線共有のモードだけ。</summary>
    public CrewRole Role { get; set; }

    /// <summary>添乗: 乗客として乗る（放送だけが聞こえる。インターホン・列車無線・内線電話は聞こえない）。</summary>
    public bool Passenger { get; set; }

    /// <summary>駅係員: 前に立ったホームの ID（次に参加したとき、同じホームに立つ）。</summary>
    public string StationPlatform { get; set; } = "";

    /// <summary>駅係員のキー（"Talk"・"Up"・"Down"・"Channel"・"Emergency" → キーかコントローラーのボタン）。</summary>
    public Dictionary<string, string> StationKeys { get; set; } = new();

    /// <summary>駅係員の画面を、いつも最前面に出すか。</summary>
    public bool StationTopMost { get; set; }

    /// <summary>駅係員: 非常停止ボタンとトランシーバーのウィンドウの、最前面・開いていたか・位置（"x,y"）・拡大率（1.0 = 100%。0.5〜2.0）。</summary>
    public bool StationEmergencyTopMost { get; set; }
    public bool StationEmergencyOpen { get; set; } = true;
    public string StationEmergencyLocation { get; set; } = "";
    public double StationEmergencyZoom { get; set; } = 1.0;
    public bool StationRadioTopMost { get; set; }
    public bool StationRadioOpen { get; set; } = true;
    public string StationRadioLocation { get; set; } = "";
    public double StationRadioZoom { get; set; } = 1.0;

    /// <summary>放送装置のポップの位置と大きさ（"x,y,幅,高さ"）。空なら画面の右下に出す。</summary>
    public string OnboardPopupBounds { get; set; } = "";

    /// <summary>放送装置のポップを、列車に乗ったときに自動で出すか（閉じるボタンで隠したら false）。</summary>
    public bool OnboardPopupOpen { get; set; } = true;

    /// <summary>放送装置のキー（"Inside"・"Outside"・"Intercom"・"HandoverMute" → キーかコントローラーのボタン。"N|Joy0:5" のように両方も可）。押すたびに入・切。</summary>
    public Dictionary<string, string> OnboardKeys { get; set; } = new();

    /// <summary>クライアント本体の画面の拡大率（1.0 = 100%。0.3〜2.0）。ゲームの画面にかぶせて使うときに縮める。</summary>
    public double MainZoom { get; set; } = 1.0;

    /// <summary>乗務タブレットの窓の位置と大きさ（"x,y,幅,高さ"）。空なら画面の右に出す。</summary>
    public string TabletBounds { get; set; } = "";

    /// <summary>乗務タブレットの窓を、いつも最前面に出すか。</summary>
    public bool TabletTopMost { get; set; } = true;

    /// <summary>乗務タブレットの窓の拡大率（1.0 = 100%）。</summary>
    public double TabletZoom { get; set; } = 1.0;

    /// <summary>乗務タブレットの2枚目の窓の位置と大きさ（"x,y,幅,高さ"）。空なら画面の左に出す。1枚目は TabletBounds・TabletTopMost・TabletZoom（前の設定をそのまま引き継ぐ）。</summary>
    public string Tablet2Bounds { get; set; } = "";

    /// <summary>乗務タブレットの2枚目の窓を、いつも最前面に出すか。</summary>
    public bool Tablet2TopMost { get; set; } = true;

    /// <summary>乗務タブレットの2枚目の窓の拡大率（1.0 = 100%）。</summary>
    public double Tablet2Zoom { get; set; } = 1.0;

    /// <summary>乗務タブレットの1枚目の窓で、最後に開いていたページ（合い札は含めない）。空なら乗務タブレットの最初の画面。</summary>
    public string TabletLastUrl { get; set; } = "";

    /// <summary>乗務タブレットの2枚目の窓で、最後に開いていたページ。</summary>
    public string Tablet2LastUrl { get; set; } = "";

    /// <summary>画面設定: 運転士で、5km/h を下回ったらドア操作の画面へ、上回ったら運転士の画面へ自動で切り替えるか。</summary>
    public bool AutoDoorSwitch { get; set; }

    /// <summary>画面設定: クライアント本体のウィンドウを、いつも最前面に出すか。</summary>
    public bool MainTopMost { get; set; }

    /// <summary>車両モニターに登録した端末の期限（UTC）と、登録した社員番号。期限内なら、起動後に端末接続をつなぎ直す。</summary>
    public DateTime MonitorDevicesUntil { get; set; }

    public string MonitorDevicesCrew { get; set; } = "";

    /// <summary>画面設定: 運転士の画面を、新しいモニター（monitor.html）で表示するか（試作）。</summary>
    public bool NewMonitor { get; set; } = true;

    /// <summary>見本の画像を作るときなど、保存しない設定（Save を何もしない）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Ephemeral { get; set; }

    // 乗務タブレットの窓を、枚（0・1）ごとに扱う
    public string TabletBoundsOf(int slot) => slot == 0 ? TabletBounds : Tablet2Bounds;
    public bool TabletTopMostOf(int slot) => slot == 0 ? TabletTopMost : Tablet2TopMost;
    public double TabletZoomOf(int slot) => slot == 0 ? TabletZoom : Tablet2Zoom;
    public string TabletLastUrlOf(int slot) => slot == 0 ? TabletLastUrl : Tablet2LastUrl;

    public void SetTabletBounds(int slot, string v) { if (slot == 0) TabletBounds = v; else Tablet2Bounds = v; }
    public void SetTabletTopMost(int slot, bool v) { if (slot == 0) TabletTopMost = v; else Tablet2TopMost = v; }
    public void SetTabletZoom(int slot, double v) { if (slot == 0) TabletZoom = v; else Tablet2Zoom = v; }
    public void SetTabletLastUrl(int slot, string v) { if (slot == 0) TabletLastUrl = v; else Tablet2LastUrl = v; }

    /// <summary>ロープレ時計の窓の位置と大きさ（"x,y,幅,高さ"）。空なら画面の右上に出す。</summary>
    public string ClockBounds { get; set; } = "";

    /// <summary>ロープレ時計の窓を、いつも最前面に出すか。</summary>
    public bool ClockTopMost { get; set; } = true;

    /// <summary>ロープレ時計の窓を開いていたか（次の起動でも開く）。</summary>
    public bool ClockOpen { get; set; }

    /// <summary>車掌用操作盤の位置と大きさ（"x,y,幅,高さ"）。空なら画面の右上に出す。</summary>
    public string ConductorPanelBounds { get; set; } = "";

    /// <summary>運転士: ゲームでブザーに使っているキー・ボタン（"N"、"Joy0:5"、両方なら "N|Joy0:5"）。押している間、車掌のゲームでもブザーを鳴らす。</summary>
    public string DriverBuzzerKey { get; set; } = "N";

    /// <summary>運転士: 自動ツーマン（車掌がいない列車で、クライアントがドアを扱う）を入れておくか。</summary>
    public bool AutoTwoman { get; set; }

    /// <summary>自動車掌のブザー（"Long" －・"ShortLong" ・－・"ShortShort" ・・・"None" 鳴らさない）。発車合図と停車予告で別に選ぶ。</summary>
    public string AutoConductorDepartBuzzer { get; set; } = "Long";
    public string AutoConductorStopBuzzer { get; set; } = "ShortShort";

    /// <summary>乗降促進ボタン動作（ゲームの設定と同じものを選ぶ）。</summary>
    public JoukouSetting Joukou { get; set; } = new();

    /// <summary>運転士: ゲームで使っているキー・コントローラーのボタン（ボタン名 → "N" や "Joy0:5"、両方なら "N|Joy0:5"）。押すと車掌のゲームでも同じボタンを押す。</summary>
    public Dictionary<string, string> DriverKeys { get; set; } = new();

    /// <summary>車掌: 運転士の列車との位置のずれを、ノッチを少し足し引きして縮める（制限速度・ATS は超えない）。</summary>
    public bool CrewCatchUp { get; set; } = true;

    /// <summary>車掌: 寄せ方（"time" タイミング優先: 運転士のノッチに1〜2段足し引きし、同じ時刻に止まる。"distance" 距離優先: 力行の一番強い段から B7 までを使って、ずれを詰める）。</summary>
    public string CrewCatchUpMode { get; set; } = "time";

    /// <summary>車掌用操作盤のキーの割り当て（操作の名前 → Keys の名前）。空なら既定（上の段の数字 2〜0）。</summary>
    public Dictionary<string, string> ConductorKeys { get; set; } = new();

    /// <summary>車掌のキーを、前の既定値（D・E・F など）から今の既定値へ移したか。</summary>
    public bool ConductorKeysMoved { get; set; }

    /// <summary>列車無線の音の設定。</summary>
    public RadioSettings Radio { get; set; } = new();

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), SandboxClient.ConfigFolder, "client.json");

    /// <summary>保存のたびに1つ前の設定を残すファイル（設定が読めなかったとき、こちらから読む）。</summary>
    private static string BackupPath => FilePath + ".bak";

    private static readonly object SaveLock = new();

    /// <summary>
    /// 読み込みで起きたこと（設定が読めず、1つ前の設定か既定値で始めたとき）。起動時にお知らせする。何もなければ空。
    /// </summary>
    public static string LoadMessage { get; private set; } = "";

    public static ClientConfig Load()
    {
        LoadMessage = "";
        if (!File.Exists(FilePath))
        {
            // 置きかえの途中で止まって本体がないときは、1つ前の設定を使う
            if (TryRead(BackupPath, out var fromBackup, out _)) return fromBackup;
            return new ClientConfig();
        }

        if (TryRead(FilePath, out var config, out var error)) return config;

        // 読めなかった: 次の保存で上書きして消えないように、壊れたファイルを別名で残す
        var kept = "";
        try
        {
            kept = $"{FilePath}.broken-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(FilePath, kept, overwrite: true);
        }
        catch
        {
            kept = "";
        }

        var keptText = kept.Length > 0 ? $"\n読めなかったファイルは {kept} に残しました。" : "";
        if (TryRead(BackupPath, out var backup, out _))
        {
            LoadMessage = $"設定ファイルが読めなかったため、1つ前に保存した設定で始めます（{error}）。{keptText}";
            return backup;
        }

        LoadMessage = $"設定ファイルが読めなかったため、既定の設定で始めます（{error}）。社員番号・キーの割り当てなどは設定し直してください。{keptText}";
        return new ClientConfig();
    }

    private static bool TryRead(string path, out ClientConfig config, out string error)
    {
        config = new ClientConfig();
        error = "";
        try
        {
            if (!File.Exists(path)) return false;
            if (JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(path)) is not { } read)
            {
                error = "中身が空";
                return false;
            }

            config = read;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 保存する。一時ファイルに書いてから置きかえる（書いている途中で落ちても、設定ファイルが半端にならない）。
    /// 置きかえる前の設定は .bak に残す。
    /// </summary>
    public void Save()
    {
        if (Ephemeral) return;
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            lock (SaveLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var temp = FilePath + ".tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(json);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(FilePath)) File.Replace(temp, FilePath, BackupPath, ignoreMetadataErrors: true);
                else File.Move(temp, FilePath);
            }
        }
        catch
        {
            // 保存できなくても動作には影響しない（前の設定ファイルはそのまま残る）
        }
    }
}

/// <summary>列車無線の音の設定（音の設定の画面で変える）。</summary>
public sealed class RadioSettings
{
    /// <summary>受話音量（0〜1）: 自分が話者として通話しているときの相手の声。無線機のつまみ。チャイム・呼出音もこの大きさ。</summary>
    public float Volume { get; set; } = 0.8f;

    /// <summary>聞いているだけのときの音量（0〜1）: 自分が当事者でない通話（ほかの人の共通通話・聞いているだけの一斉通告など）の声。</summary>
    public float ListenVolume { get; set; } = 0.8f;

    /// <summary>列車の放送装置: 車内放送・車外放送を聞く音量（0〜2。列車無線の受話音量とは別）。</summary>
    public float BroadcastVolume { get; set; } = 0.8f;

    /// <summary>列車の放送装置: インターホン（連絡）を聞く音量（0〜2）。</summary>
    public float IntercomVolume { get; set; } = 0.8f;

    /// <summary>列車の放送装置: 送る声の音量（0〜2。マイクの感度をかけたあとに、さらにかける。放送・連絡で共通）。</summary>
    public float OnboardSendGain { get; set; } = 1f;

    /// <summary>引き継ぎの会話（駅で交代する相手と、範囲にいる間は自動で入）で、自分の声を送らない（ミュート。相手の声は聞こえる）。</summary>
    public bool HandoverMute { get; set; }

    /// <summary>列車の放送装置: 自分が話した声を、スピーカー越しの音にして自分でも聞く（モニター。音量の確認用）。</summary>
    public bool OnboardMonitor { get; set; }

    /// <summary>駅係員: 自分の放送を、ホームの拡声器の音にして自分でも聞く（モニター）。はじめは入。</summary>
    public bool StationMonitor { get; set; } = true;

    /// <summary>駅係員: トランシーバーの受話音量（0〜2）。</summary>
    public float TransceiverVolume { get; set; } = 1f;

    /// <summary>マイクの感度（ブースト。倍率 0.25〜10）。</summary>
    public float MicGain { get; set; } = 1f;

    /// <summary>自動で音量をそろえる（AGC）。小さい声を持ち上げ、大きすぎる声は抑える。</summary>
    public bool AutoGain { get; set; } = true;

    /// <summary>この大きさより小さい音は送らない（0〜0.3。0 なら切らない）。</summary>
    public float Gate { get; set; } = 0.01f;

    /// <summary>入力デバイス（マイク）の ID。空なら Windows の既定のマイク。</summary>
    public string InputDeviceId { get; set; } = "";

    /// <summary>列車無線の出力デバイス（受話を流すスピーカー）の ID。空なら Windows の既定のスピーカー。</summary>
    public string RadioOutputDeviceId { get; set; } = "";

    /// <summary>放送装置（車内放送・車外放送・インターホン）の出力デバイスの ID。空なら Windows の既定のスピーカー。</summary>
    public string OnboardOutputDeviceId { get; set; } = "";

    /// <summary>放送装置: 車内・車外放送とインターホン（連絡）に混ぜる、2つめの入力デバイスの ID。空なら使わない（録音した放送を仮想デバイスで流すときなど）。</summary>
    public string OnboardSecondInputDeviceId { get; set; } = "";

    /// <summary>放送装置: 2つめの入力の音量（0〜2。感度・自動音量はかけない）。</summary>
    public float OnboardSecondInputGain { get; set; } = 1f;

    /// <summary>聞き専（声を出さず、ボタンと文字で列車無線を使う。ボタンで組んだ文は <see cref="TextVoice"/> の声で流れる）。</summary>
    public bool ListenOnly { get; set; }

    /// <summary>聞き専・文字の列車無線で、ボタンで組んだ文を流す声（運転士の声の名前）。空なら列番で決まる声。</summary>
    public string TextVoice { get; set; } = "";

    /// <summary>エコー除去（Windows の通話用の音声処理を使う）。</summary>
    public bool EchoCancel { get; set; } = true;

    /// <summary>無線風の音にする（受話の音）。</summary>
    public bool RadioEffect { get; set; } = true;

    /// <summary>無線風の強さ（0〜1）。</summary>
    public float EffectStrength { get; set; } = 0.6f;

    /// <summary>内線電話（卓上の電話機）のウィンドウの大きさ（倍率 0.6〜2）。</summary>
    public float ExtPhoneScaleDesk { get; set; } = 1f;

    /// <summary>内線電話（携帯）のウィンドウの大きさ（倍率 0.6〜2）。</summary>
    public float ExtPhoneScaleKeitai { get; set; } = 1f;

    /// <summary>内線電話の着信音色（0〜2）。</summary>
    public int ExtPhoneRingTone { get; set; }

    /// <summary>内線電話の着信ランプを点ける。</summary>
    public bool ExtPhoneRingLamp { get; set; } = true;

    /// <summary>内線電話（固定電話）の液晶の明るさ（-2〜2）。</summary>
    public int ExtPhoneBrightness { get; set; }

    /// <summary>内線電話の着信音量（0〜2。受話音量とは別）。</summary>
    public float ExtPhoneRingVolume { get; set; } = 1f;

    /// <summary>人ごとの音量（社員番号 → 倍率 0〜2）。</summary>
    public Dictionary<string, float> SpeakerVolumes { get; set; } = new();

    /// <summary>人ごとの音量の画面に出す名前（社員番号 → ユーザー名）。</summary>
    public Dictionary<string, string> SpeakerNames { get; set; } = new();

    /// <summary>最後に聞いたときの列番と役割（社員番号 → 「1040列車（運転士）」など）。</summary>
    public Dictionary<string, string> SpeakerLabels { get; set; } = new();

    /// <summary>無線機の窓を最前面に固定する。</summary>
    public bool TopMost { get; set; }

    /// <summary>無線機の窓の大きさ（もとの大きさに対する倍率。運転士・車掌の無線機と司令機で別々）。</summary>
    public float DriverScale { get; set; } = 1f;
    public float DispatcherScale { get; set; } = 1f;
}
