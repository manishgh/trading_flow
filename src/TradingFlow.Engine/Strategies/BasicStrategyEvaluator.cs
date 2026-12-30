using TradingFlow.Domain.Strategies;

namespace TradingFlow.Engine.Strategies;

public sealed class BasicStrategyEvaluator
{
    // Evaluates all declared long entry rules for a completed setup bar, returning null when every rule passes
    // or a concrete diagnostic reason naming the first failing rule.
    public string? GetLongEntryRejection(StrategyDefinition strategy, TradeSignal signal, decimal relativeVolume)
    {
        if (!AllowsLong(strategy))
        {
            return "direction_not_long";
        }

        if (!strategy.Timeframe.Equals(signal.Timeframe, StringComparison.OrdinalIgnoreCase))
        {
            return "timeframe_mismatch";
        }

        var earningsRejection = GetEarningsBlackoutRejection(strategy, signal);
        if (earningsRejection is not null)
        {
            return earningsRejection;
        }

        if (strategy.EntryRules.RequireVolumeSmaRising && !signal.IsVolumeSmaRising)
        {
            return $"volume_sma_not_rising (CurrentSma: {signal.VolumeSma?.ToString("F0") ?? "n/a"}, PreviousSma: {signal.PreviousVolumeSma?.ToString("F0") ?? "n/a"}, LookbackBars: {strategy.EntryRules.VolumeSmaRisingLookbackBars})";
        }

        if (strategy.EntryRules.MinVolumeSmaRisePct is { } minVolumeSmaRisePct &&
            (signal.VolumeSmaRisePct is null || signal.VolumeSmaRisePct.Value < minVolumeSmaRisePct))
        {
            return $"volume_sma_rise_below_minimum (Actual: {signal.VolumeSmaRisePct?.ToString("F2") ?? "n/a"}, Required: {minVolumeSmaRisePct:F2})";
        }

        if (strategy.EntryRules.MinAdx is { } minAdx &&
            (signal.CurrentAdx is null || signal.CurrentAdx.Value < minAdx))
        {
            return $"adx_below_minimum (Actual: {signal.CurrentAdx?.ToString("F2") ?? "n/a"}, Required: {minAdx:F2})";
        }

        if (strategy.EntryRules.RequireAdxRising && !signal.IsAdxRising)
        {
            return $"adx_not_rising (Current: {signal.CurrentAdx?.ToString("F2") ?? "n/a"}, Previous: {signal.PreviousAdx?.ToString("F2") ?? "n/a"}, LookbackBars: {strategy.EntryRules.AdxRisingLookbackBars})";
        }

        if (strategy.EntryRules.RequireObvRising && !signal.IsObvRising)
        {
            return $"obv_not_rising (Current: {signal.CurrentObv?.ToString("F0") ?? "n/a"}, Previous: {signal.PreviousObv?.ToString("F0") ?? "n/a"}, LookbackBars: {strategy.EntryRules.ObvRisingLookbackBars})";
        }

        if (strategy.EntryRules.MinObvChange is { } minObvChange &&
            (signal.ObvChange is null || signal.ObvChange.Value < minObvChange))
        {
            return $"obv_change_below_minimum (Actual: {signal.ObvChange?.ToString("F0") ?? "n/a"}, Required: {minObvChange:F0})";
        }

        if (signal.CurrentRsi < strategy.EntryRules.MinEntryRsi ||
            signal.CurrentRsi > strategy.EntryRules.MaxEntryRsi)
        {
            return $"rsi_outside_range (Actual: {signal.CurrentRsi:F2}, Required: {strategy.EntryRules.MinEntryRsi:F2}-{strategy.EntryRules.MaxEntryRsi:F2})";
        }

        if (strategy.EntryRules.TechnicalFactor is { } factor)
        {
            factor.Validate();
            var evidence = signal.TechnicalFactor;
            if (evidence?.Metric != factor.Metric || evidence.Value is not { } value)
                return $"technical_factor_unavailable ({evidence?.UnavailableReason ?? factor.Metric})";
            if (factor.MinValue is { } min && value <= min || factor.MaxValue is { } max && value >= max)
                return FormattableString.Invariant($"technical_factor_threshold_failed ({factor.Metric}: {value})");
            if (factor.MaxContextValue is { } context &&
                (evidence.ContextValue is null || evidence.ContextValue > context))
                return FormattableString.Invariant($"technical_factor_context_failed ({factor.Metric}: {evidence.ContextValue})");
        }
        var researchRuleRejection = GetResearchRuleRejection(strategy, signal);
        if (researchRuleRejection is not null)
        {
            return researchRuleRejection;
        }

        if (!PassesSetupType(strategy, signal))
        {
            return DescribeSetupRejection(strategy, signal);
        }

        var newsRejection = GetNewsSentimentRejection(strategy, signal);
        if (newsRejection is not null)
        {
            return newsRejection;
        }

        var logTrendRejection = GetLogTrendRejection(strategy, signal);
        if (logTrendRejection is not null)
        {
            return logTrendRejection;
        }

        var redVolumeRejection = GetRedVolumeRejection(strategy, signal);
        if (redVolumeRejection is not null)
        {
            return redVolumeRejection;
        }

        if (strategy.EntryRules.MinCloseLocationValue is { } minCloseLocation &&
            (signal.CloseLocationValue is null || signal.CloseLocationValue.Value < minCloseLocation))
        {
            return $"close_location_below_minimum (Actual: {signal.CloseLocationValue?.ToString("F2") ?? "n/a"}, Required: {minCloseLocation:F2})";
        }

        if (strategy.EntryRules.MaxMacdHistogram is { } maxMacdHistogram &&
            (signal.MacdHistogram is null || signal.MacdHistogram.Value > maxMacdHistogram))
        {
            return $"macd_histogram_above_maximum (Actual: {signal.MacdHistogram?.ToString("F4") ?? "n/a"}, RequiredMax: {maxMacdHistogram:F4})";
        }

        if (strategy.EntryRules.MaxPriorEntryGainPct is { } maxPriorEntryGainPct &&
            (signal.PriorEntryGainPct is null || signal.PriorEntryGainPct.Value > maxPriorEntryGainPct))
        {
            return $"prior_entry_gain_above_maximum (Actual: {signal.PriorEntryGainPct?.ToString("F2") ?? "n/a"}, RequiredMax: {maxPriorEntryGainPct:F2}, LookbackBars: {strategy.EntryRules.PriorEntryGainLookbackBars})";
        }

        if (strategy.EntryRules.RejectWeakCloseOnHighRelativeVolume &&
            relativeVolume >= strategy.EntryRules.WeakCloseMinRelativeVolume &&
            (signal.CloseLocationValue is null || signal.CloseLocationValue.Value < strategy.EntryRules.WeakCloseMaxLocationValue))
        {
            return $"weak_close_on_high_relative_volume (CloseLocation: {signal.CloseLocationValue?.ToString("F2") ?? "n/a"}, RelativeVolume: {relativeVolume:F2})";
        }

        if (!PassesTrendFilter(strategy.EntryRules.TrendFilter, signal))
        {
            return $"trend_{strategy.EntryRules.TrendFilter}_failed";
        }

        if (strategy.EntryRules.RequirePriceAboveVwap && !signal.IsAboveVwap)
        {
            return "price_not_above_vwap";
        }

        if (strategy.EntryRules.RequirePriceAboveEma10 && !signal.IsPriceAboveEma10)
        {
            return "price_not_above_ema10";
        }

        if (strategy.EntryRules.RequirePriceAboveEma20 && !signal.IsPriceAboveEma20)
        {
            return "price_not_above_ema20";
        }

        if (strategy.EntryRules.RequirePriceAboveEma50 && !signal.IsPriceAboveEma50)
        {
            return "price_not_above_ema50";
        }

        if (strategy.EntryRules.RequireEma20AboveEma50 && !signal.IsEma20AboveEma50)
        {
            return "ema20_not_above_ema50";
        }

        if (strategy.EntryRules.RequireEma10AboveEma20 && !signal.IsEma10AboveEma20)
        {
            return "ema10_not_above_ema20";
        }

        if (strategy.EntryRules.RequirePriceAboveSma10 && !signal.IsPriceAboveSma10)
        {
            return "price_not_above_sma10";
        }

        if (strategy.EntryRules.RequirePriceAboveSma20 && !signal.IsPriceAboveSma20)
        {
            return "price_not_above_sma20";
        }

        if (strategy.EntryRules.RequirePriceAboveSma50 && !signal.IsPriceAboveSma50)
        {
            return "price_not_above_sma50";
        }

        if (strategy.EntryRules.RequireSma10AboveSma20 && !signal.IsSma10AboveSma20)
        {
            return "sma10_not_above_sma20";
        }

        if (strategy.EntryRules.RequireSma20AboveSma50 && !signal.IsSma20AboveSma50)
        {
            return "sma20_not_above_sma50";
        }

        if (strategy.EntryRules.RequirePriceAboveAnchoredVwap && !signal.IsAboveAnchoredVwap)
        {
            return "price_not_above_anchored_vwap";
        }

        if (strategy.EntryRules.MaxAnchoredVwapExtensionAtr is { } maxAnchoredExtension &&
            (signal.AnchoredVwapExtensionAtr is null || signal.AnchoredVwapExtensionAtr.Value > maxAnchoredExtension))
        {
            return "anchored_vwap_extension_too_high";
        }

        if (strategy.EntryRules.MaxVwapExtensionAtr is { } maxExtension &&
            (signal.VwapExtensionAtr is null || signal.VwapExtensionAtr.Value > maxExtension))
        {
            return "vwap_extension_too_high";
        }

        if (strategy.EntryRules.RequirePriceAboveBollingerMiddle && !signal.IsAboveBollingerMiddle)
        {
            return "price_not_above_bollinger_middle";
        }

        if (strategy.EntryRules.RequireMacdHistogramPositive && !signal.IsMacdHistogramPositive)
        {
            return "macd_histogram_not_positive";
        }

        if (strategy.EntryRules.MacdFilter.Equals("not_bearish", StringComparison.OrdinalIgnoreCase) &&
            !signal.IsMacdNotBearish)
        {
            return "macd_bearish";
        }

        return null;
    }

