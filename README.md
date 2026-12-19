# ScreenRec

Windows 向けの画面レコーダーです。画面全体・ウィンドウ・選んだ範囲を、PC の音やマイクと一緒に MP4 で録画します。

## 使い方

1. 配布の zip を展開し、`ScreenRec` フォルダーの中の `ScreenRec.exe` を起動します（インストールは不要です）。
2. 「録画するもの」で、画面全体・ウィンドウ・範囲指定のどれかを選びます。
3. 「音声」で、PC の音とマイクを録音するかを選びます。
4. 「録画を開始」を押します。止めるときは同じボタン（「録画を停止」）を押します。
5. 録画は「保存先」のフォルダーに `rec_年月日_時分秒.mp4` の名前で保存されます。

うまく録画できないときは、右下の「動作チェック…」を押してください。短い録画を何本か行い、
取り込み方法・エンコーダー・音声ごとの結果を一覧にします。

## 画質のプリセット

| 名前 | 内容 | 向いている用途 |
|---|---|---|
| 標準 | 30 コマ/秒・標準 | 操作説明や手順の動画 |
| なめらか | 60 コマ/秒・標準 | 動きの速い映像 |
| 長時間 | 15 コマ/秒・軽量・1080p に収める | 1 時間を超える会議や打ち合わせ |
| クリップ | 30 コマ/秒・高画質 | ブログや SNS に載せる短い動画 |

## フォルダーの中身

| 場所 | 内容 |
|---|---|
| `ScreenRec.exe` | アプリ本体 |
| `ffmpeg\` | 録画と変換に使う FFmpeg（同梱） |
| `data\settings.json` | 設定（初回の起動時に作られます） |
| `data\logs\` | ログと動作チェックの結果 |

アプリを消すときは、フォルダーごと削除してください。レジストリなど、ほかの場所には何も書き込みません。

## しくみ

- 画面の取り込みとエンコードは FFmpeg が行います。取り込み方法は、使えるものを上から順に自動で選びます
  （Desktop Duplication → Windows.Graphics.Capture → GDI）。エンコーダーも同様です（NVENC → AMF → QSV → x264）。
- 音声はアプリが WASAPI で取り込み、FFmpeg に渡します。映像と音声には録画開始からの時刻を共通で付けるので、
  長時間の録画でも音がずれていきません。
- 録画中は、数秒ごとにディスクへ書き込みます。録画の途中でアプリや PC が止まっても、次に起動したときに
  止まる直前までを MP4 として救い出せます。

## 開発

- `src/ScreenRec.Core` … 録画エンジン（FFmpeg の指定の組み立て、音声の時刻合わせ、動作チェック）
- `src/ScreenRec.App` … 画面（WPF）と WASAPI の取り込み
- `tests/ScreenRec.Tests` … 自動試験（外部パッケージなし）
- `tools/` と `.github/workflows/build.yml` … GitHub Actions でのビルド・試験・配布物の作成

`main` に push すると GitHub Actions がビルドと試験を行い、成功すると `build-番号` のタグで Releases に zip を置きます。
各回のログは `ci-logs` ブランチに上書きで保存されます。

試験の実行（.NET 10 SDK と FFmpeg が必要）:

```
dotnet run --project tests/ScreenRec.Tests -- --category unit
dotnet run --project tests/ScreenRec.Tests -- --category ffmpeg
dotnet run --project tests/ScreenRec.Tests -- --category windows
```
