#include "tqsdk/base/pch.h"

#include "tqsdk/adapters/archive/archive_md_gateway.h"
#include "tqsdk/archive/archive_config.h"
#include "tqsdk/archive/archive_db.h"
#include "tqsdk/archive/archive_http_server.h"
#include "tqsdk/archive/period.h"
#include "tqsdk/archive/symbol_universe.h"
#include "tqsdk/archive/tq_history_client.h"
#include "tqsdk/node/data/archive_tick_sink.h"

#include "tqsdk/node/data/history_router.h"
#include "../../src/archive/archive_job_migration.h"
#include "../../src/archive/archive_job_store.h"
#include "../../src/archive/archive_tick_socket.h"
#include "../../src/archive/archive_tick_writer.h"

#include <fstream>

namespace asio = boost::asio;

namespace {

class TempDir {
public:
    TempDir() {
        path_ = std::filesystem::temp_directory_path() /
                ("tqsdk_archive_test_" + std::to_string(std::random_device{}()));
        std::filesystem::create_directories(path_);
    }
    ~TempDir() {
        std::error_code ec;
        std::filesystem::remove_all(path_, ec);
    }
    const std::filesystem::path& path() const { return path_; }

private:
    std::filesystem::path path_;
};

tqsdk::KlineBar bar(int64_t datetime, double open, double close, uint64_t volume = 1) {
    tqsdk::KlineBar out;
    out.datetime = datetime;
    out.open     = open;
    out.high     = std::max(open, close) + 1;
    out.low      = std::min(open, close) - 1;
    out.close    = close;
    out.volume   = volume;
    out.open_oi  = 10;
    out.close_oi = 20;
    return out;
}

} // namespace

TEST(ArchivePeriod, DerivesTenMinuteAndMonthlyPeriods) {
    using namespace tqsdk::archive;
    const auto                   five_min = period_duration("5m");
    std::vector<tqsdk::KlineBar> source{
        bar(0, 10, 11, 1),
        bar(five_min, 11, 12, 2),
        bar(five_min * 2, 12, 13, 3),
        bar(five_min * 3, 13, 14, 4),
        bar(five_min * 4, 14, 15, 5),
        bar(five_min * 5, 15, 16, 6),
    };
    auto ten = derive_bars(period_duration("10m"), source);
    ASSERT_TRUE(ten.has_value()) << ten.error();
    ASSERT_EQ(ten->size(), 3u);
    EXPECT_EQ(ten->at(0).open, 10);
    EXPECT_EQ(ten->at(0).close, 12);
    EXPECT_EQ(ten->at(0).high, 13);
    EXPECT_EQ(ten->at(0).low, 9);
    EXPECT_EQ(ten->at(0).volume, 3u);
    EXPECT_EQ(ten->at(1).open, 12);
    EXPECT_EQ(ten->at(2).close, 16);

    // 2026-01-01, 02-01, 03-01, 04-01 CST 月初时间（UTC 前一日 16:00）。
    std::vector<tqsdk::KlineBar> months{
        bar(1'767'196'800'000'000'000LL, 1, 2, 1),
        bar(1'769'875'200'000'000'000LL, 2, 3, 2),
        bar(1'772'294'400'000'000'000LL, 3, 4, 3),
        bar(1'774'972'800'000'000'000LL, 4, 5, 4),
    };
    auto quarters = derive_bars(period_duration("3M"), months);
    ASSERT_TRUE(quarters.has_value()) << quarters.error();
    ASSERT_EQ(quarters->size(), 2u);
    EXPECT_EQ(quarters->at(0).open, 1);
    EXPECT_EQ(quarters->at(0).close, 4);
    EXPECT_EQ(quarters->at(0).volume, 6u);
    EXPECT_EQ(quarters->at(1).open, 4);
    EXPECT_EQ(quarters->at(1).close, 5);
}

TEST(ArchivePeriod, RejectsNativeAndUnknownTargets) {
    using namespace tqsdk::archive;
    auto result = derive_bars(period_duration("5m"), {bar(0, 1, 2)});
    EXPECT_FALSE(result.has_value());
    auto unsupported = derive_bars(999, {bar(0, 1, 2)});
    EXPECT_FALSE(unsupported.has_value());
}

TEST(ArchiveUniverse, KeepsActiveFuturesContinuationAndIndex) {
    TempDir    temp;
    const auto path = temp.path() / "symbol.json";
    std::ofstream(path) << R"JSON({
      "SHFE.rb2701": {"class":"FUTURE","instrument_id":"SHFE.rb2701","exchange_id":"SHFE","ins_id":"rb2701","expired":false},
      "SHFE.rb2601": {"class":"FUTURE","instrument_id":"SHFE.rb2601","exchange_id":"SHFE","ins_id":"rb2601","expired":true},
      "KQ.m@SHFE.rb": {"class":"FUTURE_CONT","instrument_id":"KQ.m@SHFE.rb","exchange_id":"SHFE","expired":false},
      "KQ.i@SHFE.rb": {"class":"FUTURE_INDEX","instrument_id":"KQ.i@SHFE.rb","exchange_id":"SHFE","expired":false},
      "SPD.rb": {"class":"FUTURE_COMBINE","instrument_id":"SPD.rb","expired":false}
    })JSON";
    auto universe = tqsdk::archive::load_symbol_universe(path);
    ASSERT_TRUE(universe.has_value()) << universe.error();
    ASSERT_EQ(universe->size(), 3u);
    EXPECT_EQ(universe->at(0).symbol, "KQ.i@SHFE.rb");
    EXPECT_EQ(universe->at(1).symbol, "KQ.m@SHFE.rb");
    EXPECT_EQ(universe->at(2).symbol, "SHFE.rb2701");
    EXPECT_EQ(universe->at(2).product, "rb");
}

