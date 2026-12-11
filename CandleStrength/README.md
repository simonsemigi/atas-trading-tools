# Candle Strength

**Colours each candle by who was pushing price and who was absorbed – computed from the footprint delta.**

## Problem

A green candle only says it closed above its open. It does not say whether buyers were really pushing,
or whether sellers absorbed them and the close is weak. That information is in the footprint, but reading
dozens of cells per candle in real time is not practical.

## Solution

For every price level of the candle's footprint: delta = market buys at the ask − market sells at the bid.

| | Pushing | Absorbed |
|---|---|---|
| **Strength up** (below the close) | buyers below close, **+** | sellers below close, **−** |
| **Strength down** (above the close) | sellers above close, **+** | buyers above close, **−** |

- Total strength = pushing − absorbed, so absorption adds to strength.
- The candle is coloured by the ratio **(up − down) / (up + down)** on a −1 … +1 scale (green = pressure from
  below, red = pressure from above, grey = balanced). A ratio, not a difference, so quiet and busy candles are
  comparable without any threshold. The value can also be printed above the candle.
- Optional numbers at the candle (total, pushing, absorbed), configurable rows per footprint cell so the split
  matches the footprint you see.
- **Cumulative strength** (separate panel or a strip at the bottom of the chart): running sum of up − down,
  reset never or daily – shows whether pressure is building or fading.

## Design

The calculation lives in `StrengthEngine.cs` with no dependency on the platform, so it is shared by the ATAS
version and was ported to another platform (DeepCharts) unchanged. It is covered by unit tests in `tests/`
(`dotnet run`), including the edge cases: the level exactly at the close belongs to the candle body, doji
candles, row aggregation, formatting without `-0.00`.

## Result

I read the balance of a candle at a glance. I also backtested the idea honestly: on NQ the ratio turned out to
be mostly the position of the close in the range, with no standalone edge – so I use it as a reading aid,
not as a signal.
