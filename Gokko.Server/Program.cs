using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Hubs;
using Gokko.Server.Services;
using Microsoft.AspNetCore.SignalR;

// 設定・データ・管理画面は、exe と同じ場所から読む（systemd などで作業フォルダが違っても動くように）
if (SandboxRoster.Run(args) is { } rosterExit) return rosterExit; // サンドボックスへの名簿の写し（サーバーは起動しない）

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

var options = builder.Configuration.GetSection("Gokko").Get<ServerOptions>() ?? new ServerOptions();
var dataDir = Path.IsPathRooted(options.DataDirectory)
    ? options.DataDirectory
    : Path.Combine(AppContext.BaseDirectory, options.DataDirectory);

// データファイルの誤りは、起動時に止めて知らせる
var data = GameData.Load(dataDir);
var rail = RailData.Load(dataDir, data.Line);
if (rail.RoutesWithoutPoints is { Count: > 0 } noPoints)
    Console.Error.WriteLine($"転てつ器の鎖錠が効かない進路があります（信号制御盤の駅データにありません）: {string.Join("・", noPoints.Select(r => $"{r.Interlock} {r.Route}"))}");
// 踏切の特発を戻せる軌道回路（上下別の閉塞で）
var crossingNotes = new List<string>();
data.SetCrossingCircuits(CrossingBlocks.Load(Path.Combine(dataDir, "CrossingBlocks.csv"), data.Line, rail, data, crossingNotes));
// 停止位置目標（何両停目がどこにあるか。Data/StopMarkers.up.csv・StopMarkers.down.csv）
var stopMarkers = StopMarkers.Load(dataDir, rail.BaseDia.Values.SelectMany(d => d.Stops).Select(s => s.Name));

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(options.Random); // 管理画面から書き換える（運転会中だけ有効。再起動で appsettings の値に戻る）
builder.Services.AddSingleton(data);
builder.Services.AddSingleton(rail);
builder.Services.AddSingleton(stopMarkers); // 停止位置目標（将来の車掌単独乗務・自動運転列車の停止位置に使う）
builder.Services.AddSingleton(sp => new DutyRosters(dataDir, rail, sp.GetService<ILogger<DutyRosters>>())); // 行路表（Data/Duties*.csv から勤怠管理で選ぶ。既定は Duties.csv。なければ空）
builder.Services.AddSingleton(sp => new CrewRoster(dataDir, sp.GetService<ILogger<CrewRoster>>()) { PasswordUntil = options.Discord.PasswordUntil }); // 乗務員と行路の割り当て（Data/Crew.db）
builder.Services.AddSingleton<DiscordAuth>(); // 乗務員の Discord ログイン
builder.Services.AddSingleton<PlayerRegistry>();
builder.Services.AddSingleton<ConnectedClients>(); // クライアントでつながっている全員（車掌・司令員なども。切り替えの確認に使う）
builder.Services.AddSingleton<SandboxSwitch>(); // 本番とサンドボックスの切り替えの依頼（admin.html）
builder.Services.AddSingleton<GameClock>();
builder.Services.AddSingleton<ConductorPersonas>(); // 自動ツーマンの車掌の性格（行路ごとに固定・ロープレ時刻の再設定で決め直す）
builder.Services.AddSingleton(sp => new CarAssign(sp.GetRequiredService<GameClock>(), sp.GetRequiredService<RailData>(), dataDir, sp.GetService<ILogger<CarAssign>>())); // 運行番号ごとの車両の割り当て（Data/CarSets.csv・CarRules.csv・CarUnyo.csv・CarCycle.csv など。日をまたいで輪のとおりにつなぐ。記録は Data/CarDays.json）
builder.Services.AddSingleton<IncidentManager>();
builder.Services.AddSingleton<RunTimeModel>();
builder.Services.AddSingleton<SignalCalculator>();
builder.Services.AddSingleton<CentralControl>();
builder.Services.AddSingleton(new NoticeNumbers(dataDir)); // 車両部の通知の号（Data/NoticeNumbers.json）
builder.Services.AddSingleton(sp => new DiaChangeLog(dataDir, sp.GetRequiredService<RailData>(), sp.GetRequiredService<GameClock>(), sp.GetService<ILogger<DiaChangeLog>>())); // 運転整理の記録（通常ダイヤからの変更。Data/DiaChanges.db）
builder.Services.AddSingleton<DiaNoticeDrafts>(); // 通告の下書き（列車ごとに、最後の変更から20秒で出す。1秒ごとの見回り）
builder.Services.AddHostedService(sp => sp.GetRequiredService<DiaNoticeDrafts>());
builder.Services.AddSingleton<DiaNotices>(); // 運転整理の通告（下書きから文面・通告番号を作って DiaChanges.db に残す。起動時と6時間ごとに3か月より古い記録・通告を消す）
builder.Services.AddHostedService(sp => sp.GetRequiredService<DiaNotices>());
builder.Services.AddSingleton<DiaTickets>(); // 運転通告券をタブレットに届ける・受領を残す。自動運転列車あては2秒ごとの見回りで自動の受領（D4。DiaTicketEndpoints.cs）
builder.Services.AddHostedService(sp => sp.GetRequiredService<DiaTickets>());
builder.Services.AddSingleton<TokuhatsuRinji>(); // 特発臨（運転整理のために司令員がその場で立てる臨時列車。メモリだけ）
builder.Services.AddSingleton<EventStops>(); // 催物用臨停設定（司令用管理画面。再起動で消える）
builder.Services.AddSingleton(sp => new TempStopRetime(dataDir, rail, sp.GetRequiredService<CentralControl>(), sp.GetRequiredService<EventStops>(), sp.GetService<ILogger<TempStopRetime>>())); // 浜園の特急の臨時停車の時刻（Data/TempStopRetime.json）
builder.Services.AddSingleton<ConnectionTable>(); // 接続待ちの組（ダイヤの「(接)」から）
builder.Services.AddSingleton<RouteEngine>();
builder.Services.AddSingleton(sp => new SpeedRestrictions(rail, dataDir, sp.GetService<ILogger<SpeedRestrictions>>())); // 速度規制（Data/SpeedRestrictions.json）
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<SpeedRestrictionNotices>(sp, data.Line));
builder.Services.AddHostedService(sp => sp.GetRequiredService<SpeedRestrictionNotices>());
builder.Services.AddSingleton<ProtectionRadio>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<RadioPhones>(); // スマホの列車無線（受話器）
builder.Services.AddSingleton<ConductorPhones>(); // スマホの車掌盤（PC の車掌用操作盤のリモコン。中継だけ）
builder.Services.AddSingleton<MonitorDevices>(); // 車両モニターを端末のブラウザに表示する（登録は保存しない。中継だけ）
builder.Services.AddSingleton<MonitorConnections>();
builder.Services.AddHostedService<MonitorExpiry>();
builder.Services.AddSingleton<RadioMonitors>(); // 列車無線のモニター（受信だけ。radio-monitor.html）
builder.Services.AddSingleton<TrainRadio>();
builder.Services.AddSingleton<DispatcherProtection>();
builder.Services.AddSingleton<RadioPublisher>();
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<RadioRecorder>(sp, dataDir)); // 列車無線の交信の記録（Data/RadioLog。radio-log.html で聞き返す）
builder.Services.AddHostedService(sp => sp.GetRequiredService<RadioRecorder>());
// 列車無線の声（VOICEVOX で作った部品をつないで流す。部品は git に入れず Data/Voice へ別に置く。無ければ声なし）
var voiceDir = options.VoiceDirectory.Length == 0 ? Path.Combine(dataDir, "Voice")
    : Path.IsPathRooted(options.VoiceDirectory) ? options.VoiceDirectory : Path.Combine(AppContext.BaseDirectory, options.VoiceDirectory);