TEST(ArchiveDb, PersistsBarsAndReportsCoverage) {
    TempDir                   temp;
    tqsdk::archive::ArchiveDb db(temp.path() / "archive.duckdb");
    std::string               error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    const int64_t                duration = tqsdk::archive::period_duration("1m");
    std::vector<tqsdk::KlineBar> bars{
        bar(1, 10, 11, 1),
        bar(2, 11, 12, 2),
        bar(3, 12, 13, 3),
        bar(4, 13, 14, 4),
    };
    ASSERT_TRUE(db.upsert_bars("SHFE.rb2701", duration, bars, "test", error)) << error;
    // 重复抓取同一窗口必须幂等（UNIQUE INDEX + INSERT OR REPLACE）。
    ASSERT_TRUE(db.upsert_bars("SHFE.rb2701", duration, bars, "test", error)) << error;
    auto all = db.all_bars("SHFE.rb2701", duration);
    ASSERT_TRUE(all.has_value()) << all.error();
    EXPECT_EQ(all->size(), 4u);

    auto page = db.page_before("SHFE.rb2701", duration, 4, 2);
    ASSERT_TRUE(page.has_value()) << page.error();
    ASSERT_EQ(page->bars.size(), 2u);
    EXPECT_TRUE(page->has_more);
    EXPECT_EQ(page->bars.front().datetime, 2);
    EXPECT_EQ(page->bars.back().datetime, 3);

    auto state = db.series_state("SHFE.rb2701", duration);
    ASSERT_TRUE(state.has_value()) << state.error();
    EXPECT_EQ(state->status, "missing");

    tqsdk::archive::ArchiveSeriesState series;
    series.symbol           = "SHFE.rb2701";
    series.duration_ns      = duration;
    series.earliest_ns      = 1;
    series.latest_ns        = 4;
    series.history_complete = true;
    series.last_probe_ns    = 9;
    series.status           = "complete";
    ASSERT_TRUE(db.upsert_state(series, error)) << error;
    auto written = db.series_state("SHFE.rb2701", duration);
    ASSERT_TRUE(written.has_value()) << written.error();
    EXPECT_EQ(written->earliest_ns, 1);
    EXPECT_EQ(written->latest_ns, 4);
    EXPECT_TRUE(written->history_complete);
    EXPECT_EQ(written->last_probe_ns, 9);
    EXPECT_EQ(written->status, "complete");

    auto status = db.status_json();
    EXPECT_TRUE(status["ok"].get<bool>());
    EXPECT_EQ(status["kline_rows"].get<int64_t>(), 4);
    auto fast_status = db.status_json(false);
    EXPECT_TRUE(fast_status["kline_rows"].is_null());
    EXPECT_FALSE(fast_status["detailed"].get<bool>());
}

TEST(ArchiveDb, UpsertsLargePageTwice) {
    TempDir                   temp;
    tqsdk::archive::ArchiveDb db(temp.path() / "archive.duckdb");
    std::string               error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    const int64_t                duration = tqsdk::archive::period_duration("1m");
    std::vector<tqsdk::KlineBar> bars;
    bars.reserve(3000);
    for (int i = 1; i <= 3000; ++i) {
        bars.push_back(bar(i, 100.0 + i, 101.0 + i, 1));
    }
    ASSERT_TRUE(db.upsert_bars("SHFE.rb2701", duration, bars, "test", error)) << error;
    ASSERT_TRUE(db.upsert_bars("SHFE.rb2701", duration, bars, "test", error)) << error;
    auto all = db.all_bars("SHFE.rb2701", duration);
    ASSERT_TRUE(all.has_value()) << all.error();
    EXPECT_EQ(all->size(), 3000u);
}

TEST(ArchiveDb, WritesTickParquetShard) {
    TempDir                   temp;
    tqsdk::archive::ArchiveDb db(temp.path() / "archive.duckdb");
    std::string               error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    tqsdk::Tick tick;
    tick.instrument_id = "SHFE.rb2701";
    tick.datetime      = "2026-11-21 10:00:00.000000";
    tick.last_price    = 3000;
    tick.highest       = 3010;
    tick.lowest        = 2990;
    tick.volume        = 10;
    const auto file    = temp.path() / "ticks" / "SHFE" / "2026" / "11" / "part-0.parquet";
    ASSERT_TRUE(db.write_ticks_parquet({tick}, file, error)) << error;
    ASSERT_TRUE(std::filesystem::exists(file));
    EXPECT_GT(std::filesystem::file_size(file), 0u);
    auto ticks = db.read_ticks(temp.path() / "ticks", "SHFE.rb2701", 10);
    ASSERT_TRUE(ticks.has_value()) << ticks.error();
    ASSERT_EQ(ticks->size(), 1u);
    EXPECT_EQ(ticks->front().datetime, tick.datetime);
    EXPECT_EQ(ticks->front().last_price, tick.last_price);
}

