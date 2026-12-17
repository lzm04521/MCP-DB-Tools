# MCP Database Tools

[![release](https://github.com/lzm04521/MCP-DB-Tools/actions/workflows/release.yml/badge.svg)](https://github.com/lzm04521/MCP-DB-Tools/actions/workflows/release.yml)
[![GitHub release](https://img.shields.io/github/v/release/lzm04521/MCP-DB-Tools)](https://github.com/lzm04521/MCP-DB-Tools/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](./LICENSE)

为支持 MCP（Model Context Protocol）的 Agent（[Claude Code](https://docs.anthropic.com/claude-code)、[Codex](https://developers.openai.com/codex) 等）提供安全数据库访问能力的本机工具服务。基于 .NET 8 + 官方 `ModelContextProtocol` SDK（无状态 Streamable HTTP），支持 SQL Server、MySQL、Oracle、PostgreSQL 四种数据库，内置 SQL 安全守卫、多项目多环境配置、审计日志与本机 Admin UI。

## 亮点

- **AI 友好返回**：缺省 text 纯文本（状态行 + 列名行 + TSV 数据），无 JSON 外壳与转义税，省 token
- **安全分级**：只读白名单 + 三层黑名单 + 写环境白名单 + 生产环境兜底强制只读，四道防线
- **性能护栏**：环境级「禁止全模糊匹配」开关（默认关闭）——开启后 `LIKE '%关键字%'` 这类无法走索引的查询在执行前被拒，避免生产库全表扫描
- **错误自愈**：猜列名/表名报错时自动附真实列清单或相近表候选，Agent 一轮改对，省无效往返
- **元数据探索**：`db_schema` 一站式表清单/列/索引/外键/模糊搜索/列名反查，替代手写四方言 `information_schema` SQL
- **故障友好**：网络不通默认 15 秒内快速失败并按项目提示"检查 VPN 或网络"，Agent 不再连环盲试白等
- **开箱即用**：Windows 安装包双击即用（托盘常驻 + 应用内更新），改配置即时热重载

## 工作原理

```
MCP 客户端（Claude Code / Codex / …）
    │  POST http://127.0.0.1:61123/mcp（无状态，服务重启不失效）
    ▼
MCP 工具层  db_list / db_query / db_schema / db_explain
    │  参数解析、limit/offset/dryRun/format
    ▼
SQL 安全守卫  SqlGuard：白名单 + 三层黑名单（只读/写池按环境二选一）
    │  生产环境后端兜底强制只读
    ▼
并发闸门  每 (project, environment) 独立限流，超限排队
    ▼
数据库 Provider  SQL Server / MySQL / Oracle / PostgreSQL（连接池参数自动拼接）
    │
    ▼
审计日志  Channel 异步串行落盘 SQLite（audit.db）
    │
    ▼
返回 AI 友好结构（columns + TSV 分离、\N=NULL、状态行含行数/耗时/截断标记）
```

单进程同时承载：系统托盘 UI（WinForms）+ Admin Web（`/admin`）+ MCP HTTP（`/mcp`），仅监听 `127.0.0.1`。

## 功能特性

- **四数据库支持**：SQL Server、MySQL、Oracle（兼容 11g R2+）、PostgreSQL
- **多项目多环境**：同一项目维护 `dev` / `test` / `prod` 等多环境，设置默认环境；项目级"需要 VPN"标记（连接失败提示分流，存量配置默认需要）
- **SQL 安全守卫**：白名单（只读语句）+ 三层黑名单双重校验，拦截多语句注入
- **非生产环境 DB 写支持**：环境配置 `allowWrite=true` 时，允许 `INSERT` / `UPDATE` / `DELETE` / `CREATE` / `ALTER` / `DROP INDEX` / `MERGE` / `REPLACE` 等 DML/DDL，以及 `COMMENT ON`（补表/列注释）写操作，返回受影响行数；生产环境（`isProduction=true`）后端兜底强制只读，与 `allowWrite` 互斥（即便手改 `config.json` 也不生效）
- **全局关键字分只读池/写池**：阻止关键字按环境开关分别生效；Admin UI 关键字页额外展示代码内置固定关键字（只读，无法在页面修改）
- **配置热重载**：改 `config.json` 即时生效，无需重启（端口除外）；内容无效或文件被移走时保持上一次有效的配置，启动时内容无效会弹窗提示并退出
- **并发与连接池可控**：每个 `(project, env)` 独立并发闸门，避免高并发打满连接池
- **审计日志**：本地 SQLite 全局记录查询与阻止，支持自动/手动清理；可选记录查询结果（弹窗懒加载查看）
- **AI 友好返回**：四工具缺省返回 text 纯文本；`db_query` 可传 `format="tsv"/"json"`、`db_list` 可传 `format="json"` 回退结构化 JSON
- **分页与写影响预估**：`db_query` 支持 `offset` 分页（方言自动拼接、截断时状态行标 `nextOffset` 续翻）与 `dryRun` 预估（UPDATE/DELETE 变换 COUNT 只读查询返回 `~N affected (estimated)`，不执行写）
- **元数据探索**：`db_schema` 两级按需加载表清单/列/索引/外键（`sample` 可采样）；`table` 含 `%` 模糊搜表名、`column` 按列名反查含该列的表；Oracle / MySQL / SQL Server 的 `table` 可带 `用户.表` 前缀，Oracle 的 `V$` 等同义词名可直接查；表不存在返回 `TABLE_NOT_FOUND` 并附相近表
- **错误自愈**：猜列名/表名报错（列名无效 / ORA-00904 / ORA-00942 等）时，FAIL 消息自动附相关表真实列清单（去重，按与猜错列名的相近程度排序，被截断时提示用 `db_schema` 取完整清单）或相近表候选；SQL Server 按驱动错误号分类，不受报错语言影响；Oracle / MySQL 带 `用户.表` 前缀的表、Oracle 的同义词名（如 `V$SESSION`）也能附列清单；Oracle 同名表多用户下自动限定单一 owner，不再返回重复列
- **执行计划**：`db_explain` 对只读语句返回执行计划（MySQL/PG EXPLAIN、SQL Server SHOWPLAN 不实际执行、Oracle DBMS_XPLAN）
- **故障快速失败**：建连超时默认 15 秒（可配），网络断开时先于客户端超时返回 FAIL，并按项目"需要 VPN"标记提示"疑似 VPN 未连接/疑似网络不通，请停止重试"；查询超时默认 120 秒，客户端放弃后不空耗数据库
- **本机 Admin UI**：浏览器维护 `config.json`，含测试连接、按数据库类型拆解 / 生成连接串的表单弹窗、配置迁移、备份管理、审计查看、全局设置、系统设置与关于页一键更新
- **系统托盘应用**：WinExe 单 exe，双击运行常驻系统托盘（无控制台黑窗）；Velopack 打包，支持应用内在线更新

## 快速开始

### 1. 安装

**Windows 用户（推荐）**：从 [GitHub Releases](https://github.com/lzm04521/MCP-DB-Tools/releases) 下载 `McpDbTools-win-Setup-<版本号>.exe` 双击安装（Velopack 安装包，self-contained，免装 .NET 运行时）。安装后常驻系统托盘，可在 Admin UI「系统设置」页开启开机自启。

**源码构建 / 非 Windows**：

```bash
git clone https://github.com/lzm04521/MCP-DB-Tools.git
cd MCP-DB-Tools
dotnet build
dotnet run --project src/McpDbTools.Server
```

### 2. 配置数据库

编辑 [src/McpDbTools.Server/config.json](src/McpDbTools.Server/config.json)（安装版在 `%ProgramData%\McpDbTools\config.json`，建议直接用 Admin UI 维护），在 `databases` 下添加项目与环境：

```jsonc
{
  "databases": {
    "my-project": {
      "displayName": "示例项目",
      "defaultEnvironment": "test",
      // 数据库是否需要 VPN 才能访问（仅影响连接失败提示文案；缺省视为 true）
      "requiresVpn": true,
      "environments": {
        "test": {
          "displayName": "测试环境",
          "isProduction": false,
          "type": "sqlserver",
          "connectionString": "Server=.;Database=MyDb;Trusted_Connection=true;TrustServerCertificate=true;",
          "maxRows": 1000,
          "commandTimeout": 120,
          // 非生产环境可开启写操作（生产环境即便设 true 也会被后端兜底强制只读）
          "allowWrite": true,
          "disabledKeywords": []
        },
        "prod": {
          "displayName": "生产环境",
          "isProduction": true,
          "type": "sqlserver",
          "connectionString": "Server=prod;Database=MyDb;User Id=readonly;Password=***;TrustServerCertificate=true;",
          "maxRows": 500,
          "commandTimeout": 120,
          "blockFuzzyMatch": true,          // 禁止全模糊匹配（默认 false）
          "disabledKeywords": []
        }
      }
    }
  }
}
```

> 程序默认读取 `%ProgramData%\McpDbTools\config.json`（Windows 跨用户共享数据目录，与程序目录分离便于升级，Velopack 每版本解压到 `%LocalAppData%` 不影响数据），可用环境变量 `ConfigStore__ConfigPath` 覆盖。**首次部署后，config.json 位于 `%ProgramData%\McpDbTools\`，不在 exe 同目录**——请通过 Admin UI 维护，或直接编辑该文件。文件不存在时空配置启动，可后续通过 Admin UI 补齐。开发时若用源码目录下的 config.json，需显式设置该环境变量。

### 3. 接入 MCP 客户端

本工具通过 MCP Streamable HTTP 与 Agent 通信（无状态模式，服务重启/更新不影响客户端会话）。服务须先启动，再让 MCP 客户端连接 `http://127.0.0.1:<port>/mcp`（默认端口 61123，可由 config.json `port` 字段或 `--admin-port` 覆盖）。

> 建议先用 Admin UI 测试连接、确认配置无误再接入客户端：浏览器打开 `http://127.0.0.1:61123/admin`。

#### Claude Code

在 `mcp.json`（项目级 `.mcp.json` 或用户级配置）中配置 `mcpServers`：

```json
{
  "mcpServers": {
    "db-tools": {
      "type": "http",
      "url": "http://127.0.0.1:61123/mcp"
    }
  }
}
```

或用 CLI 一条命令添加（CLI 默认 scope 是 `local`，用户级加 `-s user`，项目级共享 `.mcp.json` 加 `-s project`）：

```bash
claude mcp add --transport http db-tools http://127.0.0.1:61123/mcp
```

#### Codex

在 `~/.codex/config.toml`（或项目级 `.codex/config.toml`）中配置，HTTP 模式只需写 `url`：

```toml
[mcp_servers.db-tools]
url = "http://127.0.0.1:61123/mcp"
```

> Codex 默认工具执行超时 `tool_timeout_sec = 60` 秒。如果数据库查询可能较慢，可在 `[mcp_servers.db-tools]` 下追加 `tool_timeout_sec = 120` 调大。

#### 其它 MCP 客户端

按各自文档以 Streamable HTTP URL 接入即可。

### 4. 验证接入

重启客户端后，在对话中让 Agent：

1. 先调用 `db_list`（不传参数）查看可用项目；
2. 再用 `db_list(project="xxx")` 查看该项目环境；
3. 探索表结构用 `db_schema`（不传 table 得表清单，传 table 得列/索引/外键；table 含 `%` 模糊搜表名，`column` 参数反查列所在表）；
4. 最后调用 `db_query` 执行查询；慢查询分析用 `db_explain`。

## Admin UI

浏览器打开 `http://127.0.0.1:61123/admin` 即可维护配置：

![Admin UI](assets/admin-ui.png)

功能分八个页面：

- **项目配置**（`#/projects`）：增删项目和环境，**key 创建后不可修改**；维护连接字符串、数据库类型、`maxRows`、`commandTimeout`、环境级并发/连接池参数与阻止关键字、与「禁止全模糊匹配」开关；项目级"需要 VPN"开关（连接失败提示分流，默认勾选）；内置测试连接（不落盘）；连接字符串可用「表单编辑」弹窗按数据库类型拆成字段修改或从零填写，其余关键字原样保留，可先测试连接再写回原文；每个环境的「连接配置」卡片内只读显示后台采集到的数据库实际信息（版本、隔离级别、是否只读、账号权限等），打开页面不会触发采集；「重置连接池」可手动重置当前已保存环境的连接池（关闭空闲连接，正在执行的查询不受影响；按已保存的配置生效，不连库），某环境连接成片异常时用。
- **配置迁移**（`#/transfer`）：勾选项目导出配置 JSON，粘贴导入并预览四类变更（新增/更新/删除/跳过）与校验问题。
- **全局关键字**（`#/keywords`）：维护只读池 / 写池全局默认与按类型追加的阻止关键字；展示代码内置固定关键字（只读，无法在页面修改）。
- **审计日志**（`#/audit-log`）：按项目/环境/类型/状态/时间/SQL 关键词筛选，分页查看，长文本点击弹窗复制。纯只读。
- **备份管理**（`#/backups`）：列出、下载、恢复（恢复前自动快照可撤销）、删除配置备份。
- **全局设置**（`#/settings`）：展示配置文件路径；审计日志与备份文件的自动清理开关和保留天数；手动清理两者（按 10/20/30/50 天）。
- **系统设置**（`#/system`）：查看/修改 Web 端口（改后自动重启生效）、开机自启开关、一键注册 MCP 到 Claude Code、重启服务。
- **关于**（`#/about`）：当前版本、检查更新（展示最新版本与更新说明）、一键更新（下载 → 自动安装并重启，Velopack 增量更新）。

写入安全：保存前自动备份当前 `config.json`，经临时文件校验后原子替换，避免 MCP 进程读到半写入文件。生产环境显示风险提示。保存会重写为标准 JSON，原注释与手工排版不保留。

## MCP 工具

### db_list

列出数据库项目与环境，**按需加载**避免环境多时返回数据量过大。建议查询前先调用。

| 参数          | 类型   | 必填 | 说明                                                                       |
| ------------- | ------ | ---- | -------------------------------------------------------------------------- |
| `project`     | string | 否   | 项目名。不传返回项目索引（轻量）；传则返回该项目环境详情                    |
| `environment` | string | 否   | 环境名，配合 `project` 缩小到单环境。单独传无意义                          |
| `format`      | string | 否   | 返回格式：缺省 `text` 纯文本；传 `"json"` 回退 JSON 结构（行为同下表矩阵） |

空白字符串等同未传。行为矩阵：

| project    | environment | 返回 |
|------------|-------------|------|
| 不传       | —           | 项目索引：每项目一行 `name (default env)`，不含环境 |
| 传（存在） | 不传        | 该项目全环境详情 |
| 传（存在） | 传（存在）  | 该单环境详情 |
| 传（存在） | 传（不存在）| `FAIL ENVIRONMENT_NOT_FOUND` + 可用环境列表（json 档附该项目全环境 `environments`） |
| 传（不存在）| 任意        | `FAIL PROJECT_NOT_FOUND` + 可用项目列表（json 档附 `availableProjects`） |

环境详情每个环境输出两行：第一行 tab 分列，`name  type  databaseName  prod=y|n  write=y|n  maxRows=N`，六个决策字段便于 Agent 按库类型组织 SQL、在生产环境谨慎操作；第二行 `info`（两个空格缩进，`info` 后接 tab）是后台采集的库实际情况（隔离级别、RCSI、只读、账号权限、大小写、时区等），`采集中` 表示尚未采集完成，`采集失败:原因` 表示该项不可用。传错时错误文案直接附可用项目或环境列表，可据此重试。

### db_query

在指定项目和环境上执行 SQL。只读环境仅允许 `SELECT` 等只读语句；写环境（`allowWrite=true` 且 `isProduction=false`）支持 `INSERT` / `UPDATE` / `DELETE` / `CREATE` / `ALTER` / `DROP INDEX` / `MERGE` / `REPLACE` 等 DML/DDL 与 `COMMENT ON`（补表/列注释）写操作，返回受影响行数 `affectedRows`。生产环境后端兜底强制只读。

| 参数          | 类型   | 必填 | 说明                                                                           |
| ------------- | ------ | ---- | ------------------------------------------------------------------------------ |
| `project`     | string | 是   | 项目名，对应 `config.json` 中 `databases` 的键                                 |
| `sql`         | string | 是   | SQL 语句；只读环境仅允许只读操作，写环境另支持 DML/DDL 写操作；SQL Server 读语句每张表加 `WITH (NOLOCK)` |
| `environment` | string | 否   | 环境名；未传时使用项目的 `defaultEnvironment`                                  |
| `limit`       | int    | 否   | 临时限制返回行数，必须为正整数；最终取 `min(limit, maxRows)`，不能突破配置上限 |
| `format`      | string | 否   | 返回格式三档：缺省 `text` 纯文本（见下方示例）；`"tsv"` JSON 壳 + `rowset`；`"json"` JSON 壳 + `rows` 二维数组 |
| `offset`      | int    | 否   | 跳过前 N 行再返回（仅读语句）；方言拼接由工具完成。SQL Server/Oracle 要求 SQL 带 `ORDER BY`；SQL 自带 `LIMIT`/`OFFSET`/`FOR UPDATE` 或多语句时不可用；截断时状态行标 `[truncated, nextOffset=N]` 供续翻 |
| `dryRun`      | bool   | 否   | 写影响行数预估：标准形态 `UPDATE`/`DELETE` 变换为 `COUNT` 只读查询返回 `OK ~N affected (estimated)` 状态行，不执行写；INSERT/DDL/别名/多表/TOP/CTE 等返回 `DRYRUN_UNSUPPORTED`；不可与 `limit`/`offset` 同用 |

缺省返回 text 纯文本（首行状态行 + 列名行 + TSV 数据，制表符分列、换行分行、`\N` 表示 NULL、二进制列显示 `<binary NB>`）：

```
OK 2 rows @my-project/test (sqlserver) 123ms
Id	Name	CreatedAt
1	张三	2024-01-15
2	李四	2024-03-22
```

状态行标注规则：成功行末尾附查询耗时（<1s 为 `823ms`，≥1s 为 `12.3s`）；`offset` 分页时类型后附 `, offset=N`；截断时行尾附 `[truncated, nextOffset=M]`（未截断无标记）；dryRun 单行 `OK ~N affected (estimated) @...`；写成功单行 `OK N affected @...`；读语句耗时 ≥5s 时输出末尾附一句慢查询提示（引导用 `db_explain` 分析执行计划）；失败单行 `FAIL 错误码 @项目/环境: 错误消息`（不带执行耗时）。

`format="tsv"` 返回 JSON 壳（`columns` + `rowset`，字段含 `rowCount`/`truncated`），`format="json"` 时 `rowset` 替换为 `rows` 二维数组——两档为结构化回退，适合程序化消费。

错误以 FAIL 状态行（text 缺省）或结构化 JSON（tsv/json 档）返回，不抛到协议层；猜列名/表名类错误（`QUERY_ERROR`）的消息会自动附相关表真实列清单（`表 X 列: ...`，已去重，按与猜错列名的相近程度排序；被截断时结尾为 `…（共 N 列，完整清单用 db_schema(table=X)）`，`X` 用 SQL 里的写法，带前缀就带前缀）或相近表候选（`相近表: ...`）。SQL Server 按驱动错误号分类，不受报错语言影响；Oracle / MySQL 带 `用户.表` 前缀的表、Oracle 的同义词名（如 `V$SESSION`）也能附列清单（PostgreSQL 带前缀的表不附）。超时或客户端取消发生时，驱动即使把取消报成普通错误（如 Oracle 的 `ORA-01013`），也按超时/取消归类，不再记为 `QUERY_ERROR`（`db_query` / `db_schema` 及 Oracle / MySQL / PostgreSQL 的 `db_explain`；SQL Server 的 `db_explain` 除外）。常见错误码：

| 错误码                  | 说明                                 |
| ----------------------- | ------------------------------------ |
| `PROJECT_NOT_FOUND`     | 项目不存在                           |
| `ENVIRONMENT_REQUIRED`  | 未指定环境且无默认环境               |
| `ENVIRONMENT_NOT_FOUND` | 环境不存在                           |
| `TABLE_NOT_FOUND`      | `db_schema` 指定的表不存在或当前账号无权查看（附相近表） |
| `SQL_BLOCKED`           | SQL 被安全守卫阻止                   |
| `FUZZY_MATCH_BLOCKED`   | 环境开启「禁止全模糊匹配」，SQL 含首字符为通配符的 LIKE 或 INSTR / CHARINDEX 等包含匹配 |
| `SQL_PARSE_ERROR`       | SQL 为空或无法识别首关键字           |
| `RATE_LIMITED`          | 并发达上限，排队等待超时             |
| `QUERY_CONNECT_TIMEOUT` | 建立连接超时（默认 15 秒内快速失败；消息按项目"需要 VPN"标记提示检查 VPN 或网络，并建议停止重试）|
| `QUERY_CONNECT_FAILED`  | 连接数据库失败（驱动在建连阶段直接报错，不是超时）；消息带驱动原始报错，同样按项目"需要 VPN"标记提示检查 VPN 或网络，并建议停止重试 |
| `QUERY_TIMEOUT`         | 查询执行超时（超过 `commandTimeout`，默认 120 秒）|
| `QUERY_SESSION_FAULT`   | 数据库报告语句被取消、但工具并未请求取消——通常是该环境的连接会话异常；也可能是数据库侧的人工 / 资源管理器取消，这种情况工具同样会清掉该环境的连接池并把读语句重发一次（最坏约两倍读上限）。读语句（含 dryRun 的 COUNT、db_schema）已自动重试一次，仍失败才返回；写语句与 `db_explain` 不自动重试。收到即停手，提示用户在管理页对该环境点「重置连接池」或重启服务 |
| `QUERY_ERROR`           | 数据库执行错误                       |
| `PARAMETER_ERROR`       | 参数冲突：offset 用于写语句、dryRun 用于读语句、dryRun 组合 limit/offset、多语句或自带分页/锁子句等 |
| `OFFSET_REQUIRES_ORDER_BY` | SQL Server/Oracle 分页且 SQL 无 ORDER BY |
| `DRYRUN_UNSUPPORTED`    | INSERT/DDL/表别名/SET 含子查询/多表/TOP/CTE 等形态不支持影响行数预估 |

### db_schema

列出数据库元数据，两级按需加载（与 `db_list` 哲学一致）：不传 `table` 返回表清单（schema、表名、注释、估算行数）；传 `table` 返回该表列/索引/外键三段；`table` 含 `%` 为表名模糊搜索；`column` 参数按列名反查含该列的表。替代手写四方言 `information_schema` / `sys.*` / `all_*` 元数据 SQL。

| 参数          | 类型   | 必填 | 说明                                                       |
| ------------- | ------ | ---- | ---------------------------------------------------------- |
| `project`     | string | 是   | 项目名                                                     |
| `environment` | string | 否   | 环境名；未传时使用项目的 `defaultEnvironment`              |
| `table`       | string | 否   | 表名（可带 `用户.表` 前缀；Oracle、MySQL、SQL Server 支持，PostgreSQL 暂不支持），仅允许常规标识符字符；**含 `%` 时转为表名模糊搜索**（`%` 通配、`_` 按字面） |
| `column`      | string | 否   | 按列名反查含该列的表（返回 schema/表名/列名三列）；可含 `%` 模糊；与 `table` / `sample` 互斥 |
| `sample`      | int    | 否   | >0 时附 `SELECT *` 采样前 N 行（需配合精确 `table`，服务端限行取 `min(sample, maxRows)`；SQL Server 带 `WITH (NOLOCK)`，环境禁用了 `NOLOCK` 或 `WITH` 时不加）；采样失败不影响结构信息，末尾加一行 `提示: 采样失败: …`；Oracle 所属用户名不是常规标识符时不采样，末尾加一行 `提示: 未采样：所属用户名不是常规标识符` |

返回 text 纯文本：首行状态行 `OK tables @项目/环境 (类型) {耗时}`（末尾的 `{耗时}` 是整个调用的总耗时，格式同 `db_query`；单表模式为 `table=名`，模糊搜索为 `tables~模式`，列名反查为 `column=名`），其后每段以 `# 段名 (行数) {耗时}` 起始 + 列名行 + TSV 数据（段体与 `db_query` 同一编码）：表清单/模糊搜索模式单段 `tables`；单表模式三段 `columns` / `indexes` / `foreignKeys`，sample 时追加 `sample` 段；列名反查单段 `matches`。段头的 `{耗时}` 是该段查询自己的用时（不含建连；`sample` 段例外，含自己的建连），如 `# columns (22) 4.1s`；该段被截断时段头行尾附 `[truncated]`。说明：Oracle 对象名以大写存储（模板内部按 `UPPER` 匹配），`all_*` 视图仅返回当前用户有权限可见的对象；同名表存在于多个用户下时，列/索引/外键段自动限定单一 owner（当前 schema 优先，否则取列数最多的用户，并在末尾加一行说明），不返回跨用户重复列；查不到返回 `TABLE_NOT_FOUND` 并附相近表。所有段之后可能出现的 `提示:` 行一共四种，按出现顺序：同名表多用户（`提示: 表 X 在多个用户下存在（…），当前账号默认 schema 下没有，已显示 …`）、同义词（`提示: X 是同义词，已按 用户.表 查询`）、采样失败（`提示: 采样失败: …`）/ 未采样（`提示: 未采样：所属用户名不是常规标识符`）。各库行数为统计信息估算值，非精确计数。

### db_explain

返回 SQL 执行计划，慢查询分析用。仅分析**只读语句**——写语句即使在写环境（`allowWrite=true`）也返回 `SQL_BLOCKED`（写环境下 SqlGuard 会对写语句放行，工具显式按语句类型拒绝）。

| 参数          | 类型   | 必填 | 说明                                          |
| ------------- | ------ | ---- | --------------------------------------------- |
| `project`     | string | 是   | 项目名                                        |
| `sql`         | string | 是   | 只读 SQL 语句                                 |
| `environment` | string | 否   | 环境名；未传时使用项目的 `defaultEnvironment` |

返回计划行集（text 纯文本：状态行 + 列名行 + TSV，与 `db_query` 读形状同构），按方言输出：MySQL 为传统 `EXPLAIN` 列（id/select_type/table/type/key/rows/Extra）；PostgreSQL 为默认文本格式计划；SQL Server 为 `SHOWPLAN_ALL` 计划列（StmtText/PhysicalOp/EstimateRows/TotalSubtreeCost 等，**不实际执行**）；Oracle 经 `DBMS_XPLAN` 输出（依赖 PLAN_TABLE，精简权限账号缺失时报 `QUERY_ERROR` 并提示）。不支持 `EXPLAIN ANALYZE`（会实际执行语句）。

## 配置

完整配置见 [src/McpDbTools.Server/config.json](src/McpDbTools.Server/config.json)。核心结构：

```jsonc
{
  "defaultDisabledKeywords": ["DROP", "DELETE", "UPDATE"],
  // 写池：allowWrite=true 环境的全局阻止关键字，空时回退代码内置 BuiltInWrite
  "defaultWriteDisabledKeywords": ["DROP TABLE", "TRUNCATE"],
  "defaultDisabledKeywordsByType": {
    "sqlserver": ["BULK INSERT", "xp_cmdshell"],
    "mysql": ["LOAD DATA", "FLUSH"],
    "oracle": ["FLASHBACK", "PURGE"],
    "postgresql": ["COPY", "VACUUM", "ANALYZE"]
  },
  // 并发与连接池全局默认（缺省时用内置默认 10/5/100/15）
  "defaultMaxConcurrency": 10,
  "defaultMaxConcurrencyWaitSeconds": 5,
  "defaultMaxPoolSize": 100,
  "defaultConnectTimeoutSeconds": 15,
  // 运维清理（缺省时全部关闭，由 Admin UI「全局设置」维护）
  "maintenance": {
    "auditLogAutoCleanup": false,
    "auditLogRetentionDays": 30,
    "backupAutoCleanup": false,
    "backupRetentionDays": 30
  },
  "databases": {
    "<项目>": {
      "displayName": "项目显示名",
      "defaultEnvironment": "test",
      // 需要 VPN 才能访问（缺省 true；仅影响连接失败提示文案）
      "requiresVpn": true,
      "environments": {
        "<环境>": {
          "displayName": "环境显示名",
          "isProduction": false,
          "type": "sqlserver|mysql|oracle|postgresql",
          "connectionString": "...",
          "maxRows": 1000,
          "commandTimeout": 120,
          "blockFuzzyMatch": false,          // 可选，默认 false；开启后 db_query 拒绝全模糊匹配
          "maxConcurrency": 10,           // 可选，覆盖全局（<=0 回退全局）
          "maxPoolSize": 100,
          "connectTimeoutSeconds": 15,
          "disabledKeywords": []
        }
      }
    }
  }
}
```

> 残留的旧 `audit` 节点会被静默忽略；`maintenance` 缺省时全部关闭，向后兼容。

### 三层 SQL 阻止关键字

| 层级 | 字段                                                    | 作用域                         |
| ---- | ------------------------------------------------------- | ------------------------------ |
| 全局 | `defaultDisabledKeywords`                               | 所有数据库、所有项目、所有环境 |
| 类型 | `defaultDisabledKeywordsByType`                         | 按数据库类型追加               |
| 环境 | `databases.<项目>.environments.<环境>.disabledKeywords` | 单个环境追加                   |

最终阻止列表 = 全局 ∪ 按类型 ∪ 环境。全部转大写去重；下层只能追加，不能缩减上层。

> **只读池 / 写池**：`defaultDisabledKeywords` 是只读环境（`allowWrite` 缺省或 `false`）的全局阻止关键字，覆盖 `DROP` / `DELETE` / `UPDATE` / `INSERT` 等所有写动词；`defaultWriteDisabledKeywords` 是写环境（`allowWrite=true` 且非生产）的全局阻止关键字，默认放开业务写（`INSERT` / `UPDATE` / `DELETE` / `CREATE` / `ALTER` / `DROP INDEX` / `MERGE` / `REPLACE` / `COMMENT ON`），保留结构删除、系统级、账号权限、动态 SQL 等高危项。同一环境按 `allowWrite` 开关二选一，由后端解析时按"`isProduction=true` 强制只读，否则看环境 `allowWrite`"自动选池；`defaultDisabledKeywordsByType` 与环境级 `disabledKeywords` 在两种环境下都按上述三层规则追加。

### 禁止全模糊匹配（环境级）

`databases.<项目>.environments.<环境>.blockFuzzyMatch`（默认 `false`）。开启后该环境的 `db_query` 在触达数据库前拒绝两类无法使用索引、必然全表扫描的写法，返回 `FUZZY_MATCH_BLOCKED`：

- 首字符为通配符的 `LIKE`：`列 LIKE '%关键字%'`、`列 LIKE '%关键字'`、`列 LIKE '_关键字%'`（含 `NOT LIKE`、`ILIKE`、SQL Server 的 `N'…'`）
- 字符串定位函数与数字比较：`CHARINDEX(…) > 0`、`INSTR(…) > 0`、`DBMS_LOB.INSTR(…) > 0`，`LOCATE` / `POSITION` / `STRPOS` / `PATINDEX` 同类写法

判据是"索引能否用上"，四类数据库一致：索引只看模式的**第一个字符是不是通配符**。`'关键字%'`（前缀匹配）和 `'a%b%'`（中间通配）仍可按前缀走索引，不受影响。写语句（`UPDATE` / `DELETE` 带 `LIKE '%…%'`）与 `dryRun` 同样被拒；`db_explain` 只出计划不执行，不受影响；系统视图、数据字典不豁免，查表名/列名请用 `db_schema`。

> PostgreSQL 装有 `pg_trgm` 扩展并建了三元组索引时，`'%关键字%'` 可以走索引，这类环境不开启即可。
> 该开关只拦"必然全扫"的写法，不是完整的慢查询防护：前缀很宽的 `'1%'`、列被函数包裹、无索引列上的等值条件仍可能扫表，兜底是查询超时。

### 并发与连接池

为避免高并发下 `db_query` 因连接池耗尽或线程池饥饿而卡死：

| 配置项 | 全局默认 key | 环境级覆盖 | 内置默认 |
| ------ | ------------ | ---------- | -------- |
| 每环境最大并发查询数 | `defaultMaxConcurrency` | `maxConcurrency` | 10 |
| 超载排队最长等待秒数 | `defaultMaxConcurrencyWaitSeconds` | —（仅全局） | 5 |
| 连接池上限 | `defaultMaxPoolSize` | `maxPoolSize` | 100 |
| 建立连接超时秒数 | `defaultConnectTimeoutSeconds` | `connectTimeoutSeconds` | 15 |
| 查询执行超时秒数 | —（仅环境级） | `commandTimeout` | 120 |

- 每个 `(project, environment)` 独立并发闸门，慢库不拖累其它环境；超限排队，等待超时返回 `RATE_LIMITED`。
- 连接池上限与建连超时按数据库类型拼接到连接串（如 SQL Server 的 `Max Pool Size` / `Connect Timeout`），并作为建连兜底超时。
- 建连超时默认 15 秒：远小于常见 MCP 客户端 30 秒工具超时，网络断开（VPN 未连）时 FAIL 能先于客户端超时返回，消息按项目 `requiresVpn` 提示"疑似 VPN 未连接/疑似网络不通，请停止重试"。
- 查询超时默认 120 秒：客户端已放弃等待后，服务端不继续空耗数据库；确有长查询需求的环境可显式调大 `commandTimeout`。
- 环境级 `<=0` 或留空回退全局；全局未配置用内置默认。旧 config.json 不写这些字段时取新默认值，且支持热重载。

### 审计日志

审计日志**全局开启**，记录到 `%ProgramData%\McpDbTools\audit.db`（SQLite，WAL 模式，与 config.json 同目录），MCP 写入与 Admin 读取可同进程并发。

- 每次成功解析到项目与环境的 `db_query` 都会记录一条（含被阻止与执行失败）；早期参数解析错误（项目/环境不存在）不入库。
- 写入经 Channel 入队、单消费者串行落盘，避免高并发下线程池饥饿与写锁竞争。
- 清理策略由「全局设置」的 `maintenance` 节点控制：默认不清理，可开启按保留天数的自动清理（后台服务每小时检查，随 Web 进程常驻运行），也可手动按 10/20/30/50 天清理。
- 「全局设置」的「记录查询结果」开关（`maintenance.auditRecordResults`，默认关闭）开启后，成功的 `db_query` 会把完整查询结果（columns + rows）以 JSON 存入 `audit_log_result` 子表（1:1 关联主表）。结果集不限制大小，关闭开关或失败查询不入子表。审计日志列表不展示结果，点击 SQL 单元格弹窗时按需懒加载渲染为表格（含行号、NULL 灰字、滚动）。开关关闭前的老记录无结果数据，弹窗提示「该记录无查询结果」。开启后请关注 `audit.db` 体积，配合自动/手动清理使用。

## 安全模型

**信任边界（本机信任模型）**：`/admin` 与 `/mcp` 同进程同端口，均仅监听 `127.0.0.1`，且 `/mcp` 与 `/admin/api/*` **均不鉴权**——`/admin` 的会话 cookie 仅限浏览器 `/admin` 路径，不保护 API 调用。任何能访问 `127.0.0.1:<port>` 的本机进程或 Agent 都可调用 `/admin/api/*` 修改配置，或经 `/mcp` 查询数据库。远程访问、TLS、端点鉴权留作后续独立设计；多用户主机或不受信任环境暂不适用。

**白名单（按数据库类型）**：

- 通用：`SELECT`、`WITH`（CTE）
- MySQL 额外：`SHOW`、`DESCRIBE` / `DESC`、`EXPLAIN`
- Oracle 额外：`DESCRIBE` / `DESC`
- SQL Server 额外：`EXEC` / `EXECUTE`（只读环境仅限下述只读诊断过程）、`DBCC`（仅只读诊断子命令）、`sp_help`、`sp_tables`、`sp_columns` 等系统存储过程
- PostgreSQL 额外：`EXPLAIN`、`SHOW`、`TABLE`、`VALUES`（不含 `EXECUTE`：PG 中为执行 prepared statement，动态 SQL 语义，风险高）

**只读环境的过程调用**：只放行一组内置的只读诊断过程，按过程名的最后一段匹配、不校验所属库与架构：`sp_columns`、`sp_databases`、`sp_enum_errorlogs`、`sp_help`、`sp_helpdb`、`sp_helpfile`、`sp_helptext`、`sp_pkeys`、`sp_readerrorlog`、`sp_spaceused`、`sp_tables`、`sp_who`、`sp_who2`、`xp_enum_errorlogs`、`xp_readerrorlog`。其余过程、动态 SQL（`EXEC ('…')`）、变量、`EXECUTE AS`、四段名与 `AT` 子句（转到链接服务器）、过程组写法（`EXEC sp_help;2`，`;2` 指同名过程的另一个成员）一律拒绝；Oracle / MySQL / PostgreSQL 的只读环境不开放过程调用。校验覆盖同一条批里每一处 `EXEC` / `EXECUTE` / `CALL`，关键字出现在语句的任何位置都算——Oracle / MySQL 里名为 `exec` / `execute` / `call` 的列、PostgreSQL 里名为 `call` / `execute` 的列也会被拒绝，写成带引号的标识符即可（Oracle 用 `"EXEC"`，MySQL 用 `` `exec` ``，PostgreSQL 用 `"call"`）。过程名要直接写，不加方括号或双引号（`EXEC [dbo].[sp_help]` 会被当作动态 SQL 拒绝）；批的首条语句省略 `EXEC`、直接写过程名时按同样的规则检查（只有 `sp_help`、`sp_tables`、`sp_columns`、`sp_pkeys`、`sp_spaceused`、`sp_helptext` 这 6 个可以省略，如 `sp_help 't'`）。`sp_spaceused` 带 `@updateusage = 'TRUE'` 会顺带更正空间统计（跑 `DBCC UPDATEUSAGE`，需要 `db_owner` 权限）。

**黑名单**：`DROP`、`DELETE`、`UPDATE`、`INSERT`、`ALTER`、`CREATE`、`TRUNCATE`、`MERGE`、`GRANT`、`REVOKE` 等，外加按类型和环境追加的关键字。只在注释和字符串字面量**之外**的代码上匹配（按各方言的引号与注释规则识别；带引号的标识符算代码，里面的字样照样匹配），命中的关键字一次全部列出。两种情况会把字面量也纳入检查：出现把字符串交给别处执行的构造（`OPENQUERY`、`OPENROWSET`、`OPENDATASOURCE`、写环境里的过程调用（`EXEC …`）、`PREPARE`、PostgreSQL 的 `DO` 与 `CREATE FUNCTION` / `PROCEDURE` 的函数体等）；SQL 里有扫描器拿不准的写法：未闭合的字符串或注释、注释的结束位置不确定等（此时按原文整段检查，被注释隔开的多词关键字照样能拦）。

**写环境追加白名单**（`allowWrite=true` 且 `isProduction=false`）：在只读白名单基础上追加 `INSERT`、`UPDATE`、`DELETE`、`MERGE`、`REPLACE`、`CREATE`、`ALTER`、`DROP INDEX`、`COMMENT ON` 等写动词首关键字。首关键字是 `EXEC` / `EXECUTE` / `CALL` 的语句在写环境一律拒绝（动态 SQL 入口）。这些动词在只读环境会被首关键字白名单拒绝；在写环境放行，但仍受写池黑名单（结构删除、系统级、动态 SQL 等）与多语句注入扫描约束。生产环境（`isProduction=true`）后端兜底强制只读，即使手改 `config.json` 设置 `allowWrite=true` 也不生效。

**校验链**：扫描并抹掉注释与字面量 → 首关键字白名单 → DBCC 子命令校验 → 只读环境过程调用校验 → 全文黑名单扫描，可拦截 `SELECT 1; DROP TABLE x`、`SELECT 'a--b'; DROP TABLE x` 这类多语句注入；`db_query` 与 `db_explain` 共用

## 开发指南

### 构建与测试

```bash
dotnet build                                            # 构建（slnx 解决方案）
dotnet test                                             # 全部测试（xUnit，纯逻辑层，不依赖真实数据库）
dotnet test --filter "FullyQualifiedName~SqlGuardTests" # 单个测试类
dotnet run --project src/McpDbTools.Server              # 启动托盘应用（/admin + /mcp）
dotnet run --project src/McpDbTools.Server -- --admin-port 61123   # 指定端口（默认 61123）

# 开发时使用源码目录的 config.json（默认读 %ProgramData%\McpDbTools\config.json）
ConfigStore__ConfigPath=D:/GitHub/MCP-DB-Tools/src/McpDbTools.Server/config.json \
  dotnet run --project src/McpDbTools.Server
```

> 开发时 `dotnet run` 走控制台 + ASP.NET Core logging 管道；托盘应用（WinExe）无控制台，日志走文件（数据目录 `logs/app-yyyyMMdd.txt`）。日志文件写不进去（被占用、磁盘满、无权限）时服务照常运行：托盘会提示，恢复后自动续写并在文件里留一行缺口说明。

### 项目结构

```text
src/McpDbTools.Server/
├── Admin/             # Admin API、配置读写、测试连接、备份管理、全局设置
├── Audit/             # 审计日志（SQLite + Channel 异步串行写入）
├── Configuration/     # 配置模型、加载校验、热重载、三层关键字合并、连接串拼接、DataDirectoryResolver 数据目录解析
├── Database/          # 四种数据库 provider + 工厂 + 每环境并发限流器 + 环境实际信息后台采集（env-info.json）
├── Maintenance/       # 运维清理后台服务（审计日志/备份自动清理）
├── Hosting/           # TrayHost 托盘宿主、WebHostRunner（后台运行 Web 宿主）、RunningState、RestartHelper（改端口延迟重启）、StartupError（启动失败提示）
├── Logging/           # FileLoggerProvider（托盘无控制台时文件日志；写失败不抛、目录被删自动重建，托盘提示）
├── Security/          # SqlGuard SQL 安全守卫
├── Tools/             # db_list / db_query / db_schema / db_explain 四个 MCP 工具
├── wwwroot/admin/     # 静态 Admin UI（无 npm 构建链 SPA）
└── Program.cs         # 运行模式入口
```

### 技术栈

.NET 8（net8.0-windows + WinForms 托盘）、ASP.NET Core Minimal API、原生 HTML/CSS/JS、[ModelContextProtocol](https://github.com/modelcontextprotocol/csharp-sdk) 2.2.0（无状态 Streamable HTTP）、[Velopack](https://github.com/velopack/velopack)（Windows 安装包 + 应用内在线更新）、SqlClient / MySqlConnector / Oracle.ManagedDataAccess.Core / Npgsql、Microsoft.Data.Sqlite、xUnit。

### 配套 Skill

[`skills/db-query/`](skills/db-query/) 是配套的 Agent 参考 skill（四工具使用规范、四 DBMS 语法差异、生产变更四件套等），可安装到 Claude Code / ZCode 等 Agent 使用；[`.claude-plugin/`](.claude-plugin/) 为 Claude Code plugin 发布清单。

## 发布与部署

### 目录结构

Velopack 安装版：程序与用户数据物理分离，应用更新（增量 delta）只切换程序，用户数据不丢失：

```text
%LocalAppData%\McpDbTools\                # Velopack 安装目录（每版本解压到此，更新自动切换）
├── current\McpDbTools.Server.exe
├── current\wwwroot\admin\                # SPA 静态资源
└── ...

%ProgramData%\McpDbTools\                  # 用户数据目录（跨版本、跨用户共享，更新不丢）
├── config.json                           # 配置
├── audit.db                              # 审计日志（首次写入自动创建）
├── env-info.json                         # 环境实际信息（版本/隔离级别等，每天采集一次；可再生缓存）
├── logs\app-yyyyMMdd.txt                 # 托盘应用文件日志
└── backups\                              # 配置备份（保存自动生成）
```

> 数据目录由 `DataDirectoryResolver` 集中解析，优先级：调用方传入 > 环境变量 `ConfigStore__ConfigPath` > `%ProgramData%\McpDbTools` > exe 同目录。多数情况下无需关心，默认值即可。

### 发布版本安装（推荐）

从 [GitHub Releases](https://github.com/lzm04521/MCP-DB-Tools/releases) 下载 `McpDbTools-win-Setup-<版本号>.exe` 双击安装：

- 安装后自动建开始菜单 / 桌面快捷方式，运行后常驻系统托盘
- 在 Admin UI「系统设置」页开启**开机自启**、**一键注册 MCP** 到 Claude Code
- **应用更新**：在「关于」页检查更新并一键安装（Velopack 增量 delta，更新源默认 GitHub Releases，展示更新说明）

便携使用可下载 `McpDbTools-win-Portable-<版本号>.zip`，解压后直接运行 `McpDbTools.Server.exe`。

> 当前仅发布 Windows x64。macOS / Linux 请走下方「手动发布」自行构建（注意 Velopack 仅 Windows，需自行配置常驻进程）。

### 从源码打包发布

仓库根目录的 [`release.ps1`](release.ps1) 完成"`dotnet publish`（self-contained win-x64）→ `vpk pack` 生成 Velopack 安装包"：

```powershell
.\release.ps1
```

依赖 `dotnet` SDK 与 [vpk](https://github.com/velopack/velopack) 全局工具（`dotnet tool install -g vpk`）。版本号取最近 git tag（去前缀 `v`），产物输出到 `Releases\`：`McpDbTools-win-Setup-<版本号>.exe`（安装器）、`McpDbTools-win-Portable-<版本号>.zip`（便携包）、`McpDbTools-*-full.nupkg` + 增量 delta、`releases.win.json`（更新元数据）。

发到 GitHub Releases 供应用内检查更新（需 Personal Access Token）：

```powershell
vpk upload github -o Releases --repoUrl https://github.com/lzm04521/MCP-DB-Tools --token <TOKEN> --publish
```

CI 自动发布：打 `v*` tag 触发 [`.github/workflows/release.yml`](.github/workflows/release.yml)，自动执行 `release.ps1` + 创建 Release + 上传 assets（含 `releases.win.json`）。

### 手动发布

如不走部署脚本（例如远程机器、便携部署、或非 Windows 平台）：

```bash
# Windows
dotnet publish src/McpDbTools.Server -c Release

# 指定目标架构（self-contained 单文件，免装运行时）
dotnet publish src/McpDbTools.Server -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
dotnet publish src/McpDbTools.Server -c Release -r win-arm64 --self-contained true -p:PublishSingleFile=true

# 非 Windows（macOS / Linux）—— 官方不发布这些平台的包，需自行构建
dotnet publish src/McpDbTools.Server -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true
dotnet publish src/McpDbTools.Server -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true
```

发布产物拷到目标目录后，首次运行会自动在 `%ProgramData%\McpDbTools` 创建数据目录与空配置。也可用环境变量 `ConfigStore__ConfigPath` 指定自定义路径。

> 非 Windows 平台构建产物后需自行配置常驻进程（systemd 单元、launchd 等）与 MCP 客户端连接 `http://127.0.0.1:<port>/mcp`；系统托盘 UI（WinForms）与 Velopack 在线更新仅 Windows 可用。

### 常驻与开机自启

托盘应用（Windows）常驻后台，开机自启由 Admin UI「系统设置」页控制（注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，当前用户级，无需管理员），无需 NSSM 服务或登录计划任务：

```bash
# 前台运行（调试）
McpDbTools.Server.exe --admin-port 61123
```

服务启动后同时暴露 Admin UI（`/admin`）与 MCP HTTP（`/mcp`）；MCP 客户端只需配置 URL，不感知承载方式。

## 已知限制

- 只读诊断过程按过程名的最后一段匹配，不校验所属库与架构
- 有些写法扫描器拿不准，遇到就按原文整段检查，注释和字符串里的黑名单字样同样会被拦：未闭合的字符串或注释；MySQL / PostgreSQL 的 SQL 字符串或带引号的标识符里带反斜杠；行注释的结束位置不确定（单独的 `\r`、注释里有 U+2028 这类字符）；MySQL 的 `--` 后面跟的是空格 / Tab / 换行 / 回车以外的控制字符或非 ASCII 字符（算不算空白取决于连接字符集）；Oracle 的块注释里又出现 `/*`；PostgreSQL 里数值、或 `$` 开头的串后面又出现 `$`；MySQL 带版本号的可执行注释（`/*!99999 … */` 这类）里的字符串、行注释含 `*/`，或内容里又出现 `/*!`；按原文检查时，被注释隔开的多词关键字照样能拦（注释当空白），整段写在字符串里、中间夹着注释的也会被拦
- 写环境里出现在语句中间的过程调用（如 `INSERT … EXEC (…)`）不单独校验，括号里的字面量照常过黑名单
- MySQL 的 `"…"` 写法的字符串仍参与黑名单匹配（服务器可能开着 `ANSI_QUOTES`，那时它是标识符）；字符串用单引号写即可
- 把字符串交给别处执行的构造靠一张固定的名单识别（`OPENQUERY`、`DBMS_` 包、PostgreSQL 的 `DO` 与 `pg_cron`、MySQL 的 `PREPARE` 等）；名单之外、由自定义函数 / 第三方扩展执行的动态 SQL（如自己包里的 `run_dyn(…)`），参数里的字样不再被黑名单检查；反过来，名单里的名字以列名等形式出现时（如 `sys_exec`），同一句里的字面量会被一并检查
- MySQL 的带版本号的可执行注释（`/*!50000 … */` 这类）有两种读法，服务器版本较低时整段被丢弃：语句以它开头、它紧贴前后的字符（如 `DR/*!99999 x */OP`）、或内容里还有一段注释（`/* … */`）时直接拒绝；其余写法按丢弃之后的文本再检查一遍，两遍都通过才放行
- 「只读环境不开放过程调用」只认 `EXEC` / `EXECUTE` / `CALL` 关键字，而且首关键字白名单只管批的第一条语句，所以写在别的构造里的过程调用拦不到：例如 PostgreSQL 写在后续语句里的 `DO $$ … $$` 块（`DO` 本身也不过白名单）、Oracle 的 `WITH` 子句里声明的 PL/SQL 子程序（`WITH PROCEDURE p IS BEGIN my_proc; END; SELECT 1 FROM dual`），里面直接调用过程、函数不会被拦下（里面用字符串写的动态 SQL 照常过黑名单）
- 不支持存储过程参数化传入，不支持跨环境/多连接 JOIN（同一连接内跨 schema 由数据库决定）
- Admin UI 仅设计为本机访问；远程访问需另行设计认证、授权、TLS 与审计
- 实际数据库连接需在目标环境用真实数据库验证（单测只覆盖纯逻辑层）
- 系统托盘 UI（WinForms）与 Velopack 在线更新仅 Windows 可用；macOS / Linux 仅能以无托盘的 Web 进程方式运行
- PostgreSQL 元数据探索有三处限制（读代码得出，未在 PostgreSQL 环境实测）：索引段、外键段不锁定 schema，同名表在多个 schema 下会重复；带 `schema.表` 前缀的表名 `db_schema` 直接拒绝、`db_query` 的报错自愈也不附列清单（列清单只按 `search_path` 的第一个 schema 取）；表在 `search_path` 靠后的 schema 里时（不带前缀能查到数据），`db_schema(table=表)` 返回 `TABLE_NOT_FOUND`，相近表里会出现它自己

## 最近更新

- **v0.11.9（未发布）**：网络断开时建连失败 15 秒内快速返回（原 TCP 层要 42 秒），消息按项目新增的"需要 VPN"开关（Admin UI 可勾选，存量默认需要）提示检查 VPN 或网络并明示停止重试；查询超时默认从 10 分钟收紧到 2 分钟，客户端放弃后不再空耗数据库；修复 Oracle 库同名表存在于多个用户下时 `db_schema` 与错误自愈返回重复列名（限定单一用户，当前 schema 优先）；可写环境放行 `COMMENT ON` 补表/列中文注释
- **v0.11.8**：MCP SDK 升级 2.2 并切换无状态模式——服务重启/应用更新后客户端会话不再失效
- **v0.11.7**：更新检查提速——自定义更新源将 11 个请求降至 2 个，实测约 1.7 秒
- **v0.11.6**：更新检查提速与失败态修正——定制下载器 + Release notes 并行拉取 + 失败红徽章与上次检查时间展示
- **v0.11.5**：`db_schema` 审计补查询结果记录——sections JSON 落盘 + Admin 详情多段渲染
- **v0.11.4**：`db_query` 错误自愈——猜列名/表名报错时 FAIL 消息自动附相关表真实列清单或相近表候选；`db_schema` 模糊搜索；text 状态行显示查询耗时并在 ≥5s 时附慢查询提示
- **v0.11.1**：四工具缺省返回 text 纯文本（省 token），`format` 参数三档 `text`/`tsv`/`json`
- **v0.11.0**：Admin 管理页全新改版——品牌顶栏 + 左侧图标导航 + 紧凑视觉；新增「关于」页与一键更新

完整变更见 [Releases](https://github.com/lzm04521/MCP-DB-Tools/releases)。

## License

[MIT](./LICENSE) © 2026 lzm04521