builder.Services.AddSingleton(sp => new Gokko.Server.Services.RadioVoice.VoiceLibrary(voiceDir, sp.GetService<ILogger<Gokko.Server.Services.RadioVoice.VoiceLibrary>>()));
builder.Services.AddSingleton<Gokko.Server.Services.RadioVoice.VoiceComposer>();
builder.Services.AddSingleton<Gokko.Server.Services.RadioVoice.RadioVoice>();
builder.Services.AddSingleton<Gokko.Server.Services.RadioVoice.RadioHeardInbox>(); // 聞き取りの結果の受け口
// PC のクライアントに配る聞き取りのモデル（Kanaria。git に入れず Data/Kanaria へ別に置く。無ければクライアントは Vosk のまま）
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Gokko.Server.Services.RadioVoice.RadioAsrFiles>(sp, Path.Combine(dataDir, "Kanaria")));
builder.Services.AddSingleton<Gokko.Server.Services.RadioVoice.RadioKana>(); // 聞き取りの文を読み（かな）に直す（駅名を読みの近さで拾う）
builder.Services.AddSingleton<Gokko.Server.Services.RadioVoice.AiRadioReports>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gokko.Server.Services.RadioVoice.AiRadioReports>()); // 自動運転列車が特発を声で司令に報告する
builder.Services.AddSingleton<Gokko.Server.Services.RadioVoice.RadioTextService>(); // 文字の列車無線（ボタンで組んだ文・手打ちの文）
builder.Services.AddSingleton<RadioActions>(); // 列車無線の操作の受け口（PC の GameHub・スマホの PhoneHub で共通）
builder.Services.AddSingleton<RadioActions>(); // 列車無線の操作の受け口（PC の GameHub・スマホの PhoneHub で共通）
builder.Services.AddSingleton<CrewRelay>();
builder.Services.AddSingleton<HandoverDesk>(); // 駅での運転士・車掌の交代（交代ボタン）
builder.Services.AddSingleton<OnboardAudio>(); // 列車ごとの放送装置（車内放送・車外放送・インターホン）
// 駅係員が立てるホーム（Data/StationPlatforms.csv。番線の回路を停目の表の駅・番線に読み替える）と、駅係員
builder.Services.AddSingleton(sp => StationPlatforms.Load(dataDir, StopTargets.Build(sp.GetRequiredService<AiTrains>(), stopMarkers, rail)));
builder.Services.AddSingleton<StationStaffs>();
builder.Services.AddSingleton<StationEmergency>(); // 駅の非常停止ボタン
builder.Services.AddSingleton(sp => new StationTransceiver(sp.GetRequiredService<StationStaffs>())); // 駅係員のトランシーバー
builder.Services.AddSingleton<BlockSignals>(); // 信号機の定期解除と、閉塞信号機の強制進行
builder.Services.AddSingleton<OccupancyLog>(); // 在線の記録（logs/occupancy-*.log）
builder.Services.AddSingleton(sp => new AiTrains(dataDir, rail, sp.GetRequiredService<PlayerRegistry>(), sp.GetRequiredService<GameClock>(),
    sp.GetRequiredService<RouteEngine>(), sp.GetRequiredService<CentralControl>(), sp.GetRequiredService<IncidentManager>(),
    sp.GetRequiredService<CrewRoster>(), sp.GetRequiredService<DutyRosters>(), sp.GetRequiredService<CrewRelay>(), sp.GetRequiredService<ProtectionRadio>(),
    sp.GetRequiredService<DispatcherProtection>(), stopMarkers, sp.GetService<ILogger<AiTrains>>())); // にぎやかしの列車（サーバーだけで走る。Data/AiTrains.json）
