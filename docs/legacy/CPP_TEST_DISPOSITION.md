# C++ 测试处置清单

最终只保留 CTP C++ 测试；其余按下表处理。

| 文件 | TEST 数 | 处置 |
|---|---:|---|
| `tests/archive/archive_test.cpp` | 25 | 迁 Rust 行为测试 |
| `tests/auth/dynamic_endpoint_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/auth/tq_auth_test.cpp` | 4 | 迁 Rust 行为测试 |
| `tests/backtest/backtest_engine_test.cpp` | 4 | 随 C++ 删除 |
| `tests/channel/channel_basic_test.cpp` | 6 | 随 C++ 删除 |
| `tests/channel/channel_bounded_test.cpp` | 2 | 随 C++ 删除 |
| `tests/channel/channel_close_test.cpp` | 7 | 随 C++ 删除 |
| `tests/channel/channel_multiplex_test.cpp` | 1 | 随 C++ 删除 |
| `tests/channel/channel_test.cpp` | 2 | 随 C++ 删除 |
| `tests/config/config_test.cpp` | 24 | 迁 Rust 行为测试 |
| `tests/data/continuous_table_test.cpp` | 4 | 随 C++ 删除 |
| `tests/data/data_manager_test.cpp` | 3 | 随 C++ 删除 |
| `tests/data/data_series_test.cpp` | 3 | 随 C++ 删除 |
| `tests/data/diff_merge_test.cpp` | 16 | 随 C++ 删除 |
| `tests/data/entity_store_test.cpp` | 6 | 随 C++ 删除 |
| `tests/data/kline_cache_integration_test.cpp` | 4 | 随 C++ 删除 |
| `tests/data/kline_store_test.cpp` | 8 | 随 C++ 删除 |
| `tests/data/tick_store_test.cpp` | 2 | 随 C++ 删除 |
| `tests/db/sql_catalog_test.cpp` | 1 | 随 C++ 删除 |
| `tests/e2e/mock_e2e_edges_test.cpp` | 10 | 迁 Rust 行为测试 |
| `tests/e2e/mock_e2e_test.cpp` | 7 | 迁 Rust 行为测试 |
| `tests/e2e/sim_td_e2e_test.cpp` | 12 | 迁 Rust 行为测试 |
| `tests/e2e/tq_md_network_test.cpp` | 2 | Rust TQ 测试通过后删除 |
| `tests/gateway/ctp_fault_injection_test.cpp` | 2 | 保留 C++ |
| `tests/gateway/ctp_mapping_test.cpp` | 8 | 保留 C++ |
| `tests/gateway/ctp_order_store_test.cpp` | 3 | 保留 C++ |
| `tests/gateway/ctp_query_pipeline_test.cpp` | 7 | 保留 C++ |
| `tests/gateway/kline_history_service_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/gateway/metrics_service_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/gateway/tq_md_history_test.cpp` | 1 | 迁 Rust 行为测试 |
| `tests/gateway/tq_md_protocol_test.cpp` | 11 | 迁 Rust 行为测试 |
| `tests/gateway/tq_md_reconnect_test.cpp` | 1 | 迁 Rust 行为测试 |
| `tests/gateway/tq_protocol_test.cpp` | 7 | 迁 Rust 行为测试 |
| `tests/gateway/tq_td_gateway_test.cpp` | 4 | 迁 Rust 行为测试 |
| `tests/instrument/instrument_catalog_auth_test.cpp` | 1 | 迁 Rust 行为测试 |
| `tests/instrument/instrument_catalog_retry_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/instrument/instrument_catalog_test.cpp` | 4 | 迁 Rust 行为测试 |
| `tests/ipc/command_ack_cache_test.cpp` | 1 | 迁 Rust 行为测试 |
| `tests/ipc/gateway_server_test.cpp` | 18 | 迁 Rust 行为测试 |
| `tests/ipc/gateway_subscription_book_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/ipc/ipc_proxy_test.cpp` | 7 | 迁 Rust 行为测试 |
| `tests/ipc/ipc_session_test.cpp` | 6 | 迁 Rust 行为测试 |
| `tests/ipc/protocol_e2e_test.cpp` | 3 | 迁 Rust 行为测试 |
| `tests/ipc/protocol_fuzz_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/ipc/protocol_test.cpp` | 27 | 迁 Rust 行为测试 |
| `tests/ipc/stream_seq_test.cpp` | 4 | 迁 Rust 行为测试 |
| `tests/ipc/tcp_channel_test.cpp` | 0 | 迁 Rust 行为测试 |
| `tests/ipc/tls_channel_test.cpp` | 6 | 迁 Rust 行为测试 |
| `tests/ipc/uds_channel_test.cpp` | 0 | 迁 Rust 行为测试 |
| `tests/main.cpp` | 0 | 迁 Rust 行为测试 |
| `tests/multiaccount/multi_account_test.cpp` | 3 | 迁 Rust 行为测试 |
| `tests/option/option_analytics_test.cpp` | 9 | 随 C++ 删除 |
| `tests/process/config_publish_test.py` | 0 | 迁 Rust 进程测试 |
| `tests/process/gateway_shutdown_test.py` | 0 | 迁 Rust 进程测试 |
| `tests/serve/account_router_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/serve/catalog_http_test.cpp` | 1 | 迁 Rust 行为测试 |
| `tests/serve/multi_account_http_test.cpp` | 11 | 迁 Rust 行为测试 |
| `tests/serve/option_http_test.cpp` | 1 | 迁 Rust 行为测试 |
| `tests/serve/p0_http_test.cpp` | 3 | 迁 Rust 行为测试 |
| `tests/serve/readiness_test.cpp` | 1 | 迁 Rust 行为测试 |
| `tests/serve/threading_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/serve/tick_cache_http_test.cpp` | 1 | 迁 Rust 行为测试 |
| `tests/serve/ws_entity_filter_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/serve/ws_fuzz_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/serve/ws_outbound_queue_test.cpp` | 6 | 迁 Rust 行为测试 |
| `tests/serve/ws_protocol_test.cpp` | 12 | 迁 Rust 行为测试 |
| `tests/serve/ws_stream_test.cpp` | 9 | 迁 Rust 行为测试 |
| `tests/trading/algo_tasks_test.cpp` | 4 | 迁 Rust 行为测试 |
| `tests/trading/order_tasks_test.cpp` | 5 | 迁 Rust 行为测试 |
| `tests/trading/risk_manager_test.cpp` | 6 | 迁 Rust 行为测试 |
| `tests/trading/tqapi_gateway_fault_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/trading/trading_calendar_test.cpp` | 7 | 迁 Rust 行为测试 |
| `tests/trading/trading_operations_test.cpp` | 3 | 迁 Rust 行为测试 |
| `tests/trading/trading_status_test.cpp` | 2 | 迁 Rust 行为测试 |
| `tests/util/audit_test.cpp` | 2 | 随 C++ 删除 |
| `tests/util/http_download_test.cpp` | 3 | 随 C++ 删除 |
| `tests/util/json_value_test.cpp` | 6 | 随 C++ 删除 |
| `tests/util/log_test.cpp` | 6 | 随 C++ 删除 |
| `tests/util/machine_id_test.cpp` | 1 | 随 C++ 删除 |
| `tests/util/metrics_test.cpp` | 1 | 随 C++ 删除 |
| `tests/util/serde_test.cpp` | 13 | 随 C++ 删除 |
| `tests/util/spawn_logged_test.cpp` | 2 | 随 C++ 删除 |

汇总：
- 总文件数：82
- 总 TEST 数：414
