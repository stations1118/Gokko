using System.Text.Json.Nodes;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 駅係員の画面の、駅の携帯電話。担当している駅の携帯電話を持ち出して、携帯電話のウィンドウ（<see cref="ExtensionPhoneForm"/>）を開く。
/// ・持つのは1台。返却するまで持ったまま（担当の駅を変えても、ウィンドウを閉じても）
/// ・つなぎ直したときは持ち出し直す。断られたら（使用中など）持っていないことにする
/// </summary>
public sealed partial class StationStaffForm
{
    private const string MobileText = "携帯電話";
    private readonly Button _mobileButton = new() { Text = MobileText, Width = 140, Height = 32, FlatStyle = FlatStyle.Flat, ForeColor = Accent };
    private ContextMenuStrip? _mobileMenu;
    private ExtensionPhoneForm? _mobileForm;
    private MobilePhone? _mobile;          // 持っている携帯電話
    private string _mobileConnection = ""; // 持ち出した接続の ID
    private long _mobileTriedMs;
    private bool _mobileBusy, _mobileListing;
    private int _mobileGeneration;         // 返却するたびに増やす（待っている間に返却した持ち出しの返事を使わないように）

    private sealed record MobilePhone(string Number, string Place, string Phone)
    {
        /// <summary>サーバーの携帯電話の名前と同じ（「館浜駅 携帯1」）。</summary>
        public string Label => $"{(Place.EndsWith('駅') || Place.EndsWith("信号場") ? Place : Place + "駅")} {Phone}";
    }

    private Button BuildMobile()
    {
        _mobileButton.FlatAppearance.BorderColor = Accent;
        _mobileButton.Enabled = false;
        _mobileButton.Click += async (_, _) => await ShowMobileMenuAsync();
        return _mobileButton;
    }

