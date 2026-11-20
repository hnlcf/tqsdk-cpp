#pragma once

#include "tqsdk/base/pch.h"

namespace tqsdk {

enum class OptionRight {
    CALL,
    PUT
};

enum class OptionExerciseStyle {
    European,
    American,
};

struct OptionGreeks {
    double delta = 0.0;
    double gamma = 0.0;
    /// 波动率变化 1.0（100%）的期权价格变化；乘 0.01 即 1 个波动率点。
    double vega = 0.0;
    /// 每年时间衰减。
    double theta = 0.0;
    double rho   = 0.0;
};

struct OptionValuation {
    double       price      = 0.0;
    double       intrinsic  = 0.0;
    double       time_value = 0.0;
    OptionGreeks greeks;
};

struct OptionSpec {
    double      spot           = 0.0;
    double      strike         = 0.0;
    double      time_to_expiry = 1.0; ///< 年
    double      risk_free_rate = 0.0;
    double      dividend_yield = 0.0;
    double      volatility     = 0.2;
    OptionRight right          = OptionRight::CALL;
};

/// Black-Scholes 欧式期权定价与 Greeks。
OptionValuation black_scholes(const OptionSpec& spec);

/// Cox-Ross-Rubinstein 二叉树；欧式/美式都用同一棵树，steps 会被限制在
/// [10, 1000] 以避免调用方传入异常步数。美式期权会在每个节点比较立即行权。
OptionValuation binomial_option(const OptionSpec&   spec,
                                OptionExerciseStyle style = OptionExerciseStyle::American,
                                int                 steps = 200);

/// 根据期权的行权方式选择模型；欧式使用 Black-Scholes，美式使用二叉树。
OptionValuation price_option(const OptionSpec&      spec,
                             OptionExerciseStyle    style = OptionExerciseStyle::European,
                             int                    steps = 200);

/// 根据市场价格反解隐含波动率；无解返回空。默认沿用欧式 Black-Scholes。
std::optional<double> implied_volatility(double     market_price,
                                         OptionSpec spec,
                                         double     tolerance      = 1e-8,
                                         int        max_iterations = 100);

/// 美式/欧式统一隐含波动率入口。
std::optional<double> implied_volatility(double                market_price,
                                         OptionSpec            spec,
                                         OptionExerciseStyle   style,
                                         double                tolerance      = 1e-8,
                                         int                   max_iterations = 100,
                                         int                   steps          = 200);

/// 在 strike 列表中选择离现货最近的执行价；空列表返回空。
std::optional<double> atm_strike(double spot, const std::vector<double>& strikes);

struct OptionAnalyticsRow {
    std::string           instrument_id;
    OptionRight           right            = OptionRight::CALL;
    double                strike           = 0.0;
    double                time_to_expiry   = 0.0;
    double                market_price     = 0.0;
    bool                  has_market_price = false;
    OptionValuation       valuation;
    std::optional<double> implied_volatility;
};

/// 一条期权报价输入；route 从合约目录/quote 构造。
struct OptionSurfaceInput {
    std::string instrument_id;
    OptionRight right          = OptionRight::CALL;
    double      strike         = 0.0;
    double      time_to_expiry = 0.0;
    /// NaN/非正表示没有市场价，仍然计算理论价。
    double      market_price   = std::numeric_limits<double>::quiet_NaN();
};

struct OptionSurfacePoint {
    OptionSurfaceInput input;
    OptionValuation    valuation;
    std::optional<double> implied_volatility;
};

/// 对多到期日/多执行价计算期权曲面。输入可来自目录中的真实合约，
/// 返回顺序与输入一致；没有市场价的点仍返回理论价。
std::vector<OptionSurfacePoint>
compute_option_surface(double                                         spot,
                       double                                         risk_free_rate,
                       double                                         dividend_yield,
                       double                                         fallback_volatility,
                       const std::vector<OptionSurfaceInput>&         inputs,
                       OptionExerciseStyle                            style = OptionExerciseStyle::European,
                       int                                            steps = 200);

/// 对一组行权价计算 ATM 附近的看涨/看跌期权估值。
///
/// `market_prices` 以 instrument_id 为键；缺失时仍返回理论价，但
/// `has_market_price=false` 且不计算 IV。
std::vector<OptionAnalyticsRow>
compute_option_chain(double                                         spot,
                     const std::vector<double>&                     strikes,
                     double                                         time_to_expiry,
                     double                                         risk_free_rate,
                     double                                         dividend_yield,
                     double                                         volatility,
                     const std::unordered_map<std::string, double>& market_prices = {},
                     std::string_view                               underlying    = {},
                     int                                            atm_window    = 5,
                     OptionExerciseStyle                            style = OptionExerciseStyle::European,
                     int                                            steps = 200);

} // namespace tqsdk
