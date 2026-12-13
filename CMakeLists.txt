cmake_minimum_required(VERSION 3.20)
project(tqsdk_cpp VERSION 0.5.1 LANGUAGES CXX)

# 包名/版本来由 CMake 生成，避免 C++/脚本/安装包各写一份。
set(TQSDK_PACKAGE_NAME  "tqsdk-cpp")
set(TQSDK_PACKAGE_SLUG  "tqsdk_cpp")
set(TQSDK_PACKAGE_SHORT "tqsdk")
file(MAKE_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/generated/tqsdk")
configure_file(
    "${CMAKE_CURRENT_SOURCE_DIR}/include/tqsdk/version.h.in"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/tqsdk/version.h"
    @ONLY
)

# ---------- 共享 SQL 编目 ----------
# sql/ 是唯一来源；构建时生成 C++ 常量头，运行时不读取外部 SQL 文件。
find_package(Python3 COMPONENTS Interpreter REQUIRED)
file(GLOB_RECURSE TQSDK_SQL_FILES CONFIGURE_DEPENDS
    "${CMAKE_CURRENT_SOURCE_DIR}/sql/*.sql")
set(TQSDK_SQL_CATALOG_HEADER
    "${CMAKE_CURRENT_BINARY_DIR}/generated/tqsdk/sql_catalog.h")
add_custom_command(
    OUTPUT "${TQSDK_SQL_CATALOG_HEADER}"
    COMMAND "${Python3_EXECUTABLE}" "${CMAKE_CURRENT_SOURCE_DIR}/tools/gen_sql_catalog.py"
            --source "${CMAKE_CURRENT_SOURCE_DIR}/sql"
            --output "${TQSDK_SQL_CATALOG_HEADER}"
            --lang cpp
    DEPENDS ${TQSDK_SQL_FILES}
            "${CMAKE_CURRENT_SOURCE_DIR}/tools/gen_sql_catalog.py"
    COMMENT "Generating shared SQL catalog"
    VERBATIM)
add_custom_target(tqsdk_sql_catalog DEPENDS "${TQSDK_SQL_CATALOG_HEADER}")

# ---------- 全局设置 ----------
set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

if(NOT CMAKE_BUILD_TYPE)
    set(CMAKE_BUILD_TYPE RelWithDebInfo)
endif()

# ---------- vcpkg 依赖查找 ----------
find_package(Boost CONFIG REQUIRED COMPONENTS asio beast)
find_package(OpenSSL CONFIG REQUIRED)
find_package(ZLIB REQUIRED)
find_package(magic_enum CONFIG REQUIRED)
find_package(nlohmann_json CONFIG REQUIRED)
find_package(tomlplusplus CONFIG REQUIRED)
find_package(spdlog CONFIG REQUIRED)
find_package(fmt CONFIG REQUIRED)
find_package(CLI11 CONFIG REQUIRED)
find_package(SQLiteCpp CONFIG REQUIRED)
find_package(DuckDB CONFIG REQUIRED)
if(TARGET duckdb)
    set(TQSDK_DUCKDB_TARGET duckdb)
elseif(TARGET duckdb_static)
    set(TQSDK_DUCKDB_TARGET duckdb_static)
else()
    message(FATAL_ERROR "DuckDB package did not provide duckdb/duckdb_static target")
endif()

# GoogleTest (仅在启用测试时)
option(TQSDK_BUILD_TESTS "Build tests" OFF)
if(TQSDK_BUILD_TESTS)
    find_package(GTest CONFIG REQUIRED)
endif()

# ---------- 组件库 ----------
# 源码按所有权分组，避免 gw 进程把 node/serve 实现编译进来，反之亦然。
set(TQSDK_BASE_SOURCES
    src/base/util/metrics.cpp
    src/base/util/log.cpp
    src/base/util/audit.cpp
    src/base/util/machine_id.cpp
    src/base/util/http_download.cpp
    src/base/trading/holiday_calendar.cpp
    src/base/core_anchor.cpp
)
set(TQSDK_IPC_SOURCES
    src/ipc/uds_channel.cpp
    src/ipc/tcp_channel.cpp
    src/ipc/tls_channel.cpp
    src/ipc/tls_options.cpp
    src/ipc/ipc_session.cpp
    src/ipc/ipc_client.cpp
    src/ipc/remote_md_gateway.cpp
    src/ipc/remote_td_gateway.cpp
    src/ipc/gateway_service.cpp
    src/ipc/gateway_subscription_book.cpp
    src/ipc/remote_metrics_service.cpp
)
set(TQSDK_ADAPTER_SOURCES
    src/adapters/archive/archive_md_gateway.cpp
    src/adapters/sim/sim_td_gateway.cpp
    src/adapters/tq/tq_md_protocol.cpp
    src/adapters/tq/tq_md_gateway.cpp
    src/adapters/tq/tq_td_gateway.cpp
)
set(TQSDK_GATEWAY_SOURCES
    src/gateway/gateway_host.cpp
    src/gateway/metrics_service.cpp
    src/gateway/kline_history_service.cpp
    src/gateway/tq_auth_service.cpp
    src/gateway/auth/tq_auth.cpp
    src/gateway/auth/dynamic_endpoint.cpp
    # 这些是 gw 侧连接服务；依赖 GatewayHost，归 gateway。
    src/ipc/gateway_server.cpp
    src/ipc/gateway_server_pumps.cpp
    src/ipc/gateway_server_control.cpp
)
set(TQSDK_NODE_SOURCES
    src/node/api/tq_api.cpp
    src/node/api/tq_api_order.cpp
    src/node/api/tq_api_operations.cpp
    src/node/api/tq_trading_service.cpp
    src/node/account/account_context.cpp
    src/node/data/diff_merge_engine.cpp
    src/node/data/diff_merge_quotes.cpp
    src/node/data/diff_merge_trade.cpp
    src/node/data/diff_merge_positions.cpp
    src/node/data/diff_merge_klines.cpp
    src/node/data/kline_store.cpp
    src/node/data/history_router.cpp
    src/node/data/market_data_session.cpp
    src/node/data/archive_tick_sink.cpp
    src/node/data/tick_store.cpp
    src/node/data/continuous_table.cpp
    src/node/data/data_downloader.cpp
    src/node/serve/http_server.cpp
    src/node/serve/http_routes.cpp
    src/node/serve/http_routes_task_risk.cpp
    src/node/serve/http_routes_catalog.cpp
    src/node/serve/http_routes_account.cpp
    src/node/serve/http_routes_market.cpp
    src/node/serve/http_routes_trading.cpp
    src/node/serve/account_router.cpp
    src/node/serve/snapshot_service.cpp
    src/node/serve/ws_stream.cpp
    src/node/serve/ws_entity_filter.cpp
    src/node/serve/json_convert.cpp
    src/node/instrument/instrument_catalog.cpp
    src/node/option/option_analytics.cpp
    src/node/multiaccount/multi_account_manager.cpp
    src/node/auth/remote_auth_service.cpp
    src/node/trading/risk_manager.cpp
    src/node/trading/order_tasks.cpp
    src/node/trading/algo_tasks.cpp
    src/node/trading/trading_status.cpp
    src/backtest/backtest_engine.cpp
    src/node/config/node_engine_factory.cpp
)

set(TQSDK_ARCHIVE_SOURCES
    src/archive/period.cpp
    src/archive/symbol_universe.cpp
    src/archive/archive_config.cpp
    src/archive/archive_db.cpp
    src/archive/duckdb_raii.cpp
    src/archive/archive_http_server.cpp
    src/archive/archive_jobs.cpp
    src/archive/archive_daemon.cpp
    src/archive/tq_history_client.cpp
)

set(TQSDK_COMMON_LIBS
    Boost::asio
    Boost::beast
    OpenSSL::SSL
    OpenSSL::Crypto
    magic_enum::magic_enum
    nlohmann_json::nlohmann_json
    tomlplusplus::tomlplusplus
    spdlog::spdlog
    fmt::fmt
    CLI11::CLI11
)

# Precompiled headers keep local rebuilds fast, but ccache cannot reuse objects
# that consume a PCH ("Could not use precompiled header"), which is exactly what
# CI relies on for incremental builds. When PCH is switched off with
# -DCMAKE_DISABLE_PRECOMPILE_HEADERS=ON, force-include the same header so
# translation units that relied on the implicit PCH include (notably the test
# fixtures pulling in gtest) keep compiling.
function(tqsdk_pch target header)
    target_precompile_headers(${target} PRIVATE ${header})
    if(CMAKE_DISABLE_PRECOMPILE_HEADERS)
        target_compile_options(${target} PRIVATE
            "$<$<COMPILE_LANGUAGE:CXX>:-include;${CMAKE_CURRENT_SOURCE_DIR}/${header}>")
    endif()
endfunction()

function(tqsdk_component target)
    target_sources(${target} PRIVATE "${TQSDK_SQL_CATALOG_HEADER}")
    add_dependencies(${target} tqsdk_sql_catalog)
    target_include_directories(${target} PUBLIC
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
        $<BUILD_INTERFACE:${CMAKE_CURRENT_BINARY_DIR}/generated>
        $<INSTALL_INTERFACE:include>)
    target_compile_definitions(${target} PUBLIC SPDLOG_ACTIVE_LEVEL=SPDLOG_LEVEL_TRACE)
    tqsdk_pch(${target} include/tqsdk/base/pch.h)
    target_link_libraries(${target} PUBLIC ${TQSDK_COMMON_LIBS})
    set_target_properties(${target} PROPERTIES
        VERSION ${PROJECT_VERSION}
        SOVERSION 0)
endfunction()

add_library(tqsdk_base SHARED ${TQSDK_BASE_SOURCES})
tqsdk_component(tqsdk_base)
target_link_libraries(tqsdk_base PRIVATE ZLIB::ZLIB)

add_library(tqsdk_ipc SHARED ${TQSDK_IPC_SOURCES})
tqsdk_component(tqsdk_ipc)
target_link_libraries(tqsdk_ipc PUBLIC tqsdk_base)

add_library(tqsdk_adapters SHARED ${TQSDK_ADAPTER_SOURCES})
tqsdk_component(tqsdk_adapters)
target_link_libraries(tqsdk_adapters PUBLIC tqsdk_base tqsdk_ipc)

add_library(tqsdk_gateway SHARED ${TQSDK_GATEWAY_SOURCES})
tqsdk_component(tqsdk_gateway)
target_link_libraries(tqsdk_gateway PUBLIC tqsdk_base tqsdk_ipc tqsdk_adapters)

add_library(tqsdk_node SHARED ${TQSDK_NODE_SOURCES})
tqsdk_component(tqsdk_node)
target_link_libraries(tqsdk_node PUBLIC tqsdk_base tqsdk_ipc tqsdk_adapters PRIVATE SQLiteCpp)

# 配置解析是共享能力；gw 与 node 都只链接这一份。
add_library(tqsdk_config SHARED src/config/config_parser.cpp)
tqsdk_component(tqsdk_config)
target_link_libraries(tqsdk_config PUBLIC tqsdk_base tqsdk_ipc)

# 全量历史归档：独占 DuckDB，tick 以 Parquet 分片保存。
add_library(tqsdk_archive SHARED ${TQSDK_ARCHIVE_SOURCES})
tqsdk_component(tqsdk_archive)
target_link_libraries(tqsdk_archive PUBLIC tqsdk_base tqsdk_adapters ${TQSDK_DUCKDB_TARGET} PRIVATE SQLiteCpp)

# 兼容目标：保留旧调用方/单测使用的 tqsdk_core 名称，但不再吞掉所有源文件。
add_library(tqsdk_core SHARED src/base/core_anchor.cpp)
tqsdk_component(tqsdk_core)
target_link_libraries(tqsdk_core PUBLIC tqsdk_base tqsdk_ipc tqsdk_adapters tqsdk_gateway tqsdk_node tqsdk_config)
# ---------- Python ctypes binding (C ABI) ----------
# Keep the C++ BacktestEngine as the implementation and expose a small stable
# C ABI. Python loads this library with ctypes, so no pybind11/CPython headers
# are required at build time.
option(TQSDK_BUILD_PYTHON_BINDING "Build C ABI shared library for Python ctypes" ON)
if(TQSDK_BUILD_PYTHON_BINDING)
    add_library(tqsdk_backtest SHARED src/backtest/backtest_c_api.cpp)
    target_include_directories(tqsdk_backtest PUBLIC
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
        $<INSTALL_INTERFACE:include>)
    target_link_libraries(tqsdk_backtest PRIVATE tqsdk_node tqsdk_base)
    set_target_properties(tqsdk_backtest PROPERTIES
        BUILD_RPATH "$ORIGIN"
        INSTALL_RPATH "$ORIGIN"
        VERSION ${PROJECT_VERSION}
        SOVERSION 0)
    install(TARGETS tqsdk_backtest
            ARCHIVE DESTINATION lib
            LIBRARY DESTINATION lib
            RUNTIME DESTINATION bin)
    install(DIRECTORY python/tqsdk_py
            DESTINATION share/tqsdk/python
            FILES_MATCHING PATTERN "*.py" PATTERN "py.typed")
    install(FILES python/tqsdk_backtest.py
                  python/tqsdk_backtest_cli.py
                  python/tqsdk_strategy.py
                  python/tqsdk_live.py
            DESTINATION share/tqsdk/python)
    install(FILES config/daily_backtest_specs.json
            DESTINATION share/tqsdk/config)
endif()

# ---------- CTP 网关 (可选，仅当找到 CTP SDK 时编译) ----------
# 将 CTP 的 .so/.dll 和头文件放在 third_party/ctp/ 下：
#   third_party/ctp/include/   (ThostFtdc*.h)
#   third_party/ctp/lib/       (libthosttraderapi_se.so, libthostmduserapi_se.so 等)
set(CTP_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/third_party/ctp" CACHE PATH "CTP SDK root")
option(TQSDK_ENABLE_CTP "Build CTP gateway" OFF)

if(TQSDK_ENABLE_CTP)
    if(EXISTS "${CTP_ROOT}/include/ThostFtdcTraderApi.h")
        set(CTP_INCLUDE_DIR "${CTP_ROOT}/include")
    elseif(EXISTS "${CTP_ROOT}/ThostFtdcTraderApi.h")
        set(CTP_INCLUDE_DIR "${CTP_ROOT}")
    else()
        message(FATAL_ERROR "CTP headers not found at ${CTP_ROOT}/include/ or ${CTP_ROOT}/")
    endif()

    # 兼容两种 SDK 布局：lib/libthost*.so 与根目录/thost*.so。
    if(WIN32)
        set(CTP_TRADER_LIB "${CTP_ROOT}/lib/thosttraderapi_se.lib")
        set(CTP_MD_LIB     "${CTP_ROOT}/lib/thostmduserapi_se.lib")
    else()
        if(EXISTS "${CTP_ROOT}/lib/libthosttraderapi_se.so")
            set(CTP_TRADER_LIB "${CTP_ROOT}/lib/libthosttraderapi_se.so")
        else()
            set(CTP_TRADER_LIB "${CTP_ROOT}/thosttraderapi_se.so")
        endif()
        if(EXISTS "${CTP_ROOT}/lib/libthostmduserapi_se.so")
            set(CTP_MD_LIB "${CTP_ROOT}/lib/libthostmduserapi_se.so")
        else()
            set(CTP_MD_LIB "${CTP_ROOT}/thostmduserapi_se.so")
        endif()
    endif()

    # CTP SDK 的 .so 没有 SONAME，且文件名没有 lib 前缀。若按绝对路径链接，
    # DT_NEEDED 会写入构建机路径；若直接 -l 又找不到文件。
    # 解决：在构建目录生成 lib 前缀的符号链接用于链接，安装时也用同名文件，
    # 这样 DT_NEEDED 只保留文件名，运行时由 $ORIGIN 找到同目录的 CTP 库。
    function(tq_ctp_lib_name out_var lib_path)
        get_filename_component(name "${lib_path}" NAME)
        if(name MATCHES "^lib")
            set("${out_var}" "${name}" PARENT_SCOPE)
        else()
            set("${out_var}" "lib${name}" PARENT_SCOPE)
        endif()
    endfunction()

    tq_ctp_lib_name(CTP_TRADER_SONAME "${CTP_TRADER_LIB}")
    tq_ctp_lib_name(CTP_MD_SONAME "${CTP_MD_LIB}")

    set(CTP_LINK_DIR "${CMAKE_CURRENT_BINARY_DIR}/ctp-libs")
    file(MAKE_DIRECTORY "${CTP_LINK_DIR}")
    set(CTP_TRADER_LINK "${CTP_LINK_DIR}/${CTP_TRADER_SONAME}")
    set(CTP_MD_LINK "${CTP_LINK_DIR}/${CTP_MD_SONAME}")
    if(NOT EXISTS "${CTP_TRADER_LINK}")
        file(CREATE_LINK "${CTP_TRADER_LIB}" "${CTP_TRADER_LINK}" SYMBOLIC)
    endif()
    if(NOT EXISTS "${CTP_MD_LINK}")
        file(CREATE_LINK "${CTP_MD_LIB}" "${CTP_MD_LINK}" SYMBOLIC)
    endif()

    add_library(ctp_trader SHARED IMPORTED)
    set_target_properties(ctp_trader PROPERTIES
        IMPORTED_LOCATION "${CTP_TRADER_LINK}"
        IMPORTED_NO_SONAME TRUE
        IMPORTED_SONAME "${CTP_TRADER_SONAME}"
        INTERFACE_INCLUDE_DIRECTORIES "${CTP_INCLUDE_DIR}"
    )

    add_library(ctp_md SHARED IMPORTED)
    set_target_properties(ctp_md PROPERTIES
        IMPORTED_LOCATION "${CTP_MD_LINK}"
        IMPORTED_NO_SONAME TRUE
        IMPORTED_SONAME "${CTP_MD_SONAME}"
        INTERFACE_INCLUDE_DIRECTORIES "${CTP_INCLUDE_DIR}"
    )

    # CTP 是 gw 进程的插件式运行时，单独成一个动态库。
    # CTP 运行时保持独立；node 不链接 tqsdk_ctp。
    add_library(tqsdk_ctp SHARED
        src/gateway/ctp/ctp_td_gateway.cpp
        src/gateway/ctp/ctp_td_orders.cpp
        src/gateway/ctp/ctp_td_queries.cpp
        src/gateway/ctp/ctp_query_pipeline.cpp
        src/gateway/ctp/ctp_md_gateway.cpp
        src/gateway/ctp/ctp_task_queue.cpp
        src/gateway/ctp/ctp_order_store.cpp
        src/gateway/ctp/ctp_spi_impl.cpp
        src/gateway/ctp/ctp_account_service.cpp
    )
    tqsdk_pch(tqsdk_ctp include/tqsdk/base/pch.h)
    target_link_libraries(tqsdk_ctp
        PUBLIC tqsdk_base tqsdk_ipc
        PRIVATE ctp_trader ctp_md
    )
    target_compile_definitions(tqsdk_ctp PUBLIC TQSDK_ENABLE_CTP=1)
    target_include_directories(tqsdk_ctp PUBLIC
        $<BUILD_INTERFACE:${CTP_INCLUDE_DIR}>
        $<INSTALL_INTERFACE:include>
    )
    set_target_properties(tqsdk_ctp PROPERTIES
        VERSION ${PROJECT_VERSION}
        SOVERSION 0
        INSTALL_RPATH "$ORIGIN"
    )

    add_executable(tqsdk-ctp-shim tools/ctp_shim/main.cpp)
    target_include_directories(tqsdk-ctp-shim PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/include)
    target_link_libraries(tqsdk-ctp-shim PRIVATE tqsdk_ctp)
    set_target_properties(tqsdk-ctp-shim PROPERTIES INSTALL_RPATH "$ORIGIN")
    install(TARGETS tqsdk-ctp-shim RUNTIME DESTINATION bin)
endif()

if(TQSDK_BUILD_APPS)
    add_executable(tqsdk-archive-history tools/archive_history/main.cpp)
    target_include_directories(tqsdk-archive-history PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/include)
    target_link_libraries(tqsdk-archive-history PRIVATE tqsdk_archive)
    install(TARGETS tqsdk-archive-history RUNTIME DESTINATION bin)
endif()

# ---------- 可执行文件：tqsdk-gw / tqsdk-node / tqsdk-archived / tqsdk-archive-cli ----------
option(TQSDK_BUILD_APPS "Build gw/node/archive executables" ON)

if(TQSDK_BUILD_APPS)
    add_executable(tqsdk-gw apps/gw_main.cpp)
    # gw 是唯一需要 CTP 的进程；node 不链接 tqsdk_ctp。
    if(TQSDK_ENABLE_CTP)
        target_link_libraries(tqsdk-gw PRIVATE tqsdk_adapters tqsdk_gateway tqsdk_config tqsdk_ctp)
    else()
        target_link_libraries(tqsdk-gw PRIVATE tqsdk_adapters tqsdk_gateway tqsdk_config)
    endif()

    add_executable(tqsdk-node apps/node_main.cpp)
    target_link_libraries(tqsdk-node PRIVATE tqsdk_node tqsdk_config)

    add_executable(tqsdk-archived apps/archived_main.cpp)
    target_link_libraries(tqsdk-archived PRIVATE tqsdk_archive tqsdk_config)
    add_executable(tqsdk-archive-cli apps/archive_cli_main.cpp)
    target_link_libraries(tqsdk-archive-cli PRIVATE tqsdk_archive tqsdk_config)

    if(UNIX AND TQSDK_BUILD_TESTS)
        add_test(NAME ComponentBoundary
                 COMMAND ${CMAKE_CURRENT_SOURCE_DIR}/scripts/check_component_boundaries.sh
                         ${CMAKE_CURRENT_BINARY_DIR})
    endif()
endif()


# ---------- 示例可执行文件 ----------
option(TQSDK_BUILD_EXAMPLES "Build example executables" OFF)

if (TQSDK_BUILD_EXAMPLES)
    add_executable(tqsdk_demo examples/demo.cpp)
    target_link_libraries(tqsdk_demo PRIVATE tqsdk_core)
endif()

# 手动网络诊断工具，不参与 CI；用真实账号测量目录下载耗时。
option(TQSDK_BUILD_BENCH_TOOLS "Build manual network benchmark tools" OFF)
if(TQSDK_BUILD_BENCH_TOOLS)
    add_executable(tqsdk-catalog-bench tools/catalog_download_bench.cpp)
    target_include_directories(tqsdk-catalog-bench PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_BINARY_DIR}/generated)
    target_link_libraries(tqsdk-catalog-bench PRIVATE tqsdk_gateway tqsdk_base)
    set_target_properties(tqsdk-catalog-bench PROPERTIES
        BUILD_RPATH "$ORIGIN"
        INSTALL_RPATH "$ORIGIN")
endif()

# ---------- Phase 0 契约 golden 捕获工具 ----------
# 只读捕获 C++ 基线行为；不参与安装，不改变 gw/node/archive 运行路径。
option(TQSDK_BUILD_CONTRACT_TOOLS "Build Phase 0 contract golden capture harness" ${TQSDK_BUILD_TESTS})
if(TQSDK_BUILD_CONTRACT_TOOLS)
    add_executable(tqsdk-contract-capture
        tools/contract_capture/main.cpp
        tools/contract_capture/common.cpp
        tools/contract_capture/ipc_capture.cpp
        tools/contract_capture/ws_capture.cpp
        tools/contract_capture/rest_capture.cpp
    )
    target_include_directories(tqsdk-contract-capture PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_BINARY_DIR}/generated)
    target_link_libraries(tqsdk-contract-capture PRIVATE tqsdk_core)
    set_target_properties(tqsdk-contract-capture PROPERTIES BUILD_RPATH "$ORIGIN")

    # Phase 1 parity fixture: Mock MD + Sim TD behind the real GatewayHost/
    # GatewayIpcServer stack. Test-only; not installed and not used by gw/node.
    add_executable(tqsdk-phase1-fixture-gw tools/phase1_fixture_gw/main.cpp)
    target_include_directories(tqsdk-phase1-fixture-gw PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_BINARY_DIR}/generated)
    target_link_libraries(tqsdk-phase1-fixture-gw PRIVATE tqsdk_core)
    set_target_properties(tqsdk-phase1-fixture-gw PROPERTIES BUILD_RPATH "$ORIGIN")
