---
name: db-query
description: >
  使用 db-tools MCP（mcp__db-tools__db_list / mcp__db-tools__db_query / mcp__db-tools__db_schema /
  mcp__db-tools__db_explain）查询多项目多环境数据库时的参考 skill。
  覆盖：项目/环境两级层级与实时核验；db_schema 元数据探索（表清单/列/索引/外键，替代手写四方言
  information_schema 系 SQL）；db_query 的 offset 分页与 dryRun 写影响预估；db_explain 执行计划
  （慢查询分析）；SQL Server/MySQL/Oracle/PostgreSQL 四 DBMS 的 schema（列）查询、索引查询、
  分页语法、字符串拼接差异；SQL Server 读查询每张表必须加 WITH (NOLOCK)；maxRows 静默截断与
  索引逐环境核验；写业务 SQL 前的 schema 验证；
  可写库谨慎；可写 Prod 环境生产变更（索引创建/清理、批量 UPDATE/DELETE）强制四件套（执行前预检查、
  回滚备份、执行后数量对账、对账通过才可报完成）；性能计数器列名特例；审批人/单据快照类 SQL 的范围确认。
  触发词：查数据库、连库、查表结构、查列、查索引、查 schema、写 SQL、拼 SQL、分页、执行计划、
  慢查询、SQL 很慢、explain、影响行数、预估、dryRun、采样、表清单、元数据、加索引、生产库、
  生产变更、批量 UPDATE、批量 DELETE、四件套、回滚备份、数量对账、SQL Server、NOLOCK、
  MySQL、Oracle、PostgreSQL、性能计数器、审批人快照、单据快照、db_list、db_query、db_schema、
  db_explain、db-tools；
  以及"用 DB Prod/Test/UAT/Dev 环境验证"、"DB Prod 环境"、"Prod 环境"、"去数据库验证/确认"、
  "查生产数据/生产库"、"验证一下数据"、"确认数据"等带环境名或"验证/确认"措辞的查库请求。
  只要调用 db-tools 任一工具（db_list / db_query / db_schema / db_explain）就应加载本 skill。
---

# db-tools 数据库查询参考

本 skill 配套 db-tools MCP，给出安全查询多项目多环境数据库的参考。核心强制约束（实时核验、schema 验证、范围确认、生产四件套）以本 skill 为准；已执行 `/init-project` 的项目，同一套约束也写在其 `AGENTS.md` 的「数据库」章节，两处内容一致。

## 工具与层级

- `mcp__db-tools__db_list()`：列出所有 project。
- `mcp__db-tools__db_list(project=...)`：列出该 project 下的 environment 与 DBMS type。
- `mcp__db-tools__db_schema(project, environment?, table?, column?, sample?)`：元数据探索——不传 `table` 返回表清单；传 `table` 返回该表列/索引/外键三段（`sample>0` 附采样行；Oracle / MySQL / SQL Server 可带 `用户.表` 前缀，PostgreSQL 暂不支持；Oracle 的 `V$SESSION` 等同义词名可直接查；表不存在返回 `TABLE_NOT_FOUND` 并附相近表）；`table` 含 `%` 模糊搜表名（`_` 按字面）；`column` 按列名（可含 `%`）反查含该列的表（与 table/sample 互斥）。**优先用它替代手写 information_schema/all_tab_columns 方言 SQL**。Oracle 对象名大写存储。
- `mcp__db-tools__db_explain(project, sql, environment?)`：执行计划（慢查询分析）——仅只读语句（写语句返回 SQL_BLOCKED）；返回计划行集（text：状态行 + 列名 + TSV，与 db_query 同构）。
- `mcp__db-tools__db_query(project, sql, environment?, limit?, format?, offset?, dryRun?)`：执行 SQL（读或写环境）。`project` 必填；`environment` 不传走 `defaultEnvironment`（通常 Test）；`limit` 与环境 `maxRows` 取较小值；`format` 三档 text（缺省纯文本）/tsv/json（见「返回格式」）；`offset` 分页跳行（见下文）；`dryRun` 写影响预估（见下文）。

层级为 project → environment 两级，无扁平环境名，且环境常增删变化。

## 每次查询必做的强制约束

