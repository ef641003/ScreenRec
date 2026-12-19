# 同梱しているソフトウェア

## FFmpeg

`ffmpeg` フォルダーの中身は、FFmpeg プロジェクトのソフトウェアを BtbN 氏がビルドしたもの（GPL 版・共有ライブラリ形式）です。
ScreenRec は FFmpeg を別のプログラムとして起動して使っています。

- ライセンス: GNU General Public License（`ffmpeg\LICENSE.txt` を参照）
- 入手元のビルド: https://github.com/BtbN/FFmpeg-Builds/releases （`ffmpeg\BUILD.txt` に使ったファイル名を記載）
- FFmpeg のソースコード: https://ffmpeg.org/download.html
- ビルドに使われたスクリプトとパッチ: https://github.com/BtbN/FFmpeg-Builds

## NAudio

音声の取り込み（WASAPI）に NAudio を使っています。

- ライセンス: MIT License
- https://github.com/naudio/NAudio

```
Copyright 2020 Mark Heath

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software,
and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions
of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO
THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,
TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## .NET

アプリには .NET ランタイム（Microsoft、MIT License）を同梱しています。https://github.com/dotnet/runtime
