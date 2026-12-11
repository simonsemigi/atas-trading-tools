# Backtest Controlling: one hotkey saves the whole market moment

One hotkey saves screenshots plus the data behind every open chart – candles, footprint, ticks and my drawn positions with their outcome – so a trade can be reviewed later on data, not memory. Own product: a C# indicator for ATAS and a local Python service in my dashboard.

| What one snapshot holds | Format |
| --- | --- |
| Screenshots of the chart windows (or all monitors) | PNG |
| Candles of the visible range + history before it: OHLC, volume, bid/ask, delta | Parquet |
| Footprint: volume by price for every visible candle | Parquet |
| Ticks: every trade with UTC time (µs), price, size, aggressor side | Parquet |
| Long/short positions drawn on the chart, with outcome (TP, SL, open, not filled, unclear) | JSON |
| My note and a link to the snapshot folder | dashboard + JSON |

## The problem

When I review a trade or a setup a week later, a screenshot shows what the chart looked like, but not the numbers: the footprint, the individual trades, exactly where my entry, stop and target were. Without them a review turns into storytelling after the fact.

Loading that history again in the platform is slow. I trade on two platforms (ATAS for crypto and NQ, DeepCharts for NQ), so the moment worth reviewing is spread across several windows and tools.

## Alternatives I considered

| Option | Why not, or not alone |
| --- | --- |
| Screenshots only | Fast, but no numbers behind the picture – exactly what a data-based review needs. |
| Market replay in the platform | Replays the market, but not my positions, notes and the exact moment I wanted to keep. |
| Reading positions through the official SDK | The SDK gives indicators only horizontal lines, not the long/short position tool, so positions are read by reflection from the chart's internals. |
| The same data from DeepCharts | Its indicator sandbox forbids network, files and threads, and its saved workspaces are encrypted – I chose not to work around either. DeepCharts snapshots get screenshots, positions detected in the image and values I fill in. |

## Why this solution

- **One action, no friction.** A global hotkey (or the SNAP button on a chart) works from any platform, so capturing a moment costs nothing in the middle of a trade.
- **Only the market I am looking at.** A snapshot from a chart takes only charts of the same symbol, and screenshots of those chart windows rather than whole monitors – a ZEC snapshot does not pick up an open NQ chart.
- **Positions are evaluated from the snapshot's own data, never guessed.** The service finds the first touch of the entry, then what came first, TP or SL. A candle that touches both is resolved by ticks, or marked unclear.
- **Robust transfer.** Ticks go in batches; a failed batch is retried with the same sequence number, and the status next to the button shows the real reason of a failure.
- **Graceful degradation.** If an ATAS update breaks the reflection, the snapshot is still taken without positions and the reason is written next to the data.
- **Open formats and a viewer.** Parquet and JSON in a plain folder can be queried with DuckDB or pandas; the dashboard opens any snapshot in an interactive chart where positions can be edited and re-evaluated.

Stack: C# (.NET, ATAS SDK, reflection), Python (local HTTP service, Parquet, DuckDB), interactive chart in a web view. The service never touches the database from its threads – it writes files and hands messages to the UI.

## What I would do differently

- **Treat “now” explicitly.** The indicator assumed the last candle on the chart was live, so a chart scrolled into the past got a tick window from the wrong day. A clear live/historical check belongs in version one.
- **Fix the data schema up front.** .NET writes 102.0 as 102, so a batch of round prices came out as integers and broke merging with the rest. An explicit schema per column avoids this class of bugs.
- **Isolate the fragile part.** Reading positions by reflection depends on ATAS internals. It is already wrapped so a failure only drops positions, but I would keep it in its own small module with its own check from the start.
