using Gokko.Common;
using Gokko.Server.Services;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Hubs;

/// <summary>号車ごとの空調と空調装置故障のリセット（運転士・車掌）。ほかのファイルとぶつからないように、使うものは接続ごとに取り出す。</summary>
public sealed partial class GameHub
{
    [HubMethodName(Protocol.SetTrainAc)]
    public string SetTrainAc(AcCommand command) =>
        Context.GetHttpContext()!.RequestServices.GetRequiredService<CarMonitors>().SetAc(Context.ConnectionId, command);

    [HubMethodName(Protocol.ResetTrainFault)]
    public string ResetTrainFault(long id) =>
        Context.GetHttpContext()!.RequestServices.GetRequiredService<TrainFaults>().Reset(Context.ConnectionId, id);
}
