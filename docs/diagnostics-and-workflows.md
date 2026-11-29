# 診断・チューニングガイド & 実践ワークフロー

`tsqlinspect` のヘルスチェック（`health`）およびチューニング診断（`tune` / `plan` / `querystore` / `xe`）は、SQL Server コミュニティで広く実績のある診断プラクティスを参考に、**サーバー上にストアドプロシージャやオブジェクトを一切作成しない読み取り専用実装**（C# + 読み取り専用 SQL）として構築されています。

---

## 診断コマンドの全体像と参考元

| コマンド | 参考プラクティス | 役割・主な出力 |
|---|---|---|
| `health check` | sp_Blitz / sp_BlitzIndex | バックアップ・CHECKDB・サーバー構成・DB オプション・ストレージ・待機・インデックス・統計の 53 項目を一括チェック |
| `tune cache` | sp_BlitzCache / sp_QuickieStore | プランキャッシュ（`--source querystore` でクエリストア）の重い文に対し、実行統計の警告（パラメーター感応・スピル・過剰グラント・高頻度・多数プラン）と実行計画警告を統合出力 |
| `tune table <t>` | sp_BlitzIndex / Ola Hallengren | インデックスのキー/INCLUDE/サイズ/使用状況/ロック・ラッチ待ち/ページ分割、不足インデックス（既存拡張候補 `facts.extendsIndex` 付き）、統計鮮度、未索引 FK、重複/重なり/未使用、断片化（`--fragmentation`） |
| `tune proc <p>` | — | ストアドプロシージャ 1 本の統合診断（キャッシュ/クエリストア実行統計・文ごとのコスト順位・劣化検出・`plan-*` 警告・参照テーブル要約・ScriptDom `code-*` 静的検査とプラン裏付け相関） |
| `tune query` | — | アドホック SQL / ファイルのワンショット診断（推定または実績プラン + 参照テーブル診断 + 静的コード検査を 1 回で統合） |
| `tune lint` | — | ScriptDom AST によるオフライン静的コード検査（`--object` で DB モジュールにも対応） |
| `tune snapshot` | sp_BlitzFirst / Glenn Berry | `--seconds` 間の待機・カウンター・ファイル I/O・実行中リクエストを差分計測し、ブロッキング・ポイズン待機・CPU 圧迫・コンパイル過多・I/O 遅延などを所見化 |
| `tune pressure` | sp_PressureDetector | スケジューラー・ワーカー・THREADPOOL・CPU 履歴、メモリ構成・バッファプール・PLE・メモリグラント・セマフォ・低メモリ通知 |
| `deps check` | `sys.dm_sql_referenced_entities` | ビューやプロシージャなどの静的参照を解決し、バインドエラーと確認できた観測範囲を返す |
| `tune rules` | — | 全 167 診断ルールの辞書（`id`, `priority`, `title`, `why`, `fix`, `threshold`, `verification`, `caveats`, `alternatives`, `source`, `next`）。接続不要 |

---

## ルールカタログ概要（全 167 ルール / 15 カテゴリ）

すべての診断ルールは `tsqlinspect tune rules` でオフライン検索できます。

```powershell
tsqlinspect tune rules --category plan,code --pretty
tsqlinspect tune rules --id plan-implicit-conversion --pretty
```

