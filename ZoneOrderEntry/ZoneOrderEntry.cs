// ============================================================================
//  ZoneOrderEntry.cs
//  Shift+drag v grafu = zóna. Z ní se spočítá vstup a SL a pošle se na
//  Order Bridge v dashboardu (http://127.0.0.1:8787), který dopočítá lotáž
//  na fixní risk a založí pending order v MT5.
//
//  Obdélník si indikátor kreslí SÁM (rohy jako bar + cena), objekty
//  z nativních kreslicích nástrojů ATASu se nečtou — ta cesta nefunguje.
//
//  Tok:
//    MouseDown (Shift+levé)  -> začátek zóny
//    MouseMove               -> druhý roh, překreslení
//    MouseUp                 -> top/bot/h, strana podle poslední Close,
//                               POST /preview  (nic se neodesílá)
//    klik na [SEND]          -> stejný payload na /order, po ok zóna zamčená
//    Escape                  -> zóna pryč, odemčeno
//
//  Vlákna: HTTP jede v Task.Run, odpověď přistává do volatile polí a pak
//  RedrawChart(). Kreslení i myš jsou na UI vlákně ATASu.
//
//  ---------------------------------------------------------------------------
//  ČÁRY POZIC Z MT5 (/state, /level)
//
//  Smyčka v OnInitialize tahá z bridge /state a kreslí pozice, pendingy a jejich
//  SL/TP přímo do grafu. Tah za čáru SL/TP = nová úroveň, Enter potvrdí, Esc zruší.
//
//  POLOHA SE PŘEPOČÍTÁVÁ, CENA NE. V ATASu jsou futures (NQ), v MT5 CFD
//  (US100.cft) — netisknou stejné číslo, nesou basis. Čára se proto kreslí na
//  `cena_MT5 × ratio`, kde ratio = poslední Close grafu / střed kotace MT5 ze
//  snímku, vyhlazené EMA. Vizuálně pak SL leží tam, kde na grafu opravdu je,
//  ale popisek i potvrzení ukazují SKUTEČNOU cenu v MT5 — to je to, co odejde.
//  Nad `BasisMaxPct` se nepřepočítává vůbec (jiný instrument nebo stará data)
//  a lišta to řekne. Stejná logika jako `basisOf` v charts/app.js v dashboardu.
//
//  Zpátky z grafu do MT5: cena_MT5 = cena_grafu / ratio, zaokrouhleno na tick
//  MT5 symbolu (`step` ze snímku) — potvrzení tedy ukazuje přesně to, co se pošle.
//
//  ---------------------------------------------------------------------------
//  ATAS X (macOS, build s ATASX): bridge běží v dashboardu na Windows u MT5 a Mac na
//  něj jde přes Tailscale (`tailscale serve --tcp 8787` na Windows, jen pro tailnet;
//  bridge dál vidí loopback a chce token). Proto jiná výchozí URL a HTTP klient přímo
//  nad sockety — nativní klient macOS by nešifrované http na cizí adresu mohl blokovat
//  (App Transport Security, ATAS X výjimku v Info.plist nemá). Barvy jsou System.Drawing,
//  klávesy z Avalonie; logika je stejná pro obě platformy.
// ============================================================================

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Control;
using OFT.Rendering.Tools;

#if ATASX
// ATAS X nemá WPF: barvy jsou System.Drawing (Cyan, Gold… jsou statické vlastnosti Color),
// klávesy z Avalonie — Enter i Escape tam jsou pod stejným jménem
using MediaColor = System.Drawing.Color;
using MediaColors = System.Drawing.Color;
using WpfKey = Avalonia.Input.Key;
using WpfKeyEventArgs = Avalonia.Input.KeyEventArgs;
#else
using MediaColor = System.Windows.Media.Color;
using MediaColors = System.Windows.Media.Colors;
using WpfKey = System.Windows.Input.Key;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
#endif

namespace AtasTradingTools
{
    [DisplayName("Zone Order Entry")]
    public class ZoneOrderEntry : Indicator
    {
        #region Parametry

        [Display(Name = "Token (z tabu Order Bridge)", GroupName = "Bridge", Order = 10)]
        public string Token { get; set; } = "";

        [Display(Name = "URL bridge", GroupName = "Bridge", Order = 20)]
#if ATASX
        // MT5 je na Windows; bridge dashboardu je odtud vidět jen přes tailnet
        public string BaseUrl { get; set; } = "http://127.0.0.1:8787";
#else
        public string BaseUrl { get; set; } = "http://127.0.0.1:8787";
#endif

        [Display(Name = "Symbol pro bridge (prázdné = z grafu)", GroupName = "Bridge", Order = 30)]
        public string SymbolOverride { get; set; } = "";

        [Display(Name = "SL = násobek výšky zóny", GroupName = "Risk", Order = 40)]
        [Range(0.1, 10)]
        public decimal SlMultiplier { get; set; } = 2m;

        [Display(Name = "Varovat, když fees > % risku", GroupName = "Risk", Order = 41)]
        [Range(0, 100)]
        public decimal FeeWarnPctR { get; set; } = 25m;

        [Display(Name = "Výplň zóny", GroupName = "Vzhled", Order = 50)]
        public MediaColor ZoneFill { get; set; } = MediaColor.FromArgb(55, 34, 211, 238);

        [Display(Name = "Okraj zóny", GroupName = "Vzhled", Order = 51)]
        public MediaColor ZoneBorder { get; set; } = MediaColors.Cyan;

        [Display(Name = "Zóna po odeslání", GroupName = "Vzhled", Order = 52)]
        public MediaColor LockedBorder { get; set; } = MediaColors.Gold;

        [Display(Name = "Text OK", GroupName = "Vzhled", Order = 53)]
        public MediaColor TextOk { get; set; } = MediaColors.Gainsboro;

        [Display(Name = "Text chyba", GroupName = "Vzhled", Order = 54)]
        public MediaColor TextError { get; set; } = MediaColors.OrangeRed;

        [Display(Name = "Font size", GroupName = "Vzhled", Order = 60)]
        [Range(8, 30)]
        public int FontSizePx { get; set; } = 11;

