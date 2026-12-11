# fnexportAPI

重複ルートを削除し、68から53のHTTP操作に統合しました。[旧URLの移行先](docs/endpoint-migration.md)、[エンドポイント一覧](docs/endpoints.md)、[検証方法と測定結果](docs/response-performance.md)を参照してください。

**Fortnite のアセットを HTTP API として取得・検索・エクスポートする Web API**

**日本語** | [English](README.en.md)

[`CUE4Parse`](https://github.com/FabianFG/CUE4Parse) を利用して、Fortnite の最新マニフェストを取得し、
必要な pak／チャンクを Epic CDN からストリーミングします。解析したアセットは JSON・PNG・音声として
HTTP で公開され、全エンドポイントを Swagger UI から確認・実行できます。

## 主な機能

| 機能 | 内容 |
|---|---|
| アセットエクスポート | `.uasset`／`.umap` を JSON、テクスチャを PNG、サウンドを音声として返却 |
| ローカライズ | `lang=ja` などを指定してローカライズ済み文字列を取得。Key からの対訳取得と表示文字列からの逆引きにも対応 |
| テーブルの CSV 出力 | DataTable／CurveTable を表計算ソフトでそのまま開ける CSV として取得 |
| アイテム・コスメ検索 | アイテムのプロパティ、コスメ情報、アイコン、OfferCatalog を抽出 |
| 全文検索 | パス・ファイル名だけでなく、読み込み済みアセットの内容も検索（結果は既定 24 時間キャッシュ） |
| FModel バックアップ | 現在のビルドのファイル一覧を FModel の `.fbkp` 形式で配信 |
| 自動アップデート | 起動時に GitHub Releases API を確認し、確認プロンプト（y/n）を経て適用・再起動 |
| AES／マニフェスト監視 | 新しいビルド・復号鍵・`.usmap` をバックグラウンドで自動反映 |
| バージョン指定 | エクスポート・検索・PAK・ローカライズ・コスメ・INI の各エンドポイントに `version` を付けて、1つ前のバージョンの内容を取得 |
| 変更リスト | ビルド間で追加・削除・変更されたファイルパスと、ファイル内の変わった行を配信 |
| API ドキュメント | 日本語・英語対応の Swagger UI と OpenAPI JSON |

## 目次

- [必要なもの](#必要なもの)
- [起動・ビルド](#起動ビルド)
- [環境変数](#環境変数)
- [API エンドポイント](#api-エンドポイント)
- [RAD Audio デコーダ](#rad-audio-デコーダradadecoderradadecoder-cs)
- [Swagger / OpenAPI](#swagger--openapi)

## 最短で起動する

1. [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) をインストールします。
2. リポジトリ直下の起動スクリプトを実行します（Windows はダブルクリックでも可）。

```bash
run.bat              # Windows
./run.sh             # Linux / macOS
```

起動後、[http://localhost:3849/swagger](http://localhost:3849/swagger) を開いて API を試せます。

- ポートを変える: `run.bat 5000`／`./run.sh 5000`
- Debug ビルドで起動: `run.bat 5000 Debug`
- Oodle・zlib-ng のネイティブライブラリ、マニフェスト、`.usmap` は初回起動時に自動で取得されます
  （手元のファイルを使いたい場合は[必要なもの](#必要なもの)を参照）。
- `libs/`・`mappings/`・`chunk_cache/`・`build_history/` などのデータは、どこから起動しても
  **リポジトリ直下**にまとめて保存されます（`PROJECT_ROOT` で変更可能）。

## 必要なもの

### 1. Oodle 圧縮ライブラリ

Fortnite の pak は Oodle 圧縮を使うため、**Oodle ネイティブライブラリ**が必要です。

Unreal Engine のインストール（または FModel などのツール）から入手してください:

- **Windows**: `oo2core_9_win64.dll`
- **Linux**: `liboo2corelinux64.so.9`

以下の順で探索されます（いずれかで配置可能）:

**方法A — 実行ファイル／ビルド出力の隣に置く**
```bash
# Windows
copy oo2core_9_win64.dll FortnitePorting/bin/Debug/net10.0/

# Linux
cp liboo2corelinux64.so.9 FortnitePorting/bin/Debug/net10.0/
```

**方法B — プロジェクトの `libs/` ディレクトリに置く**
```bash
mkdir -p libs
copy oo2core_9_win64.dll libs/      # Windows
cp liboo2corelinux64.so.9 libs/     # Linux
```

**方法C — 環境変数でパスを指定する**
```bash
# Windows
set OODLE_DLL_PATH=C:\path\to\oo2core_9_win64.dll

# Linux
export OODLE_DLL_PATH=/path/to/liboo2corelinux64.so.9
```

> 同じ探索ルールが `zlib-ng2.dll`（Windows）／`libz-ng.so`（Linux）にも適用されます。

### 2. RAD Audio デコードライブラリ（任意 — RADA → WAV 変換にのみ必要）

最近の Fortnite サウンドの多くは **RADA**（RAD Audio）形式です。RADA を WAV に変換するには
ネイティブの RAD Audio デコードライブラリ（`rada_decode.dll`）が必要です。Oodle と同様に
（実行ファイルの隣、`libs/`、または `RADA_DLL_PATH`）で解決され、以下のいずれかの名前に対応します:
`rada_decode`、`radaudio`（Windows は `.dll`、Linux は `lib*.so`）。

このライブラリは本リポジトリに同梱されています（`libs/rada_decode.dll`）。Unreal Engine 5.6 に
同梱の RAD Audio デコーダ（`Engine/Source/Runtime/RadAudioCodec/SDK`）を薄いシムでラップして
ビルドしたものです。再ビルドする場合は [`RADADecoder/shim/build.bat`](RADADecoder/shim/build.bat)
を実行してください（VS 2022 と UE 5.6 のインストールが必要。Fortnite 固有のインライン「SEEK」
チャンク除去をシム側で行っています）。

ライブラリが**無くても** API は動作します。`audio=true` は変換に失敗せず**生の RADA
ストリーム**を HTTP 200 で返し、レスポンスヘッダ `X-Audio-Decoded: false` で未変換であることを
示します。その他の形式（PCM／ADPCM → WAV、BINKA、OPUS、OGG、WEM、AT9）は常に配信されます。

## 起動・ビルド

### ローカル（開発）

```bash
run.bat                                                   # または ./run.sh
dotnet run --project FortnitePorting                      # スクリプトを使わない場合（どのフォルダからでも可）
```

既定で `http://0.0.0.0:3849` を待ち受けます（`PORT` 環境変数で変更可能）。
**http://localhost:3849/swagger** を開くと全エンドポイントを確認・実行できます。
ルート `/` は `/swagger` へリダイレクトします。

### 単一の自己完結型 `.exe` をビルド（Windows）

このプロジェクトは、**ランタイム・全マネージド依存・ネイティブライブラリを1つの実行ファイル**に
まとめて発行するよう設定されています:

```bash
build.bat
```

出力:

```
FortnitePorting/bin/Release/net10.0/FortnitePorting.exe
```

> Oodle／zlib-ng／RAD Audio のネイティブライブラリは実行時に取得されるため、exe には
> 同梱されません。`oo2core_9_win64.dll`・`zlib-ng2.dll`（および任意で RAD Audio ライブラリ）を
> `FortnitePorting.exe` の隣に置いてください。

### Docker

```bash
docker build -t fnexportapi .
docker run -p 3849:3849 \
    -v fnexport-libs:/app/libs \
    -v fnexport-manifest:/app/manifest \
    -v fnexport-cache:/app/chunk_cache \
    -v fnexport-mappings:/app/mappings \
    -e PROJECT_ROOT=/app \
    fnexportapi
```

## 環境変数

| 変数 | 既定値 | 説明 |
|---|---|---|
| `PORT` | `3849` | 待ち受けポート。 |
| `PROJECT_ROOT` | (自動) | `libs/`・`manifest/`・`chunk_cache/`・`mappings/`・`build_history/` などを置くルート。未指定時は、ソースから起動していればリポジトリ直下、配布版の exe なら exe と同じフォルダ。Docker では `/app`。 |
| `OODLE_DLL_PATH` | – | Oodle ネイティブライブラリの明示パス。 |
| `RADA_DLL_PATH` | – | RAD Audio デコードライブラリの明示パス（RADA → WAV を有効化）。 |
| `USMAP_PATH` | – | 読み込む `.usmap` の明示パス。指定時はそのファイルを使用（**存在しなければ最新版を自動ダウンロード**）。 |
| `SKIP_MAPPING` | `false` | `.usmap` マッピングのロードを完全にスキップ（省メモリ。一部アセットはデシリアライズ不可に）。 |
| `LOAD_ALL_VFS` | `false` | 厳選サブセットではなく全 VFS ファイルをマウント。 |
| `SEARCH_THREADS` | (CPU数) | 内容検索の並列スキャン数。既定は論理 CPU 数（全コア活用）。 |
| `CONTENT_CACHE_MB` | ヒープ上限の1/4 | 内容検索で読み込んだ解凍バイトのキャッシュ上限（MB）。`0` で無効化、`unlimited` で上限なし。どの設定でも、ヒープ使用率が65%を超えると追加を止め、75%を超えると解放します。 |
| `SEARCH_CONTENT_CACHE_MINUTES` | `1440`（24時間） | 内容検索（`/api/v1/search?target=content`）の同一クエリ結果を保持する分数（スライディング）。`0` でキャッシュ無効。 |
| `SEARCH_PATH_CACHE_MINUTES` | `1440`（24時間） | パス検索（`/api/v1/search`）の同一クエリ結果を保持する分数（スライディング）。`0` でキャッシュ無効。 |
| `SEARCH_CACHE_MAX_MINUTES` | `10080`（7日） | 検索結果キャッシュの絶対上限。連続ヒットしても、この時間を超えたエントリは破棄されます。 |
| `HOTFIX_CLOUDSTORAGE_URL` | `https://api.fljpapi.jp/api/v2/cloudstorage` | `hotfix=true` で読み込む cloudstorage 一覧のURL。各ファイルは `{URL}/{uniqueFilename}` から取得します。 |
| `HOTFIX_CACHE_MINUTES` | `10` | ホットフィックスの一覧を確認し直すまでの分数。 |
| `HOTFIX_CACHE_DIR` | `<PROJECT_ROOT>/hotfix_cache` | ダウンロードしたホットフィックス設定ファイルの保存先。再起動後も再利用します。 |
| `HOTFIX_DISK_CACHE` | `true` | `false` でディスクキャッシュを無効化（毎回ダウンロード）。 |
| `AESFINDER_PATH` | (未設定) | `/api/v1/aes` で使う外部 AesFinder ツールのパス（`.exe`／`.dll`／それを含むディレクトリ可）。未設定時は実行ファイルと同じフォルダの `AesFinder.exe`（自動アップデートで差し替えられるもの）、無ければ `D:\AesFinder-main\...\AesFinder.exe` を使います。 |
| `AESFINDER_AUTO` | `true` | バックグラウンドで AesFinder により MainAES を自動抽出・投入（**main 鍵が未適用の時のみ**動作。`false` で無効）。 |
| `BUILD_HISTORY_KEEP` | `2` | マニフェストを保管しておくビルド数。既定の `2` は「現在のビルド + 1つ前」で、これを超えた古いビルドのデータはアップデート時に自動削除されます（記録済みの変更リストは残ります）。 |
| `HISTORICAL_BUILDS_MAX` | `1` | 旧ビルドを同時にマウントできる数。1ビルド分のマウントは数GBのメモリを使うため、超過分は最終利用が古いものから解放されます。 |
| `HISTORICAL_BUILD_IDLE_MINUTES` | `30` | マウントした旧ビルドを未使用のまま保持する分数。経過後は自動で解放されます。`0` で自動解放を無効化。 |
| `LOCAL_GAME_DIR` | – | このPCにインストール済みの Fortnite／UEFN のディレクトリ。`dir` を省略したときの既定になります（未指定でも Epic Games Launcher の記録と既定のインストール先から自動検出します）。 |
| `LOCAL_BUILDS_MAX` | `1` | ローカルのビルドを同時にマウントできる数。1ビルド分で数GBのメモリを使うため、超過分は最終利用が古いものから解放されます。 |
| `LOCAL_BUILD_IDLE_MINUTES` | `30` | マウントしたローカルビルドを未使用のまま保持する分数。経過後は自動で解放されます。`0` で自動解放を無効化。 |
| `AUTO_UPDATE` | (未設定) | `true` = 確認せず常に更新／`false` = GitHub へ一切アクセスしない／**未設定 = 更新がある時だけ起動時に y/n を尋ねる**。 |
| `UPDATE_CHECK_ONLY` | `false` | 新しいリリースを通知するだけで、適用しません。 |
| `UPDATE_RESTART` | `true` | 差し替え後に自動で再起動。`false` の場合は差し替えのみで、起動は手動になります。 |
| `UPDATE_REPO` | `Fortniteleakjp/fnexportAPIv2` | リリースを取得する `owner/name`（フォーク運用向け）。 |
| `BUILD_API_URL` | `https://fljpapi.jp/api/v2/build/Windows` | 「今どのビルドが配信中か」を問い合わせる先。ミラーへ向けたいときに指定します。 |
| `GITHUB_TOKEN` | – | 任意。GitHub API の匿名レート制限（60回/時）を緩和します。 |

> **マッピング（.usmap）の挙動**: 既定では `.usmap` マッピングを読み込みます。`USMAP_PATH` 指定時かつファイルが存在すればそれを使用し、**それ以外（未指定／指定ファイルが無い）の場合は最新版を自動ダウンロード**します（取得失敗時は既存のローカルファイルにフォールバック）。どうしても入手できない場合のみ、起動を失敗させずにスキップします（マッピング無しでは一部アセットがデシリアライズできません）。`SKIP_MAPPING=true` で明示的に無効化できます。

> **自動更新（再起動不要）**:<br>・**新しい復号鍵**: 約30秒ごとにローカルの `/api/v1/aes/keys` を取得し、**GUID 一致**で必要な鍵を投入 → 対応する pak を自動マウントします（pak名に依存しません）。このエンドポイントが現在のアーカイブと外部キー情報を集約します。<br>・**新しいビルド**: 約30秒ごとにビルド情報をポーリングし、ビルド／マニフェストの変化を検出するとマニフェストを再取得したうえで、**旧ビルドの VFS をすべて破棄し、新マニフェストから全 VFS（utoc/pak）を登録・マウントし直します**（再起動と同じ処理）。アップデートでは既存の `pakchunk*.utoc/.ucas` が同名のまま中身ごと差し替わるため、追加分だけをマウントすると旧ビルドの内容を配信し続けてしまいます。再構築中は他のエンドポイントが `503`（`Retry-After: 30`）を返し、完了後は旧ビルド由来のキャッシュ（レスポンス／検索／ローカライズ）も全消去されます。新規の暗号化 pak は鍵が届いた時点で上記のAES監視によりマウントされます。<br>・**マッピング(.usmap)**: 新ビルド検出時に**新ビルド用の最新 .usmap を自動再取得し、ホットスワップ**します（`USMAP_PATH` でファイルを固定している場合はそれを維持）。<br>これらはすべてプロセスの自動再起動なしで行われます（外部APIが新ビルドの鍵・マッピングを配信するまでの間は、その新規コンテンツのみ未対応となり、配信され次第自動で反映されます）。

> **起動時にビルド情報が取れないとき**: ビルド API が一時的に落ちている（`503` など）場合は数秒おきに5回まで再試行します。
> それでも取れない場合は**起動を諦めず、`build_history/` に残っている最新のビルドをマウントして起動します**
> （マニフェストさえあれば pak は Epic の CDN から読めるため、内容の欠けた状態にはなりません）。
> 以降のポーリングでビルド API が復旧しだい、**再起動なしでライブビルドへ切り替わります**。
> アーカイブが1つも無い場合だけは起動できないため、その旨を1行で表示して終了します。

## API エンドポイント

ベース URL: `http://localhost:3849`

### エンドポイント一覧

| 用途 | 入口 |
|---|---|
| 仮想ファイル一覧 | `/api/v1/files` |
| パス・内容検索 | `/api/v1/search`（`target=path` または `content`） |
| アセット出力・一括出力・音声情報・表データ | `/api/v1/export` |
| アイテムのプロパティ | `/api/v1/items/properties`（`path` で1件を指定） |
| コスメ一覧・検索・ID取得・アイコン | `/api/v1/cosmetics` |
| PAK情報・PAK内ファイル | `/api/v1/paks` |
| INI一覧・設定値 | `/api/v1/config` |
| ローカライズ | `/api/v1/localization` |
| AES取得・投入・抽出 | `/api/v1/aes` |
| マッピング生成・管理 | `/api/v1/mappings` |
| ビルド状態・再読み込み | `/api/v1/build` |
| 履歴ビルド・ローカルインストール | `/api/v1/versions`、`/api/v1/local` |
| 差分・計算ジョブ | `/api/v1/changes` |
| バックアップ | `/api/v1/backup`（`format=json` または `fbkp`） |
| 更新状態・更新 | `/api/v1/update` |

全53操作のHTTPメソッド・パス・ソースは [エンドポイント一覧](docs/endpoints.md) に記載しています。

> **CORS**: すべてのオリジンからの呼び出しを許可しています（任意のオリジン／メソッド／ヘッダ）。
> 音声診断ヘッダ（`X-Audio-Format` / `X-Audio-Decoded` / `X-Rada-Native-Decoder`）と
> `Content-Disposition`、バックアップ診断ヘッダ（`X-Backup-Entries` / `X-Backup-Version`）、
> ホットフィックス診断ヘッダ（`X-Hotfix-Status` / `X-Hotfix-Applied`）、
> アイコン診断ヘッダ（`X-Icon-Source` / `X-Icon-Name`）はブラウザから読めるよう公開されています。

### アセットエクスポート — `/api/v1/export`

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/export?path={path}&image={bool}&audio={bool}&lang={code}&hotfix={bool}` | アセットをエクスポート。既定は JSON で、全エクスポートを `jsonOutput` 配列に返します。Unrealの通常プロパティ名は元の大文字・小文字を保持し、ローカライズ文字列のキーのみ FortniteAPI と同じ `namespace`・`key`・`sourceString`・`localizedString` にします。`hash` はその配列の UTF-8 JSON の SHA-256、`entries` は件数、`bytes` は同JSONのバイト数です。`image=true` でテクスチャを PNG、`audio=true` でサウンドを音声、`lang` でローカライズ（例: `ja`）、`hotfix=true` で[ホットフィックス適用済みの内容](#ホットフィックス適用--hotfixtrue)を返します。**`image=true` でも対象がテクスチャでない場合は自動的に JSON を返します。** |
| `GET /api/v1/export/audioinfo?path={path}` | サウンドアセットの形式や WAV 変換可否を、バイナリを返さずに報告。 |
| `GET /api/v1/export/datatable?path={path}&format={csv\|json}&rows={csv}&delimiter={d}&flatten={bool}&bom={bool}&download={bool}&hotfix={bool}` | DataTable／CurveTable を[CSV として取得](#datatablecurvetable-の-csv-出力)。 |

#### ホットフィックス適用 — `hotfix=true`

Fortnite は pak に焼き込まれた値をそのまま使うのではなく、cloudstorage の設定ファイルで
DataTable／CurveTable の中身や表示テキストを上書きしてから実行します。
`hotfix=true` を付けると、その上書きを適用した JSON（＝実際にゲームが動いている値）を返します。
既定は `false` で、その場合は従来どおり pak の内容をそのまま返します。

読み取るセクションは 2 つです:

- `[AssetHotfix]` — DataTable／CurveTable／CurveFloat の中身の書き換え（アセット単位）。
- `[/Script/FortniteGame.FortTextHotfixConfig]` — `+TextReplacements=` による FText の差し替え（namespace と key で一致するテキストすべて）。

対象ファイルは `https://api.fljpapi.jp/api/v2/cloudstorage` の一覧に載っている**すべての**ファイルです
（`[AssetHotfix]` は `DefaultGame.ini` だけでなく `DefaultBlastberryGame.ini` や `IOS_Game.ini` などにもあり、
`+TextReplacements=` は `PS5_Game.ini` などプラットフォーム別ファイルにもあります）。
取得内容は既定で 10 分キャッシュされ、内容が変わるとレスポンスキャッシュも自動的に無効化されます。

##### キャッシュ

ダウンロードしたファイルは `hotfix_cache/` に保存され、**再起動しても再ダウンロードしません**。
cloudstorage の `uniqueFilename` は再アップロードのたびに変わるため、キャッシュは内容アドレス方式になり、
古い内容が居座ることはありません（更新されたファイルだけが新しい名前で降ってきます）。

- 一覧（`listing.json`）も保存するので、**cloudstorage に到達できない状態で起動しても**キャッシュだけでホットフィックスを提供できます。
- 読み込み時にサイズと SHA-256 を照合し、壊れていれば自動的に取り直します。
- 一覧から消えたファイルは自動削除されます。

| | 所要時間 | ダウンロード |
|---|---|---|
| 初回（キャッシュ無し） | 約 5.1 秒 | 62 ファイル |
| 2回目以降（キャッシュ有り） | 約 0.08 秒 | 0 ファイル |

| 環境変数 | 既定値 | 説明 |
|---|---|---|
| `HOTFIX_CLOUDSTORAGE_URL` | `https://api.fljpapi.jp/api/v2/cloudstorage` | 一覧のURL。各ファイルは `{URL}/{uniqueFilename}` から取得します。 |
| `HOTFIX_CACHE_MINUTES` | `10` | 一覧を確認し直すまでの分数（メモリ上の索引の保持時間）。 |
| `HOTFIX_CACHE_DIR` | `<PROJECT_ROOT>/hotfix_cache` | ダウンロードしたファイルの保存先。 |
| `HOTFIX_DISK_CACHE` | `true` | `false` にするとディスクキャッシュを使わず毎回ダウンロードします。 |

対応している書き換えは次のとおりです:

| 行 | 動作 |
|---|---|
| `+CurveTable=Path;RowUpdate;Row;KeyTime;Value` | 指定行のカーブの、そのキー時刻の値を書き換え（無ければキーを挿入）。 |
| `+CurveTable=Path;TableUpdate;"[{...}]"` | カーブテーブルの全行を置き換え。 |
| `+DataTable=Path;RowUpdate;Row;Property;Value` | 指定行の1プロパティを書き換え。構造体リテラル `(X=1,Y=3)` はメンバー単位でマージします。 |
| `+DataTable=Path;AddRow;"{...}"` | JSON で指定した行を追加。 |
| `+DataTable=Path;TableUpdate;"[{...}]"` | データテーブルの全行を置き換え。 |
| `+CurveFloat=Path;CurveUpdate;"{...}"` | `UCurveFloat` のカーブを置き換え。 |
| `+TextReplacements=(Category=…, Namespace="", Key="…", NativeString="…", LocalizedStrings=(("ja","…"),…))` | 同じ namespace・key を持つ FText の `SourceString` を `NativeString` に、`LocalizedString` をリクエストの `lang` に対応する訳文に差し替え。 |

pak に存在しない行への `RowUpdate` はゲームと同じく無視し、レスポンスで `rowNotFound` として報告します。

テキスト差し替えはアセット単位ではなく、書き出した JSON 中の FText すべてを namespace と key で照合します。
`.locres` によるローカライズの**後**に適用するため、ホットフィックスがある文字列は locres より優先されます。
`lang` に完全一致する訳文が無い場合は、同じ言語の別地域（`pt` → `pt-BR`）、`en`、`NativeString` の順にフォールバックします。
同じ key が複数ファイルにある場合（プラットフォーム別の文言など）は、ファイル名順で最後のものを採用します。

例（冒頭のカーブを `0.0 → 1.0` に書き換えるホットフィックス）:
```
http://localhost:3849/api/v1/export?path=/SpriteBoons_Ch7S4/DataTables/SpriteBoons_Ch7S4GameData&lang=ja&hotfix=true
```

レスポンスの形は `hotfix` の有無で変わりません。`hash`・`entries`・`bytes`・`jsonOutput` の
通常のレスポンスのまま、`jsonOutput` の中身だけがホットフィックス適用後の値になります
（`hash` も適用後の JSON から計算されます）。

適用状況はヘッダで確認できます:

- `X-Hotfix-Status` — `applied`（1件以上書き換えた）／`none`（書き換えなし。該当ホットフィックスが無いか、対象行が pak に存在しない）／`unavailable`（cloudstorage に到達できず）。
- `X-Hotfix-Applied` — 実際に適用された件数。

cloudstorage に到達できない場合でもエクスポート自体は失敗させず、pak のままの内容を
`X-Hotfix-Status: unavailable` を付けて返します（この応答はキャッシュしません）。
`POST /api/v1/export/batch` でもリクエストボディの `hotfix` で同じ指定ができます。

#### 音声出力

`audio=true` は `USoundWave` または Wwise（`UAkMediaAssetData`）アセットをデコード／配信します:

| 元の形式 | 出力 | Content-Type |
|---|---|---|
| PCM／ADPCM | WAV（RIFF/WAVE をそのまま） | `audio/wav` |
| RADA | RAD Audio ライブラリがあれば WAV、無ければ生の `.rada` ストリーム | `audio/wav` / `audio/x-rada` |
| BINKA／OPUS／OGG／WEM／AT9 | 生のエンコード済みストリーム | `audio/x-binka`、`audio/opus`、`audio/ogg`、`audio/x-wwise`、`audio/x-at9` |

レスポンスヘッダで結果がわかります:

- `X-Audio-Format` — 元の音声形式（例: `RADA`）。
- `X-Audio-Decoded` — WAV に変換できたら `true`、生ストリームを返したら `false`。
- `X-Rada-Native-Decoder` — `available` / `unavailable`。

例:
```
http://localhost:3849/api/v1/export?path=FortniteGame/Content/.../MySound.uasset&audio=true
```

#### DataTable/CurveTable の CSV 出力

`GET /api/v1/export/datatable?path={path}` は `UDataTable`／`UCurveTable`（`UCompositeDataTable` などの
派生も含む）を CSV にして返します。JSON を自分で整形せずに、そのまま Excel や Google スプレッドシートで
開けます。

- **DataTable**: 1 行 = 1 ロウ。先頭列は `RowName`、以降は全ロウのプロパティの和集合（初出順）です。
  ネストした構造体は `Name.SourceString` のようにドット区切りの列へ展開されます（`flatten=false` で
  ネスト値をそのまま JSON 文字列として 1 セルに収めます）。配列は常にコンパクトな JSON のままです。
- **CurveTable**: 1 行 = **カーブのキー 1 個**（縦持ち）。列は `RowName`／`time`／`value` に続いて
  キーの各フィールド（`InterpMode` など）、さらにカーブ自体のプロパティが `Curve.` 接頭辞で並びます。
  キーが 0 個のロウも 1 行だけ出力されるため、ロウ名が失われません。

| パラメーター | 既定 | 内容 |
|---|---|---|
| `format` | `csv` | `json` を指定すると同じ表を `columns` と `rows` の構造化 JSON で返します。 |
| `rows` | （全ロウ） | 取得するロウ名のカンマ区切り。大文字小文字は区別しません。 |
| `delimiter` | `,` | `comma`／`tab`／`semicolon`／`pipe`、または任意の 1 文字。 |
| `flatten` | `true` | ネストした構造体をドット区切りの列に展開します。 |
| `bom` | `true` | UTF-8 BOM を付与します。Excel で日本語が文字化けしないための既定値です。 |
| `download` | `true` | `Content-Disposition` を付けて `{アセット名}.csv` として保存させます。 |
| `hotfix` | `false` | cloudstorage の `[AssetHotfix]` による行・カーブ書き換えを適用してから出力します。 |

対象が DataTable でも CurveTable でもない場合は `422` を返します（通常のアセットは `/api/v1/export` を
使ってください）。ロウは出力されているのに列が空になる場合は、ロウ構造体に対応する `.usmap` が不足して
いる可能性があります。

例:
```
http://localhost:3849/api/v1/export/datatable?path=FortniteGame/Content/Balance/DataTables/AthenaGameData.uasset
http://localhost:3849/api/v1/export/datatable?path=.../CurveTable.uasset&delimiter=tab&download=false
```

### アイテム検索 — `/api/v1/items`

ファイル名が `WID_`、`AGID_`、`Athena_`、`Figment_Athena_` のいずれかで始まるアセットを
検索・抽出します（`prefixes` で上書き可能）。

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/files?prefixes={csv}&page={n}&pageSize={n}&ext={ext}` | ファイルのパス一覧。prefixes省略時は全ファイル、ext省略時は全拡張子。アイテムだけならprefixesとext=.uassetを指定します。 |
| `GET /api/v1/items/properties?prefixes={csv}&page={n}&pageSize={n}` | 各アセットから `Properties.ItemName.SourceString`、`DataList → Traits`、`LargeIcon.AssetPathName` を抽出（ページング）。 |
| `GET /api/v1/items/properties?path={path}` | 単一アセットに対する同じ抽出。 |

`/files` と `/items/properties` は除外フィルターも受け付けます（いずれもCSV・大文字小文字の区別なし）。

| パラメーター | 説明 |
|---|---|
| `excludePrefixes` | この接頭辞で始まるファイル名を除外。`prefixes` に一致していても除外されます。 |
| `excludePaths` | フルパスにこの文字列を含むファイルを除外。 |

```
http://localhost:3849/api/v1/files?prefixes=WID_&ext=.uasset&excludePrefixes=WID_Harvest_&excludePaths=/Juno/
```

レスポンス例（`/api/v1/items/properties?path=...`）:
```json
{
  "path": "FortniteGame/Content/Athena/Items/Consumables/AppleSun/WID_Athena_AppleSun.uasset",
  "name": "WID_Athena_AppleSun",
  "exportType": "FortWeaponRangedItemDefinition",
  "itemName": "Crash Pad",
  "traits": ["Item.Trait.AllowEmptyFinalStack", "Item.Trait.Transient"],
  "largeIcon": "/Game/UI/Foundation/Textures/Icons/Athena/T-T-Icon-BR-AppleSunGadget-L.T-T-Icon-BR-AppleSunGadget-L"
}
```

### 文字列検索 — `/api/v1/search`

単語・文字列・コードネームを入力して、**読み込み済みの全ファイル**を対象に検索します。
パス／ファイル名の高速検索に加え、アセットの内容（プロパティ）への限定的な全文検索も提供します。

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/search?q={text}&mode={mode}&field={field}&ext={csv}&dir={dir}&dedupe={bool}&caseSensitive={bool}&page={n}&pageSize={n}` | 全ファイルのパス／名を検索。一致ファイルの `path`／`name`／`ext` を総数つきで返す（ページング、最大 10000/頁）。 |
| `GET /api/v1/search?target=content&q={text}&dir={dir}&pathContains={text}&ext={csv}&maxScan={n}&maxResults={n}&snippetsPerFile={n}&caseSensitive={bool}` | ファイルの**内容**に含まれる文字列を検索。アセット（`.uasset`/`.umap`）はエクスポートを JSON 化、設定/テキスト/バイナリ（`.ini`/`.bin`/`.json` 等）は生バイトを復号して検索。一致ファイルと該当箇所スニペットを返す。既定の対象は「アセット＋設定/テキスト」、`ext=*` で全ファイル、`ext=.ini` 等で限定。**既定で全ファイル（約165万件・約11GB）を約40秒で走査**（バイト走査＋マルチコア並列）。走査順は **(1) パスにクエリを含む → (2) 近傍アセット → (3) 設定/テキスト → (4) その他アセット**。速度優先時は `maxScan` に小さい値を指定。 |

**`mode`（照合方法）**: `contains`（部分一致・既定）／`prefix`（前方一致）／`suffix`（後方一致）／`exact`（完全一致）／`wildcard`（`*` `?` の単純ワイルドカード）／`glob`（パス構造を意識したグロブ）／`regex`（正規表現）／`tokens`（空白区切りの全語 AND 一致）

**`wildcard` と `glob` の違い**: `wildcard` の `*` は `/` も含めて何文字にも一致します。`glob` は
ディレクトリ構造を意識し、階層を指定して絞り込めます。

| 記法 | 意味 |
|---|---|
| `*` | `/` を跨がない任意の文字列 |
| `**` | `/` を跨ぐ任意の文字列（`**/` は 0 階層にも一致） |
| `?` | `/` 以外の任意の 1 文字 |
| `[abc]` `[a-z]` `[!abc]` | 文字クラス（`!` または `^` で否定） |
| `{a,b}` | いずれかに一致（選択） |

いずれも全体一致（アンカー付き）で、`regex` と同じくタイムアウトとパターン長の制限が掛かります。
**`field`（照合対象）**: `path`（フルパス・既定）／`name`（ファイル名）／`stem`（拡張子なしの名前）

例（コードネームで検索）:
```
http://localhost:3849/api/v1/search?q=HonestWasp
http://localhost:3849/api/v1/search?q=WID_&mode=prefix&field=name&dedupe=true
http://localhost:3849/api/v1/search?q=*Athena*Soldier*&mode=wildcard&field=name&ext=.uasset
http://localhost:3849/api/v1/search?q=FortniteGame/**/Cosmetics/*.uasset&mode=glob
http://localhost:3849/api/v1/search?q={CID,EID}_*&mode=glob&field=stem
```
レスポンス例（`/api/v1/search`）:
```json
{
  "query": "HonestWasp",
  "mode": "contains",
  "field": "path",
  "totalMatches": 7,
  "totalPages": 1,
  "currentPage": 1,
  "pageSize": 100,
  "results": [
    { "path": "FortniteGame/.../Character_HonestWasp.uasset", "name": "Character_HonestWasp.uasset", "ext": ".uasset" }
  ]
}
```

> **補足**: パス検索は全ファイル（約 240 万件）を走査します。`regex` は安全のため、評価ごとのタイムアウト（250 ミリ秒）・全体時間制限・パターン長制限が掛かります。内容検索（`/content`）は **アセットに加え `.ini`/`.bin`/`.json` 等の設定・テキストファイルも対象**で、パス一致 → **近傍アセット（同一プラグイン/フォルダ）** → 設定/テキスト → その他アセット の順で `maxScan` 件まで走査します。検出は文字列確保なしのバイト走査をマルチコアで並列実行するため、**既定で全ファイル（約165万件・約11GB）を約40秒で全件走査**します。これにより `RankedTier` のようにパスにヒントが無く多数のプラグインに散在するケースでも、`?q=RankedTier` だけで全件ヒットします。クイックに確認したいときは `maxScan` に小さい値（例: `maxScan=2000`）を指定すると先頭から部分走査します。対象が分かっていれば `dir`／`pathContains`／`ext` で絞ると高速です。
>
> **高速化**: 走査は**全 CPU コアで並列実行**します（`SEARCH_THREADS` で調整可）。さらに**同一クエリの結果は既定で24時間キャッシュ**されるため、2回目以降は即時に返ります（最終ヒットからのスライディング期限。上限は `SEARCH_CACHE_MAX_MINUTES` の7日）。キャッシュキーには読み込み済みファイル数が含まれ、加えて新ビルドでプロバイダーが再構築されるとレスポンスキャッシュ自体が全消去されるため、**古いビルドの結果が返ることはありません**。保持時間は `SEARCH_CONTENT_CACHE_MINUTES`／`SEARCH_PATH_CACHE_MINUTES` で変更でき、`0` で無効化できます。なお全体時間制限で打ち切られた（`truncated` かつ時間切れの）パス検索結果は、再試行で完全な結果を得られるよう **5分だけ**キャッシュされます。解凍済みバイトも既定で無制限にキャッシュするため、別クエリの再走査でも再読み込み・再展開を抑えます。
>
> **パスインデックス**: 読み込み済みのパスは**ビルドごとに一度だけ索引化**され、以降の検索・一覧系リクエストはその索引を共有します（ソート済みパス・拡張子ごとのバケット・パス→ファイルの直接引き）。そのため `dir` 指定は**二分探索**、`ext` 指定は**拡張子バケットの参照**になり、絞り込んだ検索は全件走査をしません（`mode=prefix`／`exact` の `field=path` も同様に範囲検索になります）。1件ずつのファイル取得（アイテム抽出・依存関係解析・差分表示など）も索引経由の1回のハッシュ参照で解決します。索引は**マウント済みファイル数が変わると自動で作り直され**、新ビルド検出時のプロバイダー再構築では他のキャッシュと同様に破棄されます。約100万パスで構築は約2.3秒・約50MBです（初回リクエスト時にのみ構築）。

### AES鍵取得 — `/api/v1/aes`

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/aes` | ライブの **Fortnite_Studio（UEFN）** マニフェストから `UnrealEditorFortnite-Common-Win64-Shipping.dll` を**ダウンロード**し、外部 **AesFinder** ツールと内蔵スキャナで **MainAES 鍵を抽出**して返します（**ゲーム起動・注入なし**）。鍵は外部 AES API に問い合わせず、バイナリから得た候補を暗号化アーカイブで実際に復号して決定します。抽出鍵は**そのまま provider に投入してマウント**します。`{ mainKey, version, build, fullVersion, submitted, mountedNewFiles, totalFiles, ... }` を返却。 |
| `GET /api/v1/aes?submit=false` | 鍵を返すだけで provider への投入・マウントは行いません（既定は `submit=true`）。 |
| `GET /api/v1/aes?force=true` | キャッシュを無視して Common DLL を再ダウンロード。 |
| `GET /api/v1/aes/local?dir={path}` | **このPCにインストール済みのビルドから鍵を作ります。** ダウンロードもライブビルドも不要で、GUID ごとに1本ずつ返します。詳細は[ローカルのインストール](#ローカルのインストール--apiv1local)。 |

> MainAES 鍵は Common DLL 内に `mov [rbp+d], imm32` 命令の即値（AESDumpster パターン）として**平文**で格納されています（連続した32バイトでもスケジュールでもないため、単純なバイト検索やスケジュール走査では見つかりません）。本エンドポイントは外部 AesFinder ツール（`AESFINDER_PATH` で指定）でこれを抽出します。Common DLL は初回のみダウンロードし、以降はキャッシュを再利用、**新ビルド検出時は自動で新しい DLL を取得**します。
>
> **自動投入（フォールバック）**: バックグラウンドの `AesFinderKeyService` が、**main 鍵が未適用の間だけ**（例：新ビルドの鍵を外部 AES API がまだ配信していない時）AesFinder で鍵を抽出して provider に投入し、pak を自動マウントします。鍵が既に適用済みの通常時は**一切ダウンロードせずアイドル**です（`AESFINDER_AUTO=false` で無効化）。これにより外部 AES API の配信を待たずに新ビルドへ追従できます。なお**ダイナミック鍵**（GUID 付き）は AesFinder の対象外で、従来どおり外部 AES 監視（`api.fortniteapi.com`／`uedb.dev`）が担当します。
>
> 補助として、ビルトインのスケジュール走査エンドポイント（`GET /api/v1/aes/extract`・`/api/v1/aes/scan/local`・`/api/v1/aes/finder/selftest`）も用意しています。

### ビルド状態 — `/api/v1/build`

| エンドポイント | 説明 |
|---|---|
| `GET /api/v1/build` | 現在配信中のビルド（`appliedBuild`／`appliedManifestId`）、マニフェストが指すビルド、マウント済み VFS 数、未取得の鍵数、再構築中かどうか（`reloading`）を返します。再構築中も応答します。 |
| `POST /api/v1/build/reload` | 30秒ポーリングを待たずに、最新マニフェストでプロバイダーを即座に再構築します。実行中は他のエンドポイントが `503` を返します。 |

### ビルドアーカイブ — `/api/v1/versions`

配信したビルドの**マニフェストを保管**しておき、アップデート後も1つ前のバージョンを読めるようにします。ここはアーカイブの管理だけを行い、**ファイルの読み取りは行いません**。読み取りは既存の各エンドポイントに `version` を付けて行います（次項）。

pak の中身をローカルへコピーするわけではありません。マニフェストは Epic の CDN 上のチャンクを指し示すデータなので、**約10MBのファイルを1つ残すだけ**でそのビルドを丸ごと読み直せます。したがって「旧バージョンのデータを削除する」とは、保管したマニフェスト・そのビルド用のAES鍵・チャンクキャッシュを消すことを指します。

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/versions` | 把握しているビルドと、それぞれが今も読み取れるか（`readable`）、マウント済みか（`loaded`）を返します。 |
| `POST /api/v1/versions/import` | 手元のマニフェストファイル（アップロード、または `path=` でサーバー上のパス）を取り込み、このインスタンスが配信していないビルドも読み取り・比較の対象にします。 |
| `POST /api/v1/versions/load?version=…` | 保管したマニフェストからそのビルドをマウントします。 |
| `DELETE /api/v1/versions/unload?version=…` | マウント中のビルドを解放します（マニフェストは残ります）。 |
| `DELETE /api/v1/versions/data?version=…` | そのビルドのマニフェスト・AES鍵・チャンクキャッシュを削除します。**記録済みの変更リストは残ります。** |
| `GET /api/v1/versions/keys?version=…` | そのビルドに保存されている AES 鍵を返します。 |
| `POST /api/v1/versions/keys?version=…` | そのビルドの AES 鍵を登録します。**取り込んだマニフェストには必須です**（下記）。 |

手元にマニフェストがあれば、そのビルドを取り込んでおくこともできます。

```bash
curl -X POST "http://localhost:3849/api/v1/versions/import" \
  -F "file=@++Fortnite+Release-42.00-CL-56878558-Windows.manifest"
```

> **取り込んだビルドには AES 鍵の登録が必要です。**
> Fortnite はビルドごとに AES 鍵を更新し、鍵の配信APIは**現行ビルドの分しか返しません**。
> このインスタンスが実際に配信していたビルドの鍵は自動で保存されますが、マニフェストを後から
> 取り込んだビルドには鍵がありません。そのままマウントすると多くの pak が復号できず、
> ファイルが一部しか見えない状態になります。
>
> 比較で問題になるのは「復号できない pak がある」ことそのものではありません（ライブビルドにも
> Epic が鍵を出していない pak が常に数個あります）。問題は **片方のビルドでは読めて、もう片方では
> 読めない pak** で、その中身が丸ごと「追加」「削除」として出てしまいます。
>
> API はこれを検出して、**そのコンテナだけを比較対象から外します**（拒否はしません）。外した
> コンテナ名と、それによって見えなくなったファイル数はレスポンスに含まれます
> （`X-Changes-Excluded-Archives` ヘッダーと、`format=json` の `excludedArchives` / `notes`）。
> 鍵を登録すれば外れる数は減ります。両方のビルドで読めない pak はどちらのファイル一覧にも
> 出てこないため無害で、判定の対象外です。`force=true` を付けると除外せずそのまま比較しますが、
> その結果は歪んでいるため記録には残しません。
>
> ```bash
> curl -X POST "http://localhost:3849/api/v1/versions/keys?version=42.00" \
>   -H "Content-Type: application/json" \
>   -d '{"mainKey":"0x...","dynamicKeys":[{"guid":"...","key":"0x..."}]}'
> ```
>
> `GET /api/v1/versions/keys?version=…` で登録状況を確認できます。マウント済みのビルドに鍵を
> 登録すると自動でアンマウントされ、次回マウント時に反映されます。

### バージョンを指定した読み取り — `version` パラメーター

以下のエンドポイントは `version` パラメーターを受け付け、**そのビルド時点での内容**を返します。付けなければ従来どおり配信中のビルドを読みます。

| エンドポイント | |
|---|---|
| [`/api/v1/export`](#アセットエクスポート--apiv1export) | アセットのJSON・画像・音声、DataTableのCSV、locres |
| [`/api/v1/search`](#文字列検索--apiv1search) | パス検索・内容検索 |
| `/api/v1/paks` | マウント済み PAK/UTOC の一覧と中身 |
| [`/api/v1/localization`](#ローカライズ検索--apiv1localization) | Key解決・表示文字列の逆引き |
| [`/api/v1/pak`](#コスメ抽出--apiv1pak) | コスメ抽出・アイコン |
| `/api/v1/config` | INI ファイルの一覧・設定値検索 |

`version` には次のいずれも指定できます。

- 完全なビルド文字列 — `++Fortnite+Release-42.10-CL-57566230-Windows`
- バージョンだけ — `42.10`
- CL番号だけ — `57566230`
- `latest`（＝配信中のビルド）／`previous`（＝1つ前のビルド）

```bash
# 1つ前のバージョンでのアセットを取得する
curl "http://localhost:3849/api/v1/export?path=FortniteGame/Content/Athena/Items/Foo&version=previous"

# 42.10 時点のファイル一覧を検索する
curl "http://localhost:3849/api/v1/search?q=CID_&version=42.10"
```

対象は**すでに読み込まれているビルド**だけで、未読み込みのビルドを指定すると `409` を返します。1ビルドのマウントには数分かかるため、GET リクエストで暗黙に走らせません。先に `POST /api/v1/versions/load` でマウントするか、`loadVersion=true` を付けてその場でマウントしてください。

レスポンスには `X-Build-Version`（実際に読んだビルド）と `X-Build-Is-Live` が付きます。旧ビルドを読むリクエストは、ライブビルド用のキャッシュとは別のキーで扱われるため、混ざることはありません。

### 変更リスト — `/api/v1/changes`

2つのビルド間の**正確な変更リスト**（追加・削除・変更されたファイルパスと、ファイル内の変わった行）を配信します。

アップデートが配信されると、**入れ替わる直前のビルドと新しいビルドを比較して変更リストを記録し**、そのうえで古いビルドのデータを削除します。同時に、そのビルドで終わっていた記録をすべて新ビルドまで延長するため、`v40→v41` と `v41→v42` から **`v40→v42` が自動的に作られます**。v41 のデータが消えたあとも `v40→v42` は答えられます。

**そのアップデートを経験していないインスタンスでも答えられます。** 記録が無い組み合わせでも、両方のビルドが**マウントされていれば**リクエストの中でその場で比較して返し、結果を記録します（レスポンスに `X-Changes-Computed: true` が付きます）。マウント済み同士の比較はファイルインデックスの突き合わせだけなので、チャンクのダウンロードは一切発生しません。どちらかが未マウントの場合のみ `404` を返し、マウント用の呼び出しを併記します。

変更のなかったファイルは記録に現れません。これが合成が成立する理由で、片方の記録にしか出てこないファイルは、もう片方の手順が触っていない＝そちらのビルドの内容がそのまま使われます。

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/changes` | 記録済みの変更リストを一覧します。 |
| `GET /api/v1/changes/list?from=…&to=…` | 追加・削除・変更されたファイルパスを返します。直接記録が無い組み合わせは記録済みの連鎖から合成します。`to` の既定は配信中のビルドです。 |
| `GET /api/v1/changes/modified?from=…&to=…` | **実際に書き換わったファイルパスだけ**を1行1件のテキストファイルで返します。過去バージョンと最新バージョンの両方に存在するファイルのみが対象で、追加されたファイルと削除されたファイルは除外されます。 |
| `GET /api/v1/changes/file?from=…&to=…&path=…` | **1ファイルの変わった行**を返します。`format=patch` で unified diff テキストになります。 |
| `POST /api/v1/changes/compute?from=…&to=…` | 変更リストを計算して記録します。バックグラウンドジョブとして動き、`jobId` で進捗を確認します。 |
| `GET /api/v1/changes/jobs` / `GET /api/v1/changes/jobs/{id}` | 計算ジョブの一覧・進捗。 |
| `DELETE /api/v1/changes/jobs/{id}` | 実行中の計算を中止します。 |
| `DELETE /api/v1/changes?from=…&to=…` | 記録済みの変更リストを削除します。 |

**変わった行の取り方**: テキスト（`.ini` など）はそのまま行単位で比較します。`.uasset`／`.umap` は**JSONエクスポートを介して**比較するため、アセットでも「変わった行」が意味を持ちます。どちらでもないファイルは、行番号を捏造せずにバイト単位の差分位置として返します。

```bash
# 比較したい旧ビルドをマウントしておく（初回のみ、数分かかります）
curl -X POST "http://localhost:3849/api/v1/versions/load?version=42.00"

# 実際に書き換わったファイルパスだけをテキストファイルで取得する
curl -OJ "http://localhost:3849/api/v1/changes/modified?from=42.00"

# 42.00 から現在のビルドまでに変わったファイル
curl "http://localhost:3849/api/v1/changes/list?from=42.00&kind=modified&pathFilter=FortniteGame/Content/Athena"

# 1ファイルの変わった行を unified diff で
curl "http://localhost:3849/api/v1/changes/file?from=42.00&path=FortniteGame/Config/DefaultGame.ini&format=patch"
```

**`quick` と `full` の違い**（`POST /api/v1/changes/compute` の `mode`）:

| モード | 判定に使うもの | わかること |
|---|---|---|
| `quick`（既定） | 仮想パス・ファイルサイズ・格納アーカイブ。CDN へのアクセスは発生しません。 | 追加・削除は**すべて正確**。変更はサイズが変わったものを検出。サイズが同一のファイルは「未検証」として**件数だけ**報告し、変更なしとは断定しません。 |
| `full` | 上記に加えて、サイズが同一のファイルを両ビルドで実際に読み込んでハッシュ比較。 | 変更も正確。ただし候補ごとに CDN から内容を取得するため時間がかかります。`pathFilter` と `maxHashFiles` で範囲を絞ってください。 |

アップデート時に自動で記録されるのは `quick` です。特定のディレクトリを厳密に知りたい場合は、`pathFilter` を付けて `full` を実行してください。

### FModel バックアップ — `/api/v1/backup`

現在マウント中のビルドのファイル一覧を、**FModel のバックアップ形式（`.fbkp`）**で返します。
FModel の「Load → All But New／All But Modified」に読み込ませることで、**このビルドと後のビルドの差分だけ**を一覧できます。

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/backup?format=fbkp&includePayloads={bool}&compress={bool}` | `.fbkp` をダウンロード。ファイル名は**マウント中のビルド**から決まります（例: `FortniteGame_42_00.fbkp`）。 |
| `GET /api/v1/backup?includePayloads={bool}` | 生成せずに、収録件数・バージョン・想定ファイル名・現在のビルドを返します。 |

```
curl -OJ http://localhost:3849/api/v1/backup?format=fbkp
```

> **形式**: LZ4 フレームの中に、マジック `FBKP`（`0x504B4246`）、バックアップバージョン `2`（`PerfectPath`）、件数（int32）、
> 続けて 1 件ごとに サイズ（int64）・暗号化フラグ（bool）・パス（7bit 長プレフィックス文字列）を書き出します。
> [FModel の `BackupManagerViewModel.CreateBackup`](https://github.com/4sval/FModel/blob/63a7cbccd9fbaae9db45240069a49bd6a3a00b73/FModel/ViewModels/BackupManagerViewModel.cs#L23) と同一のバイト列です。
>
> **収録範囲**: FModel と同じく `.uexp`／`.ubulk`／`.uptnl` のペイロードは除外します（`includePayloads=true` で含められます）。
> `compress=false` を指定すると LZ4 で包まずに書き出します（FModel は先頭の LZ4 マジックを見て判別するため、どちらでも読み込めます）。
> レスポンスヘッダ `X-Backup-Entries`／`X-Backup-Version` に件数とバージョンが入ります。
>
> **ファイル名**: マウント中のビルド（`++Fortnite+Release-42.00-CL-...`）から `FortniteGame_42_00.fbkp` を生成します。
> ビルドが未取得のときのみ、FModel と同じ日付形式（`FortniteGame_MM_dd_yyyy.fbkp`）にフォールバックします。

### マッピング — `/api/v1/mappings`

`MappingsGenerator/` のC++ツールを別プロセスで実行し、インストール済みUEFNのEngine・Common DLLから `.usmap` を生成します。
UEFNを起動する必要はありません。既存マッピングのマージやJSON変換、プロセスへのDLL注入は行いません。
Windows x64とUEFNのDLL一式が必要です。UHTのレイアウトはUE 6.0に対応しています。

実DLLを使う統合テストは `dotnet run --project tests/MappingsGenerator.Tests -c Release` で実行できます。
`build.bat` は生成ツールもビルドします。単独でビルドする場合は `MappingsGenerator\build.bat libs` を実行してください。
生成ツールはAPIの実行ファイルの隣、`libs/`、`MappingsGenerator/build/` の順に探索します。
`USMAP_GENERATOR_PATH` を指定すると、その実行ファイルを使用します。

| メソッド・パス | 説明 |
| --- | --- |
| `POST /api/v1/mappings/generate` | DLLから生成し、CUE4Parseで検証後に `mappings/` へ保存。既定では `.usmap` を返します。 |
| `GET /api/v1/mappings/uefn?dir={path}` | 生成ツール、必要なDLL、UEFNのビルド情報、実行可否を確認。 |
| `GET /api/v1/mappings` | 保存済みファイルを新しい順に一覧。 |
| `GET /api/v1/mappings/{fileName}` | 保存済みファイルを取得。 |
| `POST /api/v1/mappings/import?path={path}&fileName={name}&load={bool}&download={bool}` | 既存 `.usmap` を検証して取り込み。 |

生成時のクエリは `dir`、`compression`（既定 `zstd`、`brotli` / `oodle` / `none`）、`level`、`oodle`（DLLのパス）、
`fileName`、`timeoutSeconds`（既定120、1–3600秒）、`load`（既定false）、`download`（既定true）、`inferRowStructs`（既定true）です。
`dir` はインストール先または `Binaries/Win64` を受け付けます。省略時は `UEFN_BINARIES_DIR`、未設定なら標準のインストール先を使います。
出力名は `.version` のBranchNameとChangelistから決まり、圧縮方式に応じて `_zs` / `_br` / `_oo` が付きます。
`load=true` は、生成・検証後のマッピングを現在のプロバイダーに適用し、キャッシュを更新します。UEFNとマウント中のゲームのビルド番号やCLが異なる場合も適用します。ダウンロード時は `X-Usmap-Loaded: true`、`download=false` 時はJSONの `loaded: true` で適用結果を確認できます。

#### Linux での自動生成とエディター用マッピング

Linux では、マウント中のビルドのマッピングを、同じリリースの UEFN の DLL から wine で自動生成します
（`MAPPINGS_GENERATOR_DIR`、既定 `/opt/mapgen` に生成ツールと wine の prefix を置きます。`MAPPINGS_GENERATOR=false` で無効）。
ゲーム用は `mappings/<ビルド名>_zs.usmap` に保存し、同じ DLL からエディター専用プロパティを含むマッピング
（生成ツールの `--include-editor-only`）も作って `mappings/editor/<ビルド名>_zs.usmap` に保存します。

- UEFN の追加データ（optional segment、`.o.uasset`）はエディター専用プロパティを含む並びで保存されていて、
  パッケージフラグに `PKG_FilterEditorOnly` がありません。そのような部分はエディター用、それ以外はゲーム用のマッピングで読みます。
  ゲーム用だけでは番号がずれ、Niagara のカーブ（`NiagaraDataInterfaceCurve` など）の値などが正しく読めません。
- エディター用はサブフォルダーにあるため、`/api/v1/mappings` の一覧や既定のマッピングには出ません。
- エディター用が無いビルドでは、追加データもゲーム用で読みます（従来どおり）。生成に失敗したビルドは6時間後まで再試行しません。
- 生成はビルド単位で1つずつ行います（ダウンロードした DLL はビルドごとの作業フォルダーに置き、終わったら消します）。
  ゲーム用が既にあるビルドでも、エディター用が無ければ生成します。`MAPPINGS_GENERATOR_EDITOR=false` でエディター用の生成と読み込みを止めます。

#### DataTable の行構造体の補完（`inferRowStructs`）

UEFN の DLL には、ゲーム本体だけにコンパイルされている GameFeature プラグインの型が入っていません
（例: 43.00 の `DelilahTreasureHuntSharedRuntime` の `DelilahTreasurePrizeRow`）。DLL から作ったマッピングにはその行構造体が無く、
該当する DataTable は `Rows` が空になります。

`inferRowStructs=true`（既定）では、生成後にマウント中のゲームの DataTable（`DT_`／`CDT_` で始まる、名前に `DataTable` を含む、
または `/DataTables/` 配下のパッケージ。Fortnite で約8千件）を走査し、行構造体がマッピングに無いものについて、
cook 済みの行データ（unversioned プロパティ）から型を推定します。推定した構造体は生成ツールの `--extra` で
最終的な `.usmap` に加えます（DLL に同名の型があればそちらを優先）。Fortnite 43.00 では走査と推定で約30秒です。

- **名前は推定**: 型は推定できますが、プロパティ名は cook 済みデータに無いため `Name_0`、`Bool_4` のような仮名になります。
  テキストのキーが `{行名}_{名前}` の形なら（`PrizeName` など）その名前を使います。
- **誤った定義は入れません**: 行の区切り方が2通り以上考えられる表、1行しかない表、時間内に解けない表は補完しません。
  マッピングがある DataTable で推定させて照合する検証では、2行以上の表で推定できたものはすべて正しい型でした。
- 結果は JSON の `rowStructs`（`inferred` に補完した構造体と元の表・行数・推定した並び、`failed` に見送った理由）、
  ダウンロード時はヘッダー `X-Usmap-Inferred-Structs`（補完した構造体名）と `X-Usmap-Inferred-Failed`（見送った数）で確認できます。
- マウント中のゲームが無い、またはファイルが無い場合は何もしません。`inferRowStructs=false` で無効化できます。
- 生成ツールが `--extra` 未対応の古いものだった場合は補完なしのマッピングを返し、`rowStructs.error`／`X-Usmap-Inferred-Error` に理由を入れます。
- 生成ツール（`UEFNStaticMappingsGenerator.exe`）を API を通さず単体で実行した場合も、隣の `RowStructInferrer.exe` が
  インストール済みのゲームから同じ推定を行い、出力に加えます（`--no-infer` で無効化）。
  `MappingsGeneratoruild.bat libs` で両方が `libs/` に入ります。
  引数を付けずに実行すると、日本語のメニューで処理（インストール済み UEFN から生成／最新 UEFN をダウンロードして生成など）と圧縮方式を選べます。詳しくは [MappingsGenerator/README.md](MappingsGenerator/README.md) を参照してください。

`POST /dump`、`POST /dump/uefn`、`POST /dump/local` は削除しました。生成には `POST /api/v1/mappings/generate` を使用してください。
従来のJSON入力、pak走査、マージ、プロセスID、オフセットのパラメーターは廃止しました。

```bash
curl "http://localhost:3849/api/v1/mappings/uefn"
curl -OJ -X POST "http://localhost:3849/api/v1/mappings/generate"
curl -X POST "http://localhost:3849/api/v1/mappings/generate?compression=brotli&download=false"
```

生成中の重複リクエストは `409`、ツールやDLLの不足は `424`、Windows x64以外は `501`、
タイムアウトは `504`、生成・検証失敗は `502` を返します。タイムアウトやキャンセル時は生成プロセスを停止します。
保存前に検証し、一時ファイルから置き換えるため、生成失敗で既存ファイルを上書きしません。

### ローカルのインストール — `/api/v1/local`

このPCにインストール済みのFortnite／UEFNからAES鍵を取得し、アセットを読むためにマウントします。
Epic のマニフェストから配信中のビルドを読む通常の経路と違い、対象が**ライブビルドである必要がありません**。

鍵はそのインストール自身が答えます。インストール先のバイナリには鍵が即値として埋め込まれており、
正否はそのビルドの PAK/UTOC が判定できる（`TestAesKey` はコンテナ自身のマウントポイント検証バイトを復号するため、
正しい鍵でしか成功しません）ため、**外部の AES キー API がまだ配信していない新しいビルドでも、
もう配信されていない古いインストールでも鍵が取れます**。`api=false` を付ければ通信は一切発生しません。

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/local` | このPCにあるインストール先（`LOCAL_GAME_DIR`／Epic Games Launcher の記録／既定のインストール場所）と、現在マウント中のものを一覧します。何も開かず鍵も読みません。 |
| `GET /api/v1/aes/local?dir={path}&key={hex}&scan={bool}&deep={bool}&binary={name}&binaries={n}&api={bool}&mount={bool}&submit={bool}&save={bool}` | 指定したインストールの AES 鍵を、コンテナが要求する GUID ごとに1本ずつ返します。`save=true` で `aes.local.json` に書き出し、`submit=true` でこの API 自身の provider にも投入、`mount=true` でそのままマウントしたまま残します。 |
| `POST /api/v1/local/mount?dir={path}&key={hex}&scan={bool}&deep={bool}&api={bool}` | アセットを読み取れる状態までマウントし、保持します。鍵の決め方は `GET /api/v1/aes/local` と同じです。 |
| `DELETE /api/v1/local/mount?dir={path}` | マウントを解放します。`dir` 省略で全解放。読み取り中のものは、その読み取りが終わってから解放されます。 |
| `POST /api/v1/mappings/generate?dir={path}&...` | 指定したUEFNのDLLから生成します。生成パラメーターは `/api/v1/mappings/generate` と共通で、pakのマウントは不要です。 |

```bash
# 何が見つかるか
curl "http://localhost:3849/api/v1/local"

# インストール先を指定して鍵を作り、aes.local.json に保存（完全にオフライン）
curl "http://localhost:3849/api/v1/aes/local?dir=C:/Program Files/Epic Games/Fortnite&api=false&save=true"

# 手持ちの鍵が正しいかをそのビルドで検証する
curl "http://localhost:3849/api/v1/aes/local?key=0x1234...&scan=false&api=false"

# そのインストールから .usmap をダンプ
curl -OJ -X POST "http://localhost:3849/api/v1/mappings/generate?compression=zstd"

# 使い終わったら解放（数GB戻ります）
curl -X DELETE "http://localhost:3849/api/v1/local/mount"
```

> **`dir` に何を渡すか**: インストールのルート（例 `C:\Program Files\Epic Games\Fortnite`）でも、`.pak`／`.utoc` が直接置かれた
> フォルダでもかまいません。ルートを渡した場合はその配下からコンテナのあるフォルダを探し、プラグイン側の Paks も一緒に登録します。
> 省略時は `LOCAL_GAME_DIR` → Epic Games Launcher の記録 → 既定のインストール場所の順に探します。
> 走査は読めないディレクトリを飛ばして進むため、権限のないフォルダが1つあるだけで失敗することはありません。

> **鍵の決め方**: `key`（`hex` または `guid:hex`）→ インストール先のバイナリ走査 → 外部 AES API、の順に候補を試し、
> **そのビルドのコンテナが実際に復号できたものだけ**を採用します。どれも通らなかった GUID は推測で埋めず `unresolved` として返します
> （ダイナミック鍵は実行ファイルに入っていないため、外部 API も未配信なら解決できません。これは期待どおりの結果です）。
> メイン鍵が見つかった時点で残りのバイナリ走査は打ち切ります。
>
> **走査コスト**: 走査対象は UEFN の Common DLL → その他の Shipping バイナリの順で、`binaries`（既定 8）本まで。
> 参考値として、このリポジトリの開発機では Common DLL（379MB）1本でメイン鍵が確定し、鍵の決定まで約12秒でした。
> 対象を絞りたいときは `binary=Common` のようにファイル名で指定できます。鍵が展開済みで埋め込まれたビルド向けに `deep=true`
> （低速な鍵スケジュール走査）もありますが、通常は不要です。
>
> **マウントのコスト**: アセットを読むためのマウントは、これは数GBのメモリを使います（参考値: 116 コンテナ・約214万ファイルで約1.2GB、24秒）。
> 同時にマウントできる数は `LOCAL_BUILDS_MAX`（既定 1）で、`LOCAL_BUILD_IDLE_MINUTES`（既定 30分）放置されたものは自動で解放されます。
> 鍵を見るだけの `GET /api/v1/aes/local`（`mount=false`、既定）はマウントしないため、この費用はかかりません。
>
> マッピング生成はUEFNのDLLを使用します。Fortnite本体だけのインストールからは生成できません。

### 自動アップデート — `/api/v1/update`

**起動時に GitHub Releases API（`https://api.github.com/repos/{owner}/{repo}/releases/latest`）を確認し、
新しいリリースがあればダウンロード・展開・差し替えを行い、再起動します。**
この確認は Fortnite ビルドのマウントより前に実行されるため、更新がある場合は重い初期化を無駄に行いません。

**更新があるときだけ、コンソールで適用するかを尋ねます**（`AUTO_UPDATE` 未設定時）:

```
Auto-update: current 1.1.0, v1.1.14 is available
Update to v1.1.14 now? [Y/n] (Y after 30s):
```

- `y` または Enter、および 30 秒無応答 → その場で更新して再起動します。
- `n` → `AUTO_UPDATE` の設定方法を表示し、**5 秒後に通常の起動処理を開始**します（更新は行いません）。
- 最新版の場合は何も尋ねず、そのまま起動します。
- `AUTO_UPDATE=true`／`false` を設定すると以後は尋ねません。サービス実行や Docker のように
  標準入力が端末でない場合も尋ねず、従来どおり自動で処理します。

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/update` | 実行中のバージョン、GitHub の最新リリース、更新可能かどうかとその理由を返します。 |
| `POST /api/v1/update?force={bool}` | 再起動を待たずに、その場で最新リリースへ更新します（差し替えのためプロセスは一度終了します）。 |

```
curl http://localhost:3849/api/v1/update
```

> **差し替えの流れ**: 実行中の実行ファイルは自分自身を上書きできないため、リリース資産
> （`FortnitePorting-win-x64.zip` / `FortnitePorting-linux-x64.tar.gz`）を `.update/staging` に展開し、
> 本プロセスの終了を待って差し替えるスクリプト（`apply.cmd` / `apply.sh`）を起動してから終了します。
> 差し替えは**コピー**であり、ミラーではありません。アーカイブに含まれない Oodle／zlib-ng などの
> ネイティブライブラリ、`libs/`、`mappings/`、`chunk_cache/`、ローカル設定はそのまま残ります。
> 同じリリースの `AesFinder.exe`（Linux は `AesFinder-linux-x64.tar.gz`）も取得し、**既存の AesFinder を削除してから入れ直します**
> （`--json` 非対応の古い AesFinder が残るのを防ぐため）。AesFinder の取得に失敗した場合は既存のものを残し、更新自体は続行します。
>
> **自動更新されない場合**（`GET /api/v1/update` の `reason` に表示されます）:
> <br>・**ローカルビルド**: リリースワークフローがバージョンを刻んでいないビルド（`0.0.0-dev`）は、
> 比較すべきバージョンが無く、開発中の作業ツリーをリリース版で上書きしてしまうため対象外です。
> <br>・**コンテナ内**: Docker イメージは `dotnet FortnitePorting.dll` を実行する構成で、リリース資産
> （自己完結ビルド）とは形が異なり、書き込んでも次回起動で失われます。イメージを取得し直してください。
> <br>・**適用に失敗したバージョンの再試行**: 一度差し替えたのに古いままで起動した場合、無限ループを避けるため
> 自動での再試行はしません（`POST /api/v1/update?force=true` で解除できます）。

### PAK情報 — `/api/v1/paks`

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/paks?state={mounted\|unloaded\|all}&q={text}&page={n}&pageSize={n}` | PAK/UTOCのメタデータをページングして取得します。stateの既定はmounted。サイズ、ファイル数、マウントポイント、暗号化状態、GUID、圧縮方式を含みます。 |
| `GET /api/v1/paks/{pakName}/files?page={n}&pageSize={n}` | PAK名またはチャンク番号に一致するマウント済みアーカイブのファイルを取得します。 |
| `GET /api/v1/aes/keys` | 現行ビルドのversion、mainKey、dynamicKeys、unloadedを返します。キーとkeychain文字列は従来と同じ形式です。 |

ファイル一覧は `/api/v1/files`、パス検索は `/api/v1/search?q={text}` に統合しました。

### コスメ抽出 — `/api/v1/cosmetics`

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/cosmetics/{id}?lang={code}` | **コスメを ID で 1 件取得**。PAK を指定する必要はありません。`id` はアセット名（`CID_028_Athena_Commando_F`、`Character_HonestWasp`、`EID_Floss`）でも、スキンID だけ（`HonestWasp`）でも構いません。照合は「完全一致 → `接頭辞_ID` 一致 → 部分一致」の順で、最初に当たった段階の候補を `matches` に、採用した 1 件を `result` に返します。 |
| `GET /api/v1/cosmetics/{id}/icon?variant={large\|small\|offercatalog}` | **コスメのアイコンを PNG で取得**。`large`（既定）は `LargeIcon`、`small` は `Icon`、`offercatalog` は OfferCatalog テクスチャです。`large`／`small` は他方 → OfferCatalog の順にフォールバックします。実際に使ったテクスチャは `X-Icon-Source`／`X-Icon-Name` ヘッダでわかります。 |
| `GET /api/v1/cosmetics?q={text}&category={prefix}&page={n}&pageSize={n}&lang={code}` | マウント中の全 PAK からコスメを検索（`category` は `Character`／`Backpack` などの接頭辞）。 |
| `GET /api/v1/cosmetics?pakName={pakName}&includeOffers=true&page={n}&pageSize={n}&lang={code}` | 指定 PAK／チャンク（番号可）内の `FortniteGame/Plugins/GameFeatures/BRCosmetics/Content/Athena/Items/Cosmetics` 配下の各コスメと、`FortniteGame/Plugins/GameFeatures/OfferCatalog/Content/DisplayAssets` 配下のバンドル／表示アセットを抽出（ページング、最大 200/頁）。コスメ結果には名称 Key、アイコン、Tags、OfferCatalog テクスチャを含み、表示アセット結果には `FortMtxOfferData` などの export データを含みます。 |

例（ID 直指定、日本語）:
```
http://localhost:3849/api/v1/cosmetics/Character_HonestWasp?lang=ja
http://localhost:3849/api/v1/cosmetics/HonestWasp/icon
```

例（チャンク番号 30、日本語）:
```
http://localhost:3849/api/v1/cosmetics?pakName=30&includeOffers=true&pageSize=50&lang=ja
```
レスポンス例（1件、`lang=ja`）:
```json
{
  "name": "Backpack_AbstractMirror",
  "exportType": "AthenaBackpackItemDefinition",
  "itemNameKey": "62B77828400008FD63C782B57223217D",
  "itemName": "メタルギアMk.II",
  "itemDescriptionKey": "1D0C41FF4E978741F86512A2027568AC",
  "itemDescription": "...",
  "itemShortDescriptionKey": "EC0A76294172A6021A503DB756D8D8A3",
  "itemShortDescription": "バックアクセサリー",
  "largeIcon": "/BRCosmetics/UI/Foundation/Textures/Icons/Backpacks/S28/T-Icon-Backpacks-AbstractMirror-L.T-Icon-Backpacks-AbstractMirror-L",
  "icon": "/BRCosmetics/UI/Foundation/Textures/Icons/Backpacks/S28/T-Icon-Backpacks-AbstractMirror.T-Icon-Backpacks-AbstractMirror",
  "tags": ["Cosmetics.Filter.Season.28", "Cosmetics.Set.HidingTime", "Cosmetics.Source.Season29.BattlePass.Paid"]
}
```
`lang` を省略（または `en`）すると、`itemName` 等には英語の原文（SourceString）が入ります。

対象 PAK 内に `FortniteGame/Plugins/GameFeatures/OfferCatalog/Content/Textures` がある場合、各コスメの**スキンID**（名前の最初の `_` 以降。例 `Character_HonestWasp` → `HonestWasp`）に一致するテクスチャパスを `offerCatalog` キーで併記します。テクスチャは `T_Athena{カテゴリ}_{ID}` の規則で照合します（`Character` → `Soldiers`、その他は接頭辞名）。
例: `Character_HonestWasp` → `T_AthenaSoldiers_HonestWasp`、`Backpack_HonestWasp` → `T_AthenaBackpack_HonestWasp`。一致が無い／曖昧な場合は `null`。

### ローカライズ検索 — `/api/v1/localization`

マウント中のビルドの `.locres` を対象に、**Key から全言語の対訳を引く**ことと、**ゲーム内で見えている
文字列から `namespace`／`key` を逆引きする**ことができます。keyとtextを省略すると、langの統合テーブルを返します（既定ja）。

| メソッド & パス | 説明 |
|---|---|
| `GET /api/v1/localization?lang={code}` | 指定言語のnamespace/key/value統合テーブル。 |
| `GET /api/v1/localization/languages` | このビルドが `.locres` を持つ言語コードの一覧。 |
| `GET /api/v1/localization?key={key}&namespace={ns}&langs={csv}` | **順引き**。Key を全言語（既定）で解決し、見つかった `namespace` ごとに対訳をまとめて返します。 |
| `GET /api/v1/localization?text={text}&mode={mode}&lang={code}&withTranslations={bool}&maxResults={n}` | **逆引き**。表示文字列に一致するエントリの `namespace`／`key`／`lang`／`value` を返します。 |

- `key` と `text` は併用できません（`400`）。両方省略すると `lang` の統合テーブルを返します。テーブルでは `langs` は使えません。
- 言語は `lang`（1つ）または `langs`（カンマ区切り、`all` / `*` で全言語）で指定します。**既定は全言語**です。
- `mode`（逆引きの一致方法）: `contains`（既定）／`exact`／`prefix`／`suffix`／`regex`。`caseSensitive=true`
  で大文字小文字を区別します。`regex` にはタイムアウト（250ミリ秒）とパターン長制限が掛かります。
- `withTranslations=true` を付けると、逆引きの各ヒットを全言語の対訳付きで返します。
- 結果は `namespace` → `key` → `lang` の順に安定ソートしてから `maxResults`（既定 50、最大 500）件を返します。
  収集上限（10000 件）に達した場合は `truncated: true` になります。

例:
```
http://localhost:3849/api/v1/localization?key=62B77828400008FD63C782B57223217D
http://localhost:3849/api/v1/localization?text=メタルギア&lang=ja&withTranslations=true
```
レスポンス例（順引き）:
```json
{
  "key": "62B77828400008FD63C782B57223217D",
  "namespace": null,
  "found": true,
  "totalMatches": 1,
  "results": [
    {
      "namespace": "",
      "key": "62B77828400008FD63C782B57223217D",
      "translations": { "en": "Metal Gear Mk. II", "ja": "メタルギアMk.II" }
    }
  ]
}
```

## RAD Audio デコーダ（`RADADecoder` / `RADADecoder-cs`）

`RADADecoder-cs` はネイティブ RAD Audio デコードライブラリのマネージドラッパーで、API からは
`RadaDecoder.TryDecodeToWav(byte[], out byte[])` で利用されます:

- ネイティブライブラリは `DllImport` リゾルバで自動解決されます（実行ファイルの隣、`libs/`、
  `PROJECT_ROOT`、または `RADA_DLL_PATH`）。
- `RadaDecoder.IsNativeAvailable` でデコード可能かを報告します。
- ライブラリ欠如・入力破損でも例外を投げず `false` を返し、API は生ストリーム配信に
  フォールバックします。

`RADADecoder`（C++）はスタンドアロンのリファレンス CLI で、ビルドには RAD Audio SDK が必要です。

## Swagger / OpenAPI

UI には **日本語**（既定）と **English** の2ドキュメントがあり、画面右上のドロップダウンで
切り替えられます。

- Swagger UI: `http://localhost:3849/swagger`
- OpenAPI JSON（日本語）: `http://localhost:3849/swagger/ja/swagger.json`
- OpenAPI JSON（英語）: `http://localhost:3849/swagger/en/swagger.json`
