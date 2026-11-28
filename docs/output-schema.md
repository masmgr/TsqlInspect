# 出力スキーマ・JSON 契約仕様（Schema v2）

`tsqlinspect` はすべてのコマンドで **標準出力に JSON オブジェクトを 1 つだけ** 出力します（既定はコンパクト 1 行、`--pretty` でインデント整形）。
※例外として `--help` / `-h` / `--version` はプレーンテキストを出力します。JSON 形式のヘルプには `tsqlinspect help` を使用してください。

---

## 成功エンベロープと `meta`

```json
{
  "ok": true,
  "command": "tune lint",
  "data": { ... },
  "meta": {
    "tool": "tsqlinspect",
    "version": "0.1.0",
    "schemaVersion": "2",
    "rulesVersion": "2026.11.1",
    "completeness": "complete",
    "server": "localhost",
    "database": "TsqlInspectSample",
    "elapsedMs": 42,
    "rowCount": 2,
    "truncated": false
  }
}
```

※ `truncation` と `warnings` は該当が発生した場合にのみ出力されます。

### `meta` フィールド一覧

| フィールド | 型 | 出現条件 | 説明 |
|---|---|---|---|
| `tool` | string | 常時 | `"tsqlinspect"` |
| `version` | string | 常時 | CLI バージョン（例: `"0.1.0"`） |
| `schemaVersion` | string | 常時 | 出力契約バージョン（現在は `"2"`） |
| `rulesVersion` | string | 診断コマンド | 適用されたルールカタログのバージョン（例: `"2026.11.1"`） |
| `completeness` | string | `coverage` を返すコマンド | `"complete"`（全ソースが `collected` または `notRequested`）または `"partial"`（一部ソースが未取得・権限不足・無効等） |
| `server` | string | DB 接続時 | 接続先サーバー名 |
| `database` | string | DB 接続時 | 接続先データベース名 |
| `elapsedMs` | integer | 常時 | コマンド処理時間（ミリ秒） |
| `rowCount` | integer | 該当コマンド | 返却した主要リスト/結果の件数 |
| `truncated` | boolean | 常時 | `--max-rows` または `--max-chars` で切り詰めが発生したか |
| `truncation` | string[] | `truncated: true` 時 | 何が切り詰められたかと解除方法の説明 |
| `warnings` | string[] | 警告発生時 | 処理を継続できた非致命的な問題（権限不足による一部データ欠落など） |

---

## 観測カバレッジ（`coverage`）

複数のデータソースを参照するコマンド（`health check`、`tune *`、`xe *` など）では、`data.coverage.<source>` によって「**データが存在しなかった（0 件）**」ことと「**権限不足・機能無効・バージョン非対応で観測できなかった**」ことを明確に区別します。

```json
"coverage": {
  "planCache": {
    "status": "collected",
    "rowCount": 0,
    "absenceMeaning": "No matching cached statements were found in sys.dm_exec_query_stats.",
    "collectedAtUtc": "2026-11-28T12:00:00Z"
  },
  "queryStore": {
    "status": "disabled",
    "reason": "Query Store is OFF for this database.",
    "collectedAtUtc": "2026-11-28T12:00:00Z"
  }
}
```

### `coverage.<source>.status` の全 9 値

| status | `completeness` への影響 | 意味 |
|---|---|---|
| `collected` | complete | 正常に取得完了（`rowCount: 0` の場合は `absenceMeaning` が付与されることがある） |
| `notRequested` | complete | オプション指定（例: `--no-code`, `--no-tables`, `--fragmentation` 未指定）により意図的に収集を省略 |
| `unavailable` | partial | 対象ソースが存在しない・利用できない（例: ターゲットファイルが見つからない） |
| `disabled` | partial | 機能が無効（例: クエリストア OFF、XE セッション停止中） |
| `unsupported` | partial | 対象 SQL Server のバージョンやエディションが非対応 |
| `permissionDenied` | partial | 権限不足（`requiredPermission` に必要な権限名が記載されることがある） |
| `timeout` | partial | 該当ソースの取得がタイムアウト |
| `omitted` | partial | 上限や設定により一部省略 |
| `error` | partial | 該当ソースの取得中にエラーが発生 |

---

## 統一所見フォーマット（`findings[]` / `rules{}` / `summary`）

以下の診断コマンドはすべて同一の `findings[]` 契約を返します。

- `health check`
- `tune cache` / `tune table` / `tune proc` / `tune query` / `tune lint` / `tune snapshot` / `tune pressure`
- `plan estimated` / `plan actual` / `plan get` / `plan analyze`
- `querystore plan`
- `xe deadlocks`

### 優先度と重大度

sp_Blitz の慣例に従い、数値が小さいほど重要度が高く、`findings[]` は `priority` 昇順・`id` 昇順でソートされます。

