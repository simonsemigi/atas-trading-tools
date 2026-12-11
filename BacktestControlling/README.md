# Backtest Controlling

> Case study – problem, alternatives, decisions and lessons: [CASE_STUDY.md](CASE_STUDY.md) · [PDF](../docs/CaseStudy_backtest_controlling.pdf)

**One hotkey saves the whole market moment – screenshots plus the data behind every chart – for later review.**

## Problem

When I review a trade or a setup a week later, a screenshot shows what the chart looked like, but not the
numbers: the footprint, the ticks, where exactly my positions were. Re-loading that history in the platform is
slow and on my data plan often impossible.

## Solution

- A global hotkey (or the **SNAP** button on a chart) starts a snapshot. A local service takes screenshots and
  every chart with this indicator sends its data for the visible range:

  | file | content |
  |---|---|
  | `chart.json` | instrument, timeframe, visible range (bar numbers and UTC times), tick size |
  | `bars.parquet` | candles of the visible range plus `BarsBefore` earlier ones: OHLC, volume, bid/ask, delta, ticks |
  | `footprint.parquet` | visible candles by price: bid, ask, volume |
  | `ticks.parquet` | trades of the visible range: time (UTC, µs), price, volume, aggressor side |

- **Positions drawn with the long/short tool** are included with entry, SL, TP and the outcome (TP, SL, open,
  not filled, unclear) evaluated from the snapshot's own bars and ticks – a candle that touches both SL and TP
  is resolved by ticks or marked *unclear*, never guessed.
- **Snapshot of one market only:** from a chart, only charts of the same symbol are captured, and the
  screenshots are of those chart windows, not whole monitors.
- Robust transfer: ticks go in batches, a failed batch is retried with the same sequence number, and the status
  next to the button shows the real reason of a failure (timeout, exception).

## How it works (the interesting part)

The official SDK does not expose user drawings to indicators, so positions are read **by reflection** from the
chart's internals, searching by type names because member names are obfuscated. If an ATAS update breaks it,
the snapshot is still taken without positions and the reason is written to `chart.json`. Prices come from
the `True…Price` fields (the plain ones are in a different scale – verified on live positions).

## Result

Every interesting moment becomes a dataset I can query with DuckDB/pandas and replay in an interactive chart
in my dashboard, so trade reviews are based on data, not memory.

The receiving service (`127.0.0.1:8788`) is part of my private dashboard.