| カテゴリ | ルール数 | 主な対象・検出内容 |
|---|---:|---|
| `plan` | 51 | 暗黙の型変換、キー参照、スキャン、不足インデックス、スピル、推定行数乖離、Eager Index Spool、スカラー UDF、テーブル変数、シリアルプラン理由、並列歪み等 |
| `index` | 20 | ヒープ、Forwarded Fetches、未索引 FK、重複/重なり/未使用/無効/仮想インデックス、低 Fill Factor、信頼されない制約、断片化（Ola 閾値）等 |
| `code` | 18 | 非 SARGable 述語、Catch-All `OR`、カーソル、`NOT IN` サブクエリ、`SELECT *`、`NOLOCK`、WHERE なし `UPDATE`/`DELETE`、`SET NOCOUNT` 欠如、スカラー UDF 呼び出し等 |
| `cache` | 11 | パラメーター感応、過剰/不足メモリグラント、高頻度実行、多数プラン、コンパイル時間過多、スピル発生文、クエリストア劣化等 |
| `config` | 10 | `max server memory`、MAXDOP、Cost Threshold for Parallelism、Optimize for Ad Hoc Workloads、リモート管理接続等 |
| `database` | 9 | 復旧モデルとログバックアップ不整合、自動縮小/自動クローズ、ページ検証、`TRUSTWORTHY`、互換性レベル、クエリストア状態等 |
| `storage` | 9 | ボリューム空き容量、高 I/O レイテンシ、VLF 過多、`tempdb` ファイル数/均等サイズ、自動拡張イベント多発等 |
| `performance` | 8 | ポイズン待機（`THREADPOOL`, `RESOURCE_SEMAPHORE` 等）、高待機カテゴリ、ロック待ち、コンパイル率等 |
| `deadlock` | 7 | デッドロック原因分類（キー参照、Serializable 範囲ロック、ロックエスカレーション、変換デッドロック、並列 Exchange、アクセス順序逆転等） |
| `snapshot` | 6 | ライブ計測中のブロッキング、長時間クエリ、ポイズン待機、I/O スパイク、メンテナンス実行中、コンパイル急増 |
| `cpu` | 4 | 高 CPU 使用率、Runnable Tasks 蓄積、ワーカー枯渇、`THREADPOOL` 待機 |
| `memory` | 4 | 低 PLE、メモリグラント待ち、メモリ圧迫通知、`max server memory` 圧迫 |
| `dependency` | 4 | バインドエラー、未解決のローカル参照、あいまい参照、呼び出し元依存の参照 |
| `backup` | 3 | フルバックアップ未取得/古い、ログバックアップ未取得/古い、CHECKDB 未実行/古い |
| `statistics` | 3 | 古い統計（更新閾値超過）、`NORECOMPUTE` 統計、自動統計更新無効 |

---

## 実践ワークフロー集

### スキーマ変更後の参照を確認する

`tsqlinspect deps check --schema dbo --type view,procedure` で対象を検査します。`deps-broken-reference` は SQL Server が返したバインドエラーを示します。Msg 2020 単独の場合は列依存関係が不完全なので、受信した未解決参照、所見の `next[]`、`coverage.referencedEntities` を併せて確認します。`deps-caller-dependent` に候補スキーマがある場合は、意図した参照先を確認してからスキーマを明示します。動的 SQL は検査対象外です。

### 1. 「今まさに遅い」原因を特定する

```mermaid
flowchart LR
    A["tsqlinspect tune snapshot --seconds 10"] --> B{"主な所見は？"}
    B -->|ブロッキング| C["tsqlinspect sys run blocking-tree<br/>tsqlinspect sys run lock-waits"]
    B -->|CPU / メモリ圧迫| D["tsqlinspect tune pressure"]
    B -->|特定の重いクエリ| E["tsqlinspect sys run active<br/>tsqlinspect plan get &lt;plan-handle&gt;"]
```

```powershell
# 1. 10秒間の差分スナップショットで全体像と待機カテゴリを取得
tsqlinspect tune snapshot --seconds 10

# 2. ブロッキングが出ている場合、ブロッキングツリーとロック待ち対象を確認
tsqlinspect sys run blocking-tree
tsqlinspect sys run lock-waits

# 3. CPU やメモリ圧迫が疑われる場合
tsqlinspect tune pressure
```

---

### 2. ストアドプロシージャのチューニングループ

`tune proc` はキャッシュ・クエリストア・実行計画・参照テーブル・静的コード検査を 1 回で統合します。同じ文で静的検査（`code-*`）と実行計画（`plan-*`）が一致すると、`target.statementKey` / `facts.confirmedInPlan` / `causalStatus: "corroborated"` が付与されます。

