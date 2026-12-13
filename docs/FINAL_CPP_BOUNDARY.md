# Final C++ boundary

The only C++ target is `tqsdk_ctp_bridge`:

```text
ctp/include/tqsdk/ctp_bridge.h
ctp/src/ctp_bridge.cpp
ctp/tests/ctp_bridge_abi_test.cpp
ctp/third_party/ctp/
```

It implements raw CTP MD/TD SPI and exposes a JSON event C ABI to Rust.
There is no node/archive/backtest/IPC/generic gateway C++ left.

Historical C++ documentation is under `docs/legacy/`; historical code is on
the `legacy-cpp` branch.