        [Display(Name = "Kreslit pozice z MT5", GroupName = "MT5 čáry", Order = 70)]
        public bool ShowMt5Lines { get; set; } = true;

        [Display(Name = "Jak často se ptát (ms)", GroupName = "MT5 čáry", Order = 71)]
        [Range(500, 10000)]
        public int PollMs { get; set; } = 1500;

        // Nad tímto rozdílem se přestane přepočítávat. 3 % je default z dashboardu;
        // u ropy (contango) může být basis větší, pak si to zvedni — lišta ho ukazuje.
        [Display(Name = "Max basis pro přepočet (%)", GroupName = "MT5 čáry", Order = 72)]
        [Range(0.1, 50)]
        public decimal BasisMaxPct { get; set; } = 3m;

        [Display(Name = "Tahat SL/TP myší", GroupName = "MT5 čáry", Order = 73)]
        public bool AllowDrag { get; set; } = true;

        [Display(Name = "Čára vstupu", GroupName = "MT5 čáry", Order = 74)]
        public MediaColor EntryColor { get; set; } = MediaColors.Khaki;

        [Display(Name = "Čára SL", GroupName = "MT5 čáry", Order = 75)]
        public MediaColor SlColor { get; set; } = MediaColor.FromArgb(255, 239, 83, 80);

        [Display(Name = "Čára TP", GroupName = "MT5 čáry", Order = 76)]
        public MediaColor TpColor { get; set; } = MediaColor.FromArgb(255, 38, 198, 118);

        #endregion

        #region Konstanty a HTTP

        private const string SendLabel = "SEND";
        private const int SendW = 64, SendH = 22;

        // Jeden klient na celý DLL. Timeout 3 s — bridge je na loopbacku (z Macu přes
        // tailnet, ~35 ms), když neodpoví do 3 s, neběží nebo je zaseklý a čekat dál nemá smysl.
#if ATASX
        private static readonly HttpClient Http = new(new SocketsHttpHandler()) { Timeout = TimeSpan.FromSeconds(3) };
        private const string Unreachable = "bridge nedostupný (dashboard na Windows / Tailscale)";
        private const string Mono = "Menlo";          // Consolas na macOS není
#else
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
        private const string Unreachable = "appka neběží";
        private const string Mono = "Consolas";
#endif

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };

        #endregion

        #region Stav

        // --- zóna: jen UI vlákno (myš + render)
        private bool _dragging;
        private bool _hasZone;
        private int _bar1, _bar2;
        private decimal _p1, _p2;
        private Rectangle _sendRect = Rectangle.Empty;
        private string _inZoneText;             // "cena v zóně" apod. — nic se neposílá

        // --- sdílené s HTTP vláknem
        private volatile BridgePayload _payload; // poslední spočítaný payload
        private volatile BridgeResponse _resp;   // poslední odpověď bridge
        private volatile string _error;          // síťová chyba (ne reject bridge)
        private volatile string _lastKind;       // "preview" | "order"
        private volatile bool _inFlight;         // ať drag negeneruje desítky requestů
        private volatile bool _wantPreview;      // preview, který dorazil během in-flight
        private volatile bool _locked;           // po odeslání, do Escape
        private int _seq;                        // číslo zóny; stará odpověď se zahodí

        private readonly RenderFont _font;
        private readonly RenderFont _fontBold;

        // --- MT5 čáry: sdílené s pollovacím vláknem
        private volatile StateResponse _state;
        private volatile string _stateError;
        private volatile LevelResponse _levelResp;
        private volatile string _levelError;
        private volatile bool _levelInFlight;
        private CancellationTokenSource _pollCts;

        // --- basis a tah: výhradně UI vlákno (render + myš)
        private decimal _ratio;                 // 0 = ještě nespočítaný
        private bool _basisOff;                 // rozdíl nad BasisMaxPct → nepřepočítává se
        private readonly List<Target> _targets = new();   // co je kde na obrazovce, pro hit-test
        private Target _drag;                   // za co se právě táhne (nebo čeká na Enter)
        private bool _dragActive;               // drží se myš
        private bool _dragPending;              // pustil myš, čeká na Enter
        private decimal _dragMt5;               // cena, která odejde do MT5
        private string _dragLevel;              // "sl" | "tp" — u tahu ze vstupu podle směru
        private int _dragY;
        private Rectangle _okRect = Rectangle.Empty;

        private const int GrabPx = 5;           // tolerance zasažení čáry
        private const decimal BasisEma = 0.3m;  // stejné vyhlazení jako charts/app.js

        #endregion

        public ZoneOrderEntry() : base(true)
        {
            DenyToChangePanel = true;
            EnableCustomDrawing = true;
            SubscribeToDrawingEvents(DrawingLayouts.Final);

            DataSeries[0].IsHidden = true;
            ((ValueDataSeries)DataSeries[0]).VisualType = VisualMode.Hide;

            _font = new RenderFont(Mono, FontSizePx);
            _fontBold = new RenderFont(Mono, FontSizePx, FontStyle.Bold);
        }

        protected override void OnCalculate(int bar, decimal value) { }

        #region Smyčka /state

        protected override void OnInitialize()
        {
            base.OnInitialize();
            StartPolling();
        }

        protected override void OnDispose()
        {
            try
            {
                var cts = _pollCts;
                _pollCts = null;
                cts?.Cancel();
                cts?.Dispose();
            }
            catch (ObjectDisposedException) { }
            base.OnDispose();
        }

