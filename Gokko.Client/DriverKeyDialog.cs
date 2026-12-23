using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// キー設定（ゲームで使っているキーやコントローラーのボタンを登録する）。
/// 登録したものを押すと、乗っている車掌のゲームでも同じボタンを押す。ブザーは押している間だけ鳴らす。
/// 1つの操作に、キーとコントローラーのボタンを1つずつ登録できる（"N|Joy0:5"）。画面は <see cref="BindingListDialog"/>。
/// 結果は "Buzzer" とボタン名 → 割り当ての文字列（空は使わない）。
/// </summary>
public sealed class DriverKeyDialog : BindingListDialog
{
    public DriverKeyDialog(string buzzerBindings, IReadOnlyDictionary<string, string> bindings)
        : base("キー設定",
            Note,
            44, 154, Rows(),
            name => name == "Buzzer" ? buzzerBindings : bindings.GetValueOrDefault(name) ?? "",
            Prompt, topMost: false)
    {
    }

    internal const string Note = "ゲームと同じキーやボタンを登録すると、車掌のゲームにも伝わります（マウス操作は伝わりません）。";

    internal static string Prompt(string label) => $"「{label}」に使っているキーかボタンを押してください。";

    internal static List<(string Name, string Label)> Rows()
    {
        var rows = new List<(string Name, string Label)> { ("Buzzer", "ブザー（押している間）") };
        rows.AddRange(DriverInput.Actions.Select(kv => (kv.Key, kv.Value)));
        return rows;
    }
}
