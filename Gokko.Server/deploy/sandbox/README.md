# サンドボックスサーバー

新機能を、本番に載せる前にみんなで試すためのサーバーです。本番と同じ VM に置き、**本番を止めてサンドボックスを起こす**（同時には動かさない）ので、負荷は本番だけのときと同じです。

## 決まり

- 切り替えられるのは、admin.html（管理キー）と、VM に入れる人だけ
- 人がつながっていても切り替えられる。ただし、人数を見て確かめてから（確かめた人数より増えていたら断る）
- 3時間で自動で本番に戻る。admin.html から1時間ずつ延ばせる。VM が再起動したら本番で始まる
- 機能ごとに別々に試す: 1つの機能 ＝ 1つのブランチ ＝ 1つの PR ＝ 1つのサンドボックス（フォルダとデータも別）＝ 1つのプレリリース
- サンドボックスから本番へは、何も書き戻さない

## 流れ

1. 手元の PC で確かめる
2. PR のブランチをサンドボックスに載せて（下の「載せる」）、admin.html から切り替えて試す
3. 良ければ、いつもの試験をしてから main に入れ、本番に反映する。`gokko-switch remove 名前` とプレリリースの削除もする
4. だめなら差し戻す。main に入れる前なら、同じ PR に直しを足して 1 から

ほかの機能が main に入ったら、試している途中のブランチにも main を取り込んで確かめ直します。
データの保存の形が変わる機能は、反映の前に、本番のデータの写しで起動することも確かめます（サンドボックスのデータは本番と別なので）。

## はじめの用意（1回だけ）

前もって要るもの: この仕組みが入った版が本番で動いていること、アドレスをもう1つ（同じ VM を指す）、Discord の Redirects に `https://サンドボックスのアドレス/api/auth/discord/callback`。

1. ユーザーとグループを作る

   ```bash
   sudo groupadd --system gokko-switch
   sudo useradd --system --no-create-home --shell /usr/sbin/nologin gokko-sandbox
   sudo usermod -aG gokko-switch gokko-sandbox
   sudo install -d -m 755 /opt/gokko-sandbox
   ```

2. このフォルダのファイルを置く

   ```bash
   sudo install -m 755 gokko-switch /usr/local/sbin/
   sudo install -m 644 gokko-sandbox@.service gokko-switch.service gokko-switch.path gokko-switch-tick.service gokko-switch-tick.timer /etc/systemd/system/
   sudo install -m 644 gokko-switch.tmpfiles.conf /etc/tmpfiles.d/gokko-switch.conf
   sudo systemd-tmpfiles --create /etc/tmpfiles.d/gokko-switch.conf
   ```

   サービスの名前・フォルダ・ポートが `gokko-switch` の初めの値と違うときは、`/etc/gokko-switch.conf` に `MAIN_DIR=...` の形で書く。サービスの名前やフォルダは `gokko-sandbox@.service` の中にもある

3. `/etc/gokko-sandbox.env`（`chmod 600`）を作る。合言葉と管理キーは**本番と別のもの**にする。Discord の3つ（ClientId・ClientSecret・IdKey）は本番と同じ。IdKey が違うと、だれもログインできない

   ```
   Gokko__Password=
   Gokko__AdminKey=
   Gokko__DiaPassword=
   Gokko__KintaiKey=
   Gokko__Discord__ClientId=
   Gokko__Discord__ClientSecret=
   Gokko__Discord__IdKey=
   Gokko__Discord__RedirectUri=https://サンドボックスのアドレス/api/auth/discord/callback
   Gokko__Switch__MainUrl=https://本番のアドレス
   ```

4. 本番の `/etc/gokko.env` に足す

   ```
   Gokko__Switch__Dir=/run/gokko-switch
   Gokko__Switch__SandboxUrl=https://サンドボックスのアドレス
   ```

   本番のサービスにもグループを足す（`sudo systemctl edit gokko`）

   ```
   [Service]
   SupplementaryGroups=gokko-switch
   ```

   本番のサービスに `ProtectSystem=strict` などがあれば、`ReadWritePaths=-/run/gokko-switch/request` も足す

