# Backtest Controlling (ATAS)

Pošle data grafu do dashboardu, když uděláš snímek. Snímky najdeš v dashboardu
v záložce **Journal → backtest_controlling**.

## Instalace

1. Spusť `build.bat`. Zkompiluje DLL a zkopíruje ji do `%APPDATA%\ATAS\Indicators`,
   odkud ji ATAS načítá. Běžící grafy se tím přenačtou.
2. V ATASu klikni ve stavovém řádku hlavního okna na reload knihoven.
3. Přidej indikátor **Backtest Controlling** na každý graf, ze kterého chceš data.

## Ovládání

- **Ctrl+Alt+S** kdekoliv: v ATASu, DeepCharts, heatmapě. Klávesa je globální a změníš ji
  v záložce backtest_controlling. Mimo ATAS vyfotí dashboard všechny monitory a každý graf
  s tímhle indikátorem pošle svoje data. S ATASem v popředí platí totéž co SNAP pro graf,
  nad kterým byla naposled myš.
- **SNAP** uprostřed horní hrany grafu: snímek jen grafů se stejným symbolem jako tenhle
  graf. Data i obrázky jen jejich oken, ne celých monitorů.
- Vedle tlačítka uvidíš výsledek, třeba `#12: 812 svíček, 2 pozice ✓ · čekám na ticky…`
  a pak `#12: 812 svíček, 153 220 tiků ✓`. Když dávka tiků nedojde, indikátor ji zkusí
  ještě dvakrát a při chybě napíše skutečný důvod (timeout, výjimka).

## Co se ukládá (pro každý graf)

| soubor | obsah |
|---|---|
| `chart.json` | instrument, timeframe, viditelný úsek (čísla svíček i časy v UTC), tick size |
| `bars.parquet` | svíčky: viditelné a k tomu `BarsBefore` zpět (default 300). OHLC, objem, bid/ask, delta, max/min delta, počet tiků, `visible` |
| `footprint.parquet` | viditelné svíčky po cenách: `bar, t, price, bid, ask, vol` |
| `ticks.parquet` | ticky viditelného úseku: `t, p, v, s` (1 nákup agresorem, −1 prodej), `tr` (pořadí složeného obchodu) |

Pro celý snímek navíc `positions.json`: pozice nakreslené nástrojem **long/short**, které
zasahují do viditelného úseku — směr, vstup, SL, TP, RR, čas boxu a výsledek (`outcome`:
TP, SL, otevřená, nevyplněno, nejasné), který dashboard spočítá ze svíček a tiků snímku.
Oficiální SDK kresby indikátoru nedává, čtou se reflexí z grafu; když to nová verze ATASu
rozbije, snímek jde bez pozic a stav vedle tlačítka řekne proč.

Čas `t` je UTC s přesností na mikrosekundy. Ticky se berou nejvýš `MaxTickHours`
(default 8 h) zpět od konce viditelného úseku.

Čtení v Pythonu: `duckdb.sql("SELECT * FROM '<snapshots>/**/ticks.parquet'")`.

## DeepCharts

DeepCharts indikátorům zakazuje síť, soubory i vlákna, takže data z jeho grafu poslat nejde.
Klávesa v DeepCharts uloží screenshot. Když běží Heatmap Recorder v ATASu, přidá i obchody
z jeho nahrávky. Pozice long/short z DeepCharts do snímku nejdou: workspace je v cloudu,
lokální `.xmle` jsou šifrované a ukládají se jen ručně, a API indikátorů k uživatelským
kresbám nepouští. Zůstávají jen na screenshotu.