endif()

# ---------- 测试 ----------
if(TQSDK_BUILD_TESTS)
    enable_testing()

    add_executable(tqsdk_tests
        tests/main.cpp
        tests/channel/channel_test.cpp
        tests/channel/channel_basic_test.cpp
        tests/channel/channel_bounded_test.cpp
        tests/channel/channel_close_test.cpp
        tests/channel/channel_multiplex_test.cpp
        tests/data/data_manager_test.cpp
        tests/db/sql_catalog_test.cpp
        tests/data/data_series_test.cpp
        tests/data/continuous_table_test.cpp
        tests/data/tick_store_test.cpp
        tests/option/option_analytics_test.cpp
        tests/multiaccount/multi_account_test.cpp
        tests/backtest/backtest_engine_test.cpp
        tests/data/kline_store_test.cpp
        tests/data/kline_cache_integration_test.cpp
        tests/data/diff_merge_test.cpp
        tests/data/entity_store_test.cpp
        tests/ipc/uds_channel_test.cpp
        tests/ipc/tcp_channel_test.cpp
        tests/ipc/tls_channel_test.cpp
        tests/ipc/protocol_test.cpp
        tests/ipc/protocol_fuzz_test.cpp
        tests/ipc/protocol_e2e_test.cpp
        tests/ipc/stream_seq_test.cpp
        tests/ipc/ipc_session_test.cpp
        tests/ipc/command_ack_cache_test.cpp
        tests/ipc/gateway_subscription_book_test.cpp
        tests/ipc/ipc_proxy_test.cpp
        tests/ipc/gateway_server_test.cpp
        tests/config/config_test.cpp
        tests/auth/tq_auth_test.cpp
        tests/auth/dynamic_endpoint_test.cpp
        tests/util/json_value_test.cpp
        tests/util/http_download_test.cpp
        tests/util/metrics_test.cpp
        tests/gateway/metrics_service_test.cpp
        tests/gateway/kline_history_service_test.cpp
        tests/util/serde_test.cpp
        tests/util/spawn_logged_test.cpp
        tests/util/log_test.cpp
        tests/util/machine_id_test.cpp
        tests/util/audit_test.cpp
        tests/e2e/mock_e2e_test.cpp
        tests/e2e/mock_e2e_edges_test.cpp
        tests/e2e/sim_td_e2e_test.cpp
        tests/gateway/tq_md_protocol_test.cpp
        tests/gateway/tq_md_reconnect_test.cpp
        tests/gateway/tq_md_history_test.cpp
        tests/gateway/tq_protocol_test.cpp
        tests/gateway/tq_td_gateway_test.cpp
        tests/instrument/instrument_catalog_test.cpp
        tests/instrument/instrument_catalog_retry_test.cpp
        tests/instrument/instrument_catalog_auth_test.cpp
        tests/serve/ws_protocol_test.cpp
        tests/serve/account_router_test.cpp
        tests/serve/ws_fuzz_test.cpp
        tests/serve/ws_stream_test.cpp
        tests/serve/ws_entity_filter_test.cpp
        tests/serve/ws_outbound_queue_test.cpp
        tests/serve/catalog_http_test.cpp
        tests/serve/threading_test.cpp
        tests/serve/readiness_test.cpp
        tests/serve/p0_http_test.cpp
        tests/serve/option_http_test.cpp
        tests/serve/multi_account_http_test.cpp
        tests/serve/tick_cache_http_test.cpp
        tests/trading/trading_calendar_test.cpp
        tests/trading/trading_status_test.cpp
        tests/trading/risk_manager_test.cpp
        tests/trading/order_tasks_test.cpp
        tests/trading/algo_tasks_test.cpp
        tests/trading/trading_operations_test.cpp
        tests/trading/tqapi_gateway_fault_test.cpp
        tests/archive/archive_test.cpp
        tests/e2e/tq_md_network_test.cpp
    )
    target_include_directories(tqsdk_tests PRIVATE
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/tests>
    )
    target_compile_definitions(tqsdk_tests PRIVATE
        TQSDK_SOURCE_DIR="${CMAKE_CURRENT_SOURCE_DIR}")
    tqsdk_pch(tqsdk_tests tests/test_pch.h)
    target_sources(tqsdk_tests PRIVATE "${TQSDK_SQL_CATALOG_HEADER}")
    add_dependencies(tqsdk_tests tqsdk_sql_catalog)

    target_link_libraries(tqsdk_tests PRIVATE tqsdk_core tqsdk_archive GTest::gtest)

    if(TQSDK_ENABLE_CTP)
        target_sources(tqsdk_tests PRIVATE
            tests/gateway/ctp_mapping_test.cpp
            tests/gateway/ctp_query_pipeline_test.cpp
            tests/gateway/ctp_order_store_test.cpp
            tests/gateway/ctp_fault_injection_test.cpp
        )
        target_link_libraries(tqsdk_tests PRIVATE tqsdk_ctp)
    endif()

    include(GoogleTest)
    gtest_discover_tests(tqsdk_tests)

    # CLI regression: --help/--version must not start background services or
    # touch CTP-only singletons before returning.
    if(TQSDK_BUILD_APPS)
        add_test(NAME CliHelpNode COMMAND $<TARGET_FILE:tqsdk-node> --help)
        add_test(NAME CliHelpGateway COMMAND $<TARGET_FILE:tqsdk-gw> --help)
        add_test(NAME CliHelpArchived COMMAND $<TARGET_FILE:tqsdk-archived> --help)
        add_test(NAME CliHelpArchiveCli COMMAND $<TARGET_FILE:tqsdk-archive-cli> --help)
    endif()

    # Phase 0 contract gates: inventory/source parity and deterministic golden
    # corpus regeneration. These are test-only and never start prod services.
    if(Python3_Interpreter_FOUND)
        add_test(
            NAME ContractInventory
            COMMAND ${Python3_EXECUTABLE}
                    ${CMAKE_CURRENT_SOURCE_DIR}/tools/contract_inventory/check_contracts.py)
        set_tests_properties(ContractInventory PROPERTIES TIMEOUT 60)
    endif()
    if(TARGET tqsdk-contract-capture)
        add_test(
            NAME ContractGolden
            COMMAND $<TARGET_FILE:tqsdk-contract-capture> --check
                    --out ${CMAKE_CURRENT_SOURCE_DIR}/contracts/golden)
        set_tests_properties(ContractGolden PROPERTIES
            TIMEOUT 180
            ENVIRONMENT "ASAN_OPTIONS=detect_leaks=0")
    endif()

    # ctypes binding test: the C++ target is built by the normal build, then
    # Python loads it from the build tree.
    find_package(Python3 COMPONENTS Interpreter QUIET)
    if(Python3_Interpreter_FOUND AND TARGET tqsdk_backtest)
        add_test(
            NAME PythonTests
            COMMAND ${Python3_EXECUTABLE} -m unittest discover
                    -s ${CMAKE_CURRENT_SOURCE_DIR}/python/tests -v)
        set_tests_properties(PythonTests PROPERTIES
            ENVIRONMENT "PYTHONPATH=${CMAKE_CURRENT_SOURCE_DIR}/python;TQSDK_BACKTEST_LIB=$<TARGET_FILE:tqsdk_backtest>")
    endif()

    if(Python3_Interpreter_FOUND AND TQSDK_BUILD_APPS)
        add_test(
            NAME GatewayProcessShutdown
            COMMAND ${Python3_EXECUTABLE}
                    ${CMAKE_CURRENT_SOURCE_DIR}/tests/process/gateway_shutdown_test.py
                    --gw $<TARGET_FILE:tqsdk-gw>
                    --node $<TARGET_FILE:tqsdk-node>)
        set_tests_properties(GatewayProcessShutdown PROPERTIES TIMEOUT 60 RESOURCE_LOCK tqsdk_process_binaries)

        add_test(
            NAME CrossHostTls
            COMMAND ${Python3_EXECUTABLE}
                    ${CMAKE_CURRENT_SOURCE_DIR}/tests/process/gateway_shutdown_test.py
                    --gw $<TARGET_FILE:tqsdk-gw>
                    --node $<TARGET_FILE:tqsdk-node>
                    --auto-cross-host)
        set_tests_properties(CrossHostTls PROPERTIES TIMEOUT 60 RESOURCE_LOCK tqsdk_process_binaries)

        add_test(
            NAME ConfigPublishRegression
            COMMAND ${Python3_EXECUTABLE}
                    ${CMAKE_CURRENT_SOURCE_DIR}/tests/process/config_publish_test.py
                    --gw $<TARGET_FILE:tqsdk-gw>
                    --node $<TARGET_FILE:tqsdk-node>
                    --source ${CMAKE_CURRENT_SOURCE_DIR}
                    --build ${CMAKE_CURRENT_BINARY_DIR})
        set_tests_properties(ConfigPublishRegression PROPERTIES TIMEOUT 60 RESOURCE_LOCK tqsdk_process_binaries)
    endif()
