# 使っている外の部品

## LibNMeCab・LibNMeCab.IpaDicBin（Gokko.Server）

- 用途: 列車無線の聞き取りの文を読み（かな）に直し、駅名を読みの近さで拾う
- ライセンス: GPL-2.0-or-later OR LGPL-2.1-or-later。Gokko は LGPL-2.1 として、NuGet の DLL のまま使い、手を加えていない
- 入手先: https://www.nuget.org/packages/LibNMeCab ・ https://github.com/komutan/NMeCab

## IPADIC（LibNMeCab.IpaDicBin に入っている辞書）

- 著作権: Nara Institute of Science and Technology (NAIST)
- ライセンス: 辞書と一緒に置かれる `IpaDic/COPYING` のとおり（サーバーの発行物の `IpaDic` フォルダーに入る）

## DotGothic16（Gokko.Server の wwwroot/fonts、Gokko.Client の exe）

- 用途: 車両モニターの画面の文字
- 著作権: Copyright 2020 The DotGothic16 Project Authors (https://github.com/fontworks-fonts/DotGothic16)
- ライセンス: SIL Open Font License 1.1。本文は `wwwroot/fonts/OFL.txt`（クライアントの exe にも埋め込み、モニターのメニューの説明で読める）
- 入手先: https://github.com/fontworks-fonts/DotGothic16 。フォントのファイルには手を加えていない

## QRCoder（Gokko.Server、Gokko.Client）

- 用途: 車両モニターを端末につなぐときの QR コード
- ライセンス: MIT。NuGet の DLL のまま使い、手を加えていない。本文は下のとおり
- 入手先: https://www.nuget.org/packages/QRCoder

```
The MIT License (MIT)

Copyright (c) 2013-2025 Raffael Herrmann
Copyright (c) 2024-2025 Shane Krueger

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software is furnished to do so,
subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS
FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER
IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```
