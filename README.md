# ATAS trading tools

Three indicators for the [ATAS X](https://atas.net) order-flow platform that I built because the platform
did not have what I needed as a trader. I use all three every day with real money.

| Tool | Problem it solves | Status |
|---|---|---|
| [**Zone Order Entry**](ZoneOrderEntry/) | Placing a risk-sized order from the chart to a MetaTrader 5 broker took several manual steps and a calculator. | daily use |
| [**Backtest Controlling**](BacktestControlling/) | A screenshot is not enough to review a trade later – the data behind the chart is lost. | daily use |
| [**Candle Strength**](CandleStrength/) | A candle's colour says where it closed, not who was pushing price and who was absorbed. | daily use, unit-tested |

Each folder has an English README (problem → solution → how it works); Backtest Controlling and Candle Strength
also keep the original Czech documentation (`README.cs.md`). Zone Order Entry and Backtest Controlling also have a one-page
`CASE_STUDY.md`: alternatives considered, why this design, and what I would do differently. Code comments are in Czech,
except Zone Order Entry, which is fully in English.

## How I work

- **Problem first.** Every tool started as a concrete daily pain in my own trading, written down as requirements
  before any code.
- **Test in real use, then iterate.** The tools run in my trading every day; each version comes from something
  that did not work under pressure.
- **Verify, don't assume.** The ATAS SDK is partly undocumented, so behaviour that matters (mouse and keyboard
  API, drawing objects, price rounding) was verified by reflection and on live charts, and the findings are
  written next to the code.

## Build

Requires the .NET 10 SDK and an ATAS X install (its DLLs are referenced, not redistributed).

```
dotnet build ZoneOrderEntry/ZoneOrderEntry.csproj -c Release
dotnet build BacktestControlling/BacktestControlling.csproj -c Release
dotnet build CandleStrength/CandleStrength.csproj -c Release
cd CandleStrength/tests && dotnet run          # unit tests of the calculation
```

The SDK path defaults to `C:\Program Files\ATAS X`; on macOS pass
`-p:AtasXSdk="/Applications/ATAS X.app/Contents/MonoBundle"`. Copy the built DLL to the ATAS X `Indicators`
folder and reload indicators in ATAS.

Zone Order Entry talks to [ZOE Bridge](https://github.com/simonsemigi/zoe-bridge), a free Windows app that
connects it to MetaTrader 5. Backtest Controlling talks to a local snapshot service that is part of my private
trading dashboard. The HTTP contracts are described in their READMEs.
Candle Strength is fully standalone.

## License

MIT. Not affiliated with ATAS. Trading involves risk; use at your own responsibility.