- **实时核验**：每次查询前先 `db_list` 列项目、`db_list(project=...)` 列环境与 DBMS type。不缓存、不假设、不写死环境名。
- **可写库谨慎**：环境返回标识区分可写/只读；可写库谨慎操作。
- **SQL Server 查表加 NOLOCK**：DBMS type 为 sqlserver 的环境，读 SQL 每张表/视图都带 `WITH (NOLOCK)`，避免与业务事务互相等锁；写语句目标表不加。写法与注意点见下文「SQL Server 查表加 NOLOCK」。
- **只读环境的过程调用有白名单**：只有 SQL Server 开放 15 个内置只读诊断过程（`xp_readerrorlog` / `sp_readerrorlog` 读错误日志、`xp_enum_errorlogs` / `sp_enum_errorlogs` 列日志文件、`sp_who` / `sp_who2` 看会话、`sp_help` / `sp_helpdb` / `sp_helpfile` / `sp_helptext` / `sp_tables` / `sp_columns` / `sp_pkeys` 看元数据、`sp_spaceused` 看空间、`sp_databases` 列数据库），同一条批里每一处 `EXEC` 都校验；注册表、文件系统类扩展过程（`xp_regread`、`xp_dirtree` 等）、动态 SQL、`EXECUTE AS`、过程组写法（`sp_help;2`）一律 `SQL_BLOCKED`，Oracle / MySQL / PostgreSQL 的只读环境不开放过程调用（语句里任何位置的 `EXEC` / `EXECUTE` / `CALL` 都算，Oracle / MySQL 里名为 `exec` / `execute` / `call` 的列、PostgreSQL 里名为 `call` / `execute` 的列也会被拒，写成带引号的标识符即可：Oracle 用 `"EXEC"`，MySQL 用 `` `exec` ``，PostgreSQL 用 `"call"`）；过程名直接写，不加方括号或双引号。同名的列被拒时，给列名加引号是正确写法，不算绕过；除此之外，收到 `SQL_BLOCKED` 后改用查询语句，不要换写法绕过；参数里的字样（如在错误日志里搜 `'backup'`）不再被黑名单误拦。`sp_spaceused` 不要带 `@updateusage = 'TRUE'`（要 `db_owner` 权限，会改写空间统计）。
- **写前验 schema**：写业务 SQL 前强制 schema 验证——优先 `db_schema(project, table=...)` 查列（方言无关），避免列名错误。
- **写前预估影响**：写环境执行 UPDATE/DELETE 前先 `db_query(..., dryRun=true)` 预估影响行数，超过预期先缩小 WHERE 范围。
- **写前定范围**：写审批人/单据快照类 SQL 前，先确认范围是"仅更新已有单据快照"还是"含设置表"，避免越界改设置表。
- **生产变更四件套**：可写 Prod 环境执行索引创建/清理、批量 UPDATE/DELETE 等变更时强制——① 执行前预检查：阻塞会话、后台作业依赖（如 HangFire）逐一排除；② 脚本必须附带回滚备份：被删索引保留完整定义；③ 执行后数量对账：created/dropped/affected 与计划完全一致，不一致立即报告并给出补救 SQL；④ 对账通过才可报完成。
- **全模糊按环境受限**：环境开启「禁止全模糊匹配」时，`db_query` 对首字符为通配符的 LIKE（`'%x%'`、`'%x'`、`'_x%'`）及 `INSTR` / `CHARINDEX` / `DBMS_LOB.INSTR(...) > 0` 等包含匹配返回 `FUZZY_MATCH_BLOCKED`——这类写法无法走索引，会全表扫描。收到后改用前缀匹配 `'x%'`、等值或范围条件，或先缩小时间范围；查表名/列名/注释改用 `db_schema`。不要换用其它包含匹配写法绕过。中间通配 `'x%y%'` 不受限（与 `'x%'` 走同一索引范围）；`db_explain` 不受限。

## 四 DBMS 语法速查

### schema（列）

优先用 `db_schema(project, table=...)`（列/索引/外键一次返回，方言无关）。记不清表名用 `db_schema(project, table="关键词%")` 模糊搜；找"哪些表有某列"用 `db_schema(project, column="列名")` 反查。手写方言查询仅作 fallback 参考：

