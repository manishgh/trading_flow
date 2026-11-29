# Candle persistence memory comparison, 29 November 2026

The interrupted Bollinger Squeeze Breakout process held 6.28 GiB of resident memory. The change reuses canonical UTC candle records and lets the local store consume the already-sorted per-symbol series by UTC-day range. It preserves timestamp revision precedence and the single archive intent for each write. Unsorted or colliding series follow the existing grouping path.

## Measurements

A deterministic 24-symbol fixture produced 221,952 five-minute and daily candles over 32 days. Each build ran in its own fresh process three times per store mode. The baseline used commit 974d5cb4. The table shows medians. Total managed allocation is cumulative during the pipeline call. Peak working set is resident process memory sampled from the operating system's high-water mark before result hashing.

| Store | Allocated MiB, before / after | Peak working set MiB, before / after | Pipeline seconds, before / after |
| --- | ---: | ---: | ---: |
| Local file store | 674.8 / 522.9 | 153.0 / 146.0 | 7.01 / 7.33 |
| Persistence disabled | 261.8 / 177.8 | 123.0 / 118.1 | 0.79 / 0.74 |

All 12 executions produced the same candle and indicator state digest, 354bc1d61b73fdb1d8c1652cb79d5e3dbf4a07198815b373e7e3899e0df1501e. The six disk-writing executions produced 1,536 identical candle files and the same aggregate relative-path and byte digest, ccd079902e99a44f1fffd9956c4e3560d62a13eea6d4eebe026daa46673dc6fa.

The published-rules decision-hour synthetic runner fixture produced three completed trades, six fills and 44 session ledger entries in both builds. All fields of the trade, fill, session and accepted-order arrays matched after mapping the three run-specific candidate IDs one-to-one and preserving their trade/fill relationships. The normalized digest is d18db0c13bfc02d135806dd2917938bed753afb1e10795468723053dd9b7188d. The focused Release test selection passed 69 of 69 cases, including persistence failure, fencing, cancellation and revision order.

The fixture does not establish the production memory peak, end-to-end runtime or strategy returns. The operator replay must measure these on the original 874-stock input and report only published economics.
