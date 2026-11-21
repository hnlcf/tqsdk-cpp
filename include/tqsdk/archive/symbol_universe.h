#pragma once

#include "tqsdk/base/pch.h"

namespace tqsdk::archive {

struct ArchiveContract {
    std::string symbol;
    std::string kind; ///< FUTURE / FUTURE_CONT / FUTURE_INDEX
    std::string exchange;
    std::string product;
};

/// 从 symbol.json 构造归档合约池：
///   - FUTURE：只保留 expired=false；
///   - FUTURE_CONT / FUTURE_INDEX：全部保留；
///   - 忽略组合、期权、指数等其他 class。
///
/// 结果按 symbol 排序并按 symbol 去重。
std::expected<std::vector<ArchiveContract>, std::string>
load_symbol_universe(const std::filesystem::path& symbols_file);

} // namespace tqsdk::archive