| DBMS | 查列 |
|---|---|
| sqlserver | `INFORMATION_SCHEMA.COLUMNS WITH (NOLOCK)` |
| oracle | `ALL_TAB_COLUMNS` / `ALL_COL_COMMENTS` |
| mysql | `information_schema.COLUMNS` |
| postgresql | `information_schema.columns` |

### 索引

优先用 `db_schema(project, table=...)` 的 `indexes` 段（方言无关）。手写方言查询仅作 fallback 参考：

| DBMS | 查索引 |
|---|---|
| sqlserver | `sys.indexes` / `sys.index_columns` / `sys.dm_db_index_usage_stats`（各加 `WITH (NOLOCK)`） |
| oracle | `ALL_IND_COLUMNS` / `USER_INDEXES` |
| mysql | `SHOW INDEX FROM <表>` / `information_schema.STATISTICS` |
| postgresql | `pg_indexes` / `pg_stat_user_indexes` |

### 分页

**优先用 db_query 的 `offset` 参数**，工具按方言自动拼接，无需手写分页子句；截断时状态行标 `[truncated, nextOffset=N]` 直接续翻。约束：仅读语句；SQL Server/Oracle 的 SQL 必须带 `ORDER BY`；SQL 已自带 `LIMIT`/`OFFSET`/`FOR UPDATE` 或多语句时先去掉再传 offset。手写方言分页仅作参考：

| DBMS | 分页 |
|---|---|
| sqlserver | `OFFSET ... FETCH NEXT` 或 `TOP n` |
| oracle | `ROWNUM` 或 `OFFSET-FETCH`（12c+） |
| mysql | `LIMIT n OFFSET m` |
| postgresql | `LIMIT n OFFSET m`（无 `TOP`） |

### 字符串拼接

| DBMS | 拼接 |
|---|---|
| sqlserver | `+` |
| oracle | `\|\|` |
| mysql | `CONCAT()`（默认 `\|\|` 为逻辑或，除非开 `PIPES_AS_CONCAT`） |
| postgresql | `\|\|`（与 MySQL 相反） |

PostgreSQL 标识符未加引号会折叠为小写；不区分大小写的模糊匹配用 `ILIKE`，不是 `LIKE`。

### SQL Server 查表加 NOLOCK

强制：sqlserver 类型环境里手写的读 SQL（交给 `db_query` / `db_explain`），每张表/视图都带 `WITH (NOLOCK)`；写语句（UPDATE/DELETE/INSERT）的目标表不带（带了 dryRun 会按非标准形态拒绝）。

| 形态 | 写法 |
|---|---|
| 单表 | `FROM dbo.T WITH (NOLOCK)` |
| 带别名 | `FROM dbo.T AS a WITH (NOLOCK)`（`AS` 可省；别名在前、提示在后） |
| 多表 JOIN | `FROM dbo.A AS a WITH (NOLOCK) JOIN dbo.B AS b WITH (NOLOCK) ON ...`（每张各加） |
| 子查询 / CTE | 加在内部的物理表上：`FROM (SELECT ... FROM dbo.T WITH (NOLOCK)) s`、`WITH c AS (SELECT ... FROM dbo.T WITH (NOLOCK)) SELECT * FROM c` |
| 手写元数据查询 | 同样加：`FROM INFORMATION_SCHEMA.COLUMNS WITH (NOLOCK)`、`FROM sys.tables WITH (NOLOCK)` |

- 位置写错直接报语法错误：`FROM dbo.T WITH (NOLOCK) AS a`（提示放在别名前）、`FROM (...) s WITH (NOLOCK)`（提示挂在派生表上）。
- NOLOCK 是读未提交，可能脏读、漏读或重复读：定位、排查、采样适用；结论敏感的精确计数（如四件套执行后对账）不能只凭 NOLOCK 结果，去掉 NOLOCK 复核后再报完成。
- `db_schema` 的内部 SQL 与 dryRun 生成的 COUNT 由工具产生，不归本条管。
- 某环境返回 `SQL_BLOCKED` 且被阻止的关键字是 NOLOCK/WITH，说明该环境单独禁用了它：停手并转告用户，不反复重试。
- `db_query` 的 `sql` 参数说明里也带这条提醒；工具不拦截，是否加由调用方保证。

## 返回格式

四工具缺省返回 **text 纯文本**（省 token，无 JSON 外壳）：