TEST(ArchiveDb, TickQueryOnlyReadsTheSymbolExchangePartition) {
    TempDir                   temp;
    tqsdk::archive::ArchiveDb db(temp.path() / "archive.duckdb");
    std::string               error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    tqsdk::Tick tick;
    tick.instrument_id   = "SHFE.rb2701";
    tick.datetime        = "2026-11-21 10:00:00.000000";
    tick.last_price      = 3000;
    tick.volume          = 10;
    const auto ticks_dir = temp.path() / "ticks";
    const auto shfe_dir  = ticks_dir / "exchange=SHFE" / "year=2026" / "month=11";
    const auto dce_dir   = ticks_dir / "exchange=DCE" / "year=2026" / "month=11";
    ASSERT_TRUE(db.write_ticks_parquet({tick}, shfe_dir / "part-0.parquet", error)) << error;

    // A corrupt parquet file in another exchange must not be opened when the
    // query symbol belongs to SHFE. This guards the glob pruning optimization.
    std::filesystem::create_directories(dce_dir);
    {
        std::ofstream corrupt(dce_dir / "corrupt.parquet", std::ios::binary);
        corrupt << "not a parquet file";
    }
    auto loaded = db.read_ticks(ticks_dir, "SHFE.rb2701", 10);
    ASSERT_TRUE(loaded.has_value()) << loaded.error();
    ASSERT_EQ(loaded->size(), 1u);
    EXPECT_EQ(loaded->front().instrument_id, "SHFE.rb2701");
}

TEST(ArchiveDb, TickQueryFallsBackWhenSymbolIsOutsideRecentShards) {
    TempDir                   temp;
    tqsdk::archive::ArchiveDb db(temp.path() / "archive.duckdb");
    std::string               error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    const auto  ticks_dir = temp.path() / "ticks";
    const auto  partition = ticks_dir / "exchange=SHFE" / "year=2026" / "month=11";
    tqsdk::Tick old_tick;
    old_tick.instrument_id = "SHFE.old";
    old_tick.datetime      = "2026-11-21 09:00:00.000000";
    old_tick.last_price    = 3000;
    ASSERT_TRUE(db.write_ticks_parquet(
        {old_tick}, partition / "part-0000000000000000-000000.parquet", error))
        << error;

    tqsdk::Tick recent_tick;
    recent_tick.instrument_id = "SHFE.recent";
    recent_tick.datetime      = "2026-11-21 10:00:00.000000";
    recent_tick.last_price    = 3100;
    const auto source         = partition / "part-0000000000000001-000000.parquet";
    ASSERT_TRUE(db.write_ticks_parquet({recent_tick}, source, error)) << error;

    // The fast path only opens the newest 512 shards. Keep the target symbol
    // solely in the oldest shard so the full-exchange fallback must run.
    for (int i = 2; i <= 513; ++i) {
        const auto target = partition / fmt::format("part-{:016d}-000000.parquet", i);
        ASSERT_TRUE(std::filesystem::copy_file(source, target)) << target;
    }

    auto loaded = db.read_ticks(ticks_dir, "SHFE.old", 10);
    ASSERT_TRUE(loaded.has_value()) << loaded.error();
    ASSERT_EQ(loaded->size(), 1u);
    EXPECT_EQ(loaded->front().instrument_id, "SHFE.old");
}

TEST(ArchiveDb, WritesManyTickParquetShardsWithoutExecCrash) {
    TempDir                   temp;
    tqsdk::archive::ArchiveDb db(temp.path() / "archive.duckdb");
    std::string               error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    constexpr int shards    = 12;
    constexpr int per_shard = 2000;
    for (int shard = 0; shard < shards; ++shard) {
        std::vector<tqsdk::Tick> ticks;
        ticks.reserve(per_shard);
        for (int i = 0; i < per_shard; ++i) {
            tqsdk::Tick tick;
            tick.instrument_id = "SHFE.rb2701";
            tick.datetime      = fmt::format(
                "2026-11-21 10:{:02d}:{:02d}.{:06d}", shard, i / 60 % 60, i % 1'000'000);
            tick.last_price    = 3000.0 + i;
            tick.highest       = 3010.0 + i;
            tick.lowest        = 2990.0 + i;
            tick.open          = 2995.0 + i;
            tick.close         = 3001.0 + i;
            tick.volume        = static_cast<uint64_t>(i);
            tick.open_interest = 1000.0 + i;
            tick.bid_price[0]  = tick.last_price - 1;
            tick.ask_price[0]  = tick.last_price + 1;
            tick.bid_volume[0] = 10;
            tick.ask_volume[0] = 11;
            ticks.push_back(std::move(tick));
        }
        const auto file = temp.path() / "ticks" / "SHFE" / "2026" / "11" /
                          fmt::format("part-{:02d}.parquet", shard);
        ASSERT_TRUE(db.write_ticks_parquet(ticks, file, error)) << error;
        ASSERT_TRUE(std::filesystem::exists(file));
    }

    auto ticks = db.read_ticks(temp.path() / "ticks", "SHFE.rb2701", shards * per_shard);
    ASSERT_TRUE(ticks.has_value()) << ticks.error();
    ASSERT_EQ(ticks->size(), static_cast<std::size_t>(shards * per_shard));
    EXPECT_EQ(ticks->front().datetime, "2026-11-21 10:11:33.001999");
    EXPECT_EQ(ticks->back().datetime, "2026-11-21 10:00:00.000000");
}

