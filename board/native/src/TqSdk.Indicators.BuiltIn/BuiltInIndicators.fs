namespace TqSdk.Indicators.BuiltIn

open System
open System.Collections.Generic
open System.Threading
open TqSdk.Indicator.Contracts
open TqSdk.Indicators

module private Helpers =
    let param (parameters: IReadOnlyDictionary<string, double>) key fallback =
        if parameters.ContainsKey key then parameters.[key] else fallback

    let intParam parameters key fallback =
        int (Math.Round(param parameters key (float fallback)))

    let clampPeriod value =
        max 1 (min 500 value)

    let closes (bars: IReadOnlyList<IndicatorBar>) =
        Array.init bars.Count (fun index -> bars.[index].Close)

    let highs (bars: IReadOnlyList<IndicatorBar>) =
        Array.init bars.Count (fun index -> bars.[index].High)

    let lows (bars: IReadOnlyList<IndicatorBar>) =
        Array.init bars.Count (fun index -> bars.[index].Low)

type EmaPlugin() =
    let descriptor =
        IndicatorDescriptor(
            "builtin.ema",
            "EMA 双均线",
            "1.0.0",
            IndicatorApi.Version,
            [|
                IndicatorParameterDescriptor("fast", "EMA 快线", IndicatorParameterKind.Int, 20, 1, 500, 1)
                IndicatorParameterDescriptor("slow", "EMA 慢线", IndicatorParameterKind.Int, 60, 1, 500, 1)
            |],
            [|
                IndicatorOutputDescriptor("ema-fast", "EMA快", "main", IndicatorPlotKind.Line, "#f0b90b", "#a76100")
                IndicatorOutputDescriptor("ema-slow", "EMA慢", "main", IndicatorPlotKind.Line, "#53b7ff", "#2563eb")
            |])

    interface IIndicatorPlugin with
        member _.Descriptor = descriptor
        member _.Compute(bars, parameters, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            let fast = Helpers.intParam parameters "fast" 20 |> Helpers.clampPeriod
            let slow = Helpers.intParam parameters "slow" 60 |> Helpers.clampPeriod
            let (fast, slow) = if fast <= slow then (fast, slow) else (slow, fast)
            let values = Helpers.closes bars
            [| Ema.calculate fast values; Ema.calculate slow values |]

type BollPlugin() =
    let descriptor =
        IndicatorDescriptor(
            "builtin.boll",
            "BOLL 布林带",
            "1.0.0",
            IndicatorApi.Version,
            [|
                IndicatorParameterDescriptor("period", "周期", IndicatorParameterKind.Int, 20, 1, 500, 1)
                IndicatorParameterDescriptor("multiplier", "倍数", IndicatorParameterKind.Float, 2.0, 0.1, 10.0, 0.1)
            |],
            [|
                IndicatorOutputDescriptor("boll-upper", "BOLL上", "main", IndicatorPlotKind.Line, "#7f909f", "#64748b")
                IndicatorOutputDescriptor("boll-middle", "BOLL中", "main", IndicatorPlotKind.Line, "#7f909f", "#64748b")
                IndicatorOutputDescriptor("boll-lower", "BOLL下", "main", IndicatorPlotKind.Line, "#7f909f", "#64748b")
            |])

    interface IIndicatorPlugin with
        member _.Descriptor = descriptor
        member _.Compute(bars, parameters, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            let period = Helpers.intParam parameters "period" 20 |> Helpers.clampPeriod
            let multiplier = Math.Clamp(Helpers.param parameters "multiplier" 2.0, 0.1, 10.0)
            let bands = Bollinger.calculate period multiplier (Helpers.closes bars)
            [| bands.Upper; bands.Middle; bands.Lower |]

type RsiPlugin() =
    let descriptor =
        IndicatorDescriptor(
            "builtin.rsi",
            "RSI",
            "1.0.0",
            IndicatorApi.Version,
            [| IndicatorParameterDescriptor("period", "周期", IndicatorParameterKind.Int, 14, 1, 500, 1) |],
            [| IndicatorOutputDescriptor("rsi", "RSI", "rsi", IndicatorPlotKind.Line, "#a78bfa", "#7c3aed") |])

    interface IIndicatorPlugin with
        member _.Descriptor = descriptor
        member _.Compute(bars, parameters, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            let period = Helpers.intParam parameters "period" 14 |> Helpers.clampPeriod
            [| Rsi.calculate period (Helpers.closes bars) |]

type MacdPlugin() =
    let descriptor =
        IndicatorDescriptor(
            "builtin.macd",
            "MACD",
            "1.0.0",
            IndicatorApi.Version,
            [|
                IndicatorParameterDescriptor("fast", "快线", IndicatorParameterKind.Int, 12, 1, 500, 1)
                IndicatorParameterDescriptor("slow", "慢线", IndicatorParameterKind.Int, 26, 1, 500, 1)
                IndicatorParameterDescriptor("signal", "信号", IndicatorParameterKind.Int, 9, 1, 500, 1)
            |],
            [|
                IndicatorOutputDescriptor("macd-hist", "MACD柱", "macd", IndicatorPlotKind.Histogram, "#7f909f", "#64748b")
                IndicatorOutputDescriptor("macd-dif", "DIF", "macd", IndicatorPlotKind.Line, "#f0b90b", "#a76100")
                IndicatorOutputDescriptor("macd-dea", "DEA", "macd", IndicatorPlotKind.Line, "#53b7ff", "#2563eb")
            |])

    interface IIndicatorPlugin with
        member _.Descriptor = descriptor
        member _.Compute(bars, parameters, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            let fast = Helpers.intParam parameters "fast" 12 |> Helpers.clampPeriod
            let slow = Helpers.intParam parameters "slow" 26 |> Helpers.clampPeriod
            let signal = Helpers.intParam parameters "signal" 9 |> Helpers.clampPeriod
            let (fast, slow) = if fast < slow then (fast, slow) else (slow, fast + 1)
            let macd = Macd.calculate fast slow signal (Helpers.closes bars)
            [| macd.Histogram; macd.Dif; macd.Dea |]

type AtrPlugin() =
    let descriptor =
        IndicatorDescriptor(
            "builtin.atr",
            "ATR",
            "1.0.0",
            IndicatorApi.Version,
            [| IndicatorParameterDescriptor("period", "周期", IndicatorParameterKind.Int, 14, 1, 500, 1) |],
            [| IndicatorOutputDescriptor("atr", "ATR", "atr", IndicatorPlotKind.Line, "#a78bfa", "#7c3aed") |])

    interface IIndicatorPlugin with
        member _.Descriptor = descriptor
        member _.Compute(bars, parameters, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            let period = Helpers.intParam parameters "period" 14 |> Helpers.clampPeriod
            [| Atr.calculate period (Helpers.highs bars) (Helpers.lows bars) (Helpers.closes bars) |]

type DonchianPlugin() =
    let descriptor =
        IndicatorDescriptor(
            "builtin.donchian",
            "Donchian",
            "1.0.0",
            IndicatorApi.Version,
            [| IndicatorParameterDescriptor("period", "周期", IndicatorParameterKind.Int, 20, 1, 500, 1) |],
            [|
                IndicatorOutputDescriptor("donchian-upper", "上轨", "main", IndicatorPlotKind.Line, "#a78bfa", "#7c3aed")
                IndicatorOutputDescriptor("donchian-middle", "中轨", "main", IndicatorPlotKind.Line, "#7f909f", "#64748b")
                IndicatorOutputDescriptor("donchian-lower", "下轨", "main", IndicatorPlotKind.Line, "#a78bfa", "#7c3aed")
            |])

    interface IIndicatorPlugin with
        member _.Descriptor = descriptor
        member _.Compute(bars, parameters, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            let period = Helpers.intParam parameters "period" 20 |> Helpers.clampPeriod
            let channel = Donchian.calculate period (Helpers.highs bars) (Helpers.lows bars)
            [| channel.Upper; channel.Middle; channel.Lower |]
