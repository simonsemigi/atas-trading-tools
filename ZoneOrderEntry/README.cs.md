# ZoneOrderEntry — ATAS indikátor pro Order Bridge

Shift+drag v grafu nakreslí zónu. Indikátor z ní spočítá stranu, vstup a SL, pošle to na
Order Bridge v dashboardu (`http://127.0.0.1:8787`), který dopočítá lotáž na fixní risk
a založí pending order v MT5.

## Build

```
build.bat
```

Přeloží (`dotnet build -c Release`), zkopíruje DLL do `Documents\ATAS\Indicators`
(cesta přes `[Environment]::GetFolderPath('MyDocuments')`, takže funguje i s OneDrive
redirectem) a odblokuje soubor. Potom **restartuj ATAS úplně, i z tray**, a přidej
indikátor „Zone Order Entry".

SDK DLL jsou vendorované v `libs\` (`ATAS.Indicators`, `OFT.Core`, `OFT.Rendering`,
`OFT.Attributes`, `Utils.Common`) s `Private=false` — ke kopii do výstupu nedojde, ATAS
si je nese sám. Po aktualizaci ATASu je překopíruj z `C:\Program Files (x86)\ATAS Platform`.

## Nastavení indikátoru

| Parametr | Co s ním |
|---|---|
| **Token** | zkopíruj z tabu *Order Bridge* v dashboardu — bez něj bridge vrací 403 |
| URL bridge | nech `http://127.0.0.1:8787`, pokud jsi neměnil port |
| Symbol pro bridge | prázdné = název instrumentu z grafu; mapování na MT5 symbol se dělá v dashboardu |
| SL = násobek výšky zóny | default 2 (SL = 2 × h), podle zadání |
| Varovat, když fees > % risku | default 25 — řádek s poplatky zčervená, když sežerou víc než tolik % R |
| **Kreslit pozice z MT5** | default zapnuto — čáry vstupu, SL a TP z `/state` |
| Jak často se ptát (ms) | default 1500. Pod 500 to nejde; snímek se v mostu stejně cachuje 0,7 s |
| **Max basis pro přepočet (%)** | default 3. Nad tolik se poloha nepřepočítává (viz níž) |
| Tahat SL/TP myší | default zapnuto; vypnutím zůstanou čáry jen na čtení |
| Čára vstupu / SL / TP | barvy |

## Ovládání

- **Shift + levé tlačítko + tažení** = zóna. Rohy se drží jako (bar, cena), takže zóna
  jede se scrollem grafu.
- Po puštění: `top`/`bot`, `h = top − bot`, poslední Close.
  - Close **nad** zónou → `buy`, vstup = `top` (limit pod trhem, `entry_offset` záporný)
  - Close **pod** zónou → `sell`, vstup = `bot`
  - Close **v** zóně → „cena v zóně", nic se neposílá
- Hned se pošle `POST /preview`. Odpověď (strana, lotáž, vstup, SL, skutečný risk) se
  vykreslí u zóny. **`ok=false` → `reject_reason` červeně** — je to jediná zpětná vazba
  na grafu, bridge nic neodeslal.
- **[SEND]** vedle zóny = stejný payload na `/order`. Po úspěchu se zóna zamkne (zlatý
  okraj, `ODESLÁNO #ticket`) a další Shift+drag ji nepřepíše.
- **Esc** = zóna pryč, odemčeno. **Pending order v MT5 tím nezmizí** — na to je FLAT ALL
  v dashboardu.

### Čáry pozic z MT5 a tahání SL/TP

- Indikátor se sám ptá mostu na `/state` a kreslí **vstup** (čárkovaně), **SL** a **TP**
  každé pozice i pendingu na symbolu grafu. Popisek vpravo nese cenu **v MT5** a P/L na té
  úrovni (počítá ho MT5 sám). `⚙` u ticketu = order z mostu (`magic 777`).
- **Tah za čáru SL nebo TP** (bez Shiftu) ji posune. Pustit myš **neodesílá** — ukáže se
  rámeček s cenou, která odejde, a čeká na **Enter** (nebo klik na **OK**). **Esc** zruší.
