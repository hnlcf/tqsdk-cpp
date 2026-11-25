namespace TqSdk.Indicators

open System

module private Series =
    let nanArray (length: int) = Array.create length nan

    let requirePositiveInt name (value: int) =
        if value <= 0 then invalidArg name "must be positive"

    let requirePositiveFloat name (value: float) =
        if value <= 0.0 then invalidArg name "must be positive"

    let requireSameLength name (left: 'T[]) (right: 'T[]) =
        if left.Length <> right.Length then
            invalidArg name "input arrays must have the same length"

    let isFinite (value: float) = not (Double.IsNaN value || Double.IsInfinity value)

module Sma =
    [<CompiledName("Calculate")>]
    let calculate (period: int) (values: float[]) : float[] =
        Series.requirePositiveInt "period" period
        let result = Series.nanArray values.Length
        if values.Length < period then result
        else
            let mutable sum = 0.0
            for index in 0 .. values.Length - 1 do
                sum <- sum + values[index]
                if index >= period then sum <- sum - values[index - period]
                if index >= period - 1 then result[index] <- sum / float period
            result

module Ema =
    [<CompiledName("Calculate")>]
    let calculate (period: int) (values: float[]) : float[] =
        Series.requirePositiveInt "period" period
        let result = Series.nanArray values.Length
        if values.Length < period then result
        else
            let alpha = 2.0 / (float period + 1.0)
            let mutable seed = 0.0
            for index in 0 .. period - 1 do seed <- seed + values[index]
            let mutable current = seed / float period
            result[period - 1] <- current
            for index in period .. values.Length - 1 do
                current <- values[index] * alpha + current * (1.0 - alpha)
                result[index] <- current
            result

module Bollinger =
    type Bands =
        { Middle: float[]
          Upper: float[]
          Lower: float[] }

    [<CompiledName("Calculate")>]
    let calculate (period: int) (multiplier: float) (values: float[]) : Bands =
        Series.requirePositiveInt "period" period
        Series.requirePositiveFloat "multiplier" multiplier
        let middle = Sma.calculate period values
        let upper = Series.nanArray values.Length
        let lower = Series.nanArray values.Length
        if values.Length >= period then
            for index in period - 1 .. values.Length - 1 do
                let mean = middle[index]
                let mutable variance = 0.0
                for offset in index - period + 1 .. index do
                    let delta = values[offset] - mean
                    variance <- variance + delta * delta
                let deviation = sqrt (variance / float period)
                upper[index] <- mean + multiplier * deviation
                lower[index] <- mean - multiplier * deviation
        { Middle = middle; Upper = upper; Lower = lower }

module Macd =
    type Result =
        { Dif: float[]
          Dea: float[]
          Histogram: float[] }

    [<CompiledName("Calculate")>]
    let calculate (fast: int) (slow: int) (signal: int) (values: float[]) : Result =
        Series.requirePositiveInt "fast" fast
        Series.requirePositiveInt "slow" slow
        Series.requirePositiveInt "signal" signal
        if fast >= slow then invalidArg "fast" "must be smaller than slow"
        let fastValues = Ema.calculate fast values
        let slowValues = Ema.calculate slow values
        let dif = Series.nanArray values.Length
        for index in 0 .. values.Length - 1 do
            if Series.isFinite fastValues[index] && Series.isFinite slowValues[index] then
                dif[index] <- fastValues[index] - slowValues[index]
        let dea = Series.nanArray values.Length
        let offset = slow - 1
        if offset >= 0 && offset < values.Length then
            let deaValues = Ema.calculate signal dif[offset..]
            for index in 0 .. deaValues.Length - 1 do
                dea[offset + index] <- deaValues[index]
        let histogram = Series.nanArray values.Length
        for index in 0 .. values.Length - 1 do
            if Series.isFinite dif[index] && Series.isFinite dea[index] then
                histogram[index] <- dif[index] - dea[index]
        { Dif = dif; Dea = dea; Histogram = histogram }

module Rsi =
    [<CompiledName("Calculate")>]
    let calculate (period: int) (values: float[]) : float[] =
        Series.requirePositiveInt "period" period
        let result = Series.nanArray values.Length
        if values.Length <= period then result
        else
            let mutable gain = 0.0
            let mutable loss = 0.0
            for index in 1 .. period do
                let change = values[index] - values[index - 1]
                if change >= 0.0 then gain <- gain + change else loss <- loss - change
            let mutable averageGain = gain / float period
            let mutable averageLoss = loss / float period
            let value () =
                if averageLoss <= 1e-12 then 100.0
                else 100.0 - 100.0 / (1.0 + averageGain / averageLoss)
            result[period] <- value ()
            for index in period + 1 .. values.Length - 1 do
                let change = values[index] - values[index - 1]
                let currentGain = if change > 0.0 then change else 0.0
                let currentLoss = if change < 0.0 then -change else 0.0
                averageGain <- (averageGain * float (period - 1) + currentGain) / float period
                averageLoss <- (averageLoss * float (period - 1) + currentLoss) / float period
                result[index] <- value ()
            result

module Atr =
    [<CompiledName("Calculate")>]
    let calculate (period: int) (high: float[]) (low: float[]) (close: float[]) : float[] =
        Series.requirePositiveInt "period" period
        Series.requireSameLength "high/low" high low
        Series.requireSameLength "high/close" high close
        let result = Series.nanArray close.Length
        if close.Length <= period then result
        else
            let trueRange = Series.nanArray close.Length
            trueRange[0] <- high[0] - low[0]
            for index in 1 .. close.Length - 1 do
                let previousClose = close[index - 1]
                trueRange[index] <-
                    max
                        (high[index] - low[index])
                        (max (abs (high[index] - previousClose)) (abs (low[index] - previousClose)))
            let mutable current = 0.0
            for index in 1 .. period do current <- current + trueRange[index]
            current <- current / float period
            result[period] <- current
            for index in period + 1 .. close.Length - 1 do
                current <- (current * float (period - 1) + trueRange[index]) / float period
                result[index] <- current
            result

module Donchian =
    type Channel =
        { Upper: float[]
          Lower: float[]
          Middle: float[] }

    [<CompiledName("Calculate")>]
    let calculate (period: int) (high: float[]) (low: float[]) : Channel =
        Series.requirePositiveInt "period" period
        Series.requireSameLength "high/low" high low
        let upper = Series.nanArray high.Length
        let lower = Series.nanArray high.Length
        let middle = Series.nanArray high.Length
        if high.Length >= period then
            for index in period - 1 .. high.Length - 1 do
                let mutable highest = Double.MinValue
                let mutable lowest = Double.MaxValue
                for offset in index - period + 1 .. index do
                    highest <- max highest high[offset]
                    lowest <- min lowest low[offset]
                upper[index] <- highest
                lower[index] <- lowest
                middle[index] <- (highest + lowest) / 2.0
        { Upper = upper; Lower = lower; Middle = middle }
