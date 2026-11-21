#include "tqsdk/archive/symbol_universe.h"

#include <fstream>

namespace tqsdk::archive {

namespace {

std::string strip_contract_digits(std::string code) {
    while (!code.empty() && std::isdigit(static_cast<unsigned char>(code.back())) != 0) {
        code.pop_back();
    }
    return code;
}

std::string product_from_symbol(const std::string& symbol, const std::string& ins_id) {
    std::string base = symbol;
    if (const auto at = base.find('@'); at != std::string::npos) {
        base = base.substr(at + 1);
    }
    if (const auto dot = base.rfind('.'); dot != std::string::npos) {
        base = base.substr(dot + 1);
    }
    auto product = strip_contract_digits(std::move(base));
    if (!product.empty()) {
        return product;
    }
    return strip_contract_digits(ins_id);
}

std::string exchange_from_symbol(const std::string& symbol, const std::string& exchange_id) {
    if (!exchange_id.empty()) {
        return exchange_id;
    }
    if (const auto at = symbol.find('@'); at != std::string::npos) {
        const auto rest = symbol.substr(at + 1);
        if (const auto dot = rest.find('.'); dot != std::string::npos) {
            return rest.substr(0, dot);
        }
        return {};
    }
    if (const auto dot = symbol.find('.'); dot != std::string::npos) {
        return symbol.substr(0, dot);
    }
    return {};
}

} // namespace

std::expected<std::vector<ArchiveContract>, std::string>
load_symbol_universe(const std::filesystem::path& symbols_file) {
    std::ifstream in(symbols_file);
    if (!in.is_open()) {
        return std::unexpected("cannot open symbol file: " + symbols_file.string());
    }

    nlohmann::json root;
    try {
        in >> root;
    } catch (const std::exception& e) {
        return std::unexpected("parse symbol file failed: " + std::string(e.what()));
    }
    if (!root.is_object()) {
        return std::unexpected("symbol file root must be an object");
    }

    std::map<std::string, ArchiveContract> unique;
    for (auto it = root.begin(); it != root.end(); ++it) {
        if (!it.value().is_object()) {
            continue;
        }
        const auto& instrument = it.value();
        const auto  kind       = instrument.value("class", "");
        if (kind != "FUTURE" && kind != "FUTURE_CONT" && kind != "FUTURE_INDEX") {
            continue;
        }
        if (kind == "FUTURE" && instrument.value("expired", true)) {
            continue;
        }
        ArchiveContract contract;
        contract.symbol   = instrument.value("instrument_id", it.key());
        contract.kind     = kind;
        contract.exchange = exchange_from_symbol(
            contract.symbol, instrument.value("exchange_id", ""));
        contract.product =
            product_from_symbol(contract.symbol, instrument.value("ins_id", ""));
        if (contract.symbol.empty()) {
            continue;
        }
        unique[contract.symbol] = std::move(contract);
    }

    std::vector<ArchiveContract> out;
    out.reserve(unique.size());
    for (auto& [_, contract] : unique) {
        out.push_back(std::move(contract));
    }
    std::sort(out.begin(), out.end(), [](const ArchiveContract& a, const ArchiveContract& b) {
        return a.symbol < b.symbol;
    });
    return out;
}

} // namespace tqsdk::archive