builder.Services.AddSingleton(sp => new TempTrains(dataDir, rail, sp.GetService<ILogger<TempTrains>>())); // 催物用の臨時列車（Data/TempTrains.json。運転課で作り、司令用管理画面で適用）
builder.Services.AddSingleton<ServerLoad>(); // サーバーの負荷（管理画面・logs/load-*.log）
builder.Services.AddSingleton<RunCurves>(); // ランカーブ（クライアントが駅ごとに送る走り方の記録。logs/runcurve-*.log）
builder.Services.AddSingleton(sp => new BrakeProfiles(dataDir, sp.GetRequiredService<RunCurves>(), sp.GetService<ILogger<BrakeProfiles>>())); // 自動運転の見込み（Data/BrakeProfiles.json。ランカーブから管理用の API で作り直す）
builder.Services.AddSingleton<ResponseCache>(); // 何人もの画面が読みに来る API の答えを、少しのあいだ使い回す（ダイヤグラム）
builder.Services.AddSingleton<StateBroadcaster>();
builder.Services.AddSingleton<RelayPanels>(); // 信号制御盤（relaypanel.html）。盤の状態はサーバーだけが持ち、開いている全員に配る
builder.Services.AddSingleton(sp => new ArrivalBoards(dataDir, sp.GetRequiredService<IWebHostEnvironment>(), rail, sp.GetService<ILogger<ArrivalBoards>>())); // 駅の接近案内（tablet-arrivals.html）で見る回路
builder.Services.AddHostedService(sp => sp.GetRequiredService<StateBroadcaster>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AiTrains>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<ServerLoad>());
builder.Services.AddHostedService<RandomTokuhatsuService>();
builder.Services.AddSingleton(sp => new PrefectureTemps(sp.GetRequiredService<ILogger<PrefectureTemps>>())); // 都道府県の気温（Open-Meteo。使うときだけ取る）
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<CarMonitors>(sp, dataDir)); // 号車ごとの空調の設定と室温（Data/CarMonitor.json。1秒ごとに動いている列車の室温を動かす）
builder.Services.AddHostedService(sp => sp.GetRequiredService<CarMonitors>());
builder.Services.AddHostedService<PhoneRadioTicker>();
builder.Services.AddSingleton(sp => new ExtensionBook(dataDir, ExtensionStations.List(sp.GetRequiredService<RelayPanels>(), rail, data.Line), sp.GetService<ILogger<ExtensionBook>>(), ExtensionStations.Positions(data.Line), ExtensionStations.PlatformCounts(sp.GetRequiredService<StationPlatforms>()))); // 内線の番号帳（Data/PhoneBook.csv。管理画面で読み込む）
builder.Services.AddSingleton<ExtensionExchange>(); // 内線電話（駅・司令・乗務員。列車無線とは別の回線）
builder.Services.AddSingleton<ExtensionPublisher>();
builder.Services.AddHostedService<ExtensionTicker>();
builder.Services.AddSingleton<StationRelease>(); // 司令員がいないときの駅扱いの開放（申請 → 自動の進路を止める → 進路が解けたら許可して通告）
builder.Services.AddHostedService(sp => sp.GetRequiredService<StationRelease>());
builder.Services.AddHostedService<AutoDispatchService>(); // 運転整理の案（決めた間隔で裏で計算する。案を出すだけで、何も動かさない）

