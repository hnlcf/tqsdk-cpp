#include "tqsdk/sql_catalog.h"
#include "tqsdk/base/db/sql_template.h"

#include <gtest/gtest.h>

#include <stdexcept>
#include <string>

namespace {

TEST(SqlCatalog, GeneratedEntriesAndTemplatesAreUsable) {
    static_assert(std::size(tqsdk::sql::All) > 0);
    EXPECT_FALSE(tqsdk::sql::All.front().name.empty());
    EXPECT_FALSE(tqsdk::sql::All.front().sql.empty());

    const auto rendered = tqsdk::sql::render(tqsdk::sql::duckdb::archive::CopyTickImport,
                                             {{"target", "'/tmp/ticks.parquet'"}});
    EXPECT_NE(rendered.find("'/tmp/ticks.parquet'"), std::string::npos);
    EXPECT_EQ(rendered.find("{{"), std::string::npos);

    EXPECT_THROW(tqsdk::sql::render(tqsdk::sql::duckdb::archive::CopyTickImport,
                                    {{"other", "'/tmp/ticks.parquet'"}}),
                 std::invalid_argument);
}

} // namespace
