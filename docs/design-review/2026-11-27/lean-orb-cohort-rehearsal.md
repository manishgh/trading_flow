# October ORB 1.2.0 Group 2 archived comparison

On November 27, 2026, the local QuantConnect LEAN engine replayed the published October portfolio from plan 77. The five symbols were BKSY, BXDC, MRVL, OUST and PATH. The primary comparison uses plan 63064, which requires its own prepared snapshot and published Group 2 result.

The two engines matched all 40 accepted signals on direction, reference price, time and requested shares. All 80 fills matched on source bar, side, quantity, price and full recorded fee. Each engine closed 40 trades. Cash and equity matched to the cent in all 22 sessions. The October portfolio opened at $10,000 and closed flat at $9,666.315356, with a realized return of −3.34% after $83.13 in fees.

Both engines sold 59 OUST shares at $41.56839 on October 8 and charged $1.077974. TradingFlow recorded an exit at 09:50 New York because the actual entry exceeded the position limit. The independent model sent that condition through its stop-loss branch and recorded the exit at 09:55. The same price on this candle gives the same cash outcome. The execution paths can produce different results on another candle.

The verified TradingFlow snapshot supplied 16,377 regular-session five-minute rows and 1,066 daily rows including warm-up. Parsed timestamps and OHLCV matched across ingestion. Three absent regular-session intervals had separate quiet-interval evidence. Prices already reflected the saved adjustment policy. Both engines used the saved 10 bps slippage, side-specific fees and participation settings. VIX was excluded.

The archived strategy used a retrospectively selected stock list. This comparison covers accepted signals, fills and daily closing balances. Rejected hypotheses, actual intrabar price paths and historical short borrow remain unverified. The archived publication does not identify its original TradingFlow executable build.

## Reproduction identifiers

| Record | Value |
| --- | --- |
| Archived book | `4a7f27b9d9013bdb3d4c5cb639f3beb5` |
| Prepared request SHA-256 | `1356fb9525cb16cf53d4fca42919099315ee57c4c58c0cde8c985b769c2b069e` |
| Snapshot SHA-256 | `787a60b8f33807532c1569189077a34ddc94bcfcde24acf2c9c9df0bdfd5ac2d` |
| Published TradingFlow result SHA-256 | `3c4ae8af46033c7d6adc35487bc7d91c91f3d90ab2883c5271a2bb22931bce57` |
| LEAN package | QuantConnect.Lean 2.5.18257 |
| Independent algorithm DLL SHA-256 | `1906086e4b3913a29c6799600266c30570c8d9bd2eef4a5b0c487b941a05c8c2` |
| trade-reconciliation.json SHA-256 | `967101acfa12fa9649cb49617b7916ed6af7e6311ec2c1496e27ea8e42b2b660` |

The local run directory is `C:\Users\manis\Documents\Codex\2026-11-23\c\outputs\lean-orb-group2\archived-group2`. Its receipt records the actual engine, algorithm, reference and output file digests. [Replay instructions](../../../tools/research/LeanOrbComparison/README.md)