builder.Services.AddSignalR(o =>
{
    o.KeepAliveInterval = TimeSpan.FromSeconds(10);
    o.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
    o.MaximumReceiveMessageSize = 64 * 1024;
    o.AddFilter<ConnectedClientsFilter>(); // つながっている人を数える・サンドボックスでは決めたクライアントだけ
    o.AddFilter<HubTiming>(); // ハブの呼び出しごとの時間（サーバーの負荷）
    o.AddFilter<DispatcherActivityHubFilter>(); // 司令員の操作を覚える（30分操作がなければ自動で退勤）
});

var app = builder.Build();
app.Services.GetRequiredService<AiTrains>().StationEmergency = app.Services.GetRequiredService<StationEmergency>(); // 自動運転列車も、駅の非常停止ボタンで止まる
{
    // 駅係員のゲームに、自動運転列車のブレーキと扉を映す（循環する依存になるので、後から入れる）
    var staffs = app.Services.GetRequiredService<StationStaffs>();
    var motionAi = app.Services.GetRequiredService<AiTrains>();
    motionAi.StationStaffPresent = () => staffs.AnyStaff;
    staffs.AiTrains = () => motionAi.MotionTrains;
}
app.Services.GetRequiredService<Gokko.Server.Services.RadioVoice.RadioTextService>(); // 列車無線の状態に文を組むボタンを載せるため、先に作る
{
    // 車両の割り当て: 日をまたいだら、その日の試運転（検査明けの日だけ）を自動運転の列車に伝える。起動したときは記録のその日の試運転
    var carAssign = app.Services.GetRequiredService<CarAssign>();
    var carAi = app.Services.GetRequiredService<AiTrains>();
    carAssign.TrialsDecided += unyos => carAi.SetTrials(unyos);
    carAssign.FerryCanceled += numbers => carAi.RemoveNumbers(numbers);
    app.Services.GetRequiredService<TempTrains>(); // 検査の回送をダイヤに重ねてから、日の変わり目の割り当てをする
    carAi.SetTrials(carAssign.Start());
}