        private void StartPolling()
        {
            if (_pollCts != null)
                return;
            var cts = new CancellationTokenSource();
            _pollCts = cts;
            var tok = cts.Token;

            // Vlastní smyčka, ne pollování z OnRender: na zavřeném trhu se nekreslí,
            // a čáry pozic mají být aktuální i tak.
            _ = Task.Run(async () =>
            {
                while (!tok.IsCancellationRequested)
                {
                    if (ShowMt5Lines)
                        await PollState(tok).ConfigureAwait(false);
                    try { await Task.Delay(Math.Max(500, PollMs), tok).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }, tok);
        }

        private async Task PollState(CancellationToken tok)
        {
            var url = (BaseUrl ?? "").TrimEnd('/') + "/state";
            try
            {
                var json = JsonSerializer.Serialize(new StatePayload { Token = Token ?? "", Sym = Sym() },
                                                    JsonOpts);
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token ?? "");
                using var resp = await Http.SendAsync(req, tok).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(tok).ConfigureAwait(false);

                StateResponse parsed = null;
                try { parsed = JsonSerializer.Deserialize<StateResponse>(body, JsonOpts); }
                catch (JsonException) { }

                if (parsed == null)
                {
                    _stateError = $"HTTP {(int)resp.StatusCode}: {Trunc(body, 60)}";
                }
                else
                {
                    _state = parsed;
                    _stateError = parsed.Ok ? null : (parsed.RejectReason ?? $"HTTP {(int)resp.StatusCode}");
                }
            }
            // Timeout HttpClienta hodí TaskCanceledException, a ta dědí z
            // OperationCanceledException — bez `when` by splynul s naším vypnutím.
            catch (OperationCanceledException) when (tok.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { _stateError = "bridge neodpověděl do 3 s"; }
            catch (HttpRequestException) { _stateError = Unreachable; }
            catch (Exception ex) { _stateError = Trunc(ex.Message, 60); }

            if (!tok.IsCancellationRequested)
                RedrawChart();
        }

        #endregion

        #region Basis — poloha ano, cena ne

        /// <summary>
        /// ratio = Close grafu / střed kotace MT5, vyhlazené EMA. Cena z MT5 se jím
        /// NÁSOBÍ, aby čára ležela na správné poloze v grafu; zpátky se dělí.
        /// </summary>
        private decimal Basis()
        {
            var st = _state;
            var t = st?.Tick;
            if (t == null || t.Bid <= 0 || t.Ask <= 0 || CurrentBar < 1)
                return _ratio > 0 ? _ratio : 1m;

            var mid = ((decimal)t.Bid + (decimal)t.Ask) / 2m;
            var close = GetCandle(CurrentBar - 1).Close;
            if (mid <= 0 || close <= 0)
                return _ratio > 0 ? _ratio : 1m;

            var r = close / mid;
            var max = BasisMaxPct / 100m;
            if (Math.Abs(r - 1m) >= max)
            {
                _basisOff = true;          // jiný instrument nebo stará data — nepřepočítávat
                _ratio = 1m;
                return 1m;
            }
            _basisOff = false;
            _ratio = _ratio > 0 ? _ratio + BasisEma * (r - _ratio) : r;
            return _ratio;
        }

        private int YOf(decimal mt5Price, decimal ratio) => ChartInfo.GetYByPrice(mt5Price * ratio);

        /// <summary>Z pixelu na cenu v MT5, zaokrouhlenou na tick MT5 symbolu.</summary>
        private decimal Mt5PriceAt(int y, decimal ratio, decimal step)
        {
            var chart = ChartInfo.PriceChartContainer.GetPriceByY(y);
            var raw = ratio > 0 ? chart / ratio : chart;
            if (step <= 0)
                return raw;
            return Math.Round(raw / step, MidpointRounding.AwayFromZero) * step;
        }

        #endregion

        #region Myš a klávesnice

        public override bool ProcessMouseDown(RenderControlMouseEventArgs e)
        {
            if (e.Button != RenderControlMouseButtons.Left)
                return false;

            // tlačítko SEND má přednost před kreslením
            if (_hasZone && !_locked && !_inFlight && _payload != null
                && _sendRect != Rectangle.Empty && _sendRect.Contains(e.Location))
            {
                Fire("order");
                RedrawChart();
                return true;
            }

            // potvrzení tahu SL/TP má přednost taky
            if (_dragPending && _okRect != Rectangle.Empty && _okRect.Contains(e.Location))
            {
                SendLevel();
                RedrawChart();
                return true;
            }

            // Tah za čáru SL/TP. Bez Shiftu, takže se se zónou nepotkají — a je to
            // tady schválně dřív: kdo klikne na čáru, nechce kreslit zónu.
            if (AllowDrag && ShowMt5Lines && !e.Shift && !_levelInFlight)
            {
                var hit = HitTest(e.Location);
                if (hit != null)
                {
                    _drag = hit;
                    _dragActive = true;
                    _dragPending = false;
                    _levelResp = null;
                    _levelError = null;
                    UpdateDrag(e.Y);
                    RedrawChart();
                    return true;
                }
            }

            if (!e.Shift || _locked || ChartInfo?.MouseLocationInfo == null)
                return false;
            if (!ChartInfo.PriceChartContainer.Region.Contains(e.Location))
                return false;

            _seq++;                                  // nová zóna = nová generace
            _bar1 = _bar2 = ChartInfo.MouseLocationInfo.BarBelowMouse;
            _p1 = _p2 = PriceAt(e.Y);
            _dragging = true;
            _hasZone = true;
            _payload = null;
            _resp = null;
            _error = null;
            _inZoneText = null;
            _sendRect = Rectangle.Empty;
            RedrawChart();
            return true;
        }

        public override bool ProcessMouseMove(RenderControlMouseEventArgs e)
        {
            if (_dragActive)
            {
                UpdateDrag(e.Y);
                RedrawChart();
                return true;
            }
            if (!_dragging)
                return false;
            UpdateSecondCorner(e);
            RedrawChart();
            return true;
        }

        public override bool ProcessMouseUp(RenderControlMouseEventArgs e)
        {
            if (_dragActive)
            {
                // Pustit myš NEODESÍLÁ. Je to živý účet, chce to potvrzení.
                _dragActive = false;
                UpdateDrag(e.Y);
                _dragPending = _drag != null && _dragMt5 > 0 && _dragLevel != null;
                RedrawChart();
                return true;
            }
            if (!_dragging)
                return false;
            _dragging = false;
            UpdateSecondCorner(e);
            FinalizeZone();
            RedrawChart();
            return true;
        }

        public override bool ProcessKeyDown(WpfKeyEventArgs e)
        {
            if (e.Key == WpfKey.Enter && _dragPending)
            {
                SendLevel();
                RedrawChart();
                return true;
            }
            if (e.Key == WpfKey.Escape && (_dragPending || _dragActive))
            {
                CancelDrag();          // Esc ruší nejdřív tah, až potom zónu
                RedrawChart();
                return true;
            }
            if (e.Key != WpfKey.Escape || (!_hasZone && !_locked))
                return false;
            ResetZone();
            RedrawChart();
            return true;
        }

        private Target HitTest(Point loc)
        {
            if (!ChartInfo.PriceChartContainer.Region.Contains(loc))
                return null;
            Target best = null;
            var bestD = int.MaxValue;
            foreach (var t in _targets)
            {
                var d = Math.Abs(loc.Y - t.Y);
                if (d <= GrabPx && d < bestD) { best = t; bestD = d; }
            }
            return best;
        }

        private void UpdateDrag(int y)
        {
            if (_drag == null)
                return;
            var ratio = Basis();
            _dragY = y;
            _dragMt5 = Mt5PriceAt(y, ratio, _drag.Step);
            if (_drag.Level == "entry")
            {
                // Tah z čáry pozice zakládá CHYBĚJÍCÍ úroveň: na ztrátové straně SL,
                // na ziskové TP. Směr se pozná až z toho, kam se táhne.
                var ztrata = _drag.Side == "buy" ? _dragMt5 < _drag.Mt5 : _dragMt5 > _drag.Mt5;
                var chce = ztrata ? "sl" : "tp";
                // Na stranu, kde úroveň už JE, se ze vstupu netahá — jinak by tah za
                // vstup tiše přepsal existující SL. Ten se tahá za svou vlastní čáru.
                _dragLevel = (chce == "sl" ? _drag.HasSl : _drag.HasTp) ? null : chce;
            }
            else
            {
                _dragLevel = _drag.Level;
            }
        }

        private void CancelDrag()
        {
            _drag = null;
            _dragActive = _dragPending = false;
            _dragMt5 = 0m;
            _dragLevel = null;
            _okRect = Rectangle.Empty;
        }

        /// <summary>Odhad P/L na tažené úrovni z hodnoty bodu ve snímku.</summary>
        private double? DragPnl()
        {
            if (_drag == null || _drag.Vpt <= 0 || _drag.Volume <= 0)
                return null;
            var diff = (double)(_dragMt5 - _drag.Mt5Entry);
            return Math.Round(diff * _drag.Vpt * _drag.Volume * (_drag.Side == "buy" ? 1 : -1), 2);
        }

        private void UpdateSecondCorner(RenderControlMouseEventArgs e)
        {
            var mli = ChartInfo?.MouseLocationInfo;
            if (mli != null)
                _bar2 = mli.BarBelowMouse;
            _p2 = PriceAt(e.Y);
        }

        private decimal PriceAt(int y)
        {
            var p = ChartInfo.PriceChartContainer.GetPriceByY(y);
            var tick = InstrumentInfo?.TickSize ?? 0m;
            return tick > 0 ? Math.Round(p / tick, MidpointRounding.AwayFromZero) * tick : p;
        }

        private void ResetZone()
        {
            _seq++;
            _dragging = _hasZone = _locked = false;
            _payload = null;
            _resp = null;
            _error = null;
            _inZoneText = null;
            _sendRect = Rectangle.Empty;
        }

        #endregion

        #region Výpočet zóny

        private void FinalizeZone()
        {
            var top = Math.Max(_p1, _p2);
            var bot = Math.Min(_p1, _p2);
            var h = top - bot;

            if (h <= 0)
            {
                _inZoneText = "zóna má nulovou výšku";
                return;
            }
            if (CurrentBar < 1)
            {
                _inZoneText = "graf bez dat";
                return;
            }

            var last = GetCandle(CurrentBar - 1).Close;
            string side;
            decimal entry;
            if (last > top)       { side = "buy";  entry = top; }   // limit pod trhem
            else if (last < bot)  { side = "sell"; entry = bot; }   // limit nad trhem
            else
            {
                _inZoneText = "cena v zóně";
                _payload = null;
                return;
            }

            _inZoneText = null;
            _payload = new BridgePayload
            {
                Token = Token ?? "",
                Sym = Sym(),
                Side = side,
                EntryOffset = entry - last,       // buy: záporné, sell: kladné
                SlPoints = h * SlMultiplier,
                ZoneHeight = h,
            };
            Fire("preview");
        }

        private string Sym()
            => string.IsNullOrWhiteSpace(SymbolOverride)
                ? (InstrumentInfo?.Instrument ?? "")
                : SymbolOverride.Trim();

        #endregion

        #region HTTP

        private void Fire(string kind)
        {
            var payload = _payload;
            if (payload == null)
                return;
            if (_inFlight)
            {
                if (kind == "preview")
                    _wantPreview = true;         // dorazí hned po tom běžícím
                return;
            }

            _inFlight = true;
            _lastKind = kind;
            _error = null;
            var seq = _seq;
            var url = (BaseUrl ?? "").TrimEnd('/') + "/" + kind;

            _ = Task.Run(async () =>
            {
                try
                {
                    var json = JsonSerializer.Serialize(payload, JsonOpts);
                    using var req = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json"),
                    };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", payload.Token);

                    using var resp = await Http.SendAsync(req).ConfigureAwait(false);
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                    BridgeResponse parsed = null;
                    try { parsed = JsonSerializer.Deserialize<BridgeResponse>(body, JsonOpts); }
                    catch (JsonException) { /* není JSON — spadne to do HTTP chyby níž */ }

                    if (seq != _seq)
                        return;                      // mezitím je jiná zóna, odpověď je stará

                    if (parsed == null)
                    {
                        _error = $"HTTP {(int)resp.StatusCode}: {Trunc(body, 80)}";
                        return;
                    }
                    if (!parsed.Ok && string.IsNullOrEmpty(parsed.RejectReason))
                        parsed.RejectReason = $"HTTP {(int)resp.StatusCode}";

                    _resp = parsed;
                    if (kind == "order" && parsed.Ok)
                        _locked = true;
                }
                catch (HttpRequestException)
                {
                    if (seq == _seq) _error = Unreachable;
                }
                catch (TaskCanceledException)
                {
                    if (seq == _seq) _error = "bridge neodpověděl do 3 s";
                }
                catch (Exception ex)
                {
                    if (seq == _seq) _error = Trunc(ex.Message, 80);
                }
                finally
                {
                    _inFlight = false;
                    if (_wantPreview)
                    {
                        _wantPreview = false;
                        Fire("preview");
                    }
                    RedrawChart();
                }
            });
        }

        private void SendLevel()
        {
            if (_drag == null || !_dragPending || _levelInFlight || string.IsNullOrEmpty(_dragLevel))
                return;
            _levelInFlight = true;
            _levelResp = null;
            _levelError = null;

            var payload = new LevelPayload
            {
                Token = Token ?? "",
                Sym = Sym(),
                Kind = _drag.Kind,
                Ticket = _drag.Ticket,
                Level = _dragLevel,
                Price = _dragMt5,              // cena v MT5, ne v grafu
            };
            var url = (BaseUrl ?? "").TrimEnd('/') + "/level";

            _ = Task.Run(async () =>
            {
                try
                {
                    var json = JsonSerializer.Serialize(payload, JsonOpts);
                    using var req = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json"),
                    };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", payload.Token);
                    using var resp = await Http.SendAsync(req).ConfigureAwait(false);
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                    LevelResponse parsed = null;
                    try { parsed = JsonSerializer.Deserialize<LevelResponse>(body, JsonOpts); }
                    catch (JsonException) { }

                    if (parsed == null)
                        _levelError = $"HTTP {(int)resp.StatusCode}: {Trunc(body, 60)}";
                    else
                        _levelResp = parsed;
                }
                catch (HttpRequestException) { _levelError = Unreachable; }
                catch (TaskCanceledException) { _levelError = "bridge neodpověděl do 3 s"; }
                catch (Exception ex) { _levelError = Trunc(ex.Message, 60); }
                finally
                {
                    _levelInFlight = false;
                    var r = _levelResp;
                    if (r != null && r.Ok)
                        CancelDrag();          // úroveň se potvrdila, snímek ji přinese sám
                    else
                        _dragPending = _drag != null;   // ať jde zkusit znovu nebo zrušit Escem
                    RedrawChart();
                }
            });
        }

