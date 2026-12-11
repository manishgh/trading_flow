# UI Operator Runbook

This runbook describes the implemented web and Android navigation. It does not replace broker,
incident, kill-switch, or disaster-recovery procedures.

## Web

- **Desk (`/Desk`, `/Wishlists`)**: monitor the selected stock group (including Market Predictor advisory cohorts `mp:sp500`, `mp:midcap_liquid`, `mp:catalyst_earnings` when configured), Macro 2-of-3 posture banner, landmine badges, live quotes, eligibility, signals, and watchlist-wide news, and manage watchlists and saved Finviz screen presets. Selecting a symbol adds its decision, model, and news evidence without hiding the watchlist feed.
- **Trading (`/Orders`, `/OrderTicket`, `/Paper`, `/PaperJob`)**: inspect broker positions, protection state, durable order lifecycle state, and authorized paper runs. On `/OrderTicket`, long tickets also display the advisory Market Predictor Gap Guard and landmine warning panel (`/api/v1/orders/guardrail`); it never alters ticket prices or bypasses server checks. Closing or opening a position is always a separate reviewed action.
- **Research (`/Strategies`, `/Backtests`, `/Audit`)**: browse the immutable strategy catalog (active recipes, paper-ready sleeve candidates, authorization grants), configure and run wishlist-backed or frozen-screen backtests with strictly monthly MTM/Realized performance matrices, and inspect decision-tree audits.
- **Catalysts (`/Earnings`, `/News`)**: monitor today/tomorrow earnings schedules, post-release reactions, and news sentiment assessments.
- **System (`/Operations`, `/AccountLossReview`)**: inspect subsystem health (Alpaca, FinBERT, entry blocks), scheduled Finviz captures, offline research screen builds, two-step 5m bar collections, and admin account-loss guard reviews.

Trade Desk rows do not submit orders. To buy, select a symbol, open **Review protected buy**, review
the server-calculated quantity, quote, spread, session, stop, target, and expiry, then confirm only if
the server still exposes the confirmation command. A blocked review is final for that ticket; correct
the reported condition and create a new review.

## Android

- **Watch**: compact wishlist candidates and current state.
- **Positions**: open positions, P/L, and protection state.
- **Activity**: strategy signals, system notifications, and durable order/fill lifecycle with explicit
  filters.
- **More**: secondary research, earnings, news, automation, settings, and paper-operation
  destinations.

Open a watch item to reach Symbol Detail. Prediction evidence is advisory and separate from the
TradingFlow decision. A paper buy uses the same reviewed-order API as the web ticket.

## State And Safety

- Paper/live environment, connection, freshness, and blocked states are text labels, not color alone.
- Browser lists and monitoring rows are read-only unless an explicit review workflow is opened.
- Refresh or stream failures leave an explicit stale/disconnected state; they do not imply eligibility.
- The UI must never bypass strategy, admission, sizing, broker, session, or protection controls.
- Physical Android TalkBack and Accessibility Scanner checks remain release gates before deployment.