// 古い記録（logs/*-yyyyMMdd.log）を消す。30日より古いもの・全体が 2GB を超えた分（日付の古いものから）
DailyLog.Cleanup(DailyLog.Dir, DateTime.Now.Date);

app.Logger.LogInformation("データ: 踏切 {Crossings}件、区間設定 {Sections}件、理由 {Reasons}件（{Dir}）",
    data.Crossings.Count, data.CrossingZones.Count, data.Reasons.Count, dataDir);
foreach (var n in crossingNotes) app.Logger.LogWarning("{Note}", n);
app.Logger.LogInformation("踏切の閉塞: {Count}件（CrossingBlocks.csv）", data.CrossingCircuits.Count);
app.Logger.LogInformation("停止位置目標: 上り {Up}件、下り {Down}件", stopMarkers.Entries.Count(e => e.Dir == Dir.Up), stopMarkers.Entries.Count(e => e.Dir == Dir.Down));
foreach (var n in stopMarkers.Problems) app.Logger.LogWarning("停止位置目標: {Note}", n);
var stationPlatforms = app.Services.GetRequiredService<StationPlatforms>();
app.Logger.LogInformation("駅係員のホーム: {Stations}駅 {Count}件（{File}）", stationPlatforms.Stations.Count, stationPlatforms.All.Count, StationPlatforms.FileName);
foreach (var n in stationPlatforms.Problems) app.Logger.LogWarning("駅係員のホーム: {Note}", n);
app.Logger.LogInformation("進路: 駅 {Stations}件（うち扱う駅 {Control}件）、進路 {Routes}件、信号機 {Signals}件、標準運転時分 {RunTimes}区間",
    rail.Stations.Count, rail.ControlStations.Count(), rail.Routes.Count, rail.Signals.Count, rail.RunTimes.Count);