- **读成功（db_query / db_explain）**：首行状态行 `OK {行数} rows @项目/环境 (类型[, offset=N]) {耗时} [truncated, nextOffset=M]`（耗时如 `823ms`/`12.3s`），第 2 行列名，其后数据行 TSV——制表符分列、换行分行、`\N` 表示 NULL、空字段为空字符串；值内 tab/换行/反斜杠转义为 `\t`/`\n`/`\r`/`\\`；二进制列显示 `<binary NB>`（json 档保留 base64）。读语句 ≥5s 时输出末尾附 `提示: 慢查询 …，建议用 db_explain 分析执行计划`。
- **写成功**：`OK {N} affected @项目/环境 (类型) {耗时}` 单行。
- **dryRun 预估**：`OK ~{N} affected (estimated) @项目/环境 (类型) {耗时}` 单行。
- **失败**：`FAIL {错误码} @项目/环境: {错误消息}`（消息可能多行跟随）。db_query 猜列名/表名报错时，消息自动附相关表真实列清单（`表 X 列: ...`，已去重，按与猜错列名的相近程度排序；被截断时结尾为 `…（共 N 列，完整清单用 db_schema(table=X)）`，`X` 用 SQL 里的写法，带前缀就带前缀）或相近表（`相近表: ...`），直接据此改写 SQL，无需再查 schema；SQL Server 按驱动错误号分类，不受报错语言影响，Oracle / MySQL 带 `用户.表` 前缀的表、Oracle 的同义词名（如 `V$SESSION`）也能附列清单（PostgreSQL 带前缀的表不附）。拒绝消息可能一次列出多个被阻止的关键字（如 `SQL 包含被阻止的关键字: GRANT、KILL`），按出现顺序（代码里的命中排在字面量里的命中前面）；字符串字面量和注释里的内容不计入（MySQL 的双引号字符串除外）。若消息末尾带「已按原文整段检查」的括号说明，说明 SQL 里有扫描器拿不准的写法（未闭合的字符串或注释、字符串里带反斜杠、注释的结束位置不确定等）——注释和字符串里的黑名单字样也被拦了，去掉注释或改写该字符串即可。**连接类失败**消息末尾按项目"需要 VPN"标记附提示，并明示**请停止重试**：`QUERY_CONNECT_TIMEOUT`（建连超时，默认 15 秒）为"连接超时（N 秒）——疑似 VPN 未连接…"或"…疑似网络不通…"；`QUERY_CONNECT_FAILED`（驱动直接报连不上，不是超时）为"连接数据库失败: {驱动报错}——该环境需要 VPN：未连接请先连接 VPN 后重试一次；…"或"…疑似网络不通、数据库服务未启动或连接配置有误…"。收到即停手并告知用户检查网络/VPN，不要连续盲试（超时每次都白等；驱动报错在原因消除前会原样复现，SQL Server 首次可能等满建连超时）；用户确认 VPN 已连上或网络恢复后最多再试一次。**读查询超时**（`QUERY_TIMEOUT`，服务端硬上限默认 300 秒）——收到即停手：缩小时间范围/加等值过滤/分页，或先用 `db_explain` 看执行计划，不要原样重试。**会话异常**（`QUERY_SESSION_FAULT`）——数据库报告语句被取消、但工具并没有请求取消（多为该环境的连接会话异常，也可能是数据库侧的人工 / 资源管理器取消）：读语句（含 dryRun 的 COUNT、db_schema）已自动清掉该环境的连接池并用新连接重试过一次，仍失败才返回；写语句与 `db_explain` 不自动重试。收到即停手、不要原样重试，提示用户在管理页「项目配置」里对该环境点「重置连接池」，或重启服务。
- **db_schema**：首行 `OK tables @项目/环境 (类型) {耗时}`（表模式为 `table=名`，模糊搜为 `tables~模式`，列名反查为 `column=名`；首行的 `{耗时}` 是整个调用的总耗时，含排队与采样），其后每段以 `# 段名 (行数) {耗时}` 起始（耗时是该段查询自己的用时，不含建连——`sample` 段例外，含自己的建连；该段被截断时段头行尾附 `[truncated]`） + 列名行 + TSV 数据；所有段之后可能附一行或多行 `提示:`（按出现顺序：同名表多用户、同义词、采样失败 / 未采样）。
- **db_list**：项目索引每项目一行 `name (default env)`；环境详情每环境两行——环境行（`name→type→databaseName→prod=y|n→write=y|n→maxRows=N`，tab 分列），其后一行两个空格缩进、以 `info` 开头（tab 分隔），为后台采集的库实际情况（字段与含义见下文「db_list 的 info 行」）；`采集中` 表示后台正在采集、稍后重新调用可取；`采集失败:原因` 表示该项不可用。

