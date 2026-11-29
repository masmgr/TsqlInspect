# コマンドリファレンス

`tsqlinspect` の全 41 コマンド、共通オプション、入力構文、および `sys run` の全 37 DMV プリセットのリファレンスです。

> [!TIP]
> 各コマンドの詳細な引数・オプション制約・出力構造・実行例は、CLI 自身の JSON ヘルプでも最新情報を取得できます。
> ```powershell
> tsqlinspect help                  # 規約・グローバルオプション・グループ一覧・コマンドサマリー
> tsqlinspect help <group|command>  # 例: tsqlinspect help tune / tsqlinspect help plan get
> tsqlinspect help --all            # 全コマンドの完全なドキュメント
> ```

---

## 共通仕様

### グローバルオプション

すべてのコマンドで指定できます。接続先は実行ごとにコマンドラインオプションで指定します。

| オプション | 既定値 | 説明 |
|---|---|---|
| `-S, --server <host>` | — | SQL Server インスタンス（`host`, `host\instance`, `host,port`, `(localdb)\MSSQLLocalDB`） |
| `-d, --database <db>` | ログイン既定 DB | 接続先データベース |
| `-U, --user <user>` | — | SQL 認証のログイン名（省略時は統合認証） |
| `-P, --password <pass>` | — | SQL 認証のパスワード |
| `-E, --integrated` | `false` | Windows 統合認証を強制（`--user`/`--password` を無視） |
| `--auth <mode>` | `default` | 認証方式（下表参照） |
| `-C, --trust-server-certificate` | `false` | サーバー TLS 証明書を検証せずに信頼（ローカル/開発の自己署名証明書向け） |
| `--encrypt <mode>` | `mandatory` | 暗号化設定（`mandatory` / `optional` / `strict`） |
| `--connect-timeout <sec>` | `15` | 接続タイムアウト秒数（0 以上） |
| `-t, --timeout <sec>` | `30` | コマンドタイムアウト秒数（0 = 無制限） |
| `--pretty` | `false` | JSON をインデント整形して出力（既定はコンパクト 1 行） |
| `--max-rows <n>` | `200` | 結果セット / リストの最大件数（0 = 無制限） |
| `--max-chars <n>` | `0` | 長い文字列（SQL テキスト、定義、XML）の最大文字数（0 = 無制限） |

### 認証方式（`--auth`）

| モード | 動作 | 備考 |
|---|---|---|
| `default` | 既定。`--user` 指定時は SQL 認証、未指定時は Windows 統合認証 | |
| `sql` | SQL 認証 | `--user` 必須 |
| `integrated` | Windows 統合認証 | `--user`/`--password` は無視 |
| `entra-default` | Microsoft Entra ID（`ActiveDirectoryDefault`） | Azure CLI / 環境変数 / Visual Studio 等の資格情報チェーンを使用 |
| `entra-interactive` | Microsoft Entra ID（対話型ログイン） | ブラウザでサインイン |
| `entra-msi` | Microsoft Entra ID（マネージド ID） | ユーザー割り当て ID の場合は `--user` にクライアント ID を指定 |
| `entra-sp` | Microsoft Entra ID（サービスプリンシパル） | `--user`（クライアント ID）と `--password`（シークレット）必須 |
| `entra-integrated` | Microsoft Entra ID（統合認証） | |
| `entra-device-code` | Microsoft Entra ID（デバイスコードフロー） | |
| `entra-workload` | Microsoft Entra ID（ワークロード ID） | |

> [!NOTE]
> `-E` / `--integrated` は `default` / `integrated` 以外の `--auth` と併用できません。

### オブジェクト名の指定

`name`、`schema.name`、`[schema].[name]` のいずれでも指定できます。スキーマを省略した場合、データベース内で一意に一致するオブジェクトが自動解決されます。複数スキーマに同名オブジェクトが存在する場合は `AMBIGUOUS_NAME`（終了コード 4）となり、`error.details.candidates` に候補が返されます。

### 時間指定（`--since`, `--until`, `--recent`, `--history`）

以下のいずれかを指定できます。