| `priority` | `severity` | 意味 |
|---|---|---|
| `1–49` | `high` | データ損失・停止リスク・深刻な障害要因 |
| `50–99` | `medium` | パフォーマンス劣化や信頼性への明確な影響 |
| `100–199` | `low` | 改善価値が高い項目 |
| `200+` | `info` | 情報提供・ベストプラクティス提案 |

### `findings[]` の各フィールド

| フィールド | 型 | 説明 |
|---|---|---|
| `id` | string | ルール ID（kebab-case で安定。自動化やエージェントはこれをキーにできる） |
| `priority` | integer | 優先度（個別事象の深刻度に応じてルール既定値から上書きされる場合あり） |
| `severity` | string | `"high"` \| `"medium"` \| `"low"` \| `"info"` |
| `category` | string | カテゴリ（`plan`, `index`, `code`, `cache`, `config`, `database`, `storage`, `performance`, `deadlock`, `snapshot`, `cpu`, `memory`, `backup`, `statistics`） |
| `target` | object? | 対象箇所（`database`, `object`, `index`, `statistic`, `column`, `statementId`, `statementKey`, `rank`, `planIndex`, `nodeId`, `line`, `queryHash`, `planHandle`, `queryId`, `sessionId`, `waitType`, `file` 等） |
| `metrics` | object? | 数値メトリクス（camelCase キー、浮動小数は小数点第 2 位丸め） |
| `facts` | object? | 非数値の事実情報（日時・フラグ・名前・`extendsIndex`・`confirmedInPlan` 等） |
| `evidenceLevel` | string | 観測の根拠レベル（下表参照） |
| `runtimeImpact` | string | 実行時影響の計測状態（下表参照） |
| `causalStatus` | string | 因果関係の裏付け状態（下表参照） |
| `evidenceRefs` | string[]? | 関連する証拠への参照識別子 |
| `evidence` | string? | 短い証拠文字列（最大 300 文字。インデックス/統計所見ではレビュー可能な DDL 文） |
| `next` | NextAction[]? | 次に実行すべき構造化フォローアップアクション |

### 証拠・影響・因果ステータス

観察された事実と推測・静的解析結果を混同しないための 3 軸です。

| フィールド | 取りうる値 | 意味 |
|---|---|---|
| `evidenceLevel` | `staticOnly` | 静的コード解析（ScriptDom AST）のみから検出 |
| | `planObserved` | 推定/キャッシュ済み実行計画から検出 |
| | `runtimeObserved` | 実績プラン・DMV 実行統計・待機・デッドロック等の実行時データから検出 |
| | `metadataObserved` | カタログ・構成・インデックス定義・バックアップ履歴等のメタデータから検出 |
| `runtimeImpact` | `notMeasured` | 実行時コストは未計測 |
| | `estimatedOnly` | オプティマイザーの推定コスト/推定行数のみ |
| | `measured` | 実績の CPU・論理読み取り・経過時間・待機等で計測済み |
| `causalStatus` | `unverified` | 単一ソースからの検出（未裏付け） |
| | `corroborated` | 複数ソースで裏付け済み（例: `tune proc` で `code-*` と `plan-*` が同一文で一致） |
| | `confirmed` | 実行時データで直接確認済み |

### 構造化フォローアップアクション（`next[]`）

`next[]` の各要素は、シェル安全に実行できる引数配列（`argv[]`）と、実行コスト・副作用のメタデータを持ちます。データベーススコープのコマンドには `-d <database>` が自動付与されます。

```json
{
  "id": "inspect-table-tuning",
  "purpose": "Review indexes, missing-index candidates and statistics health for dbo.Orders.",
  "executable": "tsqlinspect",
  "argv": ["tune", "table", "dbo.Orders", "-d", "TsqlInspectSample"],
  "command": "tsqlinspect tune table dbo.Orders -d TsqlInspectSample",
  "connectionRef": "current",
  "expectedEvidence": ["indexes", "missingIndexes", "statistics", "tableFindings"],
  "execution": {
    "mode": "metadata",
    "executesUserSql": false,
    "costClass": "usuallyLow"
  }
}
```

#### `execution.mode` の 6 種

| `mode` | `executesUserSql` | `costClass` | 意味 |
|---|---|---|---|
| `metadata` | `false` | `usuallyLow` | カタログビュー参照のみ |
| `existingData` | `false` | `usuallyLow` | 既存の DMV・プランキャッシュ・クエリストア・XE 参照 |
| `compile` | `false` | `lowToMedium` | 推定プランのコンパイルのみ（SQL は非実行） |
| `timedSample` | `false` | `lowToMedium` | 数秒間の DMV 差分サンプリング |
| `pageScan` | `false` | `mediumToHigh` | 物理ページスキャンを伴う調査（例: 断片化詳細） |
| `execute` | `true` | `dependsOnQuery` | ユーザー SQL を実際に実行（例: `plan actual`） |

