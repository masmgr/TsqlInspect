# TsqlInspect

[![CI](https://github.com/masmgr/TsqlInspect/actions/workflows/ci.yml/badge.svg)](https://github.com/masmgr/TsqlInspect/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

SQL Server のメタデータ調査・ヘルスチェック・パフォーマンスチューニングを **AI エージェントが扱いやすい形** で行う .NET 10 製 CLI（コマンド名: `tsqlinspect`）です。
すべてのコマンドが標準出力に **JSON オブジェクトを 1 つだけ** 出力し、`tsqlinspect help` も JSON で取得できます。

- **メタデータ調査**: オブジェクト構造・DDL 取得（行番号/行範囲指定可）・定義/名前/列の横断検索・依存関係グラフ
- **DMV / システムビュー**: 厳選プリセット 37 種（WhoIsActive 風・ブロッキングツリー・ロック待ち・インデックス/統計・ストレージ/ログ/バックアップ・待機/CPU/メモリ）＋ 任意の `sys.*` ビュー参照
- **拡張イベント & リングバッファ**: `ring_buffer` / `event_file` 読み取り、デッドロックグラフ解析・原因分類、`system_health` 要約、リングバッファ XML の JSON 化
- **ヘルスチェック & チューニング診断**: サーバーに何も作成しない読み取り専用実装。53 項目のヘルスチェックと全 167 診断ルールによる統一所見フォーマット（Schema v3 / `coverage` / 構造化 `next[]` アクション）
- **クエリストア & 実行計画**: 上位クエリ・劣化検出・強制プラン、推定/実績/キャッシュ/ファイル実行計画の解析と前後比較（`plan diff`）
- **オフライン静的検査 & アドホック実行**: ScriptDom AST によるオフライン T-SQL Lint（`tune lint`）、ワンショットクエリ診断（`tune query`）、型付きパラメーター対応のアドホック SQL 実行（`query`）

## ドキュメント

| ドキュメント | 内容 |
|---|---|
| [docs/commands.md](docs/commands.md) | 全 41 コマンド・グローバルオプション・認証・型付き `--param`・全 37 DMV プリセットのリファレンス |
| [docs/output-schema.md](docs/output-schema.md) | JSON 出力契約（Schema v3）、`meta` / `coverage`、統一 `findings[]` / `next[]`、エラー・終了コード仕様 |
| [docs/diagnostics-and-workflows.md](docs/diagnostics-and-workflows.md) | `health` / `tune` / `deps check` の全体像、全 167 ルールのカテゴリ一覧、実践トラブルシューティング・チューニング手順 |
| [AGENTS.md](AGENTS.md) | AI エージェント向けクイックリファレンス（英語） |

## ビルド / インストール

動作要件: ビルド時は .NET 10 SDK。実行のみの場合は、フレームワーク依存ビルドなら .NET 10 ランタイム、自己完結型（`--self-contained`）ビルドならランタイム不要です。

### 開発ビルド・テスト

```powershell
dotnet build
dotnet test
```

Release 構成でビルドすると、`src/TsqlInspect/bin/Release/net10.0/tsqlinspect.exe`（Linux / macOS では `tsqlinspect`）が生成されます。

```powershell
dotnet build -c Release
```

ビルド時は .NET SDK 標準のコードメトリクス規則（`CA1501` 継承深度 / `CA1502` 循環的複雑度 / `CA1505` 保守容易性指数 / `CA1506` クラス結合度）が [CodeMetricsConfig.txt](CodeMetricsConfig.txt) の上限で評価されます（`Release` 構成および CI では警告をエラーとして扱います）。CI ではさらに [complexity-baseline.json](complexity-baseline.json) によるラチェット検証と、Coverlet カバレッジを結合した CRAP スコア・ホットスポットの可視化レポートを出力します。ローカルで詳細レポートを生成する場合は、カバレッジ付きテストと全量 SARIF ビルドの後に [scripts/complexity-report.py](scripts/complexity-report.py) を実行してください。

```powershell
# 全量メトリクス SARIF を生成してレポート出力（例: ErrorLog は絶対パスで指定）
dotnet build src/TsqlInspect -c Release --no-incremental -p:CodeMetricsConfigFile="$PWD\path\to\all-metrics\CodeMetricsConfig.txt" -p:ErrorLog="$PWD\artifacts\complexity\metrics.sarif" -p:TreatWarningsAsErrors=false -p:PreferredUILang=en-US
python scripts/complexity-report.py --sarif artifacts/complexity/metrics.sarif --cobertura "TestResults/**/coverage.cobertura.xml" --baseline complexity-baseline.json --markdown-out artifacts/complexity/summary.md --json-out artifacts/complexity/metrics.json --check-ratchet
```

### 実行ファイルとして発行（`dotnet publish`）

他の環境やコーディングエージェントから呼び出すための実行ファイルを出力するには `dotnet publish` を使用します。

フレームワーク依存（.NET 10 ランタイム導入済み環境向け）:

```powershell
dotnet publish src/TsqlInspect -c Release -o artifacts/publish
```

`artifacts/publish/tsqlinspect.exe`（Linux / macOS では `tsqlinspect`）と依存 DLL 一式が生成されます。別の場所へコピーする場合は実行ファイル単体ではなく**フォルダごと**配置してください。

単一ファイル・自己完結型（.NET ランタイム未導入環境向け）:

```powershell
# Windows x64（Linux x64 / macOS arm64 の場合は -r linux-x64 や -r osx-arm64 に変更）
dotnet publish src/TsqlInspect -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/publish-win-x64
```

### .NET グローバルツールとしてインストール

```powershell
dotnet pack src/TsqlInspect -c Release -o artifacts
dotnet tool install --global TsqlInspect --add-source ./artifacts
# 更新する場合:
# dotnet tool update --global TsqlInspect --add-source ./artifacts
```

インストールすると `~/.dotnet/tools` に `tsqlinspect` が配置されます。インストールせずに都度実行する場合は `dotnet run --project src/TsqlInspect -- <args>` を使用します。

## コーディングエージェントから実行ファイルを呼び出す手順

ビルド済みの実行ファイル（`tsqlinspect.exe` / `tsqlinspect`）が手元にある状態で、Claude Code・Codex・Cursor・GitHub Copilot・Antigravity などのコーディングエージェントから `tsqlinspect` を呼び出せるようにする手順です。

### 1. 実行ファイルを配置し、PATH に通す（推奨）

ビルドまたは `dotnet publish` で生成した実行ファイルを固定のディレクトリへ配置します（フレームワーク依存ビルドの場合は、依存 DLL や `runtimes/` を含む出力フォルダ一式をまとめて配置してください）。

Windows（PowerShell）でユーザー環境変数 `PATH` に追加する例（例: `C:\tools\tsqlinspect` に配置した場合）:

```powershell
$tsqlInspectDir = "C:\tools\tsqlinspect"
$currentPath = [Environment]::GetEnvironmentVariable("Path", "User")
$entries = if ([string]::IsNullOrWhiteSpace($currentPath)) { @() } else { $currentPath -split ';' }
if ($entries -notcontains $tsqlInspectDir) {
    $newPath = ($entries + $tsqlInspectDir) -join ';'
    [Environment]::SetEnvironmentVariable("Path", $newPath, "User")
}
```

macOS / Linux の例（例: `~/.local/bin/tsqlinspect` に配置した場合）:

```bash
chmod +x ~/.local/bin/tsqlinspect
# ~/.bashrc や ~/.zshrc 等に追記
export PATH="$HOME/.local/bin:$PATH"
```

> **重要**: `PATH` を変更したあとは、ターミナルおよび IDE / コーディングエージェントを再起動して環境変数を反映させてください。`PATH` に追加できない場合は、手順 2 の指示ファイルに実行ファイルのフルパス（例: `C:\tools\tsqlinspect\tsqlinspect.exe`）を明記します。

### 2. コーディングエージェントに使い方とパスを指示する

SQL Server を調査させたい対象プロジェクトの指示ファイルに、本リポジトリの [AGENTS.md](AGENTS.md) の内容をコピーするか、以下のように `tsqlinspect` の利用方法を追記します。

| コーディングエージェント | 指示ファイルの例 |
|---|---|
| Codex / Antigravity 等 | `AGENTS.md` |
| Claude Code | `CLAUDE.md` |
| Cursor | `.cursor/rules/tsqlinspect.mdc` または `AGENTS.md` |
| GitHub Copilot | `.github/copilot-instructions.md` |

既存プロジェクトの指示ファイルに追記する最小構成の例:

```markdown
## SQL Server 調査 (`tsqlinspect`)

- SQL Server のオブジェクト調査・DDL 取得・実行計画解析・チューニングには `tsqlinspect` CLI を使用する（`PATH` に通っていない場合は `C:\tools\tsqlinspect\tsqlinspect.exe` を直接呼び出す）。
- 接続先サーバー・DB は実行ごとに `-S` / `-d` オプションで明示指定する（自己署名証明書を使うローカル/開発環境では `-C` を付与する）。
- すべてのコマンドは標準出力に 1 つの JSON オブジェクトを返す。初回は `tsqlinspect help` でコマンド一覧を、`tsqlinspect connect test -S <server> -d <db>` で接続状態を確認すること。
- 個別コマンドの詳細は `tsqlinspect help <group>` で確認できる。
```

エージェントの実行承認プロンプトを毎回手動承認したくない場合は、各エージェントのコマンド許可設定（allowlist）に `tsqlinspect`（またはフルパス）を登録しておくとスムーズです。認証には可能な限り **Windows 統合認証**（既定 / `-E`）または **Microsoft Entra ID**（`--auth`）を利用し、本番環境では読み取り専用アカウントの利用を推奨します。

### 3. 動作確認

新しいターミナルで実行ファイルが呼び出せることを確認します（`PATH` 未設定時はフルパスで実行）。

```powershell
tsqlinspect help
tsqlinspect connect test -S "(localdb)\MSSQLLocalDB" -d TsqlInspectSample -C --pretty
```

正常に JSON が返ることを確認できたら、コーディングエージェントに「`tsqlinspect connect test -S "(localdb)\MSSQLLocalDB" -d TsqlInspectSample -C` を実行して接続先 SQL Server の情報を確認して」と依頼し、エージェントから実行ファイルを呼び出せることを確認してください。

## クイックスタート

```powershell
# 1. 接続先をオプションで指定して接続テスト
tsqlinspect connect test -S "(localdb)\MSSQLLocalDB" -d TsqlInspectSample -C --pretty

# 2. サーバー接続不要のオフライン T-SQL 静的検査
tsqlinspect tune lint --sql "SELECT * FROM dbo.Orders WHERE YEAR(OrderDate) = 2026" --pretty

# 3. ストアドプロシージャの統合診断
tsqlinspect tune proc sales.usp_CustomerReport -S "(localdb)\MSSQLLocalDB" -d TsqlInspectSample -C --pretty
```

## 接続とグローバルオプション

| オプション | 説明 |
|---|---|
| `-S, --server` | `host`, `host\instance`, `host,port`, `(localdb)\MSSQLLocalDB` |
| `-d, --database` | 接続先 DB（省略時はログイン既定 DB） |
| `-U, --user` | SQL 認証のログイン（省略時は Windows 統合認証） |
| `-P, --password` | SQL 認証のパスワード |
| `-E, --integrated` | Windows 統合認証を強制 |
| `--auth` | `default` / `sql` / `integrated` / `entra-default` / `entra-interactive` / `entra-msi` / `entra-sp` / `entra-integrated` / `entra-device-code` / `entra-workload` |
| `-C, --trust-server-certificate` | 自己署名証明書を信頼（ローカル/開発用） |
| `--encrypt` | `mandatory`（既定） / `optional` / `strict` |
| `--connect-timeout`, `-t, --timeout` | 接続（既定 15 秒） / コマンド（既定 30 秒、0=無制限）のタイムアウト |

出力制御: `--pretty`（インデント整形）、`--max-rows`（既定 200、0=無制限）、`--max-chars`（長い文字列の切り詰め、0=無制限）。詳細は [docs/commands.md](docs/commands.md) を参照してください。

## コマンドグループ一覧

| コマンドグループ | 主なサブコマンド | 内容 |
|---|---|---|
| `tsqlinspect help` | `help [<command...>] [--all]` | JSON ヘルプ（接続不要） |
| `tsqlinspect connect` | `test` | 接続確認・サーバー情報・診断機能チェック |
| `tsqlinspect objects` | `list`, `describe` | オブジェクト一覧、列・インデックス・FK・制約・トリガー・サイズ詳細 |
| `tsqlinspect ddl` | `get`, `search` | DDL 取得（行範囲/行番号可）、定義本文・オブジェクト名・列名の横断検索 |
| `tsqlinspect deps` | `get`, `check` | 依存関係グラフと T-SQL モジュールの静的参照解決チェック |
| `tsqlinspect sys` | `list`, `run`, `views`, `view` | DMV プリセット 37 種の実行、任意 `sys.*` / `INFORMATION_SCHEMA.*` ビュー参照 |
| `tsqlinspect xe` | `sessions`, `read`, `deadlocks`, `health` | 拡張イベント読み取り、デッドロック解析・所見化、`system_health` 要約 |
| `tsqlinspect ringbuffer` (`rb`) | `list`, `read` | リングバッファ一覧と XML レコードの JSON 変換 |
| `tsqlinspect health` | `check`, `list` | 53 項目のヘルスチェック（優先度付き所見と推奨対応） |
| `tsqlinspect tune` | `cache`, `table`, `proc`, `query`, `lint`, `snapshot`, `pressure`, `rules` | チューニング診断一式と全 167 ルール辞書 |
| `tsqlinspect querystore` (`qs`) | `status`, `top`, `query`, `regressed`, `plan`, `forced` | クエリストアの状態・上位クエリ・劣化検出・強制プラン・プラン解析 |
| `tsqlinspect plan` | `estimated`, `actual`, `cached`, `get`, `analyze`, `diff` | 実行計画の取得・解析・オフライン `.sqlplan` 解析・前後比較 |
| `tsqlinspect query` | `query --sql ...` / `--file ...` | 型付き `--param` 対応のアドホック SQL 実行 |

## 出力形式の概要

すべての出力は Schema v3 エンベロープに従います。詳細は [docs/output-schema.md](docs/output-schema.md) を参照してください。

成功時:

```json
{
  "ok": true,
  "command": "ddl get",
  "data": { ... },
  "meta": {
    "tool": "tsqlinspect",
    "version": "0.1.0",
    "schemaVersion": "3",
    "server": "localhost",
    "database": "TsqlInspectSample",
    "elapsedMs": 12,
    "rowCount": 3,
    "returnedCount": 3,
    "truncated": false
  }
}
```

失敗時（終了コード: `1`=引数/入力, `2`=接続, `3`=SQL/QS無効, `4`=未検出/曖昧, `10`=内部エラー, `130`=キャンセル）:

```json
{
  "ok": false,
  "command": "ddl get",
  "error": {
    "code": "NOT_FOUND",
    "retryable": false,
    "message": "Object 'Order' was not found.",
    "hint": "Check the object name and schema.",
    "details": { "candidates": ["sales.Orders (TABLE)"] }
  },
  "meta": { "tool": "tsqlinspect", "version": "0.1.0", "schemaVersion": "3", "elapsedMs": 8, "truncated": false }
}
```

## 読み取り専用とセキュリティについて

- `query`・`sys view`・`plan estimated|actual`・`tune query` は `ApplicationIntent=ReadOnly` で接続します（Always On 可用性グループ構成時は読み取り専用レプリカへルーティングされます）。
- ロック保持やトランザクション挙動への影響を避けるため、自動ロールバック用のトランザクションは張らずに SQL をそのまま実行します。本番環境では読み取り専用ログイン（`db_datareader` 等）で接続してください。
- 認証には可能な限り **Windows 統合認証**（`-E` / 既定）または **Microsoft Entra ID**（`--auth`）を使用してください。SQL 認証で `-P` / `--password` をコマンドライン引数に指定すると、シェル履歴やプロセス一覧にパスワードが残る可能性があるためご注意ください。

## テスト用データベース

[tests/sample-db.sql](tests/sample-db.sql) は LocalDB に `TsqlInspectSample` を作成します（テーブル・ビュー・プロシージャ・トリガー・型・シノニム・シーケンス、クエリストア有効、ワークロード実行）。`tune` の動作確認用に、ヒープ・未索引 FK・重複インデックス・インライン化されないスカラー UDF・問題を含むプロシージャ `sales.usp_CustomerReport` も含まれています。

```powershell
sqlcmd -S "(localdb)\MSSQLLocalDB" -I -f 65001 -i tests\sample-db.sql
```

## 制限事項

- テーブル DDL はカタログビューから生成するため、パーティション・圧縮・ファイルグループ・テンポラル/台帳設定・権限は含みません。
- 依存関係は SQL Server の依存関係追跡に基づくため、動的 SQL やアプリ側からの参照は検出できません。
- 多くの DMV には `VIEW SERVER STATE` / `VIEW DATABASE STATE`（SQL Server 2022 以降は `VIEW SERVER PERFORMANCE STATE` など）が必要です。
- クエリストアは SQL Server 2016 以降、待機統計は 2017 以降です。
- `active` / `blocking-tree`（`sys.dm_exec_input_buffer`）、`log-usage`（`sys.dm_db_log_stats`）、`stats-histogram` は SQL Server 2016 以降（SP 要件あり）です。`event_file` の時間絞り込みは 2017 以降でサーバー側、それ以前はクライアント側で行います。
- LocalDB など一部エディションではパフォーマンスカウンターや一部リングバッファが空のため、該当プリセット/チェックの結果が空になる場合があります。
- `tune cache` は `tsqlinspect` 自身が発行した SQL（先頭に `/*tsqlinspect*/` コメントを付与）を除外します。`tune lint` / `tune proc` の静的コード検査は T-SQL ScriptDom AST によるヒューリスティックです。

## 謝辞・参考プロジェクト

本ツールの診断ルール・ヘルスチェック・チューニング指標は、SQL Server コミュニティの以下のプロジェクト・プラクティスを参考にしています（実行計画診断ルールの一部は Performance Studio から移植しています）。詳細は [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) を参照してください。

- [Performance Studio](https://github.com/erikdarlingdata/PerformanceStudio) / [Darling Data](https://github.com/erikdarlingdata/DarlingData) (Erik Darling)
- [SQL Server First Responder Kit](https://github.com/BrentOzarULTD/SQL-Server-First-Responder-Kit) (`sp_Blitz`, `sp_BlitzIndex`, `sp_BlitzCache`, `sp_BlitzFirst`)
- [SQL Server Maintenance Solution](https://github.com/olahallengren/sql-server-maintenance-solution) (Ola Hallengren)
- SQL Server Diagnostic Information Queries (Glenn Berry)

## ライセンス

[MIT License](LICENSE)