endif()

# ==========================================================
# 安装规则
# ==========================================================
# 组件库都安装在 lib 下；可执行文件通过 ../lib 找到它们，
# lib 下的组件库可找到同目录的 CTP SDK 动态库。
if(UNIX)
    set_target_properties(tqsdk_core tqsdk_base tqsdk_ipc tqsdk_adapters tqsdk_gateway tqsdk_node tqsdk_config tqsdk_archive
                          PROPERTIES INSTALL_RPATH "$ORIGIN")
    if(TQSDK_ENABLE_CTP)
        set_target_properties(tqsdk_ctp PROPERTIES INSTALL_RPATH "$ORIGIN")
    endif()
    if(TQSDK_BUILD_APPS)
        set_target_properties(tqsdk-gw tqsdk-node tqsdk-archived tqsdk-archive-cli
                              PROPERTIES INSTALL_RPATH "$ORIGIN/../lib")
    endif()
endif()

if(TQSDK_BUILD_APPS)
    install(TARGETS tqsdk-gw tqsdk-node tqsdk-archived tqsdk-archive-cli
            RUNTIME DESTINATION bin)
    install(PROGRAMS
            scripts/archive_cli_lib.sh
            scripts/archive_backfill_all.sh
            scripts/archive_priority_backfill.sh
            scripts/archive_daily.sh
            scripts/archive_ticks_service.sh
            DESTINATION share/tqsdk/scripts)