结构化回退：db_query 传 `format="tsv"`（JSON 壳 + rowset）或 `format="json"`（JSON 壳 + rows 二维数组，需精确结构时用）；db_list 传 `format="json"`。db_schema/db_explain 不开放 format 参数。

### db_list 的 info 行

环境详情每个环境占两行：环境行（决策字段）之后是 info 行，固定两个空格缩进、`info` 后接 tab，内容是后台采集的库实际情况。字段顺序为 `ver`、`iso`、类型专属键、`ro`、`priv`、`cs`、`tz`；取不到的字段整体省略，不输出占位符。

```
myproj (default prod)
prod	sqlserver	mydb	prod=y	write=n	maxRows=1000
  info	ver=13.0.1601.5 iso=READ_COMMITTED rcsi=on snapshot=on ro=n priv=sysadmin cs=n tz=+08:00 @12-07
```

- `@MM-dd` 是采集日期；昨天的记录原样展示（日期仍是昨天），不附"刷新中"字样。
- `采集中`：没有可展示的记录（从未采集，或连接串刚变更），后台正在采集，稍后重新调用可取。
- `采集失败:类别 @MM-dd HH:mm`：该项暂不可用；类别为 `连接超时` / `连不上` / `无权限` / `采集超时` / `失败`。
- 部分取到：已取到的字段照常输出，末尾追加 ` partial=组名:类别`，多个用逗号连接（如 ` partial=role:无权限,grants:无权限`），组名见下表。
- json 档（`format="json"`）：环境对象多一个 `info`，字段同 text 档，另含 `status`（`ok` / `partial` / `failed` / `pending`）；非 `pending` 带 `collectedAt`（形如 `2026-12-07T14:00:18+08:00`），`failed` 带 `error`，`partial` 带 `partial` 字符串数组（每项为 `组名:类别`），`pending` 只有 `status`。项目索引（不传 `project`）不带 info；传 `project` 的三种环境详情响应（全环境、单环境、环境不存在时的兜底列表）行为一致。

字段（四种库共通）：

| 键 | 含义 | 取值 |
|---|---|---|
| `ver` | 数据库版本 | 原始版本串，如 `13.0.1601.5`、`8.0.28`、`19.0.0.0.0` |
| `iso` | 会话事务隔离级别 | `READ_COMMITTED` / `READ_UNCOMMITTED` / `REPEATABLE_READ` / `SERIALIZABLE` / `SNAPSHOT` / `UNSPECIFIED`（统一大写、下划线；MySQL 的 `READ-COMMITTED` 归一为 `READ_COMMITTED`） |
| `ro` | 库或会话是否只读 | `y` / `n` |
| `priv` | 账号权限级别 | `normal` / `dba` / `sysadmin` |
| `cs` | 字符串比较是否区分大小写 | `y` / `n` |
| `tz` | 库服务器相对 UTC 的时区偏移 | `+08:00` |

类型专属：

| 库 | 键 | 含义 |
|---|---|---|
| SQL Server | `rcsi` | READ COMMITTED 是否走行版本：`on` 时不加共享行锁、不被业务写事务阻塞；`off` 时加 |
| SQL Server | `snapshot` | 快照隔离是否开启，`on` / 其他原值小写 |
| MySQL | `autocommit` | 会话自动提交，`1` / `0` |
| MySQL | `mode` | 会话 `sql_mode` 原值 |
| MySQL | `tblCase` | 表名是否区分大小写：`ci` / `cs` |
| Oracle | `dbRole` | `PRIMARY` / `PHYSICAL_STANDBY` 等（空格换下划线） |
| Oracle | `schema` | 当前默认 schema |
| Oracle | `charset` | 数据库字符集 |
| PostgreSQL | `inRecovery` | 是否只读副本，`t` / `f` |
| PostgreSQL | `stmtTimeout` | 会话语句超时原值 |
| PostgreSQL | `lockTimeout` | 会话锁等待超时原值 |

