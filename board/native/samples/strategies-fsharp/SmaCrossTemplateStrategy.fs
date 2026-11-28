namespace TqSdk.Sample.FSharpStrategy

open System
open System.Collections.Generic
open TqSdk.Strategy.Contracts

/// <summary>
/// F# 策略插件模板（同时是可运行的 SMA 交叉示例）。
/// 策略只能返回意图；下单、风控、审计由客户端负责。
/// </summary>
type SmaCrossTemplateStrategy() =
    let descriptor =
        StrategyDescriptor(
            "user.fsharp-sma-cross",
            "F# SMA 交叉示例",
            "1.0.0",
            StrategyApi.Version,
            [| StrategyParameterDescriptor("fast", "快线", 5.0, 2.0, 200.0, 1.0)
               StrategyParameterDescriptor("slow", "慢线", 20.0, 3.0, 500.0, 1.0) |],
            [| "SHFE.rb2701" |])

    let closes = List<float>()
    let mutable fast = 5
    let mutable slow = 20
    let mutable previousFast: float option = None
    let mutable previousSlow: float option = None

    let normalize (parameters: IReadOnlyDictionary<string, float>) key fallback =
        if parameters.ContainsKey key then
            int (Math.Clamp(Math.Round parameters.[key], 1.0, 500.0))
        else
            fallback

    interface IStrategyPlugin with
        member _.Descriptor = descriptor

        member _.Start(parameters) =
            fast <- normalize parameters "fast" 5
            slow <- normalize parameters "slow" 20
            if fast >= slow then
                let temporary = fast
                fast <- slow
                slow <- temporary
            closes.Clear()
            previousFast <- None
            previousSlow <- None

        member _.OnEvent(value, cancellationToken) =
            cancellationToken.ThrowIfCancellationRequested()
            let decision (intents: StrategyIntent[]) =
                StrategyDecision(intents :> IReadOnlyList<StrategyIntent>)

            if value.Kind <> StrategyEventKind.Bar then
                decision [||]
            else
                match value.Bar with
                | null -> decision [||]
                | bar ->
                    closes.Add bar.Close
                    if closes.Count < slow then
                        decision [||]
                    else
                        let average count =
                            let mutable sum = 0.0
                            for index in closes.Count - count .. closes.Count - 1 do
                                sum <- sum + closes.[index]
                            sum / float count

                        let fastValue = average fast
                        let slowValue = average slow
                        let intent =
                            match previousFast, previousSlow with
                            | Some previousF, Some previousS
                                when previousF <= previousS
                                     && fastValue > slowValue
                                     && value.State.Position <= 0.0 ->
                                Some(
                                    StrategyIntent(
                                        StrategyIntentKind.TargetPosition,
                                        value.Symbol,
                                        1.0,
                                        "fast crossed above slow"))
                            | Some previousF, Some previousS
                                when previousF >= previousS
                                     && fastValue < slowValue
                                     && value.State.Position >= 0.0 ->
                                Some(
                                    StrategyIntent(
                                        StrategyIntentKind.TargetPosition,
                                        value.Symbol,
                                        -1.0,
                                        "fast crossed below slow"))
                            | _ -> None

                        previousFast <- Some fastValue
                        previousSlow <- Some slowValue
                        match intent with
                        | Some value -> decision [| value |]
                        | None -> decision [||]

        member _.Stop() =
            closes.Clear()
            previousFast <- None
            previousSlow <- None
