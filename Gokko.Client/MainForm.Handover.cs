using Gokko.Common;

namespace Gokko.Client;

/// <summary>駅での乗務員の交代: 状態を受け取り、交代のウィンドウを出す。ゲームの扱いは CrewController.Handover.cs。</summary>
public sealed partial class MainForm
{
    private HandoverState? _handover; // 最後に届いた状態（つなぎ直している間は、前の値のまま。追従が途切れないように）
    private HandoverForm? _handoverForm;

    private void UpdateHandover(ClientState? state)
    {
        if (state == null || _closing) return;
        var (before, now) = (_handover, state.Handover);
        _handover = now;

        var started = now?.FollowTrain != null && before?.FollowTrain == null;
        if (started)
        {
            KeyBeep.Notice();
            ShowMessage(now!.FollowTrain!.Length > 0 ? $"交代しました。列番 {now.FollowTrain} に追従します" : "交代しました。運転画面を出ると、次の乗務を始められます");
        }
        else if (before is { WatchTrain: not null, Pressed: true } && now == null && state.RouteMessage?.StartsWith("出現待ち", StringComparison.Ordinal) != true)
        {
            KeyBeep.Notice();
            ShowMessage("交代しました。ここからは自分で運転してください");
        }

        if (!HandoverForm.Has(now))
        {
            _handoverForm?.Dispose();
            _handoverForm = null;
            return;
        }

        if (_handoverForm == null)
        {
            _handoverForm = new HandoverForm();
            _handoverForm.Pressed += async on => ShowMessage(await _server.PressHandoverAsync(on));
            _handoverForm.EndFollow += async () => ShowMessage(await _server.EndHandoverFollowAsync());
        }

        _handoverForm.ShowState(now!);
        if (!_handoverForm.Visible) _handoverForm.Show();
    }

    private void CloseHandover()
    {
        _handover = null;
        var form = _handoverForm;
        _handoverForm = null;
        form?.Dispose();
    }
}
