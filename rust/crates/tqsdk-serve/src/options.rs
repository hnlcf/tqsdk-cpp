use std::f64::consts::PI;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Right {
    Call,
    Put,
}

impl Right {
    pub fn parse(value: &str) -> Option<Self> {
        match value.trim().to_ascii_uppercase().as_str() {
            "CALL" | "C" | "认购" => Some(Self::Call),
            "PUT" | "P" | "认沽" => Some(Self::Put),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Call => "CALL",
            Self::Put => "PUT",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OptionModel {
    European,
    American,
}

impl OptionModel {
    pub fn parse(value: &str) -> Option<Self> {
        match value.trim().to_ascii_lowercase().as_str() {
            "" | "european" | "bs" | "black_scholes" => Some(Self::European),
            "american" | "crr" | "binomial" => Some(Self::American),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::European => "european",
            Self::American => "american",
        }
    }
}

#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct Greeks {
    pub delta: f64,
    pub gamma: f64,
    pub vega: f64,
    pub theta: f64,
    pub rho: f64,
}

impl Greeks {
    pub fn is_finite(self) -> bool {
        self.delta.is_finite()
            && self.gamma.is_finite()
            && self.vega.is_finite()
            && self.theta.is_finite()
            && self.rho.is_finite()
    }
}

pub fn intrinsic(right: Right, spot: f64, strike: f64) -> f64 {
    match right {
        Right::Call => (spot - strike).max(0.0),
        Right::Put => (strike - spot).max(0.0),
    }
}

fn norm_pdf(x: f64) -> f64 {
    (-0.5 * x * x).exp() / (2.0 * PI).sqrt()
}

fn erf(x: f64) -> f64 {
    // Abramowitz & Stegun 7.1.26, |error| < 1.5e-7.
    let sign = if x < 0.0 { -1.0 } else { 1.0 };
    let x = x.abs();
    let t = 1.0 / (1.0 + 0.327_591_1 * x);
    let poly = t
        * (0.254_829_592
            + t * (-0.284_496_736
                + t * (1.421_413_741 + t * (-1.453_152_027 + t * 1.061_405_429))));
    let y = 1.0 - poly * (-x * x).exp();
    sign * y
}

fn norm_cdf(x: f64) -> f64 {
    0.5 * (1.0 + erf(x / std::f64::consts::SQRT_2))
}

fn valid_inputs(spot: f64, strike: f64, rate: f64, dividend: f64, vol: f64, time: f64) -> bool {
    spot.is_finite()
        && strike.is_finite()
        && rate.is_finite()
        && dividend.is_finite()
        && vol.is_finite()
        && time.is_finite()
        && spot > 0.0
        && strike > 0.0
        && time > 0.0
}

pub fn black_scholes_price(
    right: Right,
    spot: f64,
    strike: f64,
    rate: f64,
    dividend: f64,
    vol: f64,
    time: f64,
) -> f64 {
    if !valid_inputs(spot, strike, rate, dividend, vol, time) || vol <= 1e-8 {
        return intrinsic(right, spot, strike);
    }
    let sqrt_t = time.sqrt();
    let d1 = ((spot / strike).ln() + (rate - dividend + 0.5 * vol * vol) * time) / (vol * sqrt_t);
    let d2 = d1 - vol * sqrt_t;
    let disc_q = (-dividend * time).exp();
    let disc_r = (-rate * time).exp();
    match right {
        Right::Call => spot * disc_q * norm_cdf(d1) - strike * disc_r * norm_cdf(d2),
        Right::Put => strike * disc_r * norm_cdf(-d2) - spot * disc_q * norm_cdf(-d1),
    }
}

pub fn black_scholes_greeks(
    right: Right,
    spot: f64,
    strike: f64,
    rate: f64,
    dividend: f64,
    vol: f64,
    time: f64,
) -> Greeks {
    if !valid_inputs(spot, strike, rate, dividend, vol, time) {
        let delta = if time <= 0.0 || vol <= 1e-8 {
            match right {
                Right::Call if spot > strike => 1.0,
                Right::Put if spot < strike => -1.0,
                _ => 0.0,
            }
        } else {
            0.0
        };
        return Greeks {
            delta,
            ..Greeks::default()
        };
    }
    if vol <= 1e-8 {
        let (price_delta, _) = match right {
            Right::Call => {
                if spot > strike {
                    (1.0, 0.0)
                } else {
                    (0.0, 0.0)
                }
            }
            Right::Put => {
                if spot < strike {
                    (-1.0, 0.0)
                } else {
                    (0.0, 0.0)
                }
            }
        };
        return Greeks {
            delta: price_delta,
            ..Greeks::default()
        };
    }
    let sqrt_t = time.sqrt();
    let d1 = ((spot / strike).ln() + (rate - dividend + 0.5 * vol * vol) * time) / (vol * sqrt_t);
    let d2 = d1 - vol * sqrt_t;
    let disc_q = (-dividend * time).exp();
    let disc_r = (-rate * time).exp();
    let pdf = norm_pdf(d1);
    let gamma = disc_q * pdf / (spot * vol * sqrt_t);
    let vega = spot * disc_q * pdf * sqrt_t;
    let (delta, theta, rho) = match right {
        Right::Call => (
            disc_q * norm_cdf(d1),
            -(spot * disc_q * pdf * vol) / (2.0 * sqrt_t) - rate * strike * disc_r * norm_cdf(d2)
                + dividend * spot * disc_q * norm_cdf(d1),
            strike * time * disc_r * norm_cdf(d2),
        ),
        Right::Put => (
            disc_q * (norm_cdf(d1) - 1.0),
            -(spot * disc_q * pdf * vol) / (2.0 * sqrt_t) + rate * strike * disc_r * norm_cdf(-d2)
                - dividend * spot * disc_q * norm_cdf(-d1),
            -strike * time * disc_r * norm_cdf(-d2),
        ),
    };
    Greeks {
        delta,
        gamma,
        vega,
        theta,
        rho,
    }
}

#[allow(clippy::too_many_arguments)]
pub fn crr_price(
    right: Right,
    american: bool,
    spot: f64,
    strike: f64,
    rate: f64,
    dividend: f64,
    vol: f64,
    time: f64,
    steps: usize,
) -> f64 {
    if !valid_inputs(spot, strike, rate, dividend, vol, time) || vol <= 1e-8 {
        return intrinsic(right, spot, strike);
    }
    let n = steps.clamp(1, 2000);
    let dt = time / n as f64;
    let sigma = vol.max(1e-6);
    let step_log = sigma * dt.sqrt();
    let up = step_log.exp();
    let down = 1.0 / up;
    let growth = ((rate - dividend) * dt).exp();
    let mut p = (growth - down) / (up - down);
    if !p.is_finite() {
        p = 0.5;
    }
    p = p.clamp(1e-9, 1.0 - 1e-9);
    let discount = (-rate * dt).exp();
    let log_spot = spot.ln();
    let mut values = vec![0.0_f64; n + 1];
    for (j, value) in values.iter_mut().enumerate() {
        let log_s = log_spot + (2.0 * j as f64 - n as f64) * step_log;
        let s = if log_s > 700.0 { f64::MAX } else { log_s.exp() };
        *value = intrinsic(right, s, strike);
    }
    for i in (0..n).rev() {
        for j in 0..=i {
            let mut value = discount * (p * values[j + 1] + (1.0 - p) * values[j]);
            if american {
                let log_s = log_spot + (2.0 * j as f64 - i as f64) * step_log;
                let s = if log_s > 700.0 { f64::MAX } else { log_s.exp() };
                value = value.max(intrinsic(right, s, strike));
            }
            values[j] = value;
        }
    }
    values[0]
}

#[allow(clippy::too_many_arguments)]
pub fn price(
    model: OptionModel,
    right: Right,
    spot: f64,
    strike: f64,
    rate: f64,
    dividend: f64,
    vol: f64,
    time: f64,
    steps: usize,
) -> f64 {
    match model {
        OptionModel::European => {
            black_scholes_price(right, spot, strike, rate, dividend, vol, time)
        }
        OptionModel::American => {
            crr_price(right, true, spot, strike, rate, dividend, vol, time, steps)
        }
    }
}

#[allow(clippy::too_many_arguments)]
pub fn greeks(
    model: OptionModel,
    right: Right,
    spot: f64,
    strike: f64,
    rate: f64,
    dividend: f64,
    vol: f64,
    time: f64,
    steps: usize,
) -> Greeks {
    if !valid_inputs(spot, strike, rate, dividend, vol, time) {
        return Greeks {
            delta: match right {
                Right::Call if spot > strike => 1.0,
                Right::Put if spot < strike => -1.0,
                _ => 0.0,
            },
            ..Greeks::default()
        };
    }
    match model {
        OptionModel::European => {
            black_scholes_greeks(right, spot, strike, rate, dividend, vol, time)
        }
        OptionModel::American => {
            let base = crr_price(right, true, spot, strike, rate, dividend, vol, time, steps);
            let hs = 0.01_f64.max(1e-4);
            let up = crr_price(
                right,
                true,
                spot * (1.0 + hs),
                strike,
                rate,
                dividend,
                vol,
                time,
                steps,
            );
            let down = crr_price(
                right,
                true,
                spot * (1.0 - hs),
                strike,
                rate,
                dividend,
                vol,
                time,
                steps,
            );
            let ds = spot * hs;
            let delta = (up - down) / (2.0 * ds);
            let gamma = (up - 2.0 * base + down) / (ds * ds);
            let hv = 0.01;
            let vega = (crr_price(
                right,
                true,
                spot,
                strike,
                rate,
                dividend,
                vol + hv,
                time,
                steps,
            ) - crr_price(
                right,
                true,
                spot,
                strike,
                rate,
                dividend,
                (vol - hv).max(1e-6),
                time,
                steps,
            )) / (2.0 * hv);
            let dt = (time * 0.01).clamp(1e-5, 1.0 / 365.0);
            let theta = if time > dt {
                (crr_price(
                    right,
                    true,
                    spot,
                    strike,
                    rate,
                    dividend,
                    vol,
                    time - dt,
                    steps,
                ) - base)
                    / dt
            } else {
                0.0
            };
            let hr = 0.0001;
            let rho = (crr_price(
                right,
                true,
                spot,
                strike,
                rate + hr,
                dividend,
                vol,
                time,
                steps,
            ) - crr_price(
                right,
                true,
                spot,
                strike,
                rate - hr,
                dividend,
                vol,
                time,
                steps,
            )) / (2.0 * hr);
            let result = Greeks {
                delta,
                gamma,
                vega,
                theta,
                rho,
            };
            if result.is_finite() {
                result
            } else {
                Greeks::default()
            }
        }
    }
}

#[allow(clippy::too_many_arguments)]
pub fn implied_volatility(
    model: OptionModel,
    right: Right,
    spot: f64,
    strike: f64,
    rate: f64,
    dividend: f64,
    time: f64,
    market_price: f64,
    steps: usize,
) -> Option<f64> {
    if !valid_inputs(spot, strike, rate, dividend, 0.2, time)
        || !market_price.is_finite()
        || market_price <= 0.0
    {
        return None;
    }
    let intrinsic_value = intrinsic(right, spot, strike);
    if market_price + 1e-9 < intrinsic_value {
        return None;
    }
    if market_price <= intrinsic_value + 1e-8 {
        // No time value: IV is not identifiable; report a very small value
        // only for near-at-the-money contracts.
        return None;
    }
    let eval_price = |sigma: f64| match model {
        OptionModel::European => {
            black_scholes_price(right, spot, strike, rate, dividend, sigma, time)
        }
        OptionModel::American => crr_price(
            right,
            true,
            spot,
            strike,
            rate,
            dividend,
            sigma,
            time,
            steps.clamp(10, 120),
        ),
    };
    let low_sigma = 1e-4;
    let high_sigma = 5.0;
    let low_price = eval_price(low_sigma);
    let high_price = eval_price(high_sigma);
    if market_price < low_price - 1e-7 || market_price > high_price + 1e-7 {
        return None;
    }
    let mut lo = low_sigma;
    let mut hi = high_sigma;
    for _ in 0..80 {
        let mid = 0.5 * (lo + hi);
        let value = eval_price(mid);
        if (value - market_price).abs() <= 1e-6 * market_price.max(1.0) {
            return Some(mid);
        }
        if value < market_price {
            lo = mid;
        } else {
            hi = mid;
        }
    }
    Some(0.5 * (lo + hi))
}

pub fn time_to_expiry(expire_datetime: f64, now_secs: f64) -> f64 {
    if !expire_datetime.is_finite() || expire_datetime <= now_secs {
        return 0.0;
    }
    (expire_datetime - now_secs) / 86_400.0 / 365.0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn black_scholes_known_atm_values_and_put_call_parity() {
        let call = black_scholes_price(Right::Call, 100.0, 100.0, 0.05, 0.0, 0.2, 1.0);
        let put = black_scholes_price(Right::Put, 100.0, 100.0, 0.05, 0.0, 0.2, 1.0);
        assert!((call - 10.4506).abs() < 0.01, "call={call}");
        assert!((put - 5.5735).abs() < 0.01, "put={put}");
        let parity = call - put - (100.0 - 100.0 * (-0.05_f64).exp());
        assert!(parity.abs() < 1e-6, "parity={parity}");

        let greeks = black_scholes_greeks(Right::Call, 100.0, 100.0, 0.05, 0.0, 0.2, 1.0);
        assert!((greeks.delta - 0.6368).abs() < 0.01, "{greeks:?}");
        assert!(greeks.gamma > 0.0);
        assert!(greeks.vega > 0.0);
        assert!(greeks.theta < 0.0);
        assert!(greeks.rho > 0.0);
    }

    #[test]
    fn american_put_has_early_exercise_premium() {
        let european = black_scholes_price(Right::Put, 100.0, 100.0, 0.08, 0.0, 0.2, 1.0);
        let american = crr_price(Right::Put, true, 100.0, 100.0, 0.08, 0.0, 0.2, 1.0, 200);
        assert!(american >= european - 1e-6, "am={american} eu={european}");
        let deep_itm = crr_price(Right::Put, true, 50.0, 100.0, 0.05, 0.0, 0.2, 1.0, 100);
        assert!((deep_itm - 50.0).abs() < 0.01, "deep={deep_itm}");
    }

    #[test]
    fn implied_volatility_roundtrips_models() {
        for model in [OptionModel::European, OptionModel::American] {
            let target = 0.25;
            let price_value = price(
                model,
                Right::Call,
                3800.0,
                3800.0,
                0.02,
                0.0,
                target,
                0.1,
                80,
            );
            let solved = implied_volatility(
                model,
                Right::Call,
                3800.0,
                3800.0,
                0.02,
                0.0,
                0.1,
                price_value,
                80,
            )
            .expect("iv");
            assert!((solved - target).abs() < 0.01, "{model:?} solved={solved}");
        }
    }

    #[test]
    fn greeks_finite_difference_matches_black_scholes() {
        let bs = black_scholes_greeks(Right::Put, 3800.0, 3700.0, 0.02, 0.0, 0.2, 0.1);
        let h = 1.0;
        let up = black_scholes_price(Right::Put, 3800.0 + h, 3700.0, 0.02, 0.0, 0.2, 0.1);
        let down = black_scholes_price(Right::Put, 3800.0 - h, 3700.0, 0.02, 0.0, 0.2, 0.1);
        let delta = (up - down) / (2.0 * h);
        assert!(
            (bs.delta - delta).abs() < 0.01,
            "bs={} fd={delta}",
            bs.delta
        );
        let greeks = greeks(
            OptionModel::European,
            Right::Put,
            3800.0,
            3700.0,
            0.02,
            0.0,
            0.2,
            0.1,
            40,
        );
        assert!(greeks.is_finite());
    }

    #[test]
    fn expired_options_are_intrinsic_without_greeks() {
        let value = price(
            OptionModel::American,
            Right::Call,
            100.0,
            90.0,
            0.02,
            0.0,
            0.2,
            0.0,
            40,
        );
        assert_eq!(value, 10.0);
        assert_eq!(time_to_expiry(100.0, 200.0), 0.0);
    }
}