- **Tah ze čáry vstupu** zakládá chybějící úroveň: na ztrátové straně SL, na ziskové TP.
  Na stranu, kde úroveň už je, se ze vstupu tahat nedá — ta se tahá za svou vlastní čáru,
  aby se existující SL tiše nepřepsal.
- V **dry-runu** mostu se tah jen naplánuje a neodešle; rámeček to řekne. Nácvik tedy
  nehne ostrou pozicí.
- Lišta vpravo nahoře: účet, počet úrovní a **aktuální basis v %**.

### Proč je cena na čáře jiná než na grafu

V ATASu obchoduješ futures (NQ), v MT5 je to CFD (US100.cft). Nesou basis, takže netisknou
stejné číslo. Čára se proto kreslí na **poloze**, kde ta úroveň na grafu opravdu je:

```
poloha v grafu = cena_MT5 × ratio        ratio = Close grafu / střed kotace MT5  (EMA 0,3)
cena_MT5       = cena_grafu / ratio      zaokrouhleno na tick MT5 symbolu
```

Popisek i potvrzení ukazují **cenu v MT5** — to je to, co se pošle; cena v grafu je
v rámečku jen pro orientaci. Ratio se přepočítává při každém překreslení z poslední svíčky
a poslední kotace, takže sedí i když se basis během dne mění.

Když rozdíl přeroste **Max basis pro přepočet**, přepočet se vypne (čáry jsou pak na
surové ceně z MT5) a lišta zčervená s `basis > X % → NEPŘEPOČÍTÁVÁM`. Default 3 % je
z dashboardu; u ropy může být basis větší kvůli contangu — pak si to zvedni, ale nejdřív
se na to číslo v liště podívej, protože velký basis může taky znamenat, že máš
v mapování jiný instrument.

## Přepočet na kontrakty

Když je symbol v mapování dashboardu s poměrem (NQ → US100.cft, 20 lotů na kontrakt),
ukáže se v panelu u zóny vedle lotáže i přepočet: `12,5 lot   = 0,625 NQ`. Lotáž, která
jde do MT5, je ta první — poměr slouží jen k tomu, abys viděl velikost v jednotkách,
ve kterých uvažuješ.

## Poplatky

Pod riskem je řádek s očekávanými poplatky, které spočítá bridge. Skutečný výstup pro
BTCUSDT, risk 500, SL 400 bodů (1,25 lotu):

```
fees  ~63,36 = 12,7 % R   při SL −563,36
swap/noc  −81,44
```

- **fees** = komise na vstupu (limit na `entry`) + na výstupu na SL. Sazbu bere bridge
  z historie dealů účtu v MT5 — kolik broker opravdu strhl (krypto 0,0325 %,
  indexy 0,005 % z objemu, každá strana). Nic se nehádá ani nenastavuje.
- **% R** = kolik z risku poplatky sežerou, **při SL** = risk + poplatky, tedy skutečná
  ztráta, když to vezme SL. Lotáž se poplatky nemění.
- Nad hranicí *Varovat, když fees > % risku* je řádek červeně — úzký SL na kryptu umí
  sníst velký kus risku jen na komisích.
- **swap/noc** jen u krypta, kde je vzorec ověřený na historii účtu; u indexů a zlata
  chybí.
- `fees ? (bez historie komisí pro …)` — symbol ani jeho skupina v MT5 ještě neměly
  žádný deal, sazbu není z čeho vzít.

## Když něco nejde

- `appka neběží` — dashboard nebo Order Bridge server neběží (tab Order Bridge → Spustit
  server).
- `bridge neodpověděl do 3 s` — server visí; koukni do panelu.
- `neplatný token` — token v indikátoru ≠ token v dashboardu.
- `MT5 není připojené` — most se připojuje sám při spuštění serveru; tahle hláška
  znamená, že neběží terminál MetaTrader 5 nebo není přihlášený k účtu.
- `symbol nenalezen v MT5 — zkusil jsem: …` — vypíše, pod jakými jmény hledal. Přípona
  brokera (`.cft`) se doplňuje automaticky, jinak přidej řádek do mapování v dashboardu.
- Zóna se nekreslí — drag bez Shiftu je normální posun grafu; Shift musí být stisknutý
  před kliknutím.
- `neznámý endpoint` u `/state` — běžící dashboard má starší kód než most s `/state`.
  Restartuj appku.