5. Caddy に足す。止まっている側のアドレスを開いた人に、理由が分かるようにする

   ```
   サンドボックスのアドレス {
       reverse_proxy 127.0.0.1:5100
       handle_errors {
           header Content-Type "text/html; charset=utf-8"
           respond "<meta charset=utf-8><p>サンドボックスは、いま動いていません。" 503
       }
   }
   ```

   本番のアドレスにも同じ `handle_errors` を「いま新機能を試しているため、本番を止めています。しばらくしてから開いてください。」で足す

6. 動かし始める（本番を起こし直すので、人がいないときに）。`gokko-sandbox@` は enable しない

   ```bash
   sudo systemctl daemon-reload
   sudo systemctl enable --now gokko-switch.path gokko-switch-tick.timer
   sudo systemctl restart gokko
   sudo systemctl reload caddy
   sudo gokko-switch status
   ```

## 載せる

1. 試すブランチで、本番と同じ作り方で publish して VM に送る。git に上げない変更（パッチ）があれば、本番と同じに当てる
2. 載せる。名前は英小文字・数字・`-` だけ。`--title` は帯と admin.html に出る

   ```bash
   sudo gokko-switch add route-ui /tmp/route-ui --title "進路の画面" --build abc1234 --client route-ui/261216_01
   ```

   `--client` を付けると、その exe だけが参加できる。クライアントに変更がない機能は付けなくてよい

3. admin.html の「本番とサンドボックスの切り替え」から切り替える。VM からなら

   ```bash
   sudo gokko-switch status
   sudo gokko-switch sandbox route-ui --connected 0
   sudo gokko-switch main --connected 0
   ```

   `--connected` は、`status` で見て確かめた人数。人数に入るのはクライアントでつながっている人だけで、ブラウザの画面だけの人は入らない

同じ名前でもう一度 `add` すると、サンドボックスで作ったデータ（名簿・運転整理の記録・臨時列車など）を残して入れ替わります。行路表はそのたびに本番のものに戻ります。

**本番に反映する前に `gokko-switch status` を見てください。** サンドボックスを動かしている間に本番のサービスを起こすと、サンドボックスが止まります。

## サンドボックス用のクライアント

1. `Gokko.Client/ServerAddress.Sandbox.cs`（git には上げない）に接続先を書く

   ```csharp
   namespace Gokko.Client;
   internal static partial class ServerAddress { private const string LocalUrl = "https://サンドボックスのアドレス"; }
   ```

2. 作る（`GokkoSandbox.exe` ができる）

   ```
   dotnet publish Gokko.Client -c Release -p:GokkoSandbox=route-ui -p:GokkoRelease=261216_01 -o 出力先
   ```

3. GitHub に**プレリリース**で置く。タグは `GokkoSandbox-route-ui-261216_01` の形（本番の `GokkoClientYYMMDD_NN` と同じ形にしない）

   **機能ごとに最新の1つだけ残し、終わったら消す。** 本番のクライアントの自動更新は、プレリリースも数えた新しい20件の中から本番の版を探すので、たまると見つからなくなる

## データ

| | 扱い |
|---|---|
| 名簿（社員番号・名前・入社年度・所属・Discord の紐づけ・役職） | 切り替えるたびに本番から写す |
| パスワード・ログインの合い札・行路の割り当て・出勤・申請 | 写さない。はじめての人の申請と紐づけは本番でする |
| 行路表・開く側の表・線路のデータ・声の部品 | 載せるときに本番から写す |
| 内線番号・行路表の選択・自動運転の見込み | はじめて載せるときだけ写す |
| 臨時列車・運転整理の記録・車両の日ごとの記録・無線の記録・ログ | 空で始める |
| 聞き取りのモデル（`Data/Kanaria`） | 大きいので写さない。要るときは手で置く |
