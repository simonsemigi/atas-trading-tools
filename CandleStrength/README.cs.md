# Síla svíčky (delta)

Indikátor pro ATAS i DeepCharts. Pro každou svíčku počítá z delty po cenových úrovních jejího
footprintu, jak silně cena tlačí nahoru a jak silně dolů, a podle toho **zabarví svíčku**.

## Barva svíčky (hlavní výstup)

Porovná tlak zdola a shora: **poměr = (nahoru − dolů) / (nahoru + dolů)**, škála −1 … +1.

- +1 (všechen tlak zdola) = plná barva tlaku zdola (zelená),
- 0 (vyrovnané, nebo svíčka bez obchodů) = neutrální šedá,
- −1 (všechen tlak shora) = plná barva tlaku shora (červená),
- mezi tím plynulý přechod.

Je to poměr, ne rozdíl, takže tichá i rušná svíčka mají srovnatelnou barvu a není potřeba žádný
práh. Svíčka zavřená na samém high/low má všechny úrovně na jedné straně, a tedy plnou barvu.

- **ATAS** barví svíčku přes paintbars (jako Lower Volume Bar).
- **DeepCharts** nemá API na přebarvení svíček grafu, proto kreslí vlastní sérii ve stylu
  *CandleBody* (jen tělo) přes svíčky. Indikátor proto musí být v cenové oblasti. V nastavení
  série jde styl přepnout na celou svíčku (*Candlestick*).

## Poměr nad svíčkou (−1 … +1)

Totéž číslo, které řídí barvu, jde ukázat i jako text **nad svíčkou** — volba
*Poměr nad svíčkou*, **ve výchozím stavu zapnutá**. Když je barva na grafu špatně čitelná,
tohle je přímé odečtení: `+0.42` znamená, že 42 % převahy je na straně tlaku zdola.

Vždy dvě desetinná místa se znaménkem (`+1.00`, `-0.18`, `0.00`), takže čísla nad sebou
mají stejnou šířku a při scrollování grafu neposkakují. Hodnoty pod 0,005 se kreslí jako
`0.00`, nikdy ne `-0.00`.

Je **nezávislý na volbě „Čísla u svíčky“** — dá se nechat sám. Kreslí se nejvýš, nad
případnou silou dolů. V DeepCharts jsou obě čísla v jedné textové anotaci a ta umí jen
jednu barvu: když je poměr zapnutý, barvu určuje on.

Čísla u svíčky (níž) jsou volitelná, ve výchozím stavu vypnutá.

## Výpočet čísel

Delta úrovně = nákupy na asku − prodeje na bidu.

| | Tlačící | Absorbovaní |
|---|---|---|
| **Síla nahoru** (číslo pod svíčkou) | buyeři pod close, **+** | selleři pod close, **−** |
| **Síla dolů** (číslo nad svíčkou) | selleři nad close, **+** | buyeři nad close, **−** |

- Close nad sellerskou deltou dá zápornou hodnotu, nad buyerskou kladnou.
- Close pod buyerskou deltou dá zápornou hodnotu, pod sellerskou kladnou.
- **Celková síla = tlačící − absorbovaní**, takže absorbovaní sílu zvětšují a celková je vždy ≥ 0.
  Příklad: tlačící +197, absorbovaní −260 → celková 197 − (−260) = 457. Řádek absorbovaných
  zůstává záporný.
- **Ticků na řádek (jako footprint):** výchozí 1 = každá cena zvlášť. Když footprint skládá víc
  ticků do řádku a chceš, aby rozklad seděl s jeho buňkami, nastav stejné číslo. Delta se pak
  nejdřív sečte po řádcích a teprve potom dělí na tlačící a absorbované.
- **Úroveň přímo na close patří k tělu svíčky.** Býčí svíčka ji počítá do síly nahoru,
  medvědí do síly dolů. U doji (open = close) tělo nemá stranu, takže se nepočítá nikam.
- Hodnoty jsou absolutní, bez přepočtu na objem svíčky.

Řádky popisku: nejblíž svíčce je celková síla, za ní tlačící a nejdál absorbovaní. Každý řádek
jde vypnout zvlášť, stejně jako celá strana nad nebo pod svíčkou.

## Kumulativní síla (panel pod grafem)

Samostatný indikátor **Síla svíčky – kumulativní** ve vlastním panelu pod
grafem, jako ATR. Sčítá svíčku po svíčce **síla nahoru − síla dolů** (`Strength.Net`), v kontraktech,
takže silné objemové svíčky váží víc. Síla se počítá stejně jako u čísel u svíčky; *Kroků ceny na
řádek* nastav stejně jako v Síle svíčky. *Nulovat*: nikdy (od začátku grafu), nebo každý den.

- **ATAS:** `CandleStrengthCumulative.cs`, je ve stejné `CandleStrength.dll`. Zabere jedno ze tří
  míst na grafu; do suite nepatří (suita panel mít nemůže).
- **Pruh dole (ATAS, i v suite):** Síla svíčky má skupinu *5. Kumulativní síla (pruh dole)* —
  tatáž kumulativní síla jako čára v pruhu u spodního okraje grafu (výchozí zapnuto, 15 % výšky),
  měřítko z viditelných svíček, nula čárkovaně, barva podle znaménka, vpravo hodnota. Odsazení od
  spodního okraje, když má Auction VP v suitě vlastní pruh dole. Nezabere místo na grafu.
- **DeepCharts:** `deepchart_kum\` → samostatná `CandleStrengthCumulative.Deepchart.dll` (odmítnutí
  validátorem tak nevezme s sebou Sílu svíčky). Oblast volí uživatel: při přidání dát do vlastní
  oblasti pod grafem. Nulování podle nového dne DeepCharts (`IsNewDay`).

## Soubory

- `StrengthEngine.cs` je výpočet bez ATASu i DeepCharts, sdílený oběma verzemi.
- `CandleStrength.cs` je verze pro ATAS. Build a kopii do `%APPDATA%\ATAS\Indicators` dělá `build.bat`.
  V ATASu je pak potřeba reload indikátorů ve stavovém řádku hlavního okna.
- `deepchart\CandleStrengthDeepchart.cs` je verze pro DeepCharts. `deepchart\build.bat` ji
  zkopíruje do `Documents\Deepchart\Indicators` (sekce Personal) a zdrojáky pro portál dá do `balicek\`.
- `tests\` obsahuje testy výpočtu, spouští se příkazem `dotnet run`.

## Rozdíly mezi verzemi

Čísla:

- **ATAS** kreslí každý řádek vlastní barvou podle znaménka a celkovou sílu tučně. Odstup od
  svíčky je v pixelech. Živá svíčka se přepočítává s každým obchodem.
- **DeepCharts** kreslí přes textové anotace, jednu na každou stranu svíčky. Řádky jsou
  v jedné anotaci pod sebou a celá anotace má barvu řádku nejblíž svíčce. Odstup je v tickách.
  Kreslí se jen posledních N svíček, protože DeepCharts zpomaluje počet anotací. Detail obou
  stran je v tooltipu.