    private async Task ShowMobileMenuAsync()
    {
        if (_mobileListing || _closing) return;
        _mobileListing = true;
        List<(MobilePhone Phone, bool InUse, bool Mine)>? list = null;
        try
        {
            var json = await CrewApi.SendAsync(HttpMethod.Get, "/api/extension/phones", token: _crew.Token);
            list = (json as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(p => (bool?)p["mobile"] == true)
                .Select(p => (new MobilePhone((string?)p["number"] ?? "", (string?)p["place"] ?? "", (string?)p["phone"] ?? ""),
                    (bool?)p["inUse"] == true, (bool?)p["mine"] == true))
                .ToList();
        }
        catch (InvalidOperationException ex)
        {
            _lastMessage = ex.Message;
        }
        finally
        {
            _mobileListing = false;
        }

        if (_closing || list == null && _mobile == null) return;

        static string Station(string name) => name.EndsWith('駅') ? name[..^1] : name;
        var station = _stationBox.SelectedItem is StationItem item ? Station(item.Info.Name) : "";
        var here = (list ?? []).Where(p => Station(p.Phone.Place) == station).ToList();

        _mobileMenu?.Dispose();
        var menu = _mobileMenu = new ContextMenuStrip { Font = Font };

        void Add(string text, MobilePhone phone, bool enabled, bool held)
        {
            var entry = new ToolStripMenuItem(text) { Enabled = enabled, Checked = held };
            entry.Click += async (_, _) => await ChooseMobileAsync(phone);
            menu.Items.Add(entry);
        }

        // 持っている携帯電話が担当の駅のものでなければ、初めに出す
        if (_mobile is { } held && here.All(p => p.Phone.Label != held.Label)) Add(held.Label, held, true, true);
        foreach (var (phone, inUse, mine) in here)
            Add($"{phone.Phone}（{phone.Number}）{(inUse ? " 使用中" : "")}", phone, !inUse, mine || _mobile?.Label == phone.Label);
        if (list != null && here.Count == 0) menu.Items.Add(new ToolStripMenuItem("携帯電話がありません") { Enabled = false });
        if (_mobile != null)
        {
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("返却", null, async (_, _) => await ReturnMobileAsync());
        }

        menu.Show(_mobileButton, 0, _mobileButton.Height);
    }

    private async Task ChooseMobileAsync(MobilePhone phone)
    {
        if (_mobile?.Label == phone.Label)
        {
            _mobileForm?.OpenPhone();
            return;
        }

        if (_mobile is { } held && _server.Extension?.Calls.Count > 0
            && MessageBox.Show(this, $"通話を切って、{phone.Phone}に持ち替えますか？（いまは {held.Label}）", "携帯電話",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        await TakeMobileAsync(phone, chosen: true);
    }

    /// <summary>携帯電話を持ち出す。chosen: メニューで選んだ（false はつなぎ直したあとの持ち出し直し）。</summary>
    private async Task TakeMobileAsync(MobilePhone phone, bool chosen)
    {
        if (_mobileBusy || _closing) return;
        _mobileBusy = true;
        _mobileTriedMs = Environment.TickCount64;
        var generation = _mobileGeneration;
        try
        {
            var connection = _server.ConnectionId;
            _server.ClearExtension(); // サーバーは、返事の前に新しい状態を送る
            var result = await _server.TryExtensionCommandAsync(ExtensionProtocol.TakeMobile, phone.Number, phone.Place, phone.Phone, chosen ? "" : _mobileConnection);
            if (generation != _mobileGeneration) return;
            if (result == null)
            {
                // 断られたのではないので、持ち出し直しは次の周期でもう一度
                if (chosen) _lastMessage = "携帯電話を持ち出せませんでした（サーバーが古いか、接続が切れています）";
                return;
            }

            if (!result.Ok)
            {
                _lastMessage = result.Message;
                if (!chosen) DropMobile(); // 選んで断られたときは、前の携帯電話を持ったまま
                return;
            }

            _mobile = phone;
            _mobileConnection = connection;
            if (_mobileForm == null)
            {
                try
                {
                    _mobileForm = new ExtensionPhoneForm(_server, _config.Radio, keitai: true);
                }
                catch (Exception ex)
                {
                    _lastMessage = "内線電話を使えません: " + ex.Message;
                    await ReturnMobileAsync();
                    return;
                }
            }

            if (chosen) _mobileForm.OpenPhone();
        }
        finally
        {
            _mobileBusy = false;
            UpdateMobileButton();
        }
    }

    /// <summary>毎周期: つなぎ直したら持ち出し直す。別の画面で開かれたら、持っていないことにする。</summary>
    private void UpdateMobile()
    {
        UpdateMobileButton();
        if (_mobile is not { } phone || _mobileBusy) return;
        if (_server.Extension is { Kind: "replaced" } state)
        {
            _lastMessage = state.Reason;
            _ = ReturnMobileAsync(); // 持ち出し直さない
        }
        else if (_server.IsJoined && _server.ConnectionId != _mobileConnection && Environment.TickCount64 - _mobileTriedMs >= 2000)
        {
            _ = TakeMobileAsync(phone, chosen: false);
        }
    }

    private void UpdateMobileButton()
    {
        var text = _mobile?.Phone ?? MobileText;
        if (_mobileButton.Text != text) _mobileButton.Text = text;
        _mobileButton.Enabled = _mobile != null || _server.IsJoined;
    }

    /// <summary>持っていないことにして、携帯電話のウィンドウと音を片づける。</summary>
    private void DropMobile()
    {
        _mobile = null;
        _mobileForm?.Shutdown();
        _mobileForm?.Dispose();
        _mobileForm = null;
    }

    /// <summary>携帯電話を返却する（切断・画面を閉じるときも）。</summary>
    private async Task ReturnMobileAsync()
    {
        _mobileGeneration++;
        var held = _mobile != null || _mobileBusy;
        DropMobile();
        UpdateMobileButton();
        if (!held) return;
        await _server.TryExtensionCommandAsync(ExtensionProtocol.Return);
        _server.ClearExtension();
    }
}