- **相対指定**: `<数値><単位>` — `m`（分）、`h`（時間）、`d`（日）、`w`（週）。例: `30m`, `6h`, `7d`, `2w`
- **絶対指定**: ISO-8601 日時。例: `2026-11-01T09:00:00`, `2026-11-01T09:00:00+09:00`

### 型付き SQL パラメーター（`--param`）

`query`、`plan estimated`、`plan actual`、`tune query` で `--param name[:type]=value`（複数回指定可）が使えます。パラメーター名の先頭 `@` は省略可能です。

- 型を省略すると文字列としてバインドされます（暗黙の型変換を避けたい実行計画調査では型指定を推奨）。
- SQL `NULL` を渡す場合は型を指定して値に `null` を指定します（例: `--param customerId:int=null`）。
- 対応型:
  - 整数・真偽: `int` (`integer`), `bigint`, `smallint`, `tinyint`, `bit` (`bool`, `boolean` — `1/0/true/false/yes/no/on/off`)
  - 小数・数値: `decimal[(p,s)]` (`numeric`), `money`, `float`, `real`
  - 日時: `date`, `datetime`, `datetime2`, `datetimeoffset`, `time`
  - 文字列・バイナリ・GUID: `uniqueidentifier` (`guid`), `varchar[(n|max)]`, `nvarchar[(n|max)]`, `char[(n)]`, `nchar[(n)]`, `varbinary[(n|max)]`（16進文字列 `0x...`）

```powershell
tsqlinspect plan estimated --sql "SELECT * FROM sales.Orders WHERE CustomerId = @id AND OrderDate >= @since" `
  --param id:int=42 --param since:date=2026-01-01