endif()

install(TARGETS tqsdk_core tqsdk_base tqsdk_ipc tqsdk_adapters tqsdk_gateway tqsdk_node tqsdk_config tqsdk_archive
        EXPORT tqsdkTargets
        ARCHIVE DESTINATION lib
        LIBRARY DESTINATION lib
        RUNTIME DESTINATION bin
        INCLUDES DESTINATION include)
if(TQSDK_ENABLE_CTP)
    install(TARGETS tqsdk_ctp
            EXPORT tqsdkTargets
            ARCHIVE DESTINATION lib
            LIBRARY DESTINATION lib
            RUNTIME DESTINATION bin
            INCLUDES DESTINATION include)
endif()

include(CMakePackageConfigHelpers)
configure_package_config_file(
    cmake/tqsdkConfig.cmake.in
    "${CMAKE_CURRENT_BINARY_DIR}/tqsdkConfig.cmake"
    INSTALL_DESTINATION lib/cmake/tqsdk
)
write_basic_package_version_file(
    "${CMAKE_CURRENT_BINARY_DIR}/tqsdkConfigVersion.cmake"
    VERSION ${PROJECT_VERSION}
    COMPATIBILITY SameMajorVersion
)
install(EXPORT tqsdkTargets
        FILE tqsdkTargets.cmake
        NAMESPACE tqsdk::
        DESTINATION lib/cmake/tqsdk)