`partial` 中的组名（据此判断缺的是哪些字段）：

| 库 | 组 | 必需性 | 提供的字段 |
|---|---|---|---|
| SQL Server | `core` | 必需 | 全部 |
| MySQL | `core` | 必需 | `ver` `ro` `autocommit` `mode` `tblCase` `cs` `tz` |
| MySQL | `iso` | 可选 | `iso` |
| MySQL | `grants` | 可选 | `priv` |
| Oracle | `core` | 必需 | `schema` `tz`，以及 `priv` 判定中的 `is_dba` |
| Oracle | `role` | 可选 | `dbRole`，参与 `ro` 判定 |
| Oracle | `instance` | 可选 | `ver` `ro` |
| Oracle | `grants` | 可选 | `priv` `charset` |
| PostgreSQL | `core` | 必需 | 全部 |

判断提示（只给事实，不下结论）：

- `rcsi=on` 时 READ COMMITTED 的 SELECT 不加共享行锁，与业务写事务不互相等待；`off` 时会。
- MySQL 的普通 SELECT 是否加锁由 `iso` 与 `autocommit` 共同决定。
- Oracle 与 PostgreSQL 的普通 SELECT 不与 INSERT/UPDATE/DELETE 互等锁，是引擎常量。

## 写影响预估（dryRun）

写环境执行 `UPDATE`/`DELETE` 前，先 `dryRun=true` 预估影响行数（工具变换为 `COUNT` 只读查询，不执行写），返回 `OK ~N affected (estimated)` 状态行；超过预期就缩小 WHERE 范围。限制：仅标准形态（无别名/单表/SET 无子查询）；INSERT/DDL/别名/多表/TOP/CTE 等返回 `DRYRUN_UNSUPPORTED`；不可与 `limit`/`offset` 同用。估算不含触发器影响，审计记 `[dryRun]` 前缀。

补表/列中文注释（建表规范类任务）用 `COMMENT ON TABLE t IS '...'` / `COMMENT ON COLUMN t.c IS '...'`，写环境直接放行；只读与生产环境拒绝，不要尝试。

## 执行计划（db_explain，慢查询分析）

主动使用时机（不要等失败才想起）：

- db_query 状态行耗时 ≥5s 或末尾带慢查询提示时：先 `db_explain` 看计划再改写 SQL，不要原样重试（重试只是再慢一次）。
- 大表上首次执行复杂 SQL（多表 JOIN / OR / NOT IN / 前导通配 LIKE / 索引列上套函数）之前，先 explain 确认能走索引。
- 聚合、`COUNT(*)` 影响行数不明时，用计划中的行数估算预判规模，再决定是否执行。

慢 SQL 分析工作流：`db_explain(project, sql)` 看计划（仅只读语句）→ 关注全表扫描/大行数估算节点 → 疑缺索引时用 `db_schema(project, table=...)` 的 `indexes` 段核对现状（注意索引逐环境差异）→ 需要加索引时给出 DDL 建议由人确认执行。SQL Server 返回 SHOWPLAN 计划列（不实际执行）；Oracle 经 DBMS_XPLAN 输出；不支持 EXPLAIN ANALYZE。

## 截断与误判陷阱

- `maxRows` 默认 1000（以环境返回为准）。大结果必须限行或分页，否则被静默截断导致误判；截断时状态行标 `[truncated, nextOffset=N]`，用 `offset` 参数（或该 nextOffset）续翻。
- 索引部署因环境而异——索引存在性、使用情况要逐环境核验，不能拿一个环境的结果推广到全部。

## 特殊 case

- **性能计数器**：列名是 `counter_name`（非 `Counter`）。写分析 SQL 前先快查验证 schema，别按记忆写列名。
- **审批人/单据快照**：见上文「写前定范围」——先确认是"仅更新已有单据快照"还是"含设置表"。

## 输出

给出可直接执行的 SQL 时，附上依据的 schema 查询结果（列名/类型来源），让结果可复核。涉及写操作时，明确写出已确认的范围边界。
