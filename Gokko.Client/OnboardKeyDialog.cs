namespace Gokko.Client;

/// <summary>
/// 放送装置のキー・ボタンの設定（車内・車外・連絡・引き継ぎの会話のミュート）。押すたびに入・切。ゲームを前面にしたままでも効く（キーはゲームにもそのまま渡る）。
/// 1つの操作に、キーとコントローラーのボタンを1つずつ登録できる（"N|Joy0:5"）。画面は <see cref="BindingListDialog"/>。
/// </summary>
public sealed class OnboardKeyDialog : BindingListDialog
{
    /// <summary>操作の名前（設定の鍵）と表示名。</summary>
    public static readonly (string Name, string Label)[] Actions = [("Inside", "車内（車内放送）"), ("Outside", "車外（車外放送）"), ("Intercom", "連絡（インターホン）"), ("HandoverMute", "引き継ぎのミュート")];

    public OnboardKeyDialog(IReadOnlyDictionary<string, string> bindings)
        : base("放送装置のキー・ボタン", OnboardTexts.KeyDialogNote /* 文言は OnboardTexts.cs */, 44, 144, Actions,
            name => bindings.GetValueOrDefault(name) ?? "",
            label => $"「{label}」に使うキーかボタンを押してください。", topMost: true)
    {
    }
}