// 集中扱いの操作は、記録に残す
var central = app.Services.GetRequiredService<CentralControl>();
var incidentLog = app.Services.GetRequiredService<IncidentManager>();
central.Changed += message => incidentLog.Note(message);
// 片づけ（抜けた列車を順序から外す など）・ロープレ時刻の設定で取り消した中身は、出来事の記録のファイルにだけ残す（画面には多すぎる）
central.Recorded += message => incidentLog.NoteFileOnly(message);
rail.Turns.Changed += message => incidentLog.Note(message);
// 運転整理の記録（通常ダイヤからの変更）: 指示・折り返しの変更・催物用臨停設定を、出所つきで1件ずつ残す（見るだけで、指示の動きは変えない）
var diaChanges = app.Services.GetRequiredService<DiaChangeLog>();
central.Altered += diaChanges.OnInstruction;
rail.Turns.Altered += diaChanges.OnTurn;
app.Services.GetRequiredService<EventStops>().Altered += diaChanges.OnEventStop;
diaChanges.Saved += app.Services.GetRequiredService<DiaNoticeDrafts>().Add;
// 通告: 下書きが出たら発行する。司令員の出勤中は待たせて、司令員が司令用管理画面で発行するか選ぶ（D6）。
// 司令員がいなければすぐ発行し、待っている間に退勤したら（30分操作なしの自動退勤を含む）待っていた下書きを発行する。
// 判定は「司令員の出勤中はサーバーが自動で指示を変えない」と同じもの（AutoInstructionRule.MayOverridePerson）
var diaNotices = app.Services.GetRequiredService<DiaNotices>();
var noticeCrew = app.Services.GetRequiredService<CrewRoster>();
diaNotices.AutoIssue = _ => AutoInstructionRule.MayOverridePerson(noticeCrew);
app.Services.GetRequiredService<DiaNoticeDrafts>().Readied += diaNotices.OnReady;
diaChanges.Saved += diaNotices.OnSaved;
diaNotices.Issued += app.Services.GetRequiredService<DiaTickets>().OnIssued; // 運転通告券: 覚えている通告を読み直す
diaChanges.PruneReceipts(); // 通告の消えた受領を片づける
app.Services.GetRequiredService<EventStops>().Changed += message => incidentLog.Note(message);
// 浜園の特急の臨時停車: 指示・催物用臨停設定が変わったら、特急と関わる列車の時刻を臨停用にする・所定に戻す
app.Services.GetRequiredService<EventStops>().BaseOf = d => rail.BaseDia.GetValueOrDefault(d.Number);
var retime = app.Services.GetRequiredService<TempStopRetime>();
retime.Changed += message => incidentLog.Note(message);
central.StopsChanged += retime.Refresh;
app.Services.GetRequiredService<EventStops>().Changed += _ => retime.Refresh();
app.Services.GetRequiredService<PlayerRegistry>().Changed += message => incidentLog.Note(message);
// 速度規制: 記録に残し、自動運転列車と見込みに渡す
var speeds = app.Services.GetRequiredService<SpeedRestrictions>();
speeds.Changed += message => incidentLog.Note(message);
speeds.CircuitLength = app.Services.GetRequiredService<AiTrains>().LengthOf;
app.Services.GetRequiredService<AiTrains>().Speeds = speeds;
app.Services.GetRequiredService<RouteEngine>().Speeds = speeds;
// 催物用の臨時列車: 起動したときに、適用していたものを重ね直す。取り消したら、走っている自動運転の列車も消す
var aiTrains = app.Services.GetRequiredService<AiTrains>();
app.Services.GetRequiredService<TempTrains>().Removed += numbers => aiTrains.RemoveNumbers(numbers);
// 入換で向きを変える線（大道寺の E線）に収まる両数かを、保存するときに確かめる
app.Services.GetRequiredService<TempTrains>().CarsFor = aiTrains.CarsFor;
app.Services.GetRequiredService<TempTrains>().MaxCarsOn = aiTrains.MaxCarsOn;
// 前運用の列車の着く番線は、司令用管理画面で変えた番線も見る
app.Services.GetRequiredService<TempTrains>().TrackOverride = (train, station) => app.Services.GetRequiredService<CentralControl>().TrackOverride(train, station);
// 臨時列車のグループの運休を適用・取消したら、運転整理の記録に列車ごとに残す
app.Services.GetRequiredService<TempTrains>().CancelsChanged += (on, group, cancels) =>
{
    var temp = app.Services.GetRequiredService<TempTrains>();
    foreach (var (n, c) in cancels.OrderBy(x => x.Value.By != null))
        diaChanges.OnCancel(on, group, n, c.StationId, temp.CancelText(c, n), c.By);
};
var crewRoster = app.Services.GetRequiredService<CrewRoster>();
crewRoster.DispatcherAutoLeft += id => incidentLog.Note($"司令員 ID:{id} を自動で退勤させました（{(int)CrewRoster.DispatcherIdleLimit.TotalMinutes}分操作なし）");
// 乗務員の自動退勤: 1分ごとに、タブレットも開かず運転もしないまま30分たった人を退勤させ、行路を外す（ほかの人が選べるように）
crewRoster.CrewAutoLeft += (id, released) => incidentLog.Note($"乗務員 ID:{id} を自動で退勤させました（{(int)CrewRoster.CrewIdleLimit.TotalMinutes}分操作なし）"
    + (released.Count > 0 ? $"。行路 {string.Join("・", released)} を外しました" : ""));
