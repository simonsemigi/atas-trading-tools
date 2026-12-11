# Zone Order Entry: chart idea to risk-sized order in one click

A C# indicator for ATAS and a Python order bridge turn a zone drawn on the chart into a risk-sized pending order in MetaTrader 5. Own product, in daily use with real money.

| Metric | Value |
| --- | --- |
| Steps to place an order | ~5 manual steps → 1 click (draw a zone, check the plan, SEND) |
| Manual calculation | none – lot size from the stop distance and the broker's own contract data |
| Audit trail | every preview and order logged, including rejected ones with the reason |

## The problem

I read the market on futures charts (NQ) in ATAS, but my broker executes on CFDs in MetaTrader 5 (US100). Every trade meant reading the levels in ATAS, switching to MT5, working out the lot size for a fixed dollar risk and typing entry, stop and target. All of it under time pressure, where a typo or a wrong lot size costs real money.

The futures contract and the CFD also trade at different prices (basis), so a level from the chart is a different number in MT5. One futures contract is not one CFD lot, and fees stayed invisible until after the trade.

## Alternatives I considered

| Option | Why not, or not alone |
| --- | --- |
| Trade from MT5 directly | MT5 charts lack the order-flow data (footprint, volume profile) I decide on, so the analysis stays in ATAS and the switching remains. |
| Position-size calculator or spreadsheet | Removes the maths, not the switching and retyping: still several manual steps at the worst possible moment. |
| Expert Advisor inside MT5 only | Would still need the levels from ATAS. The decision is made on the ATAS chart, so the input has to come from there. |
| Fully automated execution | Not the goal: the decision stays mine. The tool should remove friction and errors, not judgement. |

## Why this solution

- **Input where the decision is made.** Shift + drag a zone on the ATAS chart; the side and the stop follow from the last close and the zone height.
- **A small local service (the bridge) owns all the rules; the indicator only draws.** Lot size comes from the target symbol's own contract data, never hard-coded, and is rounded down so the risk is never exceeded. Guardrails return a reason instead of sending: below minimum, above a cap, stop too close for the broker, duplicate order within 2 s.
- **Preview before send.** The plan (side, lots, entry, stop, real risk, fees as % of risk) is drawn next to the zone. Nothing goes out without SEND, moving a stop waits for Enter, and a dry-run mode allows safe practice.
- **Basis handled visibly.** Lines sit where the level really is on the futures chart, while labels show the exact MT5 price that will be sent. Above a 3 % difference it refuses to convert and says so.
- **Trade management from the same chart.** Once the trade is open, its entry, SL and TP from MT5 are drawn as lines on the ATAS chart with the P/L at each level. Dragging the SL or TP line moves it in the open position; nothing is sent until I confirm with Enter, and the confirmation shows the exact MT5 price. Dragging from the entry line adds a missing SL or TP, but never silently overwrites an existing one.

Stack: C# (.NET, ATAS SDK), Python (HTTP service, MetaTrader5 package), unit tests with a mocked MT5, DuckDB log. The bridge listens on localhost only and requires a token.

## What I would do differently

- **Design the shared broker connection first.** MT5 allows one connection per process and my stop-loss guard already used it, so one shutdown killed both. A shared, reference-counted gateway fixed it later; it should have been the starting point.
- **Test against the live terminal earlier.** One MT5 bug could not show up in unit tests at all. A small read-only check against the real terminal now guards it.
- **Show costs from version one.** Fees came later, yet on tight crypto stops they eat a large part of the risk – exactly what you need to know before the click.
- **Define the contract between the two sides explicitly.** A schema shared by C# and Python beats matching field names by hand in two languages.