```

---

## コマンド一覧（グループ別）

### トップレベル

| コマンド | 構文 | 説明 |
|---|---|---|
| `help` | `tsqlinspect help [<command...>] [--all]` | JSON 形式のヘルプを取得（接続不要） |
| `query` | `tsqlinspect query [--sql <string>] [--file <path>] [--param <name=value>]` | アドホック SQL を実行し全結果セットを JSON で返す（`ApplicationIntent=ReadOnly`、自動ロールバックなし） |

### `connect` — 接続確認

| コマンド | 構文 | 説明 |
|---|---|---|
| `connect test` | `tsqlinspect connect test` | 接続確認を行い、サーバーバージョン・エディション・現在 DB・ログイン・互換性レベル・診断機能の利用可否を返す |

### `objects` — オブジェクト調査

| コマンド | 構文 | 説明 |
|---|---|---|
| `objects list` | `tsqlinspect objects list [--type <string[]>] [--schema <string>] [--name-like <string>] [--include-system]` | 現在 DB のオブジェクト一覧（型・スキーマ・作成/更新日時） |
| `objects describe` | `tsqlinspect objects describe <names...>` | 1 つ以上のオブジェクトの構造詳細（列・型・NULL 許容・IDENTITY・既定値・計算列・インデックス・PK/UK/FK 双方向・CHECK 制約・トリガー・パラメーター・行数・サイズ） |

### `ddl` — DDL 取得・横断検索

| コマンド | 構文 | 説明 |
|---|---|---|
| `ddl get` | `tsqlinspect ddl get <names...> [--no-indexes] [--no-foreign-keys] [--no-triggers] [--line-numbers] [--lines <string>]` | オブジェクトの DDL 取得。テーブルはカタログビューから生成、ビュー/プロシージャ/関数/トリガーは格納定義を返す。`--lines 10-40 --line-numbers` で特定行範囲を抽出可能 |
| `ddl search` | `tsqlinspect ddl search <pattern> [--in <string>] [--regex] [--case-sensitive] [--whole-word] [--type <string[]>] [--schema <string>] [--context <int>] [--max-hits <int>]` | モジュール定義本文（行番号・前後コンテキスト行付き）、オブジェクト名、列名の横断検索 |

### `deps` — 依存関係と参照解決

| コマンド | 構文 | 説明 |
|---|---|---|
| `deps get` | `tsqlinspect deps get <name> [--direction <string>] [--depth <int>] [--no-columns]` | `sys.sql_expression_dependencies`、FK、トリガー、シノニムに基づく依存関係グラフ。エッジは常に「使う側 (`from`) → 使われる側 (`to`)」向き |
| `deps check` | `tsqlinspect deps check [<names...>] [--schema <string>] [--type <string[]>] [--name-like <string>] [--include-system] [--no-rules]` | `sys.dm_sql_referenced_entities` による静的参照のバインド検査。破損、未解決、あいまい、呼び出し元依存の参照を所見として返す |

名前を省略すると、接続先 DB で表示可能なユーザー T-SQL モジュールを対象とします。列挙用の 4 オプションは名前と併用できません。`--include-system` で列挙したシステムモジュールは SQL Server の依存関係追跡の対象外なので、スキップ理由を返します。モジュールの検査には `VIEW DEFINITION` 権限が必要です。

### `sys` — システムカタログビュー / DMV

| コマンド | 構文 | 説明 |
|---|---|---|
| `sys list` | `tsqlinspect sys list` | 組み込み DMV プリセット 37 種とパラメーター一覧（接続不要） |
| `sys run` | `tsqlinspect sys run <preset> [--param <name=value>] [--show-sql]` | 組み込み DMV プリセットを実行（一覧は後述） |
| `sys views` | `tsqlinspect sys views [--name-like <string>]` | サーバーで利用可能な `sys.*` / `INFORMATION_SCHEMA.*` ビューを探索 |
| `sys view` | `tsqlinspect sys view <view> [--columns <string[]>] [--where <string>] [--order-by <string>] [--describe]` | 任意のシステムビューを列指定・WHERE・ORDER BY 付きで参照（`--describe` で列定義を表示、`ApplicationIntent=ReadOnly`） |

### `xe` — 拡張イベント（Extended Events）

| コマンド | 構文 | 説明 |
|---|---|---|
| `xe sessions` | `tsqlinspect xe sessions` | 定義済みの XE セッション一覧（実行状態・自動起動・イベント・ターゲットとファイルパス） |
| `xe read` | `tsqlinspect xe read <session> [--event <string[]>] [--search <string>] [--top <int>] [--target <string>] [--file <string>] [--since <time>] [--until <time>]` | `ring_buffer` または `event_file` ターゲットからイベントを読み取り JSON 化（タイムスタンプは UTC） |
| `xe deadlocks` | `tsqlinspect xe deadlocks [--session <string>] [--top <int>] [--include-xml] [--no-rules] [--target <string>] [--file <string>] [--since <time>] [--until <time>]` | `system_health` 等からデッドロックグラフを構造化（victim・プロセス・ロックリソース）し、原因分類した統一 `findings[]` を出力 |
| `xe health` | `tsqlinspect xe health [--top <int>] [--target <string>] [--file <string>] [--since <time>] [--until <time>]` | `system_health` セッションの要約（`sp_server_diagnostics` コンポーネント状態・重大エラー・長時間待機・リングバッファイベント・デッドロック件数） |

### `ringbuffer`（別名 `rb`）— リングバッファ

| コマンド | 構文 | 説明 |
|---|---|---|
| `ringbuffer list` | `tsqlinspect ringbuffer list` | サーバー上に存在する `sys.dm_os_ring_buffers` の種別一覧（件数・最古/最新時刻） |
| `ringbuffer read` | `tsqlinspect ringbuffer read <type> [--top <int>] [--since <time>] [--raw]` | 指定種別のレコードを新しい順に取得し、XML を JSON に変換（タイムスタンプはサーバーのオフセット付き） |

### `health` — ヘルスチェック

| コマンド | 構文 | 説明 |
|---|---|---|
| `health check` | `tsqlinspect health check [--category <string[]>] [--check <string[]>] [--max-priority <int>] [--max-per-check <int>] [--no-rules]` | 53 種の組み込みチェックを実行し優先度順の `findings[]` を返す。権限やバージョン不足のチェックは `skipped` に理由付きで記録し全体を止めない |
| `health list` | `tsqlinspect health list [--category <string[]>]` | 全 53 チェックの一覧（カテゴリ・優先度・スコープ・閾値・推奨対応、接続不要） |

### `tune` — パフォーマンスチューニング診断

| コマンド | 構文 | 説明 |
|---|---|---|
| `tune cache` | `tsqlinspect tune cache [--source <string>] [--sort <string>] [--top <int>] [--object <string>] [--search <string>] [--query-hash <hex>] [--this-database] [--min-executions <int>] [--text-length <int>] [--no-plans] [--no-rules] [--since <time>] [--until <time>]` | プランキャッシュ（または `--source querystore` でクエリストア）の重い文を抽出し、実行統計・実行計画の警告を `findings[]` 化 |
| `tune table` | `tsqlinspect tune table <table> [--fragmentation] [--no-rules]` | テーブル単位のインデックス・使用状況・ロック/ラッチ待ち・ページ分割・不足インデックス（既存拡張候補含む）・統計鮮度・未索引 FK・重複/重なり・断片化（`--fragmentation`）を診断 |
| `tune proc` | `tsqlinspect tune proc <procedure> [--top-statements <int>] [--no-tables] [--no-code] [--no-rules] [--since <time>] [--until <time>]` | ストアドプロシージャ 1 本の統合診断（実行統計・文ごとのコスト順位・クエリストア回帰・プラン警告 `plan-*`・参照テーブル要約・静的コード検査 `code-*` とプラン裏付け相関） |
| `tune query` | `tsqlinspect tune query [--mode <string>] [--save <string>] [--no-tables] [--no-code] [--include-operators] [--no-rules] [--sql <string>] [--file <path>] [--param <name=value>]` | アドホック SQL / ファイルのワンショット診断（実行計画 `estimated`/`actual` + 参照テーブル診断 + 静的コード検査を 1 つの `findings[]` に統合、`ApplicationIntent=ReadOnly`） |
| `tune lint` | `tsqlinspect tune lint [--sql <string>] [--file <path>] [--object <string>] [--no-rules]` | ScriptDom AST による T-SQL 静的コード検査（`--sql` / `--file` は完全オフライン、`--object` 指定時のみ DB 接続） |
| `tune snapshot` | `tsqlinspect tune snapshot [--seconds <int>] [--top <int>] [--text-length <int>] [--no-rules]` | 短時間の差分サンプリング（待機・パフォーマンスカウンター・ファイル I/O・実行中リクエスト）で「今何が遅いか」を所見化 |
| `tune pressure` | `tsqlinspect tune pressure [--what <string>] [--minutes <int>] [--top <int>] [--text-length <int>] [--no-rules]` | CPU（スケジューラー・ワーカー・THREADPOOL・CPU 履歴）とメモリ（バッファプール・PLE・メモリグラント・セマフォ・低メモリ通知）の圧迫状況を診断 |
| `tune rules` | `tsqlinspect tune rules [--category <string[]>] [--id <string[]>]` | 全 167 診断ルールの辞書を参照（接続不要） |

### `querystore`（別名 `qs`）— クエリストア

| コマンド | 構文 | 説明 |
|---|---|---|
| `querystore status` | `tsqlinspect querystore status` | 現在 DB のクエリストア構成・状態・保持期間・件数 |
| `querystore top` | `tsqlinspect querystore top [--metric <string>] [--order <string>] [--top <int>] [--object <string>] [--search <string>] [--text-length <int>] [--since <time>] [--until <time>]` | 指定期間の上位リソース消費クエリ（duration / cpu / reads / writes / physical-reads / memory / executions） |
| `querystore query` | `tsqlinspect querystore query <query-id> [--no-runtime] [--since <time>] [--until <time>]` | 指定 `query_id` の詳細（全文・プラン一覧・強制状態・インターバル別実行統計・待機カテゴリ） |
| `querystore regressed` | `tsqlinspect querystore regressed [--metric <string>] [--recent <time>] [--history <time>] [--min-executions <int>] [--top <int>] [--text-length <int>]` | 直近ウィンドウ（`--recent`）と過去ウィンドウ（`--history`）を比較し劣化したクエリを検出 |
| `querystore plan` | `tsqlinspect querystore plan <plan-id> [--include-xml] [--save <string>] [--no-operators] [--no-rules]` | クエリストアに保存されたプランを解析（ツリー・ホットスポット・統一 `findings[]`） |
| `querystore forced` | `tsqlinspect querystore forced` | クエリストアで強制されているプラン一覧（失敗回数・理由付き） |

### `plan` — 実行計画の取得・解析・比較

| コマンド | 構文 | 説明 |
|---|---|---|
| `plan estimated` | `tsqlinspect plan estimated [--sql <string>] [--file <path>] [--param <name=value>] [--include-xml] [--save <string>] [--no-operators] [--no-rules]` | `SET SHOWPLAN_XML ON` による推定実行計画の取得と解析（SQL はコンパイルのみで実行されない、`ApplicationIntent=ReadOnly`） |
| `plan actual` | `tsqlinspect plan actual [--sql <string>] [--file <path>] [--param <name=value>] [--include-xml] [--save <string>] [--no-operators] [--no-rules] [--result-rows <int>]` | `SET STATISTICS XML ON` による実績実行計画の取得と解析（SQL が実際に実行される、`ApplicationIntent=ReadOnly`・自動ロールバックなし） |
| `plan cached` | `tsqlinspect plan cached [--search <string>] [--object <string>] [--query-hash <hex>] [--text-length <int>]` | プランキャッシュ（`sys.dm_exec_query_stats`）の軽量検索。返された `planHandle` を `plan get` に渡して解析 |
| `plan get` | `tsqlinspect plan get <plan-handle> [--start-offset <int>] [--end-offset <int>] [--include-xml] [--save <string>] [--no-operators] [--no-rules]` | `plan_handle` 指定でキャッシュ済み実行計画を取得・解析（`--start-offset` / `--end-offset` で大規模プロシージャ内の単一文を抽出可） |
| `plan analyze` | `tsqlinspect plan analyze [--file <path>] [--xml <string>] [--no-operators] [--no-rules]` | ローカルの `.sqlplan` ファイル・標準入力・XML 文字列をオフライン解析（接続不要） |
| `plan diff` | `tsqlinspect plan diff --before <spec> --after <spec>` | 2 つの実行計画を比較（コスト/実績差分・解消/新規発生した `findings`・プランハッシュ変化・ツリー比較）。`.sqlplan` ファイル（オフライン）、`qs:<plan_id>`、`cache:<plan_handle>[:start:end]` に対応 |

---

## `sys run` プリセット一覧（全 37 種）

`*` 付きパラメーターは必須です。実行例: `tsqlinspect sys run stats-histogram --param table=dbo.Orders`

### `activity`（9 種）

| プリセット | パラメーター（既定値） | 説明 |
|---|---|---|
| `active` | `text_length=1000`, `include_sleeping=True` | WhoIsActive 風の一覧（実行中リクエスト＋未コミットトランザクションを持つスリープセッション） |
| `blocking-tree` | `text_length=1000` | ヘッドブロッカーを頂点としたブロッキングツリー（階層・パス・待機・文・トランザクション経過時間） |
| `lock-waits` | — | ロック待ちリクエストとロック保持セッションのペア（誰が誰をどのオブジェクト・モードでブロックしているか） |
| `locks` | `session_id=` | セッション・リソース種別・モード・オブジェクト単位のロック集計 |
| `memory-grants` | `text_length=1000` | クエリメモリグラント（要求/付与/使用/理想サイズ）および `RESOURCE_SEMAPHORE` 待ち |
| `requests` | `text_length=1000` | 現在実行中のリクエスト一覧（`plan_handle` 付き） |
| `sessions` | `login=`, `database=` | ユーザーセッション一覧（ログイン・ホスト・アプリ・リソース使用量・オープン TX） |
| `transactions` | — | オープントランザクション一覧（経過時間・状態・ログ使用量） |
| `waiting-tasks` | `session_id=`, `include_system=False`, `text_length=1000` | 現在待機中のタスク（`sys.dm_os_waiting_tasks` の待機種別・ブロッカー・リソース詳細） |

### `indexes`（8 種）

| プリセット | パラメーター（既定値） | 説明 |
|---|---|---|
| `duplicate-indexes` | `table=`, `exact_only=False` | 完全重複および左プレフィックスが重なるインデックスの一覧 |
| `heaps` | `top=20` | ヒープテーブル一覧（サイズ・Forwarded Fetches・非クラスター化インデックス数） |
| `index-fragmentation` | `table=`, `min_pages=1000`, `mode=LIMITED` | インデックス断片化率とページ数（`sys.dm_db_index_physical_stats`） |
| `index-operational` | `table=`, `top=20`, `order=lock-waits` | ロック/ラッチ待ち・ページ分割・範囲スキャン/参照・ロックエスカレーション統計 |
| `index-usage` | `table=`, `unused_only=False` | 起動以降のインデックス使用状況（Seek/Scan/Lookup/Update）とサイズ |
| `missing-indexes` | `top=20`, `all_databases=False` | 不足インデックス提案（改善度スコアと `CREATE INDEX` 文付き） |
| `stats` | `table=`, `min_modified_pct=` | 統計の最終更新日時・サンプリング行数・更新以降の修正行数 |
| `stats-histogram` | **`table*`**, `stats=` | 指定テーブルの統計ヒストグラムステップ（`sys.dm_db_stats_histogram`）とヘッダー |

### `storage`（8 種）

| プリセット | パラメーター（既定値） | 説明 |
|---|---|---|
| `autogrowth-events` | `top=50`, `database=` | 既定トレースからのデータ/ログファイルの自動拡張・自動縮小イベント |
| `backups` | `database=` | `msdb` からの DB 別最終フル/差分/ログバックアップ日時・経過時間・サイズ |
| `db-files` | — | 現在 DB のデータ/ログファイル一覧（サイズ・使用量・最大サイズ・拡張設定） |
| `file-io` | `database=` | 起動以降のファイル別 I/O 統計と平均レイテンシ |
| `log-usage` | `database=` | トランザクションログ使用率・VLF 数・最終ログバックアップ・`log_reuse_wait` |
| `table-sizes` | `top=20` | 予約サイズ上位のテーブル一覧（行数・データ/インデックスサイズ） |
| `tempdb` | `top=20` | `tempdb` 全体の領域使用状況と上位消費セッション |
| `volumes` | — | DB ファイルが配置されたディスクボリュームの容量・空き領域 |

### `performance`（8 種）

| プリセット | パラメーター（既定値） | 説明 |
|---|---|---|
| `cpu-history` | `minutes=60` | `RING_BUFFER_SCHEDULER_MONITOR` からの分単位 CPU 使用率履歴（SQL Server / 他プロセス / Idle） |
| `memory` | — | SQL Server プロセスメモリ・OS メモリ状態・`max server memory`・PLE |
| `memory-clerks` | `top=20` | メモリクラーク別のメモリ消費量上位 |
| `memory-pressure` | `top=20` | `RING_BUFFER_RESOURCE_MONITOR` からの低メモリ通知履歴 |
| `perf-counters-delta` | `seconds=5` | 短時間サンプリングによる主要パフォーマンスカウンターの秒間レートと現在値 |
| `schedulers` | — | スケジューラー負荷（Runnable Tasks・Work Queue・ワーカー数・Pending Disk I/O） |
| `wait-stats-delta` | `seconds=5`, `top=20` | 短時間サンプリング中に発生した待機統計の差分 |
| `waits` | `top=20` | 起動以降の累積待機統計（無害な待機を除外） |

### `server`（4 種）

| プリセット | パラメーター（既定値） | 説明 |
|---|---|---|
| `agent-jobs` | — | SQL Server エージェントジョブ一覧と最終実行結果・所要時間 |
| `config` | `name_like=` | `sp_configure` 設定（`sys.configurations`） |
| `databases` | — | 全データベースの状態・復旧モデル・互換性レベル・ログ再利用待機・クエリストア有無・サイズ |
| `server-info` | — | サーバーバージョン・エディション・CPU/メモリ・起動時刻・稼働時間 |
