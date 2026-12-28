namespace Gokko.Client;

/// <summary>駅係員のキー・ボタンの設定（トランシーバーと非常停止ボタン）。ゲームを前面にしたままでも効く。</summary>
public sealed class StationKeyDialog : BindingListDialog
{
    /// <summary>操作の名前（設定の鍵）と表示名。</summary>
    public static readonly (string Name, string Label)[] Actions =
        [("Talk", "送信（押している間）"), ("Up", "△"), ("Down", "▽"), ("Channel", "📖"), ("Emergency", "非常停止ボタン")];

    public StationKeyDialog(IReadOnlyDictionary<string, string> bindings)
        : base("駅係員のキー・ボタン", "", 4, 110, Actions,
            name => bindings.GetValueOrDefault(name) ?? "",
            label => $"「{label}」に使うキーかボタンを押してください。", topMost: false)
    {
    }
}
