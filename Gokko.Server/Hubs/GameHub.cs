using Gokko.Common;
using Gokko.Server.Services;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Hubs;

/// <summary>ユーザークライアントとの接続口（/hub）。メソッド名は Protocol と一致させる。</summary>
public sealed partial class GameHub(
    PlayerRegistry players,
    IncidentManager incidents,
    GameData data,
    StateBroadcaster broadcaster,
    RouteEngine routes,
    ProtectionRadio radio,
    TrainRadio trainRadio,
    DispatcherProtection dispatcherProtection,
    RadioPublisher radioPublisher,
    RadioPhones radioPhones,
    RadioActions radioActions,
    CrewRelay relay,
    OnboardAudio onboard,
    StationStaffs staffs,
    StationEmergency stationEmergency,
    StationTransceiver transceiver,
    ServerOptions options,
    CrewRoster crew,
    HandoverDesk handover,
    RunCurves runCurves,
    ExtensionExchange extensions,
    ExtensionPublisher extensionPublisher,
    ILogger<GameHub> logger) : Hub
{
    [HubMethodName(Protocol.Join)]
    public JoinResult Join(JoinRequest request)
    {
        if (request == null) return new JoinResult { Message = "参加の申し込みが空です" };
        if (request.ProtocolVersion != Protocol.Version)
        {
            return new JoinResult
            {
                Message = $"クライアントの版が違います（サーバー: {Protocol.Version}、クライアント: {request.ProtocolVersion}）。最新のクライアントを使ってください"
            };
        }

        if (!options.PassphraseMatches(request.Password))
            return new JoinResult { Message = "合言葉が違います" };

        // 乗務員のログインが要る（社員番号とパスワードでログインして受け取った合い札）
        if (crew.UserOfClientToken(request.CrewToken) is not { } crewId)
            return new JoinResult { Message = "ログインが切れました。クライアントを起動し直して、ログインしてください" };
        crew.ConfirmToken(request.CrewToken); // 合言葉が合ったので、クライアントの仮の合い札を本物にする（タブレットなどでも使えるようになる）

        // 交代したあと追従している人がつなぎ直した: 追従の続きにする（元の役に戻すと、前の列車が在線に出たり、交代した人と乗務がぶつかったりする）
        if (request.FollowTrain is { Length: <= 64 } follow && request.Mode == ShareMode.Shared && request.Role is CrewRole.Driver or CrewRole.Conductor)
        {
            if (!relay.IsRider(Context.ConnectionId))
            {
                relay.AddFollower(Context.ConnectionId, crewId, request.Role, follow);
                logger.LogInformation("参加 {ConnectionId}（交代のあとの追従）", Context.ConnectionId);
            }

            broadcaster.Trigger();
            return new JoinResult { Ok = true, Crossings = data.Crossings.ToList(), Onboard = true, Monitor = true };
        }

        // 司令員は在線として数えない（TRAIN CREW なしで参加し、列車無線と区間防護を扱う）。役職がなければ断る
        if (request.Role == CrewRole.Dispatcher)
        {
            if (!crew.HasRole(crewId, CrewRoster.DispatcherRole))
                return new JoinResult { Message = "司令員の役職がありません。勤怠管理で「司令員」を振ってもらってください" };
            if (!trainRadio.IsDispatcher(Context.ConnectionId))
            {
                trainRadio.AddDispatcher(Context.ConnectionId, crewId);
                logger.LogInformation("参加 {ConnectionId} ID:{CrewId}（司令員）", Context.ConnectionId, crewId);
            }

            broadcaster.Trigger();
            _ = PublishRadioStateAsync();
            return new JoinResult { Ok = true, Crossings = data.Crossings.ToList(), Onboard = true, Monitor = true };
        }

        // 車掌は在線として数えない（同じ列番の運転士と同じ進路・信号を受け取るだけ）
        if (request.Role == CrewRole.Conductor)
        {
            if (!relay.IsConductor(Context.ConnectionId))
            {
                relay.AddConductor(Context.ConnectionId, crewId);
                logger.LogInformation("参加 {ConnectionId}（車掌）", Context.ConnectionId);
            }

            broadcaster.Trigger();
            return new JoinResult { Ok = true, Crossings = data.Crossings.ToList(), Onboard = true, Monitor = true };
        }

        // 添乗も在線として数えない（同じ列番の運転士と同じ進路・信号を受け取り、運転士の操作を映すだけ）
        if (request.Role == CrewRole.Rider)
        {
            if (!relay.IsRider(Context.ConnectionId))
            {
                relay.AddRider(Context.ConnectionId, crewId, request.Passenger);
                logger.LogInformation("参加 {ConnectionId}（添乗{Passenger}）", Context.ConnectionId, request.Passenger ? "・乗客" : "");
            }

            broadcaster.Trigger();
            return new JoinResult { Ok = true, Crossings = data.Crossings.ToList(), Onboard = true, Monitor = true };
        }

        // 駅係員も在線として数えない（ホームに立ち、ホームにいる列車の放送を聞き、自分の放送を流す）
        if (request.Role == CrewRole.StationStaff)
        {
            if (!staffs.IsStaff(Context.ConnectionId))
            {
                staffs.Add(Context.ConnectionId, crewId);
                logger.LogInformation("参加 {ConnectionId} ID:{CrewId}（駅係員）", Context.ConnectionId, crewId);
            }

            broadcaster.Trigger();
            return new JoinResult { Ok = true, Crossings = data.Crossings.ToList(), Onboard = true, StationStaff = true, Monitor = true };
        }

        var first = !players.IsJoined(Context.ConnectionId);
        if (first)
        {
            players.Add(Context.ConnectionId, request.Mode, crewId);
            logger.LogInformation("参加 {ConnectionId} ID:{CrewId}（{Mode}・{Count}人）", Context.ConnectionId, crewId, request.Mode, players.Count);
        }

        broadcaster.Trigger();
        return new JoinResult { Ok = true, Crossings = data.Crossings.ToList(), Onboard = true, Monitor = true };
    }

    [HubMethodName(Protocol.Report)]
    public bool Report(ClientReport report)
    {
        // 管理画面・ダイヤグラムの設定画面から強制切断された参加者は、ここで接続を切る
        if (players.IsKicked(Context.ConnectionId))
        {
            logger.LogInformation("強制切断 {ConnectionId}", Context.ConnectionId);
            Context.Abort();
            return false;
        }

        if (trainRadio.IsDispatcher(Context.ConnectionId)) return true; // 司令員の報告は、つながっている合図だけ
        if (staffs.IsStaff(Context.ConnectionId)) return true; // 駅係員も（在線として数えない）
        if (report == null) return false; // 中身のない報告は受け付けない（下で読む前に。例外で返さない）

        if (relay.IsConductor(Context.ConnectionId))
        {
            ApplyConductorReport(report);
            // 自動運転の車掌（同じ列番に運転士がいないとき）: その間だけ運転士と同じに在線に数える（進路・信号・自動運転列車の引き継ぎ）
            var conn = Context.ConnectionId;
            var train = (report.TrainNumber ?? "").Trim();
            // ほかの運転士は、つながっている人だけ数える（継続乗務で残した在線は数えない。同じ番線なら、在線に入るときにその在線を引き継ぐ）
            var drives = report.AutoDriving && train.Length > 0
                         && !players.SnapshotWithoutVirtualTrains().Any(p => p.ConnectionId != conn && !PlayerRegistry.IsVirtual(p.ConnectionId) && p.TrainNumber == train);
            if (drives)
            {
                var started = !players.IsJoined(conn);
                if (started)
                {
                    players.Add(conn, ShareMode.Shared, relay.ConductorCrew(conn) ?? "");
                    logger.LogInformation("自動運転 {ConnectionId}（車掌が {Train} を運転）", conn, train);
                }
                players.ApplyReport(conn, report);
                // すぐ配信するのは、運転を始めたときだけ。報告（0.5秒ごと）のたびに配信すると、自動運転の車掌の人数だけ
                // 進路の処理と全員への配信の回数が増える（運転士の報告では配信しない。次の周期の配信に入る）
                if (started) broadcaster.Trigger();
            }
            else if (players.IsJoined(conn))
            {
                players.Remove(conn, leaveGhost: false); // 運転士が入った・自動運転を切った: 在線は残さない（同じ列番が2本にならないように）。防護無線の発報は車掌として続く
                logger.LogInformation("自動運転おわり {ConnectionId}（車掌に戻る）", conn);
                broadcaster.Trigger();
            }
            return true;
        }

        if (relay.IsRider(Context.ConnectionId))
        {
            relay.UpdateRider(Context.ConnectionId, report);
            // 交代を終えた人が運転画面を出た: 元の役に戻す（次の乗務を始められるように）
            if (relay.FollowEnded(Context.ConnectionId, DateTime.UtcNow) is var (origin, crewId))
            {
                if (origin == CrewRole.Conductor) relay.AddConductor(Context.ConnectionId, crewId);
                else players.Add(Context.ConnectionId, ShareMode.Shared, crewId);
                relay.RemoveRider(Context.ConnectionId);
                if (origin == CrewRole.Conductor) ApplyConductorReport(report);
                else players.ApplyReport(Context.ConnectionId, report);
                broadcaster.Trigger();
            }
            return true;
        }

        // 受け取っている間に交代が成立して添乗の扱いになっていたら、次の報告から扱う（false を返すと、クライアントがつなぎ直してしまう）
        return players.ApplyReport(Context.ConnectionId, report) || relay.IsRider(Context.ConnectionId);
    }

    private void ApplyConductorReport(ClientReport report) =>
        relay.UpdateConductor(Context.ConnectionId, report, data.Line.ZonesOf(report.TrackCircuits?.Where(c => c is { Length: > 0 }) ?? []));

    /// <summary>防護無線の発報・解除（トグル）。押した時点の位置を一緒に受け取り、その位置で発報する。受け付けたら true。</summary>
    [HubMethodName(Protocol.ToggleProtectionRadio)]
    public bool ToggleProtectionRadio(ClientReport report)
    {
        var conductor = relay.IsConductor(Context.ConnectionId);
        if (!conductor && !players.IsJoined(Context.ConnectionId)) return false; // 添乗・駅係員は扱わない
        if (report != null && conductor) ApplyConductorReport(report);
        if (report != null && players.IsJoined(Context.ConnectionId)) players.ApplyReport(Context.ConnectionId, report);
        var accepted = radio.Toggle(Context.ConnectionId);
        broadcaster.Trigger();
        return accepted;
    }

    /// <summary>復帰ボタン。自分のいる区間で作動中の特発（理由が表示されているもの）だけを解除する。</summary>
    [HubMethodName(Protocol.Restore)]
    public RestoreResult Restore()
    {
        var p = players.Get(Context.ConnectionId);
        if (p == null) return new RestoreResult { Message = "サーバーに参加していません" };

        var targets = incidents.Snapshot().Where(i => data.IsNear(i.Crossing, p.TrackCircuits, p.Zones)).Select(i => i.Crossing).ToList();
        if (targets.Count == 0) return new RestoreResult { Message = "この区間に、作動中の特発はありません" };

        var who = string.IsNullOrEmpty(p.TrainNumber) ? "列番未設定" : $"列番 {p.TrainNumber}";
        var released = incidents.Release(targets, who);
        return new RestoreResult
        {
            Released = released.Count,
            Message = released.Count > 0 ? $"復帰しました: {string.Join("、", released.Select(r => r.Crossing))}" : "すでに復帰されています"
        };
    }

    /// <summary>出発要求ボタン（在線共有モード）。</summary>
    /// <summary>ランカーブ（1駅間の走り方。gzip した JSON）を受け取って、日ごとのファイルに足す。運転士と車掌（自動運転）だけ。</summary>
    [HubMethodName(Protocol.UploadRunCurve)]
    public bool UploadRunCurve(byte[] data)
    {
        var crewId = players.Get(Context.ConnectionId)?.CrewId is { Length: > 0 } id ? id : relay.ConductorCrew(Context.ConnectionId);
        return crewId is { Length: > 0 } && runCurves.Add(crewId, data);
    }

    /// <summary>
    /// 運転士の扱い（出発要求・入換で動かす・ワープの疑いの無視）をさせない人: 車掌と添乗。
    /// 自動運転の車掌は、運転士と同じに在線に数えているので扱える。
    /// </summary>
    private bool NotDriver() =>
        (relay.IsConductor(Context.ConnectionId) && !players.IsJoined(Context.ConnectionId)) || relay.IsRider(Context.ConnectionId) || staffs.IsStaff(Context.ConnectionId);

    [HubMethodName(Protocol.RequestDeparture)]
    public string RequestDeparture()
    {
        if (NotDriver()) return "出発要求は運転士が出します";
        var message = routes.RequestDeparture(Context.ConnectionId);
        broadcaster.Trigger();
        return message;
    }

    /// <summary>入換で動かすボタン（X線入換・X線停車中。在線共有モード）。</summary>
    [HubMethodName(Protocol.ShuntMove)]
    public string ShuntMove()
    {
        if (NotDriver()) return "入換で動かすのは運転士が扱います";
        var message = players.PressShunt(Context.ConnectionId);
        broadcaster.Trigger();
        return message;
    }

    /// <summary>入換で動かすのを取り消す（取消ボタン。在線共有モード）。</summary>
    [HubMethodName(Protocol.ShuntCancel)]
    public string ShuntCancel()
    {
        if (NotDriver()) return "入換で動かすのは運転士が扱います";
        var message = players.CancelShunt(Context.ConnectionId);
        broadcaster.Trigger();
        return message;
    }

    /// <summary>在線の報告を受け付けていない理由（ワープの疑い・交代前）を無視して続ける（在線共有モード。運転士だけ）。</summary>
    [HubMethodName(Protocol.IgnoreAppearCheck)]
    public string IgnoreAppearCheck()
    {
        if (NotDriver()) return "運転士が扱います";
        var message = players.IgnoreAppearCheck(Context.ConnectionId);
        broadcaster.Trigger();
        return message;
    }

    /// <summary>駅での乗務員の交代ボタン（押す・取り消す）。双方が押すと、次の配信の周期で交代する。</summary>
    [HubMethodName(Protocol.PressHandover)]
    public string PressHandover(bool on)
    {
        var message = handover.Press(Context.ConnectionId, on);
        broadcaster.Trigger();
        return message;
    }

    /// <summary>交代したあとの追従を終える。</summary>
    [HubMethodName(Protocol.EndHandoverFollow)]
    public string EndHandoverFollow()
    {
        var message = handover.EndFollow(Context.ConnectionId);
        broadcaster.Trigger();
        return message;
    }

    /// <summary>列車番号の確定（在線共有モード）。ダイヤにある列車か調べる。</summary>
    [HubMethodName(Protocol.CheckTrain)]
    public TrainCheckResult CheckTrain(string train) => routes.CheckTrain(train ?? "");

    /// <summary>TRAIN CREW の SetRoute の結果（在線共有モード）。</summary>
    [HubMethodName(Protocol.RouteResult)]
    public void RouteResult(string message)
    {
        // 車掌・添乗のゲームの返事は、運転士の進路の判断に混ぜない（自動運転の車掌は運転士と同じに数えているので混ぜる）
        if (NotDriver()) return;
        if (!string.IsNullOrEmpty(message) && message.Length < 200) routes.ReportResult(Context.ConnectionId, message);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        var wasRadioMember = trainRadio.IsDispatcher(Context.ConnectionId) || relay.IsConductor(Context.ConnectionId) || relay.IsRider(Context.ConnectionId)
                             || players.IsJoined(Context.ConnectionId) || staffs.IsStaff(Context.ConnectionId);
        dispatcherProtection.Remove(Context.ConnectionId);
        trainRadio.Remove(Context.ConnectionId);
        onboard.Remove(Context.ConnectionId);
        relay.RemoveConductor(Context.ConnectionId);
        relay.RemoveRider(Context.ConnectionId);
        radio.Remove(Context.ConnectionId);
        stationEmergency.Remove(Context.ConnectionId);
        transceiver.Remove(Context.ConnectionId);
        staffs.Remove(Context.ConnectionId);
        if (extensions.RemoveClient(Context.ConnectionId)) _ = extensionPublisher.PublishAsync(); // 駅の携帯電話を持っていた接続が切れた
        if (players.IsJoined(Context.ConnectionId))
        {
            players.Remove(Context.ConnectionId);
            broadcaster.Trigger();
            logger.LogInformation("退出 {ConnectionId}（{Count}人）", Context.ConnectionId, players.Count);
        }

        if (wasRadioMember)
        {
            broadcaster.Trigger();
            _ = PublishRadioStateAsync();
            _ = onboard.PublishAsync();
        }

        return base.OnDisconnectedAsync(exception);
    }

    // ---- 列車無線 ----

    /// <summary>列車無線の状態を、すぐ全員に送る（配信の0.5秒を待たない）。</summary>
    private Task PublishRadioStateAsync() => radioPublisher.PublishAsync();

    // 列車無線の操作は RadioActions（スマホの PhoneHub と共通）。ここは「この接続の操作」として渡すだけ
    private string Me => Context.ConnectionId;

    [HubMethodName(Protocol.RequestRadioCall)]
    public Task<TrainRadioResult> RequestRadioCall() => radioActions.RequestCall(Me);

    [HubMethodName(Protocol.CancelRadioCall)]
    public Task<TrainRadioResult> CancelRadioCall() => radioActions.CancelCall(Me);

    [HubMethodName(Protocol.AnswerRadioCall)]
    public Task<TrainRadioResult> AnswerRadioCall(long requestId, bool privateCall) => radioActions.Answer(Me, requestId, privateCall);

    [HubMethodName(Protocol.StartRadioBroadcast)]
    public Task<TrainRadioResult> StartRadioBroadcast() => radioActions.StartBroadcast(Me);

    [HubMethodName(Protocol.StartDispatchBroadcast)]
    public Task<TrainRadioResult> StartDispatchBroadcast() => radioActions.StartBroadcast(Me, dispatchNotice: true);

    [HubMethodName(Protocol.CallRadioTrain)]
    public Task<TrainRadioResult> CallRadioTrain(string targetId) => radioActions.CallTrain(Me, targetId);

    [HubMethodName(Protocol.AcceptDispatcherCall)]
    public Task<TrainRadioResult> AcceptDispatcherCall(long offerId) => radioActions.AcceptOffer(Me, offerId);

    [HubMethodName(Protocol.RespondRadioBroadcast)]
    public Task<TrainRadioResult> RespondRadioBroadcast(long callId) => radioActions.RespondBroadcast(Me, callId);

    [HubMethodName(Protocol.CancelDispatcherCall)]
    public Task<TrainRadioResult> CancelDispatcherCall(long offerId) => radioActions.CancelOffer(Me, offerId);

    [HubMethodName(Protocol.SelectRadioResponder)]
    public Task<TrainRadioResult> SelectRadioResponder(long callId, string responder) => radioActions.SelectResponder(Me, callId, responder);

    [HubMethodName(Protocol.ChangeRadioMode)]
    public Task<TrainRadioResult> ChangeRadioMode(long callId, bool privateCall) => radioActions.ChangeMode(Me, callId, privateCall);

    [HubMethodName(Protocol.EndRadioCall)]
    public Task<TrainRadioResult> EndRadioCall(long callId) => radioActions.End(Me, callId);

    /// <summary>聞き取りの結果（相手が声の通話で話したひとこと分・報告ボタン）。スマホを受話器にしているあいだは、スマホから届いたものを使う。</summary>
    [HubMethodName(Protocol.SendRadioHeard)]
    public TrainRadioResult SendRadioHeard(RadioHeard heard) =>
        radioPhones.HasPhone(Me) ? new TrainRadioResult { Message = "スマホを受話器にしています" } : radioActions.Heard(Me, heard);

    /// <summary>文字の列車無線（ボタンで組んだ文・手打ちの文）。スマホを受話器にしていても PC から送れる。</summary>
    [HubMethodName(Protocol.SendRadioText)]
    public Task<TrainRadioResult> SendRadioText(RadioTextSend send) => radioActions.SendText(Me, send);

    /// <summary>文字の列車無線の設定（聞き専・声）。</summary>
    [HubMethodName(Protocol.SetRadioTextPrefs)]
    public Task<TrainRadioResult> SetRadioTextPrefs(RadioTextPrefs prefs) => radioActions.SetTextPrefs(Me, prefs);

    [HubMethodName(Protocol.SendRadioAudio)]
    public async Task SendRadioAudio(TrainRadioPacket packet)
    {
        if (packet == null) return;
        if (radioPhones.HasPhone(Me)) return; // スマホを受話器にしているあいだは、PC のマイクの音は送らない（声が二重にならないように）
        await radioActions.SendAudio(Me, packet);
    }

    // ---- 列車ごとの放送装置（車内放送・車外放送・インターホン） ----

    [HubMethodName(Protocol.SetOnboardBroadcast)]
    public TrainRadioResult SetOnboardBroadcast(OnboardChannel channel) => onboard.SetBroadcast(Context.ConnectionId, channel);

    [HubMethodName(Protocol.SetIntercom)]
    public TrainRadioResult SetIntercom(bool on) => onboard.SetIntercom(Context.ConnectionId, on);

    /// <summary>駅係員: 担当ホーム（立つホーム）を選ぶ（"" で離れる）。</summary>
    [HubMethodName(Protocol.SetStationPlatform)]
    public TrainRadioResult SetStationPlatform(string platformId)
    {
        var result = staffs.SetPlatform(Context.ConnectionId, platformId ?? "");
        _ = onboard.PublishAsync();
        broadcaster.Trigger();
        return result;
    }

    /// <summary>駅係員: 放送範囲（スイッチの位置 0〜3）を選ぶ。</summary>
    [HubMethodName(Protocol.SetStationTarget)]
    public TrainRadioResult SetStationTarget(int target)
    {
        var result = staffs.SetTarget(Context.ConnectionId, target);
        broadcaster.Trigger();
        return result;
    }

    /// <summary>駅係員: ゲームに映す列車を選ぶ（"" で自動）。</summary>
    [HubMethodName(Protocol.SetStationMirror)]
    public TrainRadioResult SetStationMirror(string train)
    {
        var result = staffs.SetMirror(Context.ConnectionId, train ?? "");
        broadcaster.Trigger();
        return result;
    }

    /// <summary>駅係員: 放送を流す・止める。</summary>
    [HubMethodName(Protocol.SetStationBroadcast)]
    public TrainRadioResult SetStationBroadcast(bool on)
    {
        var result = staffs.SetBroadcast(Context.ConnectionId, on);
        _ = onboard.PublishAsync();
        return result;
    }

    /// <summary>駅係員: 非常停止ボタンを押す（担当駅に防護を発報する）。</summary>
    [HubMethodName(Protocol.PressStationEmergency)]
    public TrainRadioResult PressStationEmergency()
    {
        var result = stationEmergency.Press(Context.ConnectionId);
        broadcaster.Trigger();
        return result;
    }

    /// <summary>非常停止ボタンの復帰（駅係員か司令員）。</summary>
    [HubMethodName(Protocol.ReleaseStationEmergency)]
    public TrainRadioResult ReleaseStationEmergency(string station)
    {
        var result = stationEmergency.Release(Context.ConnectionId, station ?? "", trainRadio.IsDispatcher(Context.ConnectionId));
        broadcaster.Trigger();
        return result;
    }

    [HubMethodName(Protocol.SetTransceiverChannel)]
    public TrainRadioResult SetTransceiverChannel(int channel) => transceiver.SetChannel(Context.ConnectionId, channel);

    [HubMethodName(Protocol.KeyTransceiver)]
    public TrainRadioResult KeyTransceiver(bool down) => transceiver.Key(Context.ConnectionId, down);

    [HubMethodName(Protocol.SendOnboardAudio)]
    public async Task SendOnboardAudio(OnboardPacket packet)
    {
        if (packet == null) return;
        await onboard.SendAudioAsync(onboard.Route(Context.ConnectionId, packet), packet);
    }

    [HubMethodName(Protocol.SetDispatcherProtection)]
    public TrainRadioResult SetDispatcherProtection(bool active, string? firstStation, string? lastStation)
    {
        var result = dispatcherProtection.Set(Context.ConnectionId, active, firstStation, lastStation);
        broadcaster.Trigger();
        return result;
    }
}