install(FILES
        "${CMAKE_CURRENT_BINARY_DIR}/tqsdkConfig.cmake"
        "${CMAKE_CURRENT_BINARY_DIR}/tqsdkConfigVersion.cmake"
        DESTINATION lib/cmake/tqsdk)

# 头文件：include/ 下的内容原样铺到 <prefix>/include/
install(DIRECTORY include/
        DESTINATION include
        FILES_MATCHING PATTERN "*.h" PATTERN "*.hpp" PATTERN "*.ipp")
install(FILES "${CMAKE_CURRENT_BINARY_DIR}/generated/tqsdk/version.h"
        DESTINATION include/tqsdk)
install(FILES "${TQSDK_SQL_CATALOG_HEADER}"
        DESTINATION include/tqsdk)

# CTP 是唯一需要随包分发的第三方运行时库；其头文件也一并安装，
# 这样安装后的 tqsdk/gateway/ctp/*.h 仍可被下游编译。
if(TQSDK_ENABLE_CTP)
    if(WIN32)
        install(FILES "${CTP_TRADER_LIB}" "${CTP_MD_LIB}" DESTINATION bin)
    else()
        # 安装为带 lib 前缀的名字；与 tqsdk_core.so 的 DT_NEEDED 一致。
        install(FILES "${CTP_TRADER_LIB}" DESTINATION lib RENAME "${CTP_TRADER_SONAME}")
        install(FILES "${CTP_MD_LIB}" DESTINATION lib RENAME "${CTP_MD_SONAME}")
    endif()
    install(DIRECTORY "${CTP_INCLUDE_DIR}/"
            DESTINATION include
            FILES_MATCHING PATTERN "*.h")