```mermaid
flowchart LR
    A["1. tsqlinspect tune proc dbo.usp_X"] --> B["2. tsqlinspect ddl get dbo.usp_X<br/>--lines N-M --line-numbers"]
    B --> C["3. tsqlinspect plan actual<br/>--save before.sqlplan"]
    C --> D["4. SQL / インデックスを修正"]
    D --> E["5. tsqlinspect plan actual<br/>--save after.sqlplan"]
    E --> F["6. tsqlinspect plan diff<br/>--before before.sqlplan --after after.sqlplan"]
```

```powershell
# 1. プロシージャの統合診断
tsqlinspect tune proc sales.usp_CustomerReport -d TsqlInspectSample

# 2. 所見の target.line 周辺を確認
tsqlinspect ddl get sales.usp_CustomerReport --lines 1-40 --line-numbers -d TsqlInspectSample

# 3. 修正前の実績プランを保存（本番では読み取り専用アカウント・副作用に注意）
tsqlinspect plan actual --sql "EXEC sales.usp_CustomerReport @Code = N'C001'" --save before.sqlplan --no-operators -d TsqlInspectSample

# 4. 修正後に再度取得して差分比較（コスト・実績・解消/新規 findings を検証）
tsqlinspect plan actual --sql "EXEC sales.usp_CustomerReport @Code = N'C001'" --save after.sqlplan --no-operators -d TsqlInspectSample
tsqlinspect plan diff --before before.sqlplan --after after.sqlplan
```

---

### 3. アドホック SQL 診断とオフライン静的検査

開発中・PR レビュー時はサーバー接続不要の `tune lint` で静的検査を行い、検証 DB があれば `tune query` で実行計画＋テーブル＋コードを一括診断します。

```powershell
# オフラインで SQL ファイルを静的検査
tsqlinspect tune lint --file queries/report.sql

# 検証 DB で推定プラン＋参照テーブル＋コードをワンショット診断
tsqlinspect tune query --file queries/report.sql --param customerId:int=42 --param since:date=2026-01-01 -d Sales

# 実績メトリクスまで取る場合
tsqlinspect tune query --file queries/report.sql --param customerId:int=42 --mode actual -d Sales
```

---

### 4. クエリストアによる過去分析・劣化（リグレッション）調査

```powershell
# 1. 直近 24 時間 vs 過去 7 日間で劣化したクエリを検出
tsqlinspect querystore regressed --recent 24h --history 7d --metric duration -d Sales

# 2. 対象 query_id のプラン履歴・待機カテゴリを確認
tsqlinspect querystore query 1234 -d Sales

# 3. 良かったプランと劣化したプランを直接比較
tsqlinspect plan diff --before qs:101 --after qs:205 -d Sales
```

---

### 5. テーブル・インデックス・統計の棚卸し

```powershell
# 1. DB 全体のインデックス・統計系ヘルスチェック
tsqlinspect health check --category index,statistics -d Sales

# 2. 問題のあるテーブルを深掘り（断片化チェック付き）
tsqlinspect tune table dbo.Orders --fragmentation -d Sales

# 3. 統計の偏りが疑われる場合はヒストグラムを確認
tsqlinspect sys run stats-histogram --param table=dbo.Orders -d Sales
```

> [!TIP]
> `index-missing` 所見で `CREATE INDEX` を追加する前に、必ず `facts.extendsIndex` を確認してください。既存インデックスへの列追加（キーまたは `INCLUDE`）で済む場合、重複インデックスの増殖を防げます。

---

### 6. デッドロック・サーバー異常の事後調査

```powershell
# 直近 7 日間のデッドロックを原因分類付きで取得
tsqlinspect xe deadlocks --since 7d

# system_health の全体要約（重大エラー・長時間待機・コンポーネント状態）
tsqlinspect xe health --since 24h

# リングバッファから CPU・メモリ圧迫履歴を確認
tsqlinspect sys run cpu-history --param minutes=120
tsqlinspect sys run memory-pressure
```
