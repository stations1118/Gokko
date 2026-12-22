using System.Text.Json;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 車両モニターの端末の操作。PC で操作権・許可リスト・引数・押せる条件を確かめてから、PC の画面のキーと同じ処理を呼ぶ。
/// PC がどの画面を出しているかは見ない。確認のウィンドウは出さない（確認は端末の画面で行う）。
/// 結果と断った理由は、操作した端末にだけ返す。
/// </summary>
public sealed partial class MainForm
{
    private const int MaxResultLength = 500;

    private async Task HandleDeviceCommandAsync(MonitorLink link, string deviceId, MonitorCommand command)
    {
        if (_devices.All(d => d.Id != deviceId)) return;
        if (!_remoteDevices.TryGetValue(deviceId, out var device)) _remoteDevices[deviceId] = device = new RemoteDevice();
        if (!_control.Accept(deviceId, command.Session, command.Seq)) return; // 処理済みの番号

        // 時刻の問い合わせの答えは順番どおりに戻るとは限らないので、前の操作を始めてから次を始める
        var before = device.Order;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.Order = started.Task;

        var asked = Environment.TickCount64;
        Task<(bool Ok, string Message)>? running = null;
        (bool Ok, string Message) result = (false, "通信が遅れたため、実行しませんでした");
        try
        {
            var serverNow = await link.ServerTimeAsync();
            await before;
            if (_closing || _monitorLink != link || _devices.All(d => d.Id != deviceId)) return;
            if (serverNow is { } now && MonitorControl.Fresh(command.Beat, now, Environment.TickCount64 - asked))
                running = RunDeviceCommandAsync(deviceId, device, command.Name, command.Args);
        }
        finally
        {
            started.TrySetResult(); // 結果は待たずに、次の操作へ進める
        }

        if (running != null)
        {
            try
            {
                result = await running;
            }
            catch (Exception ex)
            {
                Program.LogError("端末の操作", ex);
                result = (false, "PC で実行できませんでした");
            }
        }

        if (_closing || IsDisposed || _monitorLink != link) return;
        device.SentMs = 0;
        SendDeviceStates(); // 結果を反映した状態を、すぐ送る
        RefreshMonitor();
        var message = result.Message.Length > MaxResultLength ? result.Message[..MaxResultLength] : result.Message;
        await link.SendResultAsync(deviceId, new MonitorCommandResult { Session = command.Session, Seq = command.Seq, Ok = result.Ok, Message = message });
    }

    private async Task<(bool Ok, string Message)> RunDeviceCommandAsync(string deviceId, RemoteDevice device, string name, string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return (false, "操作の内容が正しくありません");
        }

        using (doc)
        {
            var args = doc.RootElement;
            if (name == MonitorCommands.TakeControl)
            {
                if (!_control.Take(deviceId)) return (false, "PC で端末の操作を止めています");
                ResendDeviceStates(); // 前の端末にも、表示のみになったことをすぐ送る
                return (true, "");
            }

            var snap = BuildSnapshot();
            var conditions = new MonitorConditions(snap.Cars, AcCanOperate, AcCanOperate && AcStepEnabled(snap), DispCanOperate, RouteKey);
            if (MonitorCommands.Check(name, args, _control.IsOperator(deviceId), conditions) is { } refusal) return (false, refusal);

            const string disabled = "いまは操作できません";
            static (bool, string) Reason(string reason) => (reason.Length == 0, reason); // 空なら受け付けた
            switch (name)
            {
                case "acTarget":
                    device.Individual = Flag(args, "individual") == true;
                    device.Cars.Clear(); // 切り替えるたびに、選びなおす
                    break;
                case "acCar":
                    if (!device.Individual) return (false, disabled);
                    var car = Num(args, "car")!.Value;
                    if (!device.Cars.Remove(car)) device.Cars.Add(car);
                    break;
                case "acOp":
                    int[]? cars = null;
                    if (device.Individual)
                    {
                        cars = device.Cars.Where(i => i < snap.Cars).Order().Select(i => i + 1).ToArray();
                        if (cars.Length == 0) return (false, "号車を選んでください");
                    }

                    var action = Enum.Parse<AcAction>(Str(args, "action")!);
                    var mode = action == AcAction.Mode ? Enum.Parse<AcMode>(Str(args, "mode")!) : AcMode.Off;
                    return Reason(await _server.SetTrainAcAsync(new AcCommand { Cars = cars, Action = action, Mode = mode }));
                case "dispCell":
                    var value = Str(args, "value");
                    if (Flag(args, "dest") == true) device.PendDest = device.PendDest == value ? null : value;
                    else device.PendType = device.PendType == value ? null : value;
                    break;
                case "dispGo":
                    if (device.PendType == null && device.PendDest == null) return (false, "変える種別・行先を選んでください");
                    var display = new DisplayCommand { Type = device.PendType, Dest = device.PendDest };
                    device.PendType = device.PendDest = null;
                    return Reason(await _server.SetTrainDisplayAsync(display));
                case "trainKey" or "trainPrefix" or "trainClear" or "trainBack":
                    var draft = device.TrainDraft ?? _confirmedTrain;
                    draft = name switch
                    {
                        "trainKey" => draft.Length < _trainBox.MaxLength ? draft + Str(args, "key") : draft,
                        "trainPrefix" => TrainNumberInput.TogglePrefix(draft, Str(args, "key")!),
                        "trainBack" => draft.Length > 0 ? draft[..^1] : draft,
                        _ => ""
                    };
                    device.TrainDraft = draft == _confirmedTrain ? null : draft;
                    break;
                case "trainSet":
                    var train = device.TrainDraft ?? _confirmedTrain;
                    device.TrainDraft = null;
                    return (true, await ConfirmTrainAsync(train));
                case "track":
                    if (!MonitorTrack(Str(args, "station"), Str(args, "track"))) return (false, "その番線は選べません");
                    break;
                case "routeToggle": MonitorRouteToggle(Str(args, "key"), Flag(args, "on")); break;
                case "depart": return (true, await RequestDepartureCoreAsync());
                case "shunt": return (true, await ShuntMoveCoreAsync());
                case "shuntCancel": return (true, await ShuntCancelCoreAsync());
                case "ignoreAppear": return (true, await IgnoreAppearCoreAsync());
                case "restore": return (true, await RestoreCoreAsync());
            }

            return (true, "");
        }
    }
}