        #endregion

        #region Render

        protected override void OnRender(RenderContext context, DrawingLayouts layout)
        {
            if (ChartInfo == null)
                return;

            var region = ChartInfo.PriceChartContainer.Region;
            var hint = AllowDrag && ShowMt5Lines
                ? "Shift+drag = zóna  ·  tah za SL/TP = posun  ·  Enter potvrdí  ·  Esc zruší"
                : "Shift+drag = zóna  ·  Esc = zrušit";
            context.DrawString(hint, _font, Color.FromArgb(120, 200, 200, 200),
                region.Left + 8, region.Top + 6);

            DrawMt5(context, region);        // čáry pozic pod zónou

            if (!_hasZone)
                return;

            var top = Math.Max(_p1, _p2);
            var bot = Math.Min(_p1, _p2);
            var x1 = ChartInfo.PriceChartContainer.GetXByBar(Math.Min(_bar1, _bar2), true);
            var x2 = ChartInfo.PriceChartContainer.GetXByBar(Math.Max(_bar1, _bar2), false);
            var yT = ChartInfo.GetYByPrice(top);
            var yB = ChartInfo.GetYByPrice(bot);
            var rect = new Rectangle(Math.Min(x1, x2), Math.Min(yT, yB),
                                     Math.Max(Math.Abs(x2 - x1), 2), Math.Max(Math.Abs(yB - yT), 1));

            var border = _locked ? D(LockedBorder) : D(ZoneBorder);
            context.FillRectangle(D(ZoneFill), rect);
            context.DrawRectangle(new RenderPen(border, _locked ? 2.5f : 1.5f), rect);

            DrawInfo(context, rect, region, border);
        }