TEST(ArchiveGateway, FetchesPageThroughHttpService) {
    TempDir                   temp;
    tqsdk::archive::ArchiveDb db(temp.path() / "archive.duckdb");
    std::string               error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    const int64_t duration = tqsdk::archive::period_duration("1m");
    ASSERT_TRUE(db.upsert_bars(
        "SHFE.rb2701", duration, {bar(1, 10, 11), bar(2, 11, 12), bar(3, 12, 13)}, "test", error))
        << error;

    tqsdk::archive::ArchiveHttpServer server(db, "127.0.0.1", 0);
    ASSERT_TRUE(server.listen(error)) << error;
    std::thread server_thread([&] { server.run_one(); });
    const auto  endpoint = fmt::format("http://127.0.0.1:{}", server.port());

    asio::io_context                 io;
    tqsdk::archive::ArchiveMdGateway gateway(io.get_executor(), endpoint);
    const std::string                symbol = "SHFE.rb2701";
    auto                             page_future =
        asio::co_spawn(io, gateway.fetch_kline_history(symbol, duration, 4, 2), asio::use_future);
    io.run();
    auto page = page_future.get();
    ASSERT_TRUE(page.has_value()) << page.error();
    ASSERT_EQ(page->bars.size(), 2u);
    EXPECT_TRUE(page->has_more);
    EXPECT_EQ(page->bars.front().datetime, 2);
    EXPECT_EQ(page->bars.back().datetime, 3);

    server.stop();
    server_thread.join();
}

TEST(ArchiveDb, AppenderWritesManyPagesLikeBackfill) {
    using namespace tqsdk::archive;
    TempDir     dir;
    ArchiveDb   db(dir.path() / "archive.duckdb");
    std::string error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    const int64_t duration = period_duration("1m");
    constexpr int pages    = 320;
    constexpr int per_page = 2000;
    for (int page = 0; page < pages; ++page) {
        std::vector<tqsdk::KlineBar> bars;
        bars.reserve(per_page);
        for (int i = 0; i < per_page; ++i) {
            bars.push_back(bar(static_cast<int64_t>(page) * per_page + i + 1,
                               100.0 + i,
                               100.5 + i,
                               static_cast<uint64_t>(i + 1)));
        }
        ASSERT_TRUE(db.upsert_bars("SHFE.rb2701", duration, bars, "test", error)) << error;
    }

    auto status = db.status_json();
    EXPECT_TRUE(status.value("ok", false));
    EXPECT_EQ(status.value("kline_rows", 0), static_cast<int64_t>(pages * per_page));

    auto latest = db.page_before("SHFE.rb2701", duration, 1'000'000, 2);
    ASSERT_TRUE(latest.has_value()) << latest.error();
    ASSERT_EQ(latest->bars.size(), 2u);
    EXPECT_EQ(latest->bars.back().datetime, pages * per_page);
}

TEST(ArchivePeriod, DerivesMonthlyFromDaily) {
    using namespace tqsdk::archive;
    const int64_t day = period_duration("1d");
    // 2026-01-01, 2026-01-02, 2026-02-01, 2026-02-02 CST 00:00
    std::vector<tqsdk::KlineBar> daily{
        bar(1'767'196'800'000'000'000LL, 1, 2, 1),
        bar(1'767'283'200'000'000'000LL, 2, 3, 2),
        bar(1'769'875'200'000'000'000LL, 3, 4, 3),
        bar(1'769'961'600'000'000'000LL, 4, 5, 4),
    };
    auto monthly = derive_bars(period_duration("1M"), daily);
    ASSERT_TRUE(monthly.has_value()) << monthly.error();
    ASSERT_EQ(monthly->size(), 2u);
    EXPECT_EQ(monthly->at(0).open, 1);
    EXPECT_EQ(monthly->at(0).close, 3);
    EXPECT_EQ(monthly->at(0).volume, 3u);
    EXPECT_EQ(monthly->at(1).open, 3);
    EXPECT_EQ(monthly->at(1).close, 5);
    (void)day;
}

TEST(ArchiveConfig, ProxyDisabledByDefaultAndPoolParses) {
    using namespace tqsdk::archive;
    TempDir dir;

    const auto disabled_file = dir.path() / "disabled.toml";
    {
        std::ofstream out(disabled_file);
        out << "[archive]\n"
               "db = \"archive.duckdb\"\n"
               "memory_limit = \"2GB\"\n"
               "temp_directory = \"archive/tmp\"\n"
               "max_temp_directory_size = \"8GB\"\n"
               "ticks_dir = \"ticks\"\n"
               "[archive.proxy]\n"
               "enabled = false\n"
               "host = \"127.0.0.1\"\n"
               "port = 10809\n";
    }
    auto disabled = load_archive_config(disabled_file);
    ASSERT_TRUE(disabled.has_value()) << disabled.error();
    EXPECT_FALSE(disabled->tq_proxy_enabled);
    EXPECT_TRUE(disabled->tq_proxies.empty());

    const auto pool_file = dir.path() / "pool.toml";
    {
        std::ofstream out(pool_file);
        out << "[archive]\n"
               "db = \"archive.duckdb\"\n"
               "memory_limit = \"2GB\"\n"
               "temp_directory = \"archive/tmp\"\n"
               "max_temp_directory_size = \"8GB\"\n"
               "ticks_dir = \"ticks\"\n"
               "[archive.proxy]\n"
               "enabled = true\n"
               "type = \"http\"\n"
               "host = \"127.0.0.1\"\n"
               "port = 10809\n"
               "[[archive.proxy.pool]]\n"
               "name = \"p1\"\n"
               "port = 11001\n"
               "[[archive.proxy.pool]]\n"
               "name = \"p2\"\n"
               "port = 11002\n";
    }
    auto pool = load_archive_config(pool_file);
    ASSERT_TRUE(pool.has_value()) << pool.error();
    EXPECT_TRUE(pool->tq_proxy_enabled);
    ASSERT_EQ(pool->tq_proxies.size(), 2u);
    EXPECT_EQ(pool->tq_proxies[0].name, "p1");
    EXPECT_EQ(pool->tq_proxies[0].port, 11001);
    EXPECT_EQ(pool->tq_proxies[1].name, "p2");
    EXPECT_EQ(pool->tq_proxies[1].host, "127.0.0.1");
}