endif()

# 示例配置与文档；brokers.json 可能含柜台信息，不随包强制分发。
install(DIRECTORY config/
        DESTINATION share/tqsdk/config
        FILES_MATCHING PATTERN "*.toml"
        PATTERN "*.real.toml" EXCLUDE)
install(DIRECTORY docs/
        DESTINATION share/doc/tqsdk
        FILES_MATCHING PATTERN "*.md")

# ==========================================================
# CPack：生成 .tar.gz
# ==========================================================
set(CPACK_PACKAGE_NAME "${TQSDK_PACKAGE_SLUG}")
set(CPACK_PACKAGE_VERSION "${PROJECT_VERSION}")
set(CPACK_PACKAGE_DESCRIPTION_SUMMARY "TQSDK C++ core library, gateway and node")
set(CPACK_PACKAGE_VENDOR "TQSDK")
set(CPACK_PACKAGE_CONTACT "louchangfeng@outlook.com")

set(CPACK_GENERATOR "TGZ")
set(CPACK_PACKAGE_FILE_NAME
    "${CPACK_PACKAGE_NAME}-${CPACK_PACKAGE_VERSION}-${CMAKE_SYSTEM_NAME}-${CMAKE_SYSTEM_PROCESSOR}")

# 绿色分发：包内直接是 bin/lib/include，不再套一层 <包名>/ 目录。
set(CPACK_PACKAGING_INSTALL_PREFIX "/")
set(CPACK_INCLUDE_TOPLEVEL_DIRECTORY OFF)

# 源码包先关掉，避免 cpack --config 时额外生成 source tarball
set(CPACK_SOURCE_GENERATOR "")

include(CPack)