        private void DrawMt5(RenderContext context, Rectangle region)
        {
            _targets.Clear();
            _okRect = Rectangle.Empty;
            if (!ShowMt5Lines)
                return;

            var st = _state;
            var err = _stateError;
            var ratio = Basis();
            DrawMt5Status(context, region, st, err, ratio);

            if (st == null || !st.Ok || st.Items == null)
                return;

            var lineH = context.MeasureString("X", _font).Height;
            foreach (var it in st.Items)
            {
                var step = (decimal)(it.Step > 0 ? it.Step : 0);
                var popis = it.Kind == "ord" ? (it.Type ?? "ORDER") : (it.Side == "buy" ? "LONG" : "SHORT");
                var baseTxt = $"{popis} {FmtLots(it.Volume)} #{it.Ticket}{(it.Bridge ? " ⚙" : "")}";

                Line(context, region, (decimal)it.Price, ratio, D(EntryColor), DashStyle.Dash, 1.4f,
                     baseTxt, it, lineH);
                if (it.Sl <= 0 || it.Tp <= 0)        // ze vstupu se jen ZAKLÁDÁ, ne přepisuje
                    _targets.Add(Mk(it, "entry", (decimal)it.Price, ratio, step));

                if (it.Sl > 0)
                {
                    Line(context, region, (decimal)it.Sl, ratio, D(SlColor), DashStyle.Solid, 1.6f,
                         $"SL {FmtDig(it.Sl, it.Digits)}{Pnl(it.SlPnl, st.Currency)}", it, lineH);
                    _targets.Add(Mk(it, "sl", (decimal)it.Sl, ratio, step));
                }
                if (it.Tp > 0)
                {
                    Line(context, region, (decimal)it.Tp, ratio, D(TpColor), DashStyle.Solid, 1.6f,
                         $"TP {FmtDig(it.Tp, it.Digits)}{Pnl(it.TpPnl, st.Currency)}", it, lineH);
                    _targets.Add(Mk(it, "tp", (decimal)it.Tp, ratio, step));
                }
            }

            DrawDrag(context, region, ratio, lineH);
        }

