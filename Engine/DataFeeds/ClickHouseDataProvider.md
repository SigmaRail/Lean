# ClickHouse Bar Provider Intent

## Purpose

This provider is the **bar** layer for LEAN integration with ClickHouse. It serves
US equity daily bars and the factor files LEAN needs to apply splits and dividends.
`ClickHouseMapFileProvider` serves the matching map files.

LEAN's daily equity feed requires a zip-shaped stream (`ticker.csv` inside
`ticker.zip`). That zip is a **transport format**. ClickHouse emits the CSV
lines; C# wraps them as a one-entry zip for `ZipDataCacheProvider`.

## Important separation of concerns

This provider should **not** be used for universe screening.

That job belongs to the universe-selection classes under:

- `Lean/Common/Data/UniverseSelection/`

Bars are read from **`daily_prices`** (Sharadar SEP + SFP, narrow
ReplacingMergeTree, read with `FINAL`). Do not hydrate from L7
`screener_price_tech_daily` (wide, costly `FINAL`) or from `daily_metrics`
(split-adjusted only). Screening stays on L7 via `/v1/universe/run`.

## Price basis: raw bars, LEAN applies corporate actions

SigmaRail ADR 0015: orders, fills and positions use raw (as traded) prices.

- close = `closeunadj`;
- open, high, low = Sharadar split-adjusted value × that session's `closeunadj / close`;
- volume = split-adjusted volume × `close / closeunadj` (shares as traded).

Algorithms use `DataNormalizationMode.Raw`, so LEAN must emit Split and Dividend
events itself. They come from factor files:

- `equity/usa/factor_files/{ticker}.csv` is built from Sharadar `actions`
  (`split`, `dividend`) for the bar range and served through `Fetch`, so the stock
  `LocalDiskFactorFileProvider` reads it.
- A row sits on the last session before each ex-date and carries the cumulative
  price and split factors for that session and earlier; its reference price is that
  session's raw close. The file ends with `20501231,1,1,0`.
- A split row uses the declared ratio (`value` 2 = 2-for-1, split factor 0.5).
- Sharadar restates each dividend to today's share basis (divided by every later
  split), so the raw dividend is `value` × the product of later split ratios; the
  price factor is `(reference - dividend) / reference`.

Why actions rather than price ratios: the declared ratios are exact. `close` is
rounded to three decimals, so `closeunadj / close` drifts (NVDA 2021-07-15:
40.0005 for a cumulative 40), and `closeadj` ratios are noisier still. The bar
conversion still uses the per-session `closeunadj / close` ratio, which keeps
open/high/low on the same basis as the exact raw close.

Known limits:

- LEAN rounds each dividend distribution to cents (`Dividend.Create`, 2 decimals),
  and Sharadar's restated dividend values carry about five decimals.
- Only `split` and `dividend` actions are applied. Spinoffs, stock-for-stock
  acquisitions and `adrratiosplit` (not part of Sharadar's `close` adjustment) are
  not modeled.
- A split and a dividend with the same ex-date are combined on one row; that case is
  not verified against Sharadar data.

## Map files

`ClickHouseMapFileProvider` (config `map-file-provider`) builds one map file per
ticker from Sharadar `tickers` (SEP/SFP rows): first price date, and the last
price date when delisted (LEAN then emits a delisting) or 2050-12-31 otherwise.
Ticker changes are not mapped: Sharadar keys a security's full history by its
current ticker, so `daily_prices` has no rows under old tickers. If `tickers` is
missing or empty, the provider falls back to `LocalDiskMapFileProvider`.

## Intended flow

1. Python `prehydrate_tickers` calls `PreHydrate(all unique names)` **before** `AddEquity`.
2. `PreHydrate` runs large (`2000` tickers) ClickHouse queries against
   `daily_prices` and `actions`:
   `ticker IN (...) AND date BETWEEN backtest_start-pad AND backtest_end`.
   Screen-span `start`/`end` arguments are **ignored**.
3. Rows are split by ticker and stored as full-range zip envelopes and factor files in RAM.
4. Lean `Fetch("equity/usa/daily/{ticker}.zip")` and
   `Fetch(".../equity/usa/factor_files/{ticker}.csv")` are **cache hits**. Misses
   fall back to one single-ticker full-range load, which stores both.
5. `Evict` is a no-op so a still-invested name cannot lose bars.

Empty CH results return `null` from `Fetch` so `DefaultDataProvider` can try disk.
If the `actions` table is unavailable the provider logs an error once and serves
bars with event-free factor files (no splits or dividends).

## Why this exists

- Bulk load (not one query per ticker per day, not 50-name overlapping scans)
- Full-range envelopes so a 10-year hold still has bars
- TabSeparated from ClickHouse (no JSON bar path)
- no universe filtering logic mixed into this provider

## Related classes

- `ClickHouseDataProvider`
- `ClickHouseCorporateActions` (factor file construction)
- `ClickHouseMapFileProvider`
- `ClickHouseHttp`