### `rules{}` と `summary`

- **`rules`**: 同じレスポンス内の `findings[]` に出現したルール ID の説明（`title`, `why?`, `fix`, `threshold?`, `verification?`, `caveats?`, `alternatives?`, `source`）を 1 回ずつ格納します。`--no-rules` で省略でき、後から `tsqlinspect tune rules --id <id>` で参照できます。
- **`summary`**: `{ "total": <件数>, "bySeverity": { "high", "medium", "low", "info" }, "byId": { "<rule-id>": <件数> } }` の形式で全体像を即座に把握できます。

### 実出力サンプル（`tune lint`・一部抜粋）

※ 実際には `code-select-star` も `findings[]` と `rules{}` に出力されますが、以下では 1 件目のみ抜粋しています。

```json
{
  "ok": true,
  "command": "tune lint",
  "data": {
    "source": "inline",
    "lines": 1,
    "parseErrors": [],
    "summary": {
      "total": 2,
      "bySeverity": { "high": 0, "medium": 0, "low": 1, "info": 1 },
      "byId": { "code-non-sargable": 1, "code-select-star": 1 }
    },
    "findings": [
      {
        "id": "code-non-sargable",
        "priority": 100,
        "severity": "low",
        "category": "code",
        "target": { "line": 1 },
        "evidenceLevel": "staticOnly",
        "runtimeImpact": "notMeasured",
        "causalStatus": "unverified",
        "evidence": "SELECT * FROM dbo.Orders WHERE YEAR(OrderDate) = 2026"
      }
    ],
    "rules": {
      "code-non-sargable": {
        "title": "Function applied to a column in a predicate",
        "fix": "Rewrite so the column stands alone ...",
        "verification": "Confirm in the execution plan whether the predicate causes a scan ...",
        "caveats": "Static check only: ...",
        "source": "tsqlinspect"
      }
    }
  },
  "meta": {
    "tool": "tsqlinspect",
    "version": "0.1.0",
    "schemaVersion": "2",
    "rulesVersion": "2026.11.1",
    "elapsedMs": 122,
    "rowCount": 2,
    "truncated": false
  }
}
```

---

## エラーエンベロープと終了コード

失敗時は `ok: false` となり、`error` に原因・再試行可否・対処ヒント・候補リストや SQL Server エラー詳細が入ります。

```json
{
  "ok": false,
  "command": "objects describe",
  "error": {
    "code": "NOT_FOUND",
    "retryable": false,
    "message": "Object 'Order' was not found.",
    "hint": "Check the object name and schema.",
    "details": {
      "candidates": ["sales.Orders (TABLE)"]
    }
  },
  "meta": {
    "tool": "tsqlinspect",
    "version": "0.1.0",
    "schemaVersion": "2",
    "elapsedMs": 18,
    "truncated": false
  }
}
```

SQL Server 起因エラー（`SQL_ERROR`）では `error.sqlErrors[]` に `{number, severity, state, line, message, procedure?}` が付与されます。一時的なエラー（タイムアウト `-2`、デッドロック `1205`、ロックタイムアウト `1222`、Azure SQL 一時的障害等）では `retryable: true` になります。

### エラーコードと終了コード一覧

| `error.code` | 終了コード | 説明 |
|---|---|---|
| `OK` | `0` | 成功 |
| `INVALID_ARGUMENT` | `1` | 引数・オプション指定誤り（不明なオプション、必須値不足、不正な選択肢） |
| `FILE_NOT_FOUND` | `1` | `--file` で指定したファイル/ディレクトリが存在しない |
| `INVALID_PLAN_XML` | `1` | 入力が有効な ShowPlan XML ではない |
| `NOT_SUPPORTED` | `1` | 対象オブジェクト種別やサーバーバージョンで非対応の操作 |
| `CONNECTION_FAILED` | `2` | サーバーへの接続・ログイン失敗。一時的な通信障害やタイムアウトは `retryable: true`、認証失敗や設定エラーは `false` |
| `SQL_ERROR` | `3` | SQL Server がエラーを返却（詳細は `error.sqlErrors` を参照） |
| `QUERY_STORE_OFF` | `3` | 現在データベースでクエリストアが無効 |
| `NOT_FOUND` | `4` | 指定オブジェクトやルール ID が見つからない（`error.details.candidates` に類似候補） |
| `AMBIGUOUS_NAME` | `4` | 複数スキーマに同名オブジェクトが存在（`schema.name` で修飾が必要） |
| `INTERNAL_ERROR` | `10` | 予期しない内部エラー |
| `CANCELLED` | `130` | ユーザー操作（Ctrl+C 等）によるキャンセル（`retryable: true`） |