namespace {

class EmptyArchiveProvider final : public tqsdk::HistoryProvider {
public:
    asio::awaitable<tqsdk::KlineHistoryResult>
    fetch_kline_history(const std::string&, int64_t, int64_t, int) override {
        co_return tqsdk::KlineHistoryPage{{}, false, "archive"};
    }
    asio::awaitable<std::expected<tqsdk::HistoryCoverage, std::string>>
    history_coverage(const std::string&, int64_t) override {
        co_return tqsdk::HistoryCoverage{true, false, 0, 0, "partial"};
    }
};

class FallbackHistoryProvider final : public tqsdk::HistoryProvider {
public:
    asio::awaitable<tqsdk::KlineHistoryResult>
    fetch_kline_history(const std::string&, int64_t, int64_t, int) override {
        co_return tqsdk::KlineHistoryPage{{bar(1, 10, 11)}, false, "tq"};
    }
};

class FailingArchiveProvider final : public tqsdk::HistoryProvider {
public:
    int calls = 0;
    asio::awaitable<tqsdk::KlineHistoryResult>
    fetch_kline_history(const std::string&, int64_t, int64_t, int) override {
        ++calls;
        co_return std::unexpected(std::string("archive down"));
    }
    asio::awaitable<std::expected<tqsdk::HistoryCoverage, std::string>>
    history_coverage(const std::string&, int64_t) override {
        co_return std::unexpected(std::string("archive down"));
    }
};

} // namespace

TEST(JobStore, PersistsAndRecoversQueuedJobs) {
    TempDir    dir;
    const auto path = dir.path() / "jobs.sqlite3";
    {
        tqsdk::archive::detail::JobStore store(8, path);
        const auto id = store.submit("derive", nlohmann::json{{"symbol", "SHFE.rb2701"}}, 7);
        EXPECT_EQ(id, "job-1");
    }
    {
        tqsdk::archive::detail::JobStore store(8, path);
        auto                             job = store.get("job-1");
        ASSERT_TRUE(job.has_value());
        EXPECT_EQ((*job)["state"], "queued");
        EXPECT_EQ((*job)["priority"], 7);
        EXPECT_EQ((*job)["stage"], "recovered");
        auto running = store.take_queued();
        ASSERT_TRUE(running != nullptr);
        store.finish(running->id, "succeeded", nlohmann::json{{"ok", true}}, "");
    }
    {
        tqsdk::archive::detail::JobStore store(8, path);
        auto                             job = store.get("job-1");
        ASSERT_TRUE(job.has_value());
        EXPECT_EQ((*job)["state"], "succeeded");
        EXPECT_EQ((*job)["stage"], "succeeded");
        EXPECT_EQ((*job)["progress"], 100);
    }
}

TEST(JobStore, MigratesLegacyJournalWithoutTouchingSource) {
    TempDir    dir;
    const auto legacy = dir.path() / "archive" / "jobs.sqlite3";
    const auto target = dir.path() / "run" / "archive-jobs.sqlite3";
    {
        tqsdk::archive::detail::JobStore store(8, legacy);
        store.submit("derive", nlohmann::json{{"symbol", "SHFE.rb2701"}}, 7);
    }
    ASSERT_TRUE(std::filesystem::exists(legacy));

    std::string error;
    ASSERT_TRUE(tqsdk::archive::detail::migrate_legacy_job_journal(legacy, target, &error))
        << error;
    ASSERT_TRUE(std::filesystem::exists(legacy));
    ASSERT_TRUE(std::filesystem::exists(target));

    tqsdk::archive::detail::JobStore migrated(8, target);
    auto                             job = migrated.get("job-1");
    ASSERT_TRUE(job.has_value());
    EXPECT_EQ((*job)["kind"], "derive");
    EXPECT_EQ((*job)["state"], "queued");
    EXPECT_EQ((*job)["stage"], "recovered");
    EXPECT_EQ((*job)["priority"], 7);

    // 目标已存在时绝不覆盖，避免第二次启动把新 journal 回滚成旧快照。
    EXPECT_TRUE(tqsdk::archive::detail::migrate_legacy_job_journal(legacy, target, &error));
}

