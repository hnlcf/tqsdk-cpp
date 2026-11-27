# 共享 SQL 源

`sql/` 是 C++ 后端和 Avalonia/C# 客户端共用的 SQL 唯一来源。

## 目录

```text
sql/
  common/                 # 引擎无关的事务控制
  sqlite/
    common/               # SQLite 连接 PRAGMA
    node/                 # node Kline/Tick 缓存
    archive/              # archive SQLite journal
    client/               # C# 客户端本地缓存
  duckdb/
    archive/              # archive 批量历史库
```

- 普通查询/写入：一个文件一个语句；
- schema：允许一个文件包含多条建表/迁移语句；
- 动态值不能硬编码成 SQL 字符串，使用 `{{name}}` slot：
  - `{{source}}`：`read_parquet(...)` 这类 SQL 表达式；
  - `{{target}}`：已经安全 quote 的文件路径；
  - `{{value}}`：PRAGMA 参数；
  - `{{name}}`：设置名等白名单值。
- slot 在运行时由代码填充；生成器不会、也不能把运行时路径/表名写入二进制常量。

## 生成

C++：

```bash
python3 tools/gen_sql_catalog.py --source sql --output build/generated/tqsdk/sql_catalog.h --lang cpp
```

C#：

```bash
python3 tools/gen_sql_catalog.py --source sql --output board/native/src/TqSdk.Cache/obj/SqlCatalog.g.cs --lang cs
```

CMake 和 `TqSdk.Cache.csproj` 已自动调用生成器；SQL 改动会触发重新生成和编译。

生成代码：

- C++：`tqsdk::sql::<path>::<Name>`，例如
  `tqsdk::sql::sqlite::node::kline::SelectRecent`；
- C#：`TqSdk.Sql.Catalog.<Path>.<Name>`，例如
  `Catalog.Sqlite.Client.LocalCache.SelectKlines`。

## 动态模板

C++ 使用 `tqsdk::sql::render()`：

```cpp
const auto sql = tqsdk::sql::render(
    tqsdk::sql::duckdb::archive::CopyParquet,
    {{"sources", list}, {"target", quoted_target}});
```

要求：

- 值必须先安全 quote；普通查询参数仍用 `?`/`$name` 绑定；
- 不允许把用户输入当作表名、列名或任意 SQL 片段；
- 动态表名只能走代码白名单。

## 校验

- `tools/gen_sql_catalog.py` 检查空文件、非法路径、重复命名空间和畸形 slot；
- C++ `tests/db/sql_catalog_test.cpp` 校验生成常量和模板渲染；
- C# `tests/TqSdk.Cache.Tests/SqlCatalogTests.cs` 对所有客户端语句执行 SQLite prepare；
- 现有 node/archive/cache 集成测试继续覆盖实际执行路径。