var crewPlayers = app.Services.GetRequiredService<PlayerRegistry>();
var crewIdleTimer = new System.Threading.Timer(_ =>
{
    try { crewRoster.ExpireIdleCrew(crewPlayers.CrewTrains().Select(x => x.CrewId).ToList(),
        app.Services.GetRequiredService<CrewRelay>().ApprovedConductors().Select(x => x.CrewId).ToList()); }
    catch (Exception ex) { app.Logger.LogWarning(ex, "乗務員の自動退勤で失敗しました"); }
}, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
app.Lifetime.ApplicationStopping.Register(() => crewIdleTimer.Dispose());
if (string.IsNullOrEmpty(options.AdminKey))
    app.Logger.LogWarning("Gokko:AdminKey が未設定です。管理画面は使えません");
if (string.IsNullOrEmpty(options.DiaPassword))
    app.Logger.LogInformation("Gokko:DiaPassword が未設定です。司令用管理画面（diasettings.html）は使えません");
if (!options.Discord.Enabled)
    app.Logger.LogInformation("Gokko:Discord が未設定です。乗務員は社員番号とパスワードでだけログインできます");
else if (options.Discord.PasswordUntil is { } until)
    app.Logger.LogInformation("パスワードでのログインは {Until} まで", until);
if (string.IsNullOrEmpty(options.Password))
    app.Logger.LogWarning("Gokko:Password が未設定です。URL を知っていれば誰でも参加できます");

// 画面の API ごとの時間（サーバーの負荷）。操作のあとは、使い回している答えを捨てる
app.UseLoadTiming(app.Services.GetRequiredService<ServerLoad>(), app.Services.GetRequiredService<ResponseCache>());

// 運転整理の記録: API の呼び出し1回（GET 以外）で入った変更を、まとめて1件にする
app.Use(async (ctx, next) =>
{
    if (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method) || !ctx.Request.Path.StartsWithSegments("/api", out var rest))
    {
        await next(ctx);
        return;
    }
    // 操作の名前は、グループ（/api/dia など）を除いた道（"route/turn"）
    var path = rest.Value ?? "";
    var cut = path.IndexOf('/', 1);
    using (diaChanges.Begin(cut > 0 ? path[(cut + 1)..] : path.TrimStart('/')))
        await next(ctx);
});

// 司令員の操作（画面の GET 以外）を覚える。30分操作がなければ自動で退勤（CrewRoster.DispatcherIdleLimit）
app.UseDispatcherActivity(crewRoster);

app.UseRadioLogSwitch(options.RadioLog); // 交信の記録を止めていて、一覧も見せないときは、radio-log.html と API を 404 にする

app.UseSandboxMark(options); // サンドボックスのときだけ、すべての画面に帯を出す

// 管理画面・ダイヤグラムの画面は、差し替えたらすぐ反映されるように、毎回確かめさせる（古い diapanel.js が残らないように）
// フォント（wwwroot/fonts の .ttf）は中身が変わらないので、30日キャッシュさせる
var contentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
contentTypes.Mappings[".ttf"] = "font/ttf";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypes,
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
        ctx.File.Name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ? "public, max-age=2592000" : "no-cache"
});
app.MapGet("/", () => Results.Redirect("/admin.html"));
app.MapGet("/healthz", (PlayerRegistry players, ConnectedClients connected, IncidentManager incidents) =>
    Results.Ok(new { ok = true, players = players.Count, connected = connected.Count, activeIncidents = incidents.ActiveCount, protocol = Protocol.Version }));