        private Target Mk(StateItem it, string level, decimal mt5, decimal ratio, decimal step)
            => new Target
            {
                Ticket = it.Ticket, Kind = it.Kind, Level = level, Y = YOf(mt5, ratio),
                Step = step, Digits = it.Digits ?? 2, Mt5 = mt5, Mt5Entry = (decimal)it.Price,
                Side = it.Side, Vpt = it.Vpt, Volume = it.Volume,
                HasSl = it.Sl > 0, HasTp = it.Tp > 0,
            };

        private void Line(RenderContext context, Rectangle region, decimal mt5, decimal ratio,
                          Color color, DashStyle dash, float w, string label, StateItem it, int lineH)
        {
            var y = YOf(mt5, ratio);
            if (y < region.Top || y > region.Bottom)
                return;
            context.DrawLine(new RenderPen(color, w, dash), region.Left, y, region.Right, y);
            var sz = context.MeasureString(label, _font);
            var x = Math.Max(region.Left + 2, region.Right - sz.Width - 6);
            context.FillRectangle(Color.FromArgb(190, 12, 14, 18),
                new Rectangle(x - 3, y - lineH / 2 - 1, sz.Width + 6, lineH + 2));
            context.DrawString(label, _font, color, x, y - lineH / 2);
        }

        private void DrawMt5Status(RenderContext context, Rectangle region, StateResponse st,
                                   string err, decimal ratio)
        {
            string txt;
            var col = Color.FromArgb(150, 180, 190, 200);
            if (err != null)
            {
                txt = $"MT5: {err}";
                col = D(TextError);
            }
            else if (st == null)
            {
                txt = "MT5: čekám…";
            }
            else
            {
                var n = st.Items?.Count ?? 0;
                // Basis je ta podstatná informace: o kolik % se poloha posouvá.
                var basis = _basisOff
                    ? $"basis > {BasisMaxPct:0.#} % → NEPŘEPOČÍTÁVÁM"
                    : $"basis {(ratio - 1m) * 100m:+0.00;-0.00;0.00} %";
                // Režim vždycky slovem: samotná chybějící přípona „DRY-RUN" se nedala
                // odlišit od ostrého účtu na první pohled — ostré je proto barvou chyby.
                txt = $"MT5 {st.Account} · {(n == 0 ? "nic otevřeného" : n + " úrovní")} · {basis}"
                      + (st.DryRun ? " · DRY-RUN" : " · OSTRÉ");
                if (_basisOff || !st.DryRun)
                    col = D(TextError);
            }
            var sz = context.MeasureString(txt, _font);
            // vpravo dole — vpravo nahoře sedí info čtvereček
            context.DrawString(txt, _font, col, region.Right - sz.Width - 6, region.Bottom - sz.Height - 6);
        }

        private void DrawDrag(RenderContext context, Rectangle region, decimal ratio, int lineH)
        {
            if (_drag == null || (!_dragActive && !_dragPending))
                return;

            var col = _dragLevel == "tp" ? D(TpColor) : D(SlColor);
            var y = Math.Max(region.Top, Math.Min(region.Bottom, _dragY));
            context.DrawLine(new RenderPen(col, 1.8f, DashStyle.Dot), region.Left, y, region.Right, y);

            var resp = _levelResp;
            var lerr = _levelError;
            var pnl = DragPnl();
            // Potvrzení ukazuje cenu v MT5 — to je to, co odejde. Cena v grafu je jen pro orientaci.
            var hlavni = _dragLevel == null
                ? "tahej za čáru SL/TP"          // na téhle straně úroveň už existuje
                : $"{_dragLevel.ToUpperInvariant()} → {FmtDig((double)_dragMt5, _drag.Digits)}";
            var radky = new List<(string text, Color color)>
            {
                (hlavni, col),
            };
            if (!_basisOff && ratio != 1m)
                radky.Add(($"v grafu {FmtDig((double)(_dragMt5 * ratio), _drag.Digits)}",
                           Color.FromArgb(150, 180, 190, 200)));
            if (pnl.HasValue)
                radky.Add(($"P/L {pnl.Value:+#,##0.00;-#,##0.00;0}", D(TextOk)));
            if (lerr != null)
                radky.Add(($"chyba: {lerr}", D(TextError)));
            else if (resp != null && !resp.Ok)
                radky.Add(($"odmítnuto: {Trunc(resp.RejectReason, 60)}", D(TextError)));
            else if (_levelInFlight)
                radky.Add(("posílám…", D(TextOk)));
            else if (_dragPending)
                radky.Add(("Enter potvrdí · Esc zruší", D(TextOk)));

            var w = 0;
            foreach (var r in radky)
                w = Math.Max(w, context.MeasureString(r.text, _fontBold).Width);
            var h = radky.Count * (lineH + 2) + 8;
            var bx = Math.Max(region.Left + 4, Math.Min(region.Right - w - 16, region.Left + 90));
            var by = Math.Max(region.Top + 2, Math.Min(region.Bottom - h - 2, y + 6));
            var box = new Rectangle(bx, by, w + 12, h);
            context.FillRectangle(Color.FromArgb(225, 12, 14, 18), box);
            context.DrawRectangle(new RenderPen(col, 1.5f), box);

            var ty = by + 4;
            for (var i = 0; i < radky.Count; i++)
            {
                context.DrawString(radky[i].text, i == 0 ? _fontBold : _font, radky[i].color,
                                   bx + 6, ty);
                ty += lineH + 2;
            }

            if (_dragPending && !_levelInFlight && lerr == null && (resp == null || !resp.Ok))
            {
                _okRect = new Rectangle(box.Right + 6, by, 34, Math.Min(SendH, h));
                context.FillRectangle(Color.FromArgb(230, 22, 110, 60), _okRect);
                context.DrawRectangle(new RenderPen(Color.FromArgb(200, 120, 230, 160), 1.5f), _okRect);
                var sz = context.MeasureString("OK", _fontBold);
                context.DrawString("OK", _fontBold, Color.White,
                    _okRect.Left + (_okRect.Width - sz.Width) / 2,
                    _okRect.Top + (_okRect.Height - sz.Height) / 2);
            }
        }

        private static string Pnl(double? v, string ccy)
            => v.HasValue ? $"  {v.Value:+#,##0;-#,##0;0} {ccy}".TrimEnd() : "";

