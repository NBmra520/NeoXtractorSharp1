# NeoXtractorSharp

[English](README.md) | [简体中文](README.zh-CN.md) | **日本語**

![.NET](https://img.shields.io/badge/.NET-11.0-512BD4)
![GitHub Actions Workflow Status](https://img.shields.io/github/actions/workflow/status/NeoXtractor/NeoXtractorSharp/self-contained-release.yml)
![License](https://img.shields.io/badge/license-AGPL--3.0-blue)

NetEase の NeoX ゲームエンジンが使用する NPK アーカイブから、ファイルを抽出・閲覧・変換するための C# / .NET ツールです。

本プロジェクトは [NeoXtractor](https://github.com/NeoXtractor/NeoXtractor) の C# リライト版です。パース処理の中核、CLI、デスクトップ GUI はすべて .NET で新規に実装されており、ゲーム固有のフォーマットはプラグイン側に置くため、コアは特定のゲームに依存しません。

本ツールはまだ初期段階です。協力を歓迎します！機能追加や不具合修正を行いたい場合は、お気軽に Pull Request を送るか、リポジトリを Fork してください。

## ダウンロード

最新版は [GitHub Releases](https://github.com/NeoXtractor/NeoXtractorSharp/releases) からダウンロードできます。

### 最新ビルド

正式リリースを待たずに最新ビルドを使いたい場合は、[Actions](https://github.com/NeoXtractor/NeoXtractorSharp/actions) タブで自動ビルドの一覧を確認できます。

使いたいビルドを開き、**Artifacts** セクションからダウンロードしてください。

## 使い方

### GUI

1. `NeoXtractor.Gui.exe`（または `dotnet run --project src/NeoXtractor.Gui`）を実行してデスクトップアプリを起動します。
2. ゲーム選択でゲームを指定します。この選択によって、パスマッピングとゲーム固有のデコードを担当するプラグインが決まります。
3. 一部のゲームの NPK（EXPK）は XOR キーや AES キーの設定が必要です。設定 JSON で指定するか、インストール済みプラグインのプリセットを使用してください。
4. NPK ファイルを開きます。

メインウィンドウはファイル一覧エリアとプレビューエリアの 2 つに分かれています。

ファイル一覧エリアでは次の操作ができます。

- 現在のゲーム / 設定を選択する

  ゲームを切り替えるたびに、読み込み済みのアーカイブはアンロードされます。

- アーカイブ内のエントリを絞り込む
- アーカイブのファイル一覧を表示する

選択したエントリを右クリックすると操作できます。現在できることは次のとおりです。

- 選択したエントリをすべて抽出する
- 選択したエントリを指定のビューアで開く（テクスチャ、オーディオ、ビデオ、メッシュ、Cocos、コード、16 進、PYC）
- 選択したエントリを元のバイト列のまま書き出す

### VFS パスの復元（WPK）

IDX/WPK アーカイブにはハッシュ化された名前が格納されています。ゲームが THFB 名テーブルと `path_index.bin` を提供している場合、GUI は開いたときに元の VFS パスを復元するため、エントリはハッシュではなく実際の名前で表示されます。復元は既定で有効です。テーブルが無い場合は名前はハッシュのままになります。

パスインデックスはコンパクトな `NXZ1` コンテナ（マジック、ビルド時刻、元サイズ、その後に Zstandard フレーム）で、内部の `NXTR` テーブルが `xxh32(相対パス, seed 163)` から元のパスへの対応を保持します。

### CLI

```bash
# 情報表示と一覧
neoxtractor-cli info    <archive>
neoxtractor-cli list    <archive> --filter *.png

# すべて、またはフィルタしたエントリを抽出
neoxtractor-cli extract <archive> -o out --filter *.png

# 単体ファイルの変換
neoxtractor-cli image   <texture|archive> -o out.png --ext png
neoxtractor-cli audio   <wem|bnk|fsb> -o out --target ogg
neoxtractor-cli nbs     <nbs> -o out.mkv --to mkv
neoxtractor-cli mesh    <mesh> --game identity_v -o out.gltf --format gltf
neoxtractor-cli bindict <pyc> -o out.txt --json

# インデックス用ツール
neoxtractor-cli pathindex  build <dir> -o path_index.bin
neoxtractor-cli wwiseindex info  <bin>
neoxtractor-cli selftest --vectors vectors.json
```

コマンドとオプションの一覧は `neoxtractor-cli --help` で確認できます。

主なオプション：

| オプション | 説明 |
| --- | --- |
| `--game <id>` | インストール済みプラグインが提供するゲーム設定を使用する |
| `--config <json>` | ゲーム設定 JSON（XOR/AES キー、名前マップ） |
| `--xor-key <uint>` | BASIC_XOR の復号キーを上書きする |
| `--filter <glob>` | ファイル名でエントリを絞り込む |
| `--raw` | 形式変換前のデータを書き出します。コンテナの復号や展開はすでに完了している場合があります。 |
| `--merge-counterpart` | 本体 / ホットアップデートの対応する IDX を重ねる（WPK のみ） |
| `--restore-paths` | THFB + `path_index.bin` から元の VFS パスを復元する（WPK のみ） |
| `--log-level <level>` | `Debug` / `Info` / `Warning` / `Error` / `Critical` |

一括書き出しで出力先が重複すると、書き出し順で最後のファイルが元の名前を保持します。それ以前のファイルには `skybox~76.mtl` のように番号が付きます。指定された出力先の既存ファイルは上書きされる場合があります。自動で付ける名前は既存のパスを避けます。

### 対応ゲーム

| ゲーム ID | ゲーム | プラグイン |
| --- | --- | --- |
| `identity_v` | Identity V（第五人格） | `IdentityV` + `IdentityV.Ui` |
| `eggyparty` | EggyParty（エッグパーティ） | `EggyParty` |
| `hpma` | Harry Potter: Magic Awakened | `Hpma` |
| `lifeafter` | LifeAfter（明日之后） | `LifeAfter` |
| `infla_new` | Infinite Lagrange - モバイル（果てなきラグランジュ） | `InflaNew` |
| `infla_pc` | Infinite Lagrange - PC（果てなきラグランジュ） | `InflaNew` |
| `infla_res` | Infinite Lagrange - Res（果てなきラグランジュ） | `InflaNew` |
| `omy_omrc` | Onmyoji（陰陽師） | `OmyOmrc` |
| `smc` | Super Mecha Champions（機動都市アルファ） | `Smc` |
| `stzb` | Infinite Borders | `Stzb` |
| `wj` | Westward Journey（西遊記） | `Wj` |
| `generic` | 汎用フォールバック | `Generic` |

`--game stzb` で NPK を開けます。ゲームのアセンブリは `assembly.npk`、ランタイムは `runtime.npk` にあります。NPK と同じディレクトリに `res/_all_res_file.bin` または `_all_res_file.bin` を置くと既知のパスを復元できます。`--raw` は NPK 展開直後の DLL を保持します。モデルの変換には `mesh model.mesh --game stzb --format gltf` を使用します。

`Infinite Borders - Res`（CLI: `--game stzb_res`）を選択し、Open から RES リソースフォルダーを開きます。単独の DLL や APK は開けません。Raw エクスポートは元のバイト列を保持します。 通常のエクスポートでは元の形式を先に確認し、既知の XOR を試した結果が対応形式の検証に通った場合だけデコードします。判定できないファイルは変更しません。

`info`、`list`、`extract` でフォルダーを開けます。デコーダーがない場合は元のデータを保持します。`infla_new` は単一ファイルにも対応し、既存の `infla_res` も利用できます。`--raw` で元のデータを出力します。

ゲームプラグインはコンストラクターまたは `Initialize` で `RegisterCapability<T>` を使って各機能を登録します。プラグイン自身が `IFolderArchiveProvider` を実装する場合も `RegisterCapability<IFolderArchiveProvider>(this)` を呼び出します。CLI コマンドは `IReadOnlyList<IGameCommand>`、パスの対応付けは `IGameMappingSupport` として登録します。旧プラグインは仮想プロパティとグローバル登録を移行し、現在の Core で再ビルドしてください。

## 開発

ビルドには [.NET 11 SDK](https://dotnet.microsoft.com/download) が必要です。動画再生には LibVLC を使用します。Windows と macOS では NuGet 経由でランタイムが入りますが、Linux ではシステムの `libvlc` をインストールしてください。

1. ソリューションをビルドする

```bash
dotnet build NeoXtractor.slnx -c Release
```

2. GUI を実行する

```bash
dotnet run --project src/NeoXtractor.Gui -c Release
```

3. CLI を実行する

```bash
dotnet run --project src/NeoXtractor.Cli -c Release -- list <archive>
```

プラグインプロジェクトはビルド時に出力先の `plugins/` フォルダへコピーされ、実行時に読み込まれます。そのためホストがコンパイル時に参照することはありません。

リポジトリ構成：

```
src/
  NeoXtractor.Core/             アーカイブ読み込み、デコーダ、マッピング契約
  NeoXtractor.Cli/              コマンドラインのエントリポイント
  NeoXtractor.Gui/              Avalonia デスクトップアプリとビューア
  NeoXtractor.Gui.Abstractions/ デスクトップ拡張の契約
  NeoXtractor.Plugin/           ゲーム別プラグインと Identity V デスクトップ拡張
```

コードを変更する前に [AGENTS.md](AGENTS.md) を読んでください。アーキテクチャの境界、コーディングとコメントの規約、変更手順が定義されています。

## 質問がありますか？

[issue tracker](https://github.com/NeoXtractor/NeoXtractorSharp/issues) で issue を作成してください。

## 謝辞

**NeoX は NetEase が自社開発したゲームエンジンです。**

**NeoXtractor は NetEase とは一切関係ありません。**

本ツールは学習・研究目的に限定されます。

サードパーティ製コンポーネントはそれぞれのライセンスに従います。詳細は [`licenses/`](licenses)（LibVLC LGPL-2.1-or-later、ww2ogg）を参照してください。本プロジェクト自体は [AGPL-3.0](LICENSE) で公開されています。

Platinum ADPCM デコーダーは [vgmstream](https://github.com/vgmstream/vgmstream) の実装を参考にしています。GUI と CLI の両方に [vgmstream のライセンス](licenses/LICENSE.vgmstream.txt) を同梱しています。