TEST(JobStore, DeduplicatesScheduledUpdatesAndRecoveredCopies) {
    using tqsdk::archive::detail::JobStore;
    TempDir    dir;
    const auto path   = dir.path() / "jobs.sqlite3";
    const auto params = nlohmann::json{{"all", true}};
    JobStore   store(8, path);

    auto first = store.submit_unique("update", params, 0);
    ASSERT_TRUE(first.has_value());
    EXPECT_FALSE(store.submit_unique("update", params, 0).has_value());

    auto running = store.take_queued();
    ASSERT_TRUE(running != nullptr);
    const auto duplicate = store.submit("update", params, 0);
    EXPECT_EQ(store.cancel_duplicate_queued(), 1);
    auto duplicate_state = store.get(duplicate);
    ASSERT_TRUE(duplicate_state.has_value());
    EXPECT_EQ((*duplicate_state)["state"], "cancelled");

    // running 的同参数 job 仍在执行，不能重复入队；finish 后才可以提交下一轮。
    EXPECT_FALSE(store.submit_unique("update", params, 0).has_value());
    store.finish(running->id, "succeeded", nlohmann::json{{"ok", true}}, "");
    EXPECT_TRUE(store.submit_unique("update", params, 0).has_value());
}

TEST(JobStore, NormalizesLegacyUpdatePrioritySoBackfillRunsNext) {
    using tqsdk::archive::detail::JobStore;
    TempDir  dir;
    JobStore store(8);

    const auto update_params   = nlohmann::json{{"all", true}};
    const auto backfill_params = nlohmann::json{{"all", true}, {"workers", 2}};
    const auto first_update    = store.submit("update", update_params, 100);
    const auto backfill        = store.submit("backfill", backfill_params, 0);
    const auto second_update   = store.submit("update", update_params, 100);

    auto running = store.take_queued();
    ASSERT_TRUE(running != nullptr);
    EXPECT_EQ(running->id, first_update);
    EXPECT_EQ(store.normalize_update_priorities(), 2);

    store.finish(running->id, "succeeded", nlohmann::json{{"ok", true}}, "");
    auto next = store.take_queued();
    ASSERT_TRUE(next != nullptr);
    EXPECT_EQ(next->id, backfill);
    EXPECT_EQ(next->kind, "backfill");

    // 第二个 update 仍保留，backfill 不会被丢掉。
    auto second = store.get(second_update);
    ASSERT_TRUE(second.has_value());
    EXPECT_EQ((*second)["state"], "queued");
    EXPECT_EQ((*second)["priority"], 0);
}

TEST(JobStore, ShutdownPreservesQueuedJobAndCancelsRunning) {
    using tqsdk::archive::detail::JobStore;
    TempDir     dir;
    const auto  path = dir.path() / "jobs.sqlite3";
    std::string running_id;
    std::string queued_id;
    {
        JobStore store(8, path);
        running_id   = store.submit("update", nlohmann::json{{"all", true}}, 0);
        queued_id    = store.submit("backfill", nlohmann::json{{"all", true}, {"workers", 2}}, 0);
        auto running = store.take_queued();
        ASSERT_TRUE(running != nullptr);
        EXPECT_EQ(running->id, running_id);
        EXPECT_EQ(store.cancel_running(), 1);
        EXPECT_TRUE(running->cancel.load());

        auto queued = store.get(queued_id);
        ASSERT_TRUE(queued.has_value());
        EXPECT_EQ((*queued)["state"], "queued");
        EXPECT_FALSE((*queued)["cancel_requested"].get<bool>());

        // 模拟旧版关机留下的 queued+cancel=1；重开 journal 时必须恢复，而不是丢弃。
        store.cancel_all();
        queued = store.get(queued_id);
        ASSERT_TRUE(queued.has_value());
        EXPECT_TRUE((*queued)["cancel_requested"].get<bool>());
        store.finish(running_id, "cancelled", nlohmann::json::object(), "");
    }
    {
        JobStore recovered(8, path);
        auto     queued = recovered.get(queued_id);
        ASSERT_TRUE(queued.has_value());
        EXPECT_EQ((*queued)["state"], "queued");
        EXPECT_EQ((*queued)["stage"], "recovered");
        EXPECT_FALSE((*queued)["cancel_requested"].get<bool>());
        auto running = recovered.get(running_id);
        ASSERT_TRUE(running.has_value());
        EXPECT_EQ((*running)["state"], "cancelled");
    }
}

TEST(ArchiveTickSink, PostsBatchToIngestEndpoint) {
    using namespace tqsdk::archive;
    TempDir     dir;
    ArchiveDb   db(dir.path() / "archive.duckdb");
    std::string error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    const auto                ticks_dir = dir.path() / "ticks";
    detail::ArchiveTickWriter writer(db, ticks_dir, 20, 1024 * 1024);
    writer.start();
    ArchiveHttpServer server(db, "127.0.0.1", 0, {}, ticks_dir);
    server.set_tick_writer(&writer);
    ASSERT_TRUE(server.listen(error)) << error;
    std::thread server_thread([&] { server.run(); });
    const auto  endpoint = fmt::format("http://127.0.0.1:{}", server.port());

    tqsdk::ArchiveTickSink::Options options;
    options.endpoint          = endpoint;
    options.batch_size        = 2;
    options.flush_interval_ms = 20;
    tqsdk::ArchiveTickSink sink(options);

    tqsdk::Tick tick;
    tick.instrument_id = "SHFE.rb2701";
    tick.datetime      = "2026-11-23 14:00:00.000000";
    tick.last_price    = 3000;
    tick.volume        = 10;
    sink.on_tick(tick);
    sink.on_tick(tick);
    sink.stop();
    writer.stop();

    auto loaded = db.read_ticks(ticks_dir, "SHFE.rb2701", 10);
    ASSERT_TRUE(loaded.has_value()) << loaded.error();
    EXPECT_EQ(loaded->size(), 1u);
    EXPECT_EQ(loaded->front().last_price, 3000);

    server.stop();
    server_thread.join();
}

