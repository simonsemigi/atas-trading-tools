# Zone Order Entry

> Case study – problem, alternatives, decisions and lessons: [CASE_STUDY.md](CASE_STUDY.md) · [PDF](../docs/CaseStudy_zone_order_entry.pdf)

**Draw a zone on the chart, get a risk-sized order in MetaTrader 5 in one click.**

## Problem

I analyse futures (NQ) in ATAS, but my broker executes on MetaTrader 5 CFDs (US100). Placing a trade meant:
read the levels in ATAS, switch to MT5, compute the lot size for a fixed dollar risk from the stop distance,
type entry, stop and target – under time pressure, with room for typos. On top of that, futures and the CFD
carry a basis, so the same level has a different price on each platform.

## Solution

- **Shift + drag** on the chart draws a zone. From the last close the indicator decides the side (close above
  the zone → buy limit at the top, below → sell limit at the bottom, inside → nothing) and the stop
  (a configurable multiple of the zone height).
- The zone is sent to a local **order bridge** (`POST /preview`), which computes the lot size for a fixed risk
  from the broker's own contract data, rounds **down** so the risk is never exceeded, and returns the plan.
  Side, lots, entry, stop, real risk and **fees as % of risk** are drawn next to the zone; a rejected plan
  (too small, too big, duplicate, stop too close for the broker…) shows the reason in red.
- **[SEND]** submits the same payload (`POST /order`); the zone locks and shows the ticket.
- **Live MT5 lines:** open positions and pending orders of the chart's symbol are drawn as entry / SL / TP lines
  with P/L at each level (`GET /state`). An open position's entry line also shows its open P/L, the same
  figure as MT5's Profit column, refreshed with every poll. Dragging a SL or TP line moves it – nothing is sent
  until you confirm with Enter, and the confirmation shows the exact price that will go to MT5 (`POST /level`).
  Dragging from the entry line creates a missing SL/TP, but never silently overwrites an existing one.
- **Basis-aware drawing:** lines are placed at `price_MT5 × ratio`, where ratio = last chart close / MT5 mid
  (EMA-smoothed), so a level sits where it really is on the futures chart while labels show the real MT5 price.
  Above a configurable basis (default 3 %) no conversion is done and the toolbar says so.

## Result

A trade goes from idea to a correctly sized pending order in seconds, without leaving the chart, and stops
and targets are managed from the same place. Every preview and order is logged by the bridge.

## Bridge contract

All requests are JSON with a Bearer token; default bridge address `http://127.0.0.1:8787`.

| Endpoint | Purpose |
|---|---|
| `POST /preview` | plan: side, lots, entry, SL, risk, fees, `ok` / `reject_reason` |
| `POST /order` | same payload, places the pending order |
| `GET/POST /state` | positions and pending orders of the symbol, tick, digits, P/L at SL/TP, MT5 quote |
| `POST /level` | move SL or TP of a position/order |

The bridge is [ZOE Bridge](https://github.com/simonsemigi/zoe-bridge) – a free Windows app (Python, MetaTrader5
package). Download `ZOE.Bridge.exe` from its
[Releases](https://github.com/simonsemigi/zoe-bridge/releases), create a token there and paste it into the
indicator settings: **Token (from ZOE Bridge)** and **Bridge URL**.