        private static string FmtDig(double v, int? digits)
            => v.ToString("F" + Math.Max(0, Math.Min(digits ?? 2, 8)));

        private void DrawInfo(RenderContext context, Rectangle zone, Rectangle region, Color border)
        {
            var ok = D(TextOk);
            var err = D(TextError);
            var lines = new System.Collections.Generic.List<(string text, Color color, bool bold)>();

            var h = Math.Abs(_p1 - _p2);
            lines.Add(($"zóna {Fmt(Math.Min(_p1, _p2))} – {Fmt(Math.Max(_p1, _p2))}  h={Fmt(h)}",
                       Color.FromArgb(170, 200, 200, 200), false));

            var resp = _resp;
            var error = _error;
            var payload = _payload;

            if (_dragging)
                lines.Add(("…", ok, false));
            else if (_inZoneText != null)
                lines.Add((_inZoneText, err, true));
            else if (error != null)
                lines.Add((error, err, true));                 // "appka neběží" apod.
            else if (resp == null && _inFlight)
                lines.Add(("čekám na bridge…", ok, false));
            else if (resp != null && !resp.Ok)
                lines.Add((resp.RejectReason ?? "odmítnuto", err, true));   // jediná zpětná vazba
            else if (resp != null)
            {
                var side = payload?.Side == "buy" ? "BUY LIMIT" : "SELL LIMIT";
                // Bridge posila i prepocet do jednotek, ve kterych se uvazuje
                // (1 NQ = 20 lotu US100.cft). Lotaz je uz v lotech brokera.
                var vJednotkach = resp.Contracts.HasValue && !string.IsNullOrEmpty(resp.ContractUnit)
                    ? $"   = {FmtLots(resp.Contracts)} {resp.ContractUnit}"
                    : "";
                lines.Add(($"{side}  {FmtLots(resp.Lots)} lot{vJednotkach}", ok, true));
                lines.Add(($"entry {Fmt(resp.Entry)}   SL {Fmt(resp.Sl)}", ok, false));
                lines.Add(($"risk  {resp.RiskActual?.ToString("0.00") ?? "—"}"
                           + (payload != null ? $"   SL {Fmt(payload.SlPoints)} b" : ""), ok, false));
                // Poplatky počítá bridge z historie dealů v MT5: komise na vstupu
                // + na výstupu na SL. Lotáž se jimi NEmění, risk je pořád bez nich.
                var dim = Color.FromArgb(170, 200, 200, 200);
                if (resp.Fees.HasValue)
                {
                    double? pctR = resp.FeesR.HasValue ? resp.FeesR.Value * 100 : null;
                    var warn = pctR.HasValue && FeeWarnPctR > 0 && pctR.Value >= (double)FeeWarnPctR;
                    var naSl = resp.RiskActual.HasValue
                        ? $"   při SL −{resp.RiskActual.Value + resp.Fees.Value:0.00}"
                        : "";
                    lines.Add(($"fees  ~{resp.Fees.Value:0.00}"
                               + (pctR.HasValue ? $" = {pctR.Value:0.0} % R" : "") + naSl,
                               warn ? err : ok, warn));
                }
                else if (!string.IsNullOrEmpty(resp.FeeBasis))
                    lines.Add(($"fees  ? ({Trunc(resp.FeeBasis, 48)})", dim, false));
                if (resp.SwapNight.HasValue)
                    lines.Add(($"swap/noc  {resp.SwapNight.Value:0.00}", dim, false));
                if (_locked)
                    lines.Add((resp.Ticket.HasValue ? $"ODESLÁNO  #{resp.Ticket}" : "ODESLÁNO",
                               border, true));
                else if (_lastKind == "order")
                    lines.Add(("order neprošel — viz výš", err, true));
            }
            if (_locked)
                lines.Add(("Esc = odemknout (order v MT5 zůstává)", Color.FromArgb(170, 200, 200, 200), false));

            // panel nad zónou, když se nevejde, tak pod ni
            int w = 0, hh = 8;
            foreach (var l in lines)
            {
                var sz = context.MeasureString(l.text, l.bold ? _fontBold : _font);
                w = Math.Max(w, sz.Width);
                hh += sz.Height + 2;
            }
            w += 16;
            var px = Math.Max(region.Left + 2, Math.Min(zone.Left, region.Right - w - 2));
            var py = zone.Top - hh - 4;
            if (py < region.Top + 22)
                py = zone.Bottom + 4;
            var box = new Rectangle(px, py, w, hh);
            context.FillRectangle(Color.FromArgb(215, 18, 18, 24), box);
            context.DrawRectangle(new RenderPen(Color.FromArgb(120, border), 1f), box);

            var ty = py + 4;
            foreach (var l in lines)
            {
                var f = l.bold ? _fontBold : _font;
                context.DrawString(l.text, f, l.color, px + 8, ty);
                ty += context.MeasureString(l.text, f).Height + 2;
            }

            // SEND — jen když preview prošlo a ještě se neodeslalo
            _sendRect = Rectangle.Empty;
            if (!_locked && !_dragging && resp != null && resp.Ok && payload != null
                && _lastKind == "preview" && error == null)
            {
                var bx = Math.Min(zone.Right + 8, region.Right - SendW - 2);
                var by = Math.Max(zone.Top, region.Top + 2);
                _sendRect = new Rectangle(bx, by, SendW, SendH);
                var fill = _inFlight ? Color.FromArgb(200, 60, 60, 70) : Color.FromArgb(230, 22, 110, 60);
                context.FillRectangle(fill, _sendRect);
                context.DrawRectangle(new RenderPen(Color.FromArgb(200, 120, 230, 160), 1.5f), _sendRect);
                var sz = context.MeasureString(SendLabel, _fontBold);
                context.DrawString(SendLabel, _fontBold, Color.White,
                    bx + (SendW - sz.Width) / 2, by + (SendH - sz.Height) / 2);
            }
        }

        #endregion

        #region Pomocné