TEST(ArchiveTickSink, PostsOverUnixSocket) {
    using namespace tqsdk::archive;
    TempDir     dir;
    ArchiveDb   db(dir.path() / "archive.duckdb");
    std::string error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    const auto                ticks_dir = dir.path() / "ticks";
    detail::ArchiveTickWriter writer(db, ticks_dir, 20, 1024 * 1024);
    writer.start();
    detail::ArchiveTickSocketServer socket_server(dir.path() / "tick.sock", writer);
    ASSERT_TRUE(socket_server.listen(error)) << error;
    std::thread socket_thread([&] { socket_server.run(); });

    tqsdk::ArchiveTickSink::Options options;
    options.endpoint          = "unix://" + socket_server.path().string();
    options.batch_size        = 1;
    options.flush_interval_ms = 20;
    tqsdk::ArchiveTickSink sink(options);

    tqsdk::Tick tick;
    tick.instrument_id = "SHFE.rb2701";
    tick.datetime      = "2026-11-23 14:01:00.000000";
    tick.last_price    = 3001;
    sink.on_tick(tick);
    sink.stop();
    writer.stop();
    socket_server.stop();
    socket_thread.join();

    auto loaded = db.read_ticks(ticks_dir, "SHFE.rb2701", 10);
    ASSERT_TRUE(loaded.has_value()) << loaded.error();
    ASSERT_EQ(loaded->size(), 1u);
    EXPECT_EQ(loaded->front().last_price, 3001);
}

TEST(ArchiveTickWriter, CompactsSmallParquetFiles) {
    using namespace tqsdk::archive;
    TempDir     dir;
    ArchiveDb   db(dir.path() / "archive.duckdb");
    std::string error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;

    const auto ticks_dir = dir.path() / "ticks";
    const auto partition = ticks_dir / "exchange=SHFE" / "year=2026" / "month=11";
    std::filesystem::create_directories(partition);
    tqsdk::Tick tick;
    tick.instrument_id = "SHFE.rb2701";
    tick.datetime      = "2026-11-23 14:02:00.000000";
    tick.last_price    = 3002;
    ASSERT_TRUE(db.write_ticks_parquet({tick}, partition / "part-a.parquet", error)) << error;
    ASSERT_TRUE(db.write_ticks_parquet({tick}, partition / "part-b.parquet", error)) << error;

    detail::ArchiveTickWriter writer(db, ticks_dir, 20, 1024 * 1024);
    const auto                merged = writer.compact(error);
    EXPECT_EQ(merged, 1u);
    EXPECT_TRUE(error.empty()) << error;
    EXPECT_EQ(static_cast<int>(std::distance(std::filesystem::directory_iterator(partition),
                                             std::filesystem::directory_iterator{})),
              1);
    auto loaded = db.read_ticks(ticks_dir, "SHFE.rb2701", 10);
    ASSERT_TRUE(loaded.has_value()) << loaded.error();
    // compact 使用 SELECT DISTINCT，两个完全相同的小文件合并后只保留一行。
    EXPECT_EQ(loaded->size(), 1u);
}

