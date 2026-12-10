namespace Gokko.Client;

/// <summary>埋め込んだ窓（運転士のキー・通信状況など）を、本体の画面の色にそろえる。</summary>
internal static class EmbedStyle
{
    public static void Apply(Control root)
    {
        root.BackColor = Mon.Screen;
        root.ForeColor = Mon.Text;
        foreach (Control c in root.Controls) Walk(c);
    }

    private static void Walk(Control c)
    {
        switch (c)
        {
            case Button b:
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = Mon.Line;
                b.BackColor = Mon.Key;
                b.ForeColor = Mon.Text;
                break;
            case CheckBox or Label:
                c.ForeColor = c.ForeColor == SystemColors.GrayText ? Mon.Dim : Mon.Text;
                c.BackColor = Color.Transparent;
                break;
            case ComboBox or ListView or TextBox:
                c.BackColor = Mon.Field;
                c.ForeColor = Mon.Text;
                break;
            default:
                c.BackColor = Mon.Screen;
                c.ForeColor = Mon.Text;
                break;
        }
        foreach (Control k in c.Controls) Walk(k);
    }
}
