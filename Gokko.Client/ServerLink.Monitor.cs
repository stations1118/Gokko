using Gokko.Common;
using Microsoft.AspNetCore.SignalR.Client;

namespace Gokko.Client;

/// <summary>号車ごとの空調・故障。操作（空調・リセット）を送る。</summary>
public sealed partial class ServerLink
{
    /// <summary>つないでいるサーバーが、号車ごとの空調・故障（<see cref="ClientState.Monitor"/>）を扱えるか（古いサーバーなら false）。</summary>
    public bool MonitorSupported { get; private set; }

    /// <summary>空調の操作。戻り値は断られた訳（空なら成功）。</summary>
    public async Task<string> SetTrainAcAsync(AcCommand command)
    {
        var conn = _conn;
        if (conn == null || !IsJoined) return "サーバーに接続していません";
        if (!MonitorSupported) return "サーバーが古いため、空調は操作できません";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await conn.InvokeAsync<string>(Protocol.SetTrainAc, command, timeout.Token);
        }
        catch
        {
            return "空調の操作を送れませんでした";
        }
    }

    /// <summary>故障のリセット。戻り値は断られた訳（空なら成功）。</summary>
    public async Task<string> ResetTrainFaultAsync(long id)
    {
        var conn = _conn;
        if (conn == null || !IsJoined) return "サーバーに接続していません";
        if (!MonitorSupported) return "サーバーが古いため、リセットできません";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await conn.InvokeAsync<string>(Protocol.ResetTrainFault, id, timeout.Token);
        }
        catch
        {
            return "リセットを送れませんでした";
        }
    }
}