TEST(HistoryRouter, OpensCircuitAfterArchiveFailures) {
    asio::io_context        io;
    FallbackHistoryProvider fallback;
    auto                    archive     = std::make_unique<FailingArchiveProvider>();
    auto*                   archive_ptr = archive.get();
    tqsdk::HistoryRouter    router(std::move(archive), &fallback, true, true, 1, 60, 0);
    const std::string       symbol = "SHFE.rb2701";

    auto first = asio::co_spawn(
        io, router.fetch_kline_history(symbol, 60'000'000'000LL, 2, 1), asio::use_future);
    io.run();
    EXPECT_TRUE(first.get().has_value());
    EXPECT_EQ(archive_ptr->calls, 1);

    io.restart();
    auto second = asio::co_spawn(
        io, router.fetch_kline_history(symbol, 60'000'000'000LL, 2, 1), asio::use_future);
    io.run();
    EXPECT_TRUE(second.get().has_value());
    EXPECT_EQ(archive_ptr->calls, 1);
    const auto metrics = router.metrics();
    EXPECT_EQ(metrics["circuit_opens"], 1);
    EXPECT_EQ(metrics["circuit_skips"], 1);
}

TEST(HistoryRouter, FallsBackWhenArchiveCoverageIsIncomplete) {
    asio::io_context        io;
    FallbackHistoryProvider fallback;
    tqsdk::HistoryRouter    router(std::make_unique<EmptyArchiveProvider>(), &fallback, true, true);
    const std::string       symbol = "SHFE.rb2701";
    auto                    future = asio::co_spawn(
        io, router.fetch_kline_history(symbol, 60'000'000'000LL, 2, 1), asio::use_future);
    io.run();
    auto page = future.get();
    ASSERT_TRUE(page.has_value()) << page.error();
    EXPECT_EQ(page->source, "tq");
    ASSERT_EQ(page->bars.size(), 1u);
    EXPECT_EQ(router.metrics()["fallbacks"], 1);
}

TEST(ArchiveConfig, ParsesRuntimeUniverseAndTickSections) {
    using namespace tqsdk::archive;
    TempDir    dir;
    const auto file = dir.path() / "runtime.toml";
    {
        std::ofstream out(file);
        out << "[archive]\n"
               "db = \"archive.duckdb\"\n"
               "memory_limit = \"2GB\"\n"
               "temp_directory = \"archive/tmp\"\n"
               "max_temp_directory_size = \"8GB\"\n"
               "ticks_dir = \"ticks\"\n"
               "[archive.universe]\n"
               "all = false\n"
               "priority = true\n"
               "symbols = [\"KQ.m@SHFE.rb\"]\n"
               "skip_periods = [\"1m\", \"3d\"]\n"
               "[archive.daemon]\n"
               "update_interval_seconds = 0\n"
               "initial_update = false\n"
               "default_workers = 4\n"
               "max_queued_jobs = 12\n"
               "jobs_db = \"runtime-jobs.sqlite3\"\n"
               "job_retention_days = 3\n"
               "[archive.tick]\n"
               "enabled = true\n"
               "batch_size = 50\n"
               "flush_interval_ms = 750\n"
               "subscribe_chunk = 10\n"
               "rotation_bytes = 1048576\n"
               "writer_flush_ms = 100\n"
               "compact_retain_hours = 48\n"
               "[archive.http]\n"
               "ingest_enabled = true\n"
               "ingest_bind = \"127.0.0.1\"\n"
               "ingest_port = 19094\n"
               "ingest_token = \"ingest\"\n"
               "tick_socket = \"run/tick.sock\"\n"
               "tick_socket_enabled = false\n";
    }
    auto cfg = load_archive_config(file);
    ASSERT_TRUE(cfg.has_value()) << cfg.error();
    EXPECT_EQ(cfg->memory_limit, "2GB");
    EXPECT_EQ(cfg->temp_directory, "archive/tmp");
    EXPECT_EQ(cfg->max_temp_directory_size, "8GB");
    EXPECT_FALSE(cfg->universe.all);
    EXPECT_TRUE(cfg->universe.priority);
    ASSERT_EQ(cfg->universe.symbols.size(), 1u);
    EXPECT_EQ(cfg->universe.symbols[0], "KQ.m@SHFE.rb");
    ASSERT_EQ(cfg->universe.skip_periods.size(), 2u);
    EXPECT_EQ(cfg->daemon.update_interval_seconds, 0);
    EXPECT_FALSE(cfg->daemon.initial_update);
    EXPECT_EQ(cfg->daemon.default_workers, 4);
    EXPECT_EQ(cfg->daemon.max_queued_jobs, 12);
    EXPECT_EQ(cfg->jobs_db, "runtime-jobs.sqlite3");
    EXPECT_EQ(cfg->daemon.job_retention_days, 3);
    EXPECT_TRUE(cfg->tick.enabled);
    EXPECT_EQ(cfg->tick.batch_size, 50);
    EXPECT_EQ(cfg->tick.flush_interval_ms, 750);
    EXPECT_EQ(cfg->tick.subscribe_chunk, 10);
    EXPECT_EQ(cfg->tick.rotation_bytes, 1048576);
    EXPECT_EQ(cfg->tick.writer_flush_ms, 100);
    EXPECT_EQ(cfg->tick.compact_retain_hours, 48);
    EXPECT_TRUE(cfg->ingest_enabled);
    EXPECT_EQ(cfg->ingest_port, 19094);
    EXPECT_EQ(cfg->ingest_token, "ingest");
    EXPECT_EQ(cfg->tick_socket, "run/tick.sock");
    EXPECT_FALSE(cfg->tick_socket_enabled);
}

TEST(HistoryRouter, PrefersArchiveForHistory) {
    using namespace tqsdk::archive;
    TempDir     dir;
    ArchiveDb   db(dir.path() / "archive.duckdb");
    std::string error;
    ASSERT_TRUE(db.open(error)) << error;
    ASSERT_TRUE(db.initialize(error)) << error;
    const int64_t duration = period_duration("1m");
    ASSERT_TRUE(db.upsert_bars(
        "SHFE.rb2701", duration, {bar(1, 10, 11), bar(2, 11, 12), bar(3, 12, 13)}, "test", error))
        << error;

    ArchiveHttpServer server(db, "127.0.0.1", 0);
    ASSERT_TRUE(server.listen(error)) << error;
    std::thread server_thread([&] { server.run(); });
    const auto  endpoint = fmt::format("http://127.0.0.1:{}", server.port());

    asio::io_context io;
    auto             archive_provider = std::make_unique<tqsdk::archive::ArchiveMdGateway>(
        io.get_executor(), endpoint, std::string{});
    tqsdk::HistoryRouter gateway(std::move(archive_provider), nullptr, true, false);
    const std::string    symbol = "SHFE.rb2701";
    auto                 future =
        asio::co_spawn(io, gateway.fetch_kline_history(symbol, duration, 4, 2), asio::use_future);
    io.run();
    auto page = future.get();
    ASSERT_TRUE(page.has_value()) << page.error();
    ASSERT_EQ(page->bars.size(), 2u);
    EXPECT_EQ(page->source, "archive");
    EXPECT_EQ(page->bars.front().datetime, 2);
    EXPECT_EQ(page->bars.back().datetime, 3);

    server.stop();
    server_thread.join();
}
