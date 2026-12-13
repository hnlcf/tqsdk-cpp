# 期权 ATM 与 Greeks

## 1. 模型

实现欧式 Black-Scholes 和 Cox-Ross-Rubinstein 二叉树：

- 欧式期权使用 Black-Scholes；
- 美式期权使用二叉树，在每个节点比较继续持有和立即行权；
- 美式 Greeks 使用有限差分重估，步数可配置但有上限。

```cpp
// 欧式
auto european = black_scholes(spec);
// 美式/统一入口
auto american = binomial_option(spec, OptionExerciseStyle::American, 200);
auto either   = price_option(spec, OptionExerciseStyle::American);
```

欧式示例：

```cpp
OptionSpec spec;
spec.spot = 3000;
spec.strike = 3000;
spec.time_to_expiry = 30.0 / 365.0;
spec.risk_free_rate = 0.02;
spec.volatility = 0.2;
spec.right = OptionRight::CALL;

auto valuation = black_scholes(spec);
```

返回：

- 理论价、内在价值、时间价值；
- Delta / Gamma / Vega / Theta / Rho；
- Vega 是波动率变化 1.0 的价格变化，乘 0.01 即一个波动率点；
- Theta 是每年衰减，按交易日换算时可再除以 365。

## 2. 隐含波动率与 ATM

```cpp
implied_volatility(market_price, spec);
atm_strike(spot, strikes);
compute_option_chain(spot, strikes, T, r, q, vol,
                     market_prices, underlying, /*atm_window=*/5);
```

- IV 使用有界二分，价格越界返回空；美式 IV 使用二叉树重估；
- `compute_option_surface()` 对多到期日/多执行价返回理论价和逆向 IV；
- ATM 选择离现货绝对距离最近的执行价；
- chain 只返回 ATM 附近窗口，按 strike 排序，每个执行价同时给出 CALL/PUT。

## 3. REST

```text
GET /option/analytics/{underlying}?spot=3000&rate=0.02&dividend=0&vol=0.2&window=5
GET /option/surface/{underlying}?spot=3000&rate=0.02&vol=0.2&model=american&steps=120
```

字段：

- `atm_strike`、`spot`、`time_to_expiry`；
- `rows[].instrument_id/right/strike/price/intrinsic/time_value`；
- `rows[].market_price`、`rows[].implied_volatility`；
- `rows[].greeks`。

`spot` 缺省时尝试读取标的 quote；`expire_datetime` 来自合约目录。

## 4. Web

期权页现在：

- 平值行权价和高亮行由后端 `atm_strike` 驱动，不再硬编码 3000；
- 平值隐波显示 ATM 行；
- 选中合约后显示 Delta/Gamma/Vega/Theta/Rho/IV；
- 理论值窗口默认 ATM ±6 档。

## 5. 假设与边界

- Black-Scholes 是欧式连续无套利模型；二叉树是 CRR 近似，步数会影响价格；
- 不建模期货保证金/期权保证金和行权交割；
- 无风险利率、股息率、波动率参数由调用方提供，默认值不是市场推荐；
- 期权实际交易价格可能偏离理论价；Greeks 用于风险观察，不构成投资建议；
- 当前只覆盖定价/波动率曲面，CTP 期权行权、询价和组合保证金尚未打通。