    // Daily short entries: strategy-owned liquidity/ADR%, SEC Rule 201 circuit breaker, bearish trend/gap/CLV gates,
    // all supported daily short setups, short RSI(14) range, and close-above-SMA stretch. Returns null when every
    // declared short rule passes, otherwise the first failing rule with concrete diagnostics.
    public string? GetShortEntryRejection(StrategyDefinition strategy, TradeSignal signal, decimal relativeVolume)
    {
        if (!strategy.AllowsShortEntries())
        {
            return "direction_not_short";
        }

        if (!strategy.Timeframe.Equals(signal.Timeframe, StringComparison.OrdinalIgnoreCase))
        {
            return "timeframe_mismatch";
        }

        var earningsRejection = GetEarningsBlackoutRejection(strategy, signal);
        if (earningsRejection is not null)
        {
            return earningsRejection;
        }

        var rules = strategy.EntryRules;
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var liquidityRejection = GetLiquidityAndVolatilityFilterRejection(rules, signal);
        if (liquidityRejection is not null)
        {
            return liquidityRejection;
        }

        if (strategy.Execution.EnforceSecRule201 && signal.IsSecRule201Triggered)
        {
            return "sec_rule_201_short_restriction";
        }

        if (rules.RequirePriceBelowSma50ForShort && !signal.IsPriceBelowSma50)
        {
            return "price_not_below_sma50";
        }

        if (rules.Sma50FallingLookbackBars > 0 && !signal.IsSma50Falling)
        {
            return "sma50_not_falling";
        }

        if (rules.MinGapDownAtr is { } minGapDownAtr &&
            (signal.GapDownAtr is null || signal.GapDownAtr.Value < minGapDownAtr))
        {
            return $"gap_down_atr_below_minimum (Actual: {signal.GapDownAtr?.ToString("F2", invariant) ?? "n/a"}, Required: {minGapDownAtr.ToString("F2", invariant)})";
        }

        if (rules.MaxShortCloseLocationValue is { } maxShortClv &&
            (signal.CloseLocationValue is null || signal.CloseLocationValue.Value > maxShortClv))
        {
            return $"short_close_location_above_maximum (Actual: {signal.CloseLocationValue?.ToString("F2", invariant) ?? "n/a"}, RequiredMax: {maxShortClv.ToString("F2", invariant)})";
        }

        var setupTriggered = rules.ShortSetupType.ToLowerInvariant() switch
        {
            "rsi2_overbought" => signal.IsConnorsRsi2Overbought,
            "momentum" => true,
            "bollinger_squeeze_breakdown" => IsBollingerSqueezeBreakdown(strategy, signal),
            "news_orb_breakdown" => IsNewsOrbBreakdown(strategy, signal),
            _ => throw new NotSupportedException($"Unsupported short_setup_type: {rules.ShortSetupType}.")
        };
        if (!setupTriggered)
        {
            return DescribeShortSetupRejection(strategy, signal);
        }

        var shortNewsRejection = GetShortNewsSentimentRejection(strategy, signal);
        if (shortNewsRejection is not null)
        {
            return shortNewsRejection;
        }

        if (rules.MinShortEntryRsi is { } minShortRsi && signal.CurrentRsi < minShortRsi)
        {
            return $"short_rsi_below_range (Actual: {signal.CurrentRsi:F2}, RequiredMin: {minShortRsi:F2})";
        }

        if (rules.MaxShortEntryRsi is { } maxShortRsi && signal.CurrentRsi > maxShortRsi)
        {
            return $"short_rsi_above_range (Actual: {signal.CurrentRsi:F2}, RequiredMax: {maxShortRsi:F2})";
        }

        // Snapback short stretch: the close must sit at least the configured percent above its SMA; missing evidence fails closed.
        if (rules.MinCloseAboveSmaPct is { } minStretch &&
            (signal.CloseAboveSmaPct is null || signal.CloseAboveSmaPct < minStretch))
        {
            return $"close_not_far_enough_above_sma{rules.CloseAboveSmaPeriod} (Actual: {signal.CloseAboveSmaPct?.ToString("F2") ?? "n/a"}, Required: {minStretch:F2})";
        }

        return null;
    }