- Čáry pozic nejsou vidět, i když pozice v MT5 je — zkontroluj lištu vpravo nahoře.
  `nic otevřeného` znamená, že most na tomhle symbolu nic nenašel: nejspíš sedí symbol
  z grafu (`NQ 12-26`) jinak než mapování; vyplň *Symbol pro bridge*.
- Čáry leží očividně vedle — koukni na basis v liště. Při `NEPŘEPOČÍTÁVÁM` je buď opravdu
  velký, nebo je v mapování jiný instrument.
- Tah za SL nejde — *Tahat SL/TP myší* musí být zapnuté a zasáhnout se musí do ±5 px.

## Technicky

- `System.Text.Json`, ne Newtonsoft (ATAS má vlastní verzi).
- Jeden statický `HttpClient` na DLL, timeout 3 s. Volání `_ = Task.Run(async …)`,
  nikde `.Result` / `.Wait()`.
- Odpověď v `volatile` polích, po doručení `RedrawChart()`. `_inFlight` brání tomu, aby
  drag generoval desítky requestů; preview dokreslený během běžícího requestu se pošle
  hned po něm. Každá zóna má číslo generace — odpověď na starou zónu se zahodí.
- Lotáž se formátuje bez zaokrouhlení na celé (crypto: klidně desítky milionů).
- Pole poplatků v `BridgeResponse` mají `[JsonPropertyName]` podle `COST_KEYS`
  v `order_bridge/service.py` — přejmenování na jedné straně = prázdný řádek na druhé.
- `/state` se pollu ve **vlastní smyčce** (`OnInitialize` → `Task.Run`, ukončuje ji
  `OnDispose` přes `CancellationTokenSource`), ne z `OnRender`. Na zavřeném trhu se
  nekreslí, a čáry pozic mají být aktuální i tak. Timeout `HttpClienta` hodí
  `TaskCanceledException`, která dědí z `OperationCanceledException` — proto se náš cancel
  odlišuje `when (tok.IsCancellationRequested)`, jinak by timeout splynul s vypnutím.
- Hit-test čar jde proti seznamu `_targets`, který plní `OnRender` — tedy proti tomu, co je
  skutečně na obrazovce, ne proti přepočtu z ceny. Stejný vzor jako `_sendRect` u SEND.
- Tah za čáru je v `ProcessMouseDown` **před** zónou, ale jen bez Shiftu, takže se se zónou
  nepotkají. Proto je tahle věc v témhle indikátoru a ne ve druhém: dva indikátory by si
  oba sahaly na `ProcessMouseDown` a rozhodovalo by pořadí na grafu.
- Pole v `StateItem` mají `[JsonPropertyName]` podle `mt5_snapshot()` v
  `order_bridge/service.py`. `price` je vstup, `sl`/`tp` nula = úroveň chybí (ne null),
  `step`/`digits` jsou tick a desetinná místa **MT5** symbolu a `vpt` hodnota bodu pro
  odhad P/L při tahu.

## ATAS X na Macu (MT5 zůstává na Windows)

Build `atasx/ZoneOrderEntry.AtasX.csproj` (`dotnet build -c Release` v `atasx/`) → DLL do
`~/Library/Application Support/ATAS/Indicators` (jen když ATAS X neběží).

Bridge běží v dashboardu na Windows u MT5 a Mac na něj jde přes **Tailscale**: na Windows
`tailscale serve --bg --tcp 8787 tcp://localhost:8787` — port je vidět jen z vlastních
zařízení v tailnetu, do LAN ani na internet nic. Bridge dál vidí jen loopback a chce token,
všechny pojistky jsou na Windows. Výchozí *URL bridge* v ATAS X je
adresu mostu v tailnetu (`http://<stroj>.<tailnet>.ts.net:8787`); **Token** zkopíruj z tabu Order Bridge
na Windows do nastavení indikátoru.

Na Windows musí běžet dashboard s **puštěným tabem Order Bridge** (sám se nestartuje).
Nejdřív zkoušet v **DRY-RUN** (přepínač v tabu) — lišta v grafu ho ukazuje.
Když Windows spí nebo tailnet nejede, lišta napíše „bridge nedostupný" a nic neodejde.
Vypnutí přístupu z Macu: na Windows `tailscale serve --tcp=8787 off`.