        private static Color D(MediaColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

        private string Fmt(decimal price)
        {
            var tick = InstrumentInfo?.TickSize ?? 0m;
            if (tick <= 0)
                return price.ToString("0.########");
            var scale = BitConverter.GetBytes(decimal.GetBits(tick)[3])[2];
            return price.ToString("F" + Math.Min((int)scale, 8));
        }

        private string Fmt(double? v) => v.HasValue ? Fmt((decimal)v.Value) : "—";

        // crypto: lotáž klidně v desítkách milionů, žádné zaokrouhlení na celé
        private static string FmtLots(double? v)
            => v.HasValue ? v.Value.ToString("#,##0.########") : "—";

        private static string Trunc(string s, int n)
            => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…");

        #endregion

        #region DTO

        private sealed class BridgePayload
        {
            [JsonPropertyName("token")]        public string Token { get; set; }
            [JsonPropertyName("sym")]          public string Sym { get; set; }
            [JsonPropertyName("side")]         public string Side { get; set; }
            [JsonPropertyName("entry_offset")] public decimal EntryOffset { get; set; }
            [JsonPropertyName("sl_points")]    public decimal SlPoints { get; set; }
            [JsonPropertyName("zone_height")]  public decimal ZoneHeight { get; set; }
        }

        private sealed class Target
        {
            public long Ticket;
            public string Kind;          // "pos" | "ord"
            public string Level;         // "sl" | "tp" | "entry"
            public int Y;
            public decimal Step;         // tick MT5 symbolu
            public int Digits;
            public decimal Mt5;          // cena té úrovně v MT5
            public decimal Mt5Entry;     // vstup, kvůli odhadu P/L
            public string Side;
            public double Vpt;
            public double Volume;
            public bool HasSl;           // kvůli tahu ze vstupu: co už existuje, se nepřepisuje
            public bool HasTp;
        }

        private sealed class StatePayload
        {
            [JsonPropertyName("token")] public string Token { get; set; }
            [JsonPropertyName("sym")]   public string Sym { get; set; }
        }

        private sealed class LevelPayload
        {
            [JsonPropertyName("token")]  public string Token { get; set; }
            [JsonPropertyName("sym")]    public string Sym { get; set; }
            [JsonPropertyName("kind")]   public string Kind { get; set; }
            [JsonPropertyName("ticket")] public long Ticket { get; set; }
            [JsonPropertyName("level")]  public string Level { get; set; }
            [JsonPropertyName("price")]  public decimal Price { get; set; }
        }

        private sealed class LevelResponse
        {
            [JsonPropertyName("ok")]            public bool Ok { get; set; }
            [JsonPropertyName("price")]         public double? Price { get; set; }
            [JsonPropertyName("dry_run")]       public bool DryRun { get; set; }
            [JsonPropertyName("retcode")]       public int? Retcode { get; set; }
            [JsonPropertyName("reject_reason")] public string RejectReason { get; set; }
        }

        private sealed class StateTick
        {
            [JsonPropertyName("bid")] public double Bid { get; set; }
            [JsonPropertyName("ask")] public double Ask { get; set; }
        }

        // pole podle mt5_snapshot() v order_bridge/service.py
        private sealed class StateItem
        {
            [JsonPropertyName("kind")]   public string Kind { get; set; }
            [JsonPropertyName("ticket")] public long Ticket { get; set; }
            [JsonPropertyName("type")]   public string Type { get; set; }
            [JsonPropertyName("side")]   public string Side { get; set; }
            [JsonPropertyName("volume")] public double Volume { get; set; }
            [JsonPropertyName("price")]  public double Price { get; set; }
            [JsonPropertyName("sl")]     public double Sl { get; set; }
            [JsonPropertyName("tp")]     public double Tp { get; set; }
            [JsonPropertyName("magic")]  public int Magic { get; set; }
            [JsonPropertyName("bridge")] public bool Bridge { get; set; }
            [JsonPropertyName("vpt")]    public double Vpt { get; set; }
            [JsonPropertyName("step")]   public double Step { get; set; }
            [JsonPropertyName("digits")] public int? Digits { get; set; }
            [JsonPropertyName("sl_pnl")] public double? SlPnl { get; set; }
            [JsonPropertyName("tp_pnl")] public double? TpPnl { get; set; }
        }

        private sealed class StateResponse
        {
            [JsonPropertyName("ok")]            public bool Ok { get; set; }
            [JsonPropertyName("connected")]     public bool Connected { get; set; }
            [JsonPropertyName("account")]       public long? Account { get; set; }
            [JsonPropertyName("currency")]      public string Currency { get; set; }
            [JsonPropertyName("dry_run")]       public bool DryRun { get; set; }
            [JsonPropertyName("symbol")]        public string Symbol { get; set; }
            [JsonPropertyName("items")]         public List<StateItem> Items { get; set; }
            [JsonPropertyName("tick")]          public StateTick Tick { get; set; }
            [JsonPropertyName("reject_reason")] public string RejectReason { get; set; }
        }

        private sealed class BridgeResponse
        {
            [JsonPropertyName("ok")]            public bool Ok { get; set; }
            [JsonPropertyName("entry")]         public double? Entry { get; set; }
            [JsonPropertyName("sl")]            public double? Sl { get; set; }
            [JsonPropertyName("lots")]          public double? Lots { get; set; }
            [JsonPropertyName("risk_actual")]   public double? RiskActual { get; set; }
            [JsonPropertyName("reject_reason")] public string RejectReason { get; set; }
            [JsonPropertyName("contracts")]     public double? Contracts { get; set; }
            [JsonPropertyName("contract_unit")] public string ContractUnit { get; set; }
            [JsonPropertyName("ticket")]        public long? Ticket { get; set; }
            [JsonPropertyName("retcode")]       public int? Retcode { get; set; }
            // poplatky — jména podle COST_KEYS v order_bridge/service.py
            [JsonPropertyName("fees")]          public double? Fees { get; set; }
            [JsonPropertyName("fee_open")]      public double? FeeOpen { get; set; }
            [JsonPropertyName("fee_close")]     public double? FeeClose { get; set; }
            [JsonPropertyName("fees_r")]        public double? FeesR { get; set; }
            [JsonPropertyName("swap_night")]    public double? SwapNight { get; set; }
            [JsonPropertyName("fee_basis")]     public string FeeBasis { get; set; }
        }

        #endregion
    }
}