app.MapHub<GameHub>(Protocol.HubPath);
app.MapHub<CrewHub>(CrewProtocol.HubPath);
app.MapHub<PhoneHub>(Protocol.PhoneHubPath);
app.MapHub<RadioMonitorHub>(RadioMonitorHub.Path);
app.MapHub<ExtensionHub>(ExtensionProtocol.HubPath);
app.MapHub<OnboardPhoneHub>(OnboardPhoneHub.Path); // 乗務タブレット（スマホ）のマイクで放送装置に話す
app.MapHub<TransceiverHub>(TransceiverHub.Path); // ブラウザのトランシーバー（station.html）
app.MapHub<ConductorPhoneHub>(ConductorPhoneProtocol.HubPath); // スマホの車掌盤（タッチでドア扱い）
app.MapHub<MonitorHub>(MonitorProtocol.HubPath); // 車両モニターの端末（タブレット・スマホに表示）
app.MapAdminEndpoints(options);
app.MapSandboxEndpoints(options); // サンドボックスの印と、本番との切り替え（admin.html）
app.MapServerRestart(options, dataDir); // サーバーの再起動（司令用管理画面。管理者だけ。systemd に起こし直してもらう）
app.MapDiscordEndpoints(options);
app.MapExtensionEndpoints(options);
app.MapOnboardEndpoints(); // 乗務タブレット（スマホ）から放送装置を扱う
app.MapDiaTicketEndpoints(); // 乗務タブレットの運転通告券（受け取り・受領）
app.MapNoticeHistory(); // 通告の履歴（notice-history.html。誰でも見られる）
app.MapRelayPanelEndpoints();
app.MapRelayFax(); // 信号制御盤の FAX に、その駅あての運転通告書を届ける
app.MapStationRelease(); // 人間卒業モードの画面に、駅扱いの開放の様子と許可の通告を返す
app.MapRadioLogEndpoints(options.RadioLog); // 列車無線の交信の記録（radio-log.html）
app.MapLineFiles(dataDir); // 線路のデータ（ログインした乗務員だけ）
app.Services.GetRequiredService<RelayPanels>(); // 起動時に駅のデータを読む（誤りをすぐ記録に出す）

// 特発臨: 自動運転の列車は、発駅で特発臨の列番に変わる。走り出してから取り消したら、自動運転の列車を消す
var rinji = app.Services.GetRequiredService<TokuhatsuRinji>();
var rinjiAi = app.Services.GetRequiredService<AiTrains>();
rinjiAi.Rinji = rinji;
// 特発臨の発駅で列番が変わるのを待っている列車には、引上げの入換などを自動で開けない
app.Services.GetRequiredService<RouteEngine>().RinjiPendingAt = (train, station) => rinji.PendingFor(train) is { } rp && rp.StationId == station;
app.Services.GetRequiredService<RouteEngine>().RinjiShuntStart = train => rinji.PendingFor(train) is { } sp ? rinji.ShuntStartOf(sp.Number) : null;
rinji.AiCars = rinjiAi.CarsNow; // 元の列車から立てた特発臨は、元の列車の両数を引き継ぐ
rinji.Changed += message => incidentLog.Note(message);
rinji.Removed += numbers => rinjiAi.RemoveNumbers(numbers);
// 出庫の特発臨に充てた編成: 立てた・取り消した・後運用を差し替えたら、車両の割り当てに伝える（つながった運行は、そこから特発臨の編成で走る）
var rinjiCars = app.Services.GetRequiredService<CarAssign>();
rinji.CarDay = () => rinjiCars.DayChanges;
rinji.CheckSets = (depot, items) => rinjiCars.CheckRinji(depot, items);
app.Services.GetRequiredService<PlayerRegistry>().DifferentCars = rinjiCars.DifferentCars;
app.Services.GetRequiredService<PlayerRegistry>().DiaUnyo = rail.UnyoOfNumber;
rinji.Cleared += rinjiCars.ClearRinji;
rinji.Changed += _ => rinjiCars.SyncRinji(rinji.DepotCars());
rail.Turns.Changed += _ => { rinjiCars.SyncTurns(); rinjiCars.SyncRinji(rinji.DepotCars()); };

app.RestoreAfterRestart(dataDir); // 司令用管理画面から再起動したときは、前のロープレ時刻・運転モードに戻す（Data/RestartState.json）

app.Run();
return Environment.ExitCode; // 画面からの再起動は 0 でない値で終わる（ServerRestartEndpoints）