    // Formats setup-specific rejection diagnostics when the declared short setup type did not fire on the signal bar.
    private static string DescribeShortSetupRejection(StrategyDefinition strategy, TradeSignal signal) =>
        strategy.EntryRules.ShortSetupType.ToLowerInvariant() switch
        {
            "bollinger_squeeze_breakdown" => DescribeShortSqueezeRejection(strategy, signal),
            "news_orb_breakdown" => DescribeNewsOrbBreakdownRejection(strategy, signal),
            _ => $"setup_{strategy.EntryRules.ShortSetupType}_not_triggered"
        };

    // Bollinger squeeze breakdown: prior band width ranks at or below MaxBollingerWidthPercentile and close breaks recent low.
    private static bool IsBollingerSqueezeBreakdown(StrategyDefinition strategy, TradeSignal signal) =>
        signal.IsRecentLowBreakdown &&
        signal.PriorBollingerWidthPercentile is { } rank &&
        strategy.EntryRules.MaxBollingerWidthPercentile is { } maximum &&
        rank <= maximum;

    // Formats the short squeeze rejection with prior width rank, maximum rank, and recent-low breakdown status.
    private static string DescribeShortSqueezeRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var rank = signal.PriorBollingerWidthPercentile?.ToString("F3", invariant) ?? "n/a";
        var maximum = strategy.EntryRules.MaxBollingerWidthPercentile?.ToString("F3", invariant) ?? "n/a";
        var lookback = strategy.EntryRules.RecentLowLookbackBars > 0
            ? strategy.EntryRules.RecentLowLookbackBars
            : strategy.EntryRules.RecentHighLookbackBars;
        return $"setup_bollinger_squeeze_breakdown_not_triggered (PriorWidthRank: {rank}, MaxRank: {maximum}, " +
            $"CloseBelowRecentLow{lookback}: {signal.IsRecentLowBreakdown})";
    }

    // Evaluates short Swing ORB on negative news: requires complete 5m bearish opening-range confirmation and
    // a qualifying negative Tier-1 catalyst inside the receipt-delayed window with no positive sentiment veto.
    private static bool IsNewsOrbBreakdown(StrategyDefinition strategy, TradeSignal signal) =>
        GetShortOpeningRangeConfirmationRejection(strategy.EntryRules, signal) is null &&
        (strategy.EntryRules.AllowedCatalystCategories is null ||
         (signal.MatchedCatalystCategory is not null && signal.CatalystCategoryRejectionDetail is null));

    // Formats the first failing condition for news_orb_breakdown (Tier-1 negative catalyst/veto or 5m opening-range confirmation).
    private static string DescribeNewsOrbBreakdownRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        if (strategy.EntryRules.AllowedCatalystCategories is not null &&
            signal.CatalystCategoryRejectionDetail is { } catalystRejection)
        {
            return catalystRejection;
        }

        if (GetShortOpeningRangeConfirmationRejection(strategy.EntryRules, signal) is { } openingRejection)
        {
            return $"setup_news_orb_breakdown_not_triggered ({openingRejection})";
        }

        return "setup_news_orb_breakdown_not_triggered";
    }

    // Validates completed daily sub-session 5-minute opening-range rules for short ORB (RVOL, opening stays <= VWAP,
    // daily close < opening low, daily close < session VWAP). Fails closed whenever any measurement is missing.
    private static string? GetShortOpeningRangeConfirmationRejection(EntryRules rules, TradeSignal signal)
    {
        if (rules.OpeningRangeMinutes <= 0)
        {
            return null;
        }

        if (signal.OpeningRangeRejectionDetail is { } unavailable)
        {
            return unavailable;
        }

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (rules.MinOpeningRelativeVolume is { } minOpeningRvol &&
            (signal.OpeningRelativeVolume is null || signal.OpeningRelativeVolume.Value < minOpeningRvol))
        {
            return $"opening_relative_volume_below_minimum (Actual: {signal.OpeningRelativeVolume?.ToString("F2", invariant) ?? "n/a"}, Required: {minOpeningRvol.ToString("F2", invariant)})";
        }

        if (rules.RequireOpeningStayedAtOrBelowVwap && signal.OpeningStayedAtOrBelowVwap != true)
        {
            return "opening_range_reclaimed_session_vwap";
        }

        if (rules.RequireDailyCloseBelowOpeningRangeLow &&
            (signal.OpeningRangeLow is null || signal.CurrentPrice >= signal.OpeningRangeLow.Value))
        {
            return $"daily_close_not_below_opening_range_low (Close: {signal.CurrentPrice.ToString("F2", invariant)}, OpeningLow: {signal.OpeningRangeLow?.ToString("F2", invariant) ?? "n/a"})";
        }

        if (rules.RequireDailyCloseBelowSessionVwap &&
            (signal.SessionVwap is null || signal.CurrentPrice >= signal.SessionVwap.Value))
        {
            return $"daily_close_not_below_session_vwap (Close: {signal.CurrentPrice.ToString("F2", invariant)}, SessionVwap: {signal.SessionVwap?.ToString("F2", invariant) ?? "n/a"})";
        }

        return null;
    }

    private static bool PassesSetupType(StrategyDefinition strategy, TradeSignal signal)
    {
        var setupType = strategy.EntryRules.SetupType;
        return setupType.ToLowerInvariant() switch
        {
            "momentum" => true,
            "mean_reversion_reclaim" => signal.IsMeanReversionReclaim,
            "rsi2_oversold" => signal.IsConnorsRsi2Oversold,
            "bollinger_squeeze_breakout" => IsBollingerSqueezeBreakout(strategy, signal),
            "ema21_pullback_reclaim" => signal.IsEma21PullbackReclaim,
            "news_orb_swing" => IsNewsOrbSwing(strategy, signal),
            VcpContractionRules.SetupType => signal.IsVcpContractionBreakout,
            OneilBaseBreakoutRules.SetupType => signal.IsOneilBaseBreakout,
            _ => throw new NotSupportedException($"Unsupported setup_type: {setupType}.")
        };
    }

    // Formats setup-specific rejection diagnostics when the declared setup type did not fire on the signal bar.
    private static string DescribeSetupRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        return strategy.EntryRules.SetupType.ToLowerInvariant() switch
        {
            "bollinger_squeeze_breakout" => DescribeSqueezeRejection(strategy, signal),
            "ema21_pullback_reclaim" => DescribeEma21PullbackRejection(strategy, signal),
            "news_orb_swing" => DescribeNewsOrbSwingRejection(strategy, signal),
            VcpContractionRules.SetupType => DescribeVcpContractionRejection(signal),
            OneilBaseBreakoutRules.SetupType => DescribeOneilBaseRejection(signal),
            _ => $"setup_{strategy.EntryRules.SetupType}_not_triggered"
        };
    }

    /// <summary>Formats the O'Neil CAN SLIM base breakout rejection with the concrete failing detail.</summary>
    private static string DescribeOneilBaseRejection(TradeSignal signal)
    {
        var detail = signal.OneilBaseRejectionDetail ?? "oneil_base_not_triggered";
        return $"setup_oneil_base_breakout_not_triggered (Reason: {detail})";
    }

    /// <summary>Formats the VCP contraction breakout rejection with the concrete failing detail.</summary>
    private static string DescribeVcpContractionRejection(TradeSignal signal)
    {
        var detail = signal.VcpContractionRejectionDetail ?? "vcp_contraction_not_triggered";
        return $"setup_vcp_contraction_breakout_not_triggered (Reason: {detail})";
    }

    // Evaluates long Swing ORB on news: requires complete 5-minute opening-range confirmation and (when configured)
    // a qualifying Tier-1 catalyst inside the receipt-delayed window with no sentiment veto.
    private static bool IsNewsOrbSwing(StrategyDefinition strategy, TradeSignal signal) =>
        GetOpeningRangeConfirmationRejection(strategy.EntryRules, signal) is null &&
        (strategy.EntryRules.AllowedCatalystCategories is null ||
         (signal.MatchedCatalystCategory is not null && signal.CatalystCategoryRejectionDetail is null));

    // Formats the first failing condition for news_orb_swing (Tier-1 catalyst/veto or 5m opening-range confirmation).
    private static string DescribeNewsOrbSwingRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        if (strategy.EntryRules.AllowedCatalystCategories is not null &&
            signal.CatalystCategoryRejectionDetail is { } catalystRejection)
        {
            return catalystRejection;
        }

        if (GetOpeningRangeConfirmationRejection(strategy.EntryRules, signal) is { } openingRejection)
        {
            return $"setup_news_orb_swing_not_triggered ({openingRejection})";
        }

        return "setup_news_orb_swing_not_triggered";
    }

    // Validates completed daily sub-session 5-minute opening-range rules (RVOL, close > opening high, close > VWAP).
    // Fails closed whenever any required sub-session measurement is missing.
    private static string? GetOpeningRangeConfirmationRejection(EntryRules rules, TradeSignal signal)
    {
        if (rules.OpeningRangeMinutes <= 0)
        {
            return null;
        }

        if (signal.OpeningRangeRejectionDetail is { } unavailable)
        {
            return unavailable;
        }

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (rules.MinOpeningRelativeVolume is { } minOpeningRvol &&
            (signal.OpeningRelativeVolume is null || signal.OpeningRelativeVolume.Value < minOpeningRvol))
        {
            return $"opening_relative_volume_below_minimum (Actual: {signal.OpeningRelativeVolume?.ToString("F2", invariant) ?? "n/a"}, Required: {minOpeningRvol.ToString("F2", invariant)})";
        }

        if (rules.RequireDailyCloseAboveOpeningRangeHigh &&
            (signal.OpeningRangeHigh is null || signal.CurrentPrice <= signal.OpeningRangeHigh.Value))
        {
            return $"daily_close_not_above_opening_range_high (Close: {signal.CurrentPrice.ToString("F2", invariant)}, OpeningHigh: {signal.OpeningRangeHigh?.ToString("F2", invariant) ?? "n/a"})";
        }

        if (rules.RequireDailyCloseAboveSessionVwap &&
            (signal.SessionVwap is null || signal.CurrentPrice <= signal.SessionVwap.Value))
        {
            return $"daily_close_not_above_session_vwap (Close: {signal.CurrentPrice.ToString("F2", invariant)}, SessionVwap: {signal.SessionVwap?.ToString("F2", invariant) ?? "n/a"})";
        }

        return null;
    }

    // Formats the EMA-21 pullback reclaim rejection with the concrete failing detail and configured thresholds
    // so backtest diagnostics and audit pages explain why a bar did not qualify.
    private static string DescribeEma21PullbackRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var detail = signal.Ema21PullbackRejectionDetail ?? "no_ema21_zone_pullback_in_lookback";
        var maxAtr = strategy.EntryRules.MaxEma21PullbackAtr?.ToString("F2", invariant) ?? "n/a";
        var maxRvol = strategy.EntryRules.MaxPullbackRelativeVolume?.ToString("F2", invariant) ?? "n/a";
        return $"setup_ema21_pullback_reclaim_not_triggered (Reason: {detail}, LookbackBars: {strategy.EntryRules.PullbackLookbackBars}, MaxAtr: {maxAtr}, MaxPullbackRvol: {maxRvol})";
    }

    // Enforces pre-earnings blackout symmetrically for long and short setups: fails closed when the earnings schedule
    // is unavailable, enforces explicit ExcludeDaysBeforeEarnings, and prevents ExitBeforeEarningsClose strategies from
    // opening a position that would immediately be trapped overnight into an earnings release.
    private static string? GetEarningsBlackoutRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        var excludeDays = strategy.EntryRules.ExcludeDaysBeforeEarnings;
        var exitBeforeClose = strategy.ExitRules.ExitBeforeEarningsClose;
        if (excludeDays is null && !exitBeforeClose)
        {
            return null;
        }

        if (signal.EarningsScheduleUnavailable)
        {
            return "earnings_schedule_unavailable";
        }

        if (signal.UpcomingEarningsDaysAway is not { } days)
        {
            return null;
        }

        var releaseWindow = signal.UpcomingEarningsReleaseWindow ?? TradingFlow.Domain.Earnings.EarningsReleaseWindow.Unknown;
        var dateText = signal.UpcomingEarningsReportDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        if (excludeDays is { } maxDays && days <= maxDays)
        {
            return $"upcoming_earnings_blackout (ReportDate: {dateText}, ReleaseWindow: {releaseWindow}, TradingSessionsAway: {days}, ExcludeWithin: {maxDays})";
        }

        var fillAtNextOpen = TradingFlow.Engine.Market.TimeframeParser.IsDailyOrHigher(strategy.Execution.Timeframe);
        if (TradingFlow.Engine.Earnings.EarningsProximityCalculator.IsEntryBlockedByExitBeforeEarningsClose(
                exitBeforeClose,
                days,
                releaseWindow,
                fillAtNextOpen))
        {
            var exitWindow = TradingFlow.Engine.Earnings.EarningsProximityCalculator.ResolveExitBeforeEarningsMaxSessionsAway(
                releaseWindow,
                fillAtNextOpen);
            return $"upcoming_earnings_blackout (ReportDate: {dateText}, ReleaseWindow: {releaseWindow}, TradingSessionsAway: {days}, ExitBeforeEarningsCloseWithin: {exitWindow})";
        }

        return null;
    }

    // Enforces strategy-owned 20-session ADR% and average daily dollar-volume floors across backtest and paper/live
    // evaluation. Missing measurements fail closed when a floor is configured.
    private static string? GetLiquidityAndVolatilityFilterRejection(EntryRules rules, TradeSignal signal)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (rules.MinAverageRangePct is { } minAdr &&
            (signal.AverageRangePct is null || signal.AverageRangePct.Value < minAdr))
        {
            return $"average_range_pct_below_minimum (Actual: {signal.AverageRangePct?.ToString("F2", invariant) ?? "n/a"}, Required: {minAdr.ToString("F2", invariant)})";
        }

        if (rules.MinAverageDollarVolume is { } minDollarVolume &&
            (signal.AverageDollarVolume is null || signal.AverageDollarVolume.Value < minDollarVolume))
        {
            return $"average_dollar_volume_below_minimum (Actual: {signal.AverageDollarVolume?.ToString("F0", invariant) ?? "n/a"}, Required: {minDollarVolume.ToString("F0", invariant)})";
        }

        return rules.DailyShape is { } shape ? GetDailyShapeRejection(shape, signal.DailyShape) : null;
    }

    // The first rule about the shape of the day that is not met. A value that could not be measured counts as not met.
    private static string? GetDailyShapeRejection(DailyShapeRules rules, DailyShape? day)
    {
        if (rules.MinAverageVolume is { } average && !(day?.AverageVolume >= average)) return Refuse("average_volume_below_minimum", day?.AverageVolume, average);
        if (rules.MinVolumeVsAverage is { } volume && !(day?.VolumeVsAverage >= volume)) return Refuse("volume_vs_average_below_minimum", day?.VolumeVsAverage, volume);
        if (rules.MinExtensionAtr is { } least && !(day?.ExtensionAtr >= least)) return Refuse("extension_from_sma10_below_minimum", day?.ExtensionAtr, least);
        if (rules.MaxExtensionAtr is { } most && !(day?.ExtensionAtr <= most)) return Refuse("extension_from_sma10_above_maximum", day?.ExtensionAtr, most);
        if (rules.MinRisingCloses is { } rising && !(day?.RisingCloses >= rising)) return Refuse("rising_closes_below_minimum", day?.RisingCloses, rising);
        if (rules.MaxRangeAtr is { } range && !(day?.RangeAtr <= range)) return Refuse("day_range_above_maximum", day?.RangeAtr, range);
        if (rules.MinCloseVsHighPct is { } near && !(day?.CloseVsHighPct >= near)) return Refuse("close_too_far_below_high", day?.CloseVsHighPct, near);
        return null;

        static string Refuse(string reason, decimal? actual, decimal limit) => FormattableString.Invariant($"{reason} (Actual: {(actual is { } value ? value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "n/a")}, Limit: {limit:0.##})");
    }

    // Bollinger squeeze breakout: the previous session's band width ranks at or below the strategy's maximum among its
    // look-back widths, and the signal bar closes above the highest high of the preceding recent_high_lookback_bars.
    // A missing width rank fails closed.
    // The squeeze rejection with the matched values, for the audit pages: the previous session's width rank against the
    // maximum (or "n/a" when it could not be measured) and whether the close broke the recent high.
    private static string DescribeSqueezeRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var rank = signal.PriorBollingerWidthPercentile?.ToString("F3", invariant) ?? "n/a";
        var maximum = strategy.EntryRules.MaxBollingerWidthPercentile?.ToString("F3", invariant) ?? "n/a";
        return $"setup_bollinger_squeeze_breakout_not_triggered (PriorWidthRank: {rank}, MaxRank: {maximum}, " +
            $"CloseAboveRecentHigh{strategy.EntryRules.RecentHighLookbackBars}: {signal.IsRecentHighBreakout})";
    }

    private static bool IsBollingerSqueezeBreakout(StrategyDefinition strategy, TradeSignal signal) =>
        signal.IsRecentHighBreakout &&
        signal.PriorBollingerWidthPercentile is { } rank &&
        strategy.EntryRules.MaxBollingerWidthPercentile is { } maximum &&
        rank <= maximum;

    // Enforces shared liquidity/volatility floors, gap thresholds, moving-average trend filters, and 52-week bounds.
    private static string? GetResearchRuleRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        var rules = strategy.EntryRules;

        var liquidityRejection = GetLiquidityAndVolatilityFilterRejection(rules, signal);
        if (liquidityRejection is not null)
        {
            return liquidityRejection;
        }

        if (rules.MinGapUpPct is { } minGapUp &&
            (signal.GapUpPct is null || signal.GapUpPct.Value < minGapUp))
        {
            return $"gap_up_below_minimum (Actual: {signal.GapUpPct?.ToString("F2") ?? "n/a"}, Required: {minGapUp:F2})";
        }

        if (rules.MinGapUpAtr is { } minGapUpAtr &&
            (signal.GapUpAtr is null || signal.GapUpAtr.Value < minGapUpAtr))
        {
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            return $"gap_up_atr_below_minimum (Actual: {signal.GapUpAtr?.ToString("F2", invariant) ?? "n/a"}, Required: {minGapUpAtr.ToString("F2", invariant)})";
        }

        if (rules.RequirePriceAboveEma5_65m && !signal.IsPriceAboveEma5)
        {
            return "price_not_above_ema5";
        }

        if (rules.RequirePriceAboveSma50Daily && !CanEvaluateDailyRule(signal))
        {
            return "daily_sma50_check_unavailable";
        }

        if (rules.RequirePriceAboveSma50Daily && !signal.IsPriceAboveSma50)
        {
            return "price_not_above_daily_sma50";
        }

        if (rules.RequirePriceAboveSma200Daily && !CanEvaluateDailyRule(signal))
        {
            return "daily_sma200_check_unavailable";
        }

        if (rules.RequirePriceAboveSma200Daily && !signal.IsPriceAboveSma200)
        {
            return "price_not_above_daily_sma200";
        }

        if (rules.RequirePriceAboveSma150 && !signal.IsPriceAboveSma150)
        {
            return "price_not_above_sma150";
        }

        if (rules.RequirePriceAboveSma200 && !signal.IsPriceAboveSma200)
        {
            return "price_not_above_sma200";
        }

        if (rules.RequireSma50AboveSma150 && !signal.IsSma50AboveSma150)
        {
            return "sma50_not_above_sma150";
        }

        if (rules.Sma50RisingLookbackBars > 0 && !signal.IsSma50Rising) return "sma50_not_rising";
        if (rules.Sma200RisingLookbackBars > 0 && !signal.IsSma200Rising) return "sma200_not_rising";
        if (rules.MinBreakoutVolumeVs50DayAverage is { } requiredVolume &&
            (signal.BreakoutVolumeVs50DayAverage is null || signal.BreakoutVolumeVs50DayAverage < requiredVolume))
            return "breakout_volume_below_prior_50_day_average_threshold";
        if (rules.MinCloseBelowSmaPct is { } minStretch &&
            (signal.CloseBelowSmaPct is null || signal.CloseBelowSmaPct < minStretch))
            return $"close_not_far_enough_below_sma{rules.CloseBelowSmaPeriod} (Actual: {signal.CloseBelowSmaPct?.ToString("F2") ?? "n/a"}, Required: {minStretch:F2})";

        if (rules.RequireSma150AboveSma200 && !signal.IsSma150AboveSma200)
        {
            return "sma150_not_above_sma200";
        }

        if (rules.MinPriceVs52WeekLowPct is { } minVsLow &&
            (signal.PriceVs52WeekLowPct is null || signal.PriceVs52WeekLowPct.Value < minVsLow))
        {
            return $"price_vs_52_week_low_below_minimum (Actual: {signal.PriceVs52WeekLowPct?.ToString("F2") ?? "n/a"}, Required: {minVsLow:F2})";
        }

        if (rules.MaxPriceVs52WeekHighPct is { } maxDistanceFromHigh &&
            (signal.PriceVs52WeekHighPct is null || signal.PriceVs52WeekHighPct.Value < maxDistanceFromHigh))
        {
            return $"price_too_far_below_52_week_high (Actual: {signal.PriceVs52WeekHighPct?.ToString("F2") ?? "n/a"}, RequiredMin: {maxDistanceFromHigh:F2})";
        }

        return null;
    }

    private static bool CanEvaluateDailyRule(TradeSignal signal)
    {
        return signal.Timeframe.EndsWith("d", StringComparison.OrdinalIgnoreCase);
    }

    // Applies shared Tier-1 category presence, fresh-news veto, and MaxNewsAgeHours staleness resolution for both long and short entries.
    private static string? ResolveActiveCatalystOrRejection(
        EntryRules rules,
        TradeSignal signal,
        out TradingFlow.Domain.Market.CatalystEvent? activeCatalyst)
    {
        activeCatalyst = null;
        if (rules.AllowedCatalystCategories is not null &&
            (signal.MatchedCatalystCategory is null || signal.CatalystCategoryRejectionDetail is not null))
        {
            return signal.CatalystCategoryRejectionDetail ?? "tier1_catalyst_missing";
        }

        var catalyst = signal.Catalyst;
        var freshVeto = GetFreshNewsVetoRejection(rules, signal, catalyst);
        if (freshVeto is not null)
        {
            return freshVeto;
        }

        if (catalyst is not null)
        {
            var ageHours = signal.CatalystAgeHours ?? (decimal)Math.Abs((signal.Timestamp - catalyst.Timestamp).TotalHours);
            if (ageHours > rules.MaxNewsAgeHours)
            {
                catalyst = null;
            }
        }

        activeCatalyst = catalyst;
        return null;
    }

    // Enforces Tier-1 catalyst requirement, fresh-news veto, and positive-sentiment veto symmetrically for all short setups.
    private static string? GetShortNewsSentimentRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        var preambleRejection = ResolveActiveCatalystOrRejection(strategy.EntryRules, signal, out var catalyst);
        if (preambleRejection is not null)
        {
            return preambleRejection;
        }

        if (catalyst is not null &&
            strategy.EntryRules.VetoShortNewsSentimentAtOrAbove is { } vetoThreshold &&
            catalyst.SentimentScore >= vetoThreshold)
        {
            return $"positive_news_sentiment_short_veto (Actual: {catalyst.SentimentScore:F2}, VetoAtOrAbove: {vetoThreshold:F2}, Headline: {catalyst.Headline})";
        }

        return null;
    }

    // Shared fresh-news veto (Chan 2003): any catalyst within VetoFreshNewsHours disqualifies the entry regardless of sentiment or MaxNewsAgeHours.
    private static string? GetFreshNewsVetoRejection(EntryRules rules, TradeSignal signal, TradingFlow.Domain.Market.CatalystEvent? catalyst)
    {
        if (catalyst is null || rules.VetoFreshNewsHours is not { } vetoFreshHours)
        {
            return null;
        }

        var freshAgeHours = signal.CatalystAgeHours ?? (decimal)Math.Abs((signal.Timestamp - catalyst.Timestamp).TotalHours);
        return freshAgeHours <= vetoFreshHours
            ? $"fresh_news_veto (AgeHours: {freshAgeHours:F1}, VetoWithin: {vetoFreshHours:F1}, Headline: {catalyst.Headline})"
            : null;
    }

    // Enforces Tier-1 catalyst requirement, fresh-news veto, negative-sentiment veto, and positive-catalyst rules for long entries.
    private static string? GetNewsSentimentRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        var preambleRejection = ResolveActiveCatalystOrRejection(strategy.EntryRules, signal, out var catalyst);
        if (preambleRejection is not null)
        {
            return preambleRejection;
        }

        if (catalyst is not null &&
            strategy.EntryRules.VetoNewsSentimentBelow is { } vetoThreshold &&
            catalyst.SentimentScore <= vetoThreshold)
        {
            return $"negative_news_sentiment (Actual: {catalyst.SentimentScore:F2}, VetoBelow: {vetoThreshold:F2}, Headline: {catalyst.Headline})";
        }

        if (catalyst is not null &&
            strategy.EntryRules.MaxCatalystConfirmationBars is { } maxConfirmationBars &&
            (signal.CatalystAgeBars is null || signal.CatalystAgeBars.Value > maxConfirmationBars))
        {
            return $"catalyst_confirmation_window_expired (ActualBars: {signal.CatalystAgeBars?.ToString() ?? "n/a"}, RequiredMax: {maxConfirmationBars}, Headline: {catalyst.Headline})";
        }

        if (!strategy.EntryRules.RequirePositiveNews)
        {
            return null;
        }

        if (catalyst is null)
        {
            return $"positive_news_required (MaxAgeHours: {strategy.EntryRules.MaxNewsAgeHours:F1})";
        }

        var minSentiment = strategy.EntryRules.MinNewsSentiment ?? 0.15m;
        if (catalyst.SentimentScore < minSentiment)
        {
            return $"news_sentiment_below_minimum (Actual: {catalyst.SentimentScore:F2}, Required: {minSentiment:F2}, Headline: {catalyst.Headline})";
        }

        if (strategy.EntryRules.MinCatalystPriceMovePct is { } minMove &&
            (signal.CatalystPriceMovePct is null || signal.CatalystPriceMovePct.Value < minMove))
        {
            return $"catalyst_price_move_below_minimum (Actual: {signal.CatalystPriceMovePct?.ToString("F2") ?? "n/a"}, Required: {minMove:F2})";
        }

        if (strategy.EntryRules.MaxCatalystPriceMovePct is { } maxMove &&
            (signal.CatalystPriceMovePct is null || signal.CatalystPriceMovePct.Value > maxMove))
        {
            return $"catalyst_entry_too_extended (Actual: {signal.CatalystPriceMovePct?.ToString("F2") ?? "n/a"}, RequiredMax: {maxMove:F2})";
        }

        return null;
    }

    private static bool AllowsLong(StrategyDefinition strategy)
    {
        return strategy.Direction.Equals("long", StringComparison.OrdinalIgnoreCase) ||
            strategy.Direction.Equals("long_short", StringComparison.OrdinalIgnoreCase) ||
            strategy.Direction.Equals("both", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetRedVolumeRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        if (!strategy.EntryRules.RejectFallingPriceRisingVolume)
        {
            return null;
        }

        if (signal.PriceLogSlope is null || signal.VolumeLogSlope is null)
        {
            return "red_volume_check_unavailable";
        }

        if (signal.PriceLogSlope.Value <= strategy.EntryRules.RedVolumeMaxPriceSlope &&
            signal.VolumeLogSlope.Value >= strategy.EntryRules.RedVolumeMinVolumeSlope)
        {
            return $"falling_price_rising_volume (PriceLogSlope: {signal.PriceLogSlope.Value:F6}, VolumeLogSlope: {signal.VolumeLogSlope.Value:F6})";
        }

        return null;
    }

    private static string? GetLogTrendRejection(StrategyDefinition strategy, TradeSignal signal)
    {
        if (strategy.EntryRules.RequireLogPriceRising)
        {
            if (signal.PriceLogSlope is null)
            {
                return $"log_price_trend_unavailable (LookbackBars: {strategy.EntryRules.LogPriceLookbackBars})";
            }

            if (signal.PriceLogSlope.Value < strategy.EntryRules.MinLogPriceSlope)
            {
                return $"log_price_slope_below_minimum (Actual: {signal.PriceLogSlope.Value:F6}, Required: {strategy.EntryRules.MinLogPriceSlope:F6}, LookbackBars: {strategy.EntryRules.LogPriceLookbackBars})";
            }

            if (strategy.EntryRules.MinLogPriceR2 is { } minPriceR2 &&
                (signal.PriceLogR2 is null || signal.PriceLogR2.Value < minPriceR2))
            {
                return $"log_price_trend_quality_below_minimum (Actual: {signal.PriceLogR2?.ToString("F2") ?? "n/a"}, Required: {minPriceR2:F2}, LookbackBars: {strategy.EntryRules.LogPriceLookbackBars})";
            }
        }

        if (strategy.EntryRules.RequireLogVolumeRising)
        {
            if (signal.VolumeLogSlope is null)
            {
                return $"log_volume_trend_unavailable (LookbackBars: {strategy.EntryRules.LogVolumeLookbackBars})";
            }

            if (signal.VolumeLogSlope.Value < strategy.EntryRules.MinLogVolumeSlope)
            {
                return $"log_volume_slope_below_minimum (Actual: {signal.VolumeLogSlope.Value:F6}, Required: {strategy.EntryRules.MinLogVolumeSlope:F6}, LookbackBars: {strategy.EntryRules.LogVolumeLookbackBars})";
            }

            if (strategy.EntryRules.MinLogVolumeR2 is { } minVolumeR2 &&
                (signal.VolumeLogR2 is null || signal.VolumeLogR2.Value < minVolumeR2))
            {
                return $"log_volume_trend_quality_below_minimum (Actual: {signal.VolumeLogR2?.ToString("F2") ?? "n/a"}, Required: {minVolumeR2:F2}, LookbackBars: {strategy.EntryRules.LogVolumeLookbackBars})";
            }
        }

        return null;
    }

    private static bool PassesTrendFilter(string trendFilter, TradeSignal signal)
    {
        return trendFilter.ToLowerInvariant() switch
        {
            "none" => true,
            "vwap" => signal.IsAboveVwap,
            "ema20" => signal.IsPriceAboveEma20,
            "ema50" => signal.IsPriceAboveEma50,
            "ema20_above_ema50" => signal.IsPriceAboveEma20 && signal.IsPriceAboveEma50 && signal.IsEma20AboveEma50,
            "sma10_above_sma20" => signal.IsPriceAboveSma10 && signal.IsPriceAboveSma20 && signal.IsSma10AboveSma20,
            "sma_stack_10_20_50" => signal.IsPriceAboveSma10 && signal.IsPriceAboveSma20 && signal.IsPriceAboveSma50 && signal.IsSma10AboveSma20 && signal.IsSma20AboveSma50,
            _ => throw new NotSupportedException($"Unsupported trend_filter: {trendFilter}.")
        };
    }
}
