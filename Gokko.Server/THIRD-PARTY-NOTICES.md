# 使っている外の部品

## LibNMeCab・LibNMeCab.IpaDicBin（Gokko.Server）

- 用途: 列車無線の聞き取りの文を読み（かな）に直し、駅名を読みの近さで拾う
- ライセンス: GPL-2.0-or-later OR LGPL-2.1-or-later。Gokko は LGPL-2.1 として、NuGet の DLL のまま使い、手を加えていない
- 入手先: https://www.nuget.org/packages/LibNMeCab ・ https://github.com/komutan/NMeCab

## IPADIC（LibNMeCab.IpaDicBin に入っている辞書）

- 著作権: Nara Institute of Science and Technology (NAIST)
- ライセンス: 辞書と一緒に置かれる `IpaDic/COPYING` のとおり（サーバーの発行物の `IpaDic` フォルダーに入る）
