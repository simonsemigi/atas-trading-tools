// ============================================================================
//  BacktestControlling.cs
//  Snímek trhu do dashboardu (záložka Journal → backtest_controlling).
//
//  Spoušť je v dashboardu: globální klávesa (default Ctrl+Alt+S) nebo tlačítko
//  SNAP uprostřed horní hrany grafu. Dashboard vyfotí všechny monitory a založí snímek;
//  každý graf s tímhle indikátorem se na něj ptá (GET /snap/pending, ~0,7 s)
//  a pošle svoje data:
//    /snap/chart   meta grafu + svíčky (viditelné + BarsBefore zpět) + footprint
//    /snap/ticks   ticky viditelného úseku (RequestForCumulativeTrades) po dávkách
//
//  Časy jdou jako epoch mikrosekundy UTC — ATAS má candle.Time i čas obchodu
//  v UTC (časové pásmo grafu je jen zobrazení), posílá se i InstrumentInfo.TimeZone.
//
//  Snímek z grafu (SNAP, nebo klávesa dashboardu s ATASem v popředí) bere jen
//  grafy TÉHOŽ symbolu. Proto se v dotazu posílá `sym`, okno pod myší (`hwnd`,
//  WindowFromPoint) a před kolika ms tu byla myš (`act`): dashboard podle toho pozná
//  graf, na který se koukám, a vyřízne screenshot jen z oken grafů jeho symbolu.
//
//  Vlákna: dotazování a HTTP v Task.Run. Data se sbírají v OnRender (vlákno
//  grafu). Graf, který se do 1,5 s nepřekreslí (schovaná záložka), se sebere
//  z vlákna dotazování — jsou to jen čtení svíček. Kdo data pošle, rozhoduje
//  TryClaim, takže se nepošlou dvakrát.
//
//  Pozice: kresby nástrojem long/short, které zasahují do viditelného úseku, jdou
//  s /snap/chart jako vstup/SL/TP (CollectPositions). Dashboard je vyhodnotí.
//
//  Obdélníky: každé ~3 s se z grafu přečtou všechny obdélníky jeho symbolu a když se
//  změnily (nebo po minutě), jdou na /draw/rects. Dashboard je tlačítkem Sync z ATASu
//  přenese do Grafů — bez čekání, až ATAS uloží workspace.
// ============================================================================

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Control;
using OFT.Rendering.Tools;

using TradeDir = ATAS.Indicators.TradeDirection;
#if !ATASX
// ATAS X (macOS) nemá WPF — klávesa v grafu je jen ve windowsí verzi,
// na Macu zůstává tlačítko SNAP (signaturu ProcessKeyDown v ATAS X neznáme)
using System.Runtime.InteropServices;
using WpfKey = System.Windows.Input.Key;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
#endif

namespace AtasTradingTools
{
    [DisplayName("Backtest Controlling")]
    public class BacktestControlling : Indicator
    {
        #region Parametry

        [Display(Name = "URL dashboardu", GroupName = "Spojení", Order = 10)]
        public string BaseUrl { get; set; } = "http://127.0.0.1:8788";

        [Display(Name = "Jak často se ptát (ms)", GroupName = "Spojení", Order = 11)]
        [Range(300, 5000)]
        public int PollMs { get; set; } = 700;

        [Display(Name = "Svíček před viditelným úsekem", GroupName = "Data", Order = 20)]
        [Range(0, 20000)]
        public int BarsBefore { get; set; } = 300;

        [Display(Name = "Footprint viditelných svíček", GroupName = "Data", Order = 21)]
        public bool Footprint { get; set; } = true;

        [Display(Name = "Ticky viditelného úseku", GroupName = "Data", Order = 22)]
        public bool Ticks { get; set; } = true;

        // Den NQ má statisíce obchodů; nad tohle se ticky berou jen od konce úseku zpět.
        [Display(Name = "Ticky max hodin zpět", GroupName = "Data", Order = 23)]
        [Range(0.1, 48)]
        public decimal MaxTickHours { get; set; } = 8m;

#if !ATASX
        // Hlavní spoušť je globální klávesa v dashboardu — ta funguje i v DeepCharts.
        // Tady jen pro případ, že ji tam máš vypnutou (zabranou klávesu ATAS nedostane).
        [Display(Name = "Klávesa v ATASu (None = jen dashboard)", GroupName = "Spoušť", Order = 30)]
        public WpfKey SnapKey { get; set; } = WpfKey.None;
#endif

        [Display(Name = "Tlačítko SNAP v grafu", GroupName = "Spoušť", Order = 31)]
        public bool ShowButton { get; set; } = true;

        #endregion

        #region Konstanty a stav

        private const int TickChunk = 50_000;
        private const int TickAttempts = 3;       // pokusů o jednu dávku tiků
        private const long NetEpochTicks = 621_355_968_000_000_000L;
        private static readonly TimeSpan TickTimeout = TimeSpan.FromSeconds(120);

        // dotazování na loopback: když nejde do 3 s, appka neběží
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
        // nahrávání dat: dávka tiků má pár MB, footprint dne víc
        private static readonly HttpClient Upload = new() { Timeout = TimeSpan.FromSeconds(60) };

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };

        private readonly string _inst = Guid.NewGuid().ToString("N").Substring(0, 12);
        private CancellationTokenSource _pollCts;
        private volatile int _want;           // snímek, na který se mají poslat data
        private int _claimed;                 // poslední snímek, který si tenhle graf vzal
        private int _lastSeen;

        private readonly object _reqLock = new();
        private readonly Dictionary<CumulativeTradesRequest, TickJob> _tickJobs = new();

        private volatile string _status;      // poslední výsledek, kreslí se vedle tlačítka
        private volatile bool _statusErr;
        private Rectangle _btn = Rectangle.Empty;

        // kdy byla nad grafem myš (Environment.TickCount64, 0 = ještě ne) a ve kterém je okně
        private long _mouseAt;
        private long _rectsAt;                // kdy se naposledy četly obdélníky (TickCount64)
        private long _rectsSentAt;
        private string _rectsSig;             // co se poslalo naposledy — posílá se jen změna

#if !ATASX
        private long _hwnd;
        private long _hwndAt;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT p);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT p);
#endif

#if ATASX
        private const string Mono = "Menlo";          // Consolas na macOS není
#else
        private const string Mono = "Consolas";
#endif
        private readonly RenderFont _font = new(Mono, 10);
        private readonly RenderFont _fontBold = new(Mono, 10, FontStyle.Bold);

        #endregion

        public BacktestControlling() : base(true)
        {
            DenyToChangePanel = true;
            EnableCustomDrawing = true;
            SubscribeToDrawingEvents(DrawingLayouts.Final);
            DataSeries[0].IsHidden = true;
            ((ValueDataSeries)DataSeries[0]).VisualType = VisualMode.Hide;
        }

        protected override void OnCalculate(int bar, decimal value) { }

        #region Dotazování

        protected override void OnInitialize()
        {
            base.OnInitialize();
            if (_pollCts != null)
                return;
            var cts = new CancellationTokenSource();
            _pollCts = cts;
            var tok = cts.Token;
            _ = Task.Run(async () =>
            {
                while (!tok.IsCancellationRequested)
                {
                    await Poll(tok).ConfigureAwait(false);
                    try { await Task.Delay(Math.Max(300, PollMs), tok).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }, tok);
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

        private string Url(string path) => (BaseUrl ?? "").TrimEnd('/') + path;

        private string ChartLabel()
            => $"{InstrumentInfo?.Instrument} {ChartInfo?.TimeFrame}".Trim();

        private async Task Poll(CancellationToken tok)
        {
            try
            {
                await PushRects(tok).ConfigureAwait(false);
                var at = Interlocked.Read(ref _mouseAt);
                var url = Url("/snap/pending") + "?src=atas&inst=" + _inst
                          + "&chart=" + Uri.EscapeDataString(ChartLabel())
                          + "&sym=" + Uri.EscapeDataString(InstrumentInfo?.Instrument ?? "")
                          + "&act=" + (at == 0 ? -1 : Environment.TickCount64 - at);
#if !ATASX
                url += "&hwnd=" + Interlocked.Read(ref _hwnd);     // okno jen na Windows
#endif
                var body = await Http.GetStringAsync(url, tok).ConfigureAwait(false);
                var r = JsonSerializer.Deserialize<PendingResponse>(body, JsonOpts);
                var id = r?.Id ?? 0;
                if (id <= 0 || id == _lastSeen)
                    return;
                _lastSeen = id;
                _want = id;
                RedrawChart();                       // sběr v OnRender, na vlákně grafu
                await Task.Delay(1500, tok).ConfigureAwait(false);
                if (TryClaim(id))                    // graf se nepřekreslil (schovaná záložka)
                    Collect(id, hidden: true);
            }
            catch (OperationCanceledException) when (tok.IsCancellationRequested) { }
            catch (OperationCanceledException) { }   // timeout: appka neodpověděla, zkusí se znovu
            catch (HttpRequestException) { }         // appka neběží — neotravovat
            catch (Exception ex) { SetStatus("chyba: " + Trunc(ex.Message, 60), true); }
        }

        private bool TryClaim(int id)
        {
            while (true)
            {
                var prev = Volatile.Read(ref _claimed);
                if (prev >= id)
                    return false;
                if (Interlocked.CompareExchange(ref _claimed, id, prev) == prev)
                    return true;
            }
        }

        #endregion

        #region Sběr dat

        private static long Us(DateTime t) => (t.Ticks - NetEpochTicks) / 10;

        /// <summary>
        /// Běží poslední svíčka grafu ještě? Její poslední obchod musí být nedávno — nejvýš dvě
        /// délky svíčky (podle předchozí), aspoň 10 minut, ať tichý trh nevypadá jako historie.
        /// Graf načtený do minulosti má poslední obchod dávno pryč. Omyl směrem „neběží" nic
        /// nestojí: okno pak končí posledním obchodem svíčky, a po něm žádný není.
        /// </summary>
        private bool IsLive(int bar)
        {
            var last = GetCandle(bar);
            var span = bar > 0 ? last.Time - GetCandle(bar - 1).Time : TimeSpan.Zero;
            var limit = TimeSpan.FromTicks(Math.Max(2 * span.Ticks, TimeSpan.FromMinutes(10).Ticks));
            return DateTime.UtcNow - last.LastTime <= limit;
        }

        private void Collect(int id, bool hidden)
        {
            try
            {
                var lastBar = CurrentBar - 1;
                if (lastBar < 0)
                {
                    SetStatus($"#{id}: graf bez dat", true);
                    return;
                }
                var visLast = Math.Max(0, Math.Min(LastVisibleBarNumber, lastBar));
                var visFirst = Math.Max(0, Math.Min(FirstVisibleBarNumber, visLast));
                var from = Math.Max(0, visFirst - BarsBefore);

                var bars = new Dictionary<string, object>();
                var t = new List<long>(); var o = new List<double>(); var h = new List<double>();
                var l = new List<double>(); var c = new List<double>(); var v = new List<double>();
                var bid = new List<double>(); var ask = new List<double>(); var dl = new List<double>();
                var mxd = new List<double>(); var mnd = new List<double>(); var tk = new List<double>();
                var vis = new List<bool>();

                var fpBar = new List<int>(); var fpT = new List<long>(); var fpP = new List<double>();
                var fpB = new List<double>(); var fpA = new List<double>(); var fpV = new List<double>();

                for (var i = from; i <= visLast; i++)
                {
                    var cn = GetCandle(i);
                    t.Add(Us(cn.Time));
                    o.Add((double)cn.Open); h.Add((double)cn.High); l.Add((double)cn.Low); c.Add((double)cn.Close);
                    v.Add((double)cn.Volume); bid.Add((double)cn.Bid); ask.Add((double)cn.Ask);
                    dl.Add((double)cn.Delta); mxd.Add((double)cn.MaxDelta); mnd.Add((double)cn.MinDelta);
                    tk.Add((double)cn.Ticks);
                    vis.Add(i >= visFirst);

                    if (!Footprint || i < visFirst)
                        continue;
                    foreach (var lv in cn.GetAllPriceLevels())
                    {
                        fpBar.Add(i); fpT.Add(Us(cn.Time)); fpP.Add((double)lv.Price);
                        fpB.Add((double)lv.Bid); fpA.Add((double)lv.Ask); fpV.Add((double)lv.Volume);
                    }
                }
                bars["t"] = t; bars["o"] = o; bars["h"] = h; bars["l"] = l; bars["c"] = c;
                bars["v"] = v; bars["bid"] = bid; bars["ask"] = ask; bars["delta"] = dl;
                bars["max_delta"] = mxd; bars["min_delta"] = mnd; bars["ticks"] = tk; bars["visible"] = vis;

                var first = GetCandle(visFirst);
                var last = GetCandle(visLast);
                // úsek tiků: od první viditelné svíčky do konce poslední; živá svíčka = do teď.
                // Poslední svíčka grafu ale nemusí být živá: graf načtený do minulosti (backtest,
                // např. H1 končící dávno v minulosti) s „teď" dostal okno tiků mimo svá
                // data a ATAS neposlal nic. Proto „teď" jen u svíčky, která opravdu běží.
                var live = visLast == lastBar && IsLive(visLast);
                var tickFrom = first.Time;
                var tickTo = live ? DateTime.UtcNow : last.LastTime;
                var maxSpan = TimeSpan.FromHours((double)MaxTickHours);
                var cut = tickTo - tickFrom > maxSpan;
                if (cut)
                    tickFrom = tickTo - maxSpan;

                var chart = new Dictionary<string, object>
                {
                    ["instrument"] = InstrumentInfo?.Instrument ?? "",
                    ["exchange"] = InstrumentInfo?.Exchange ?? "",
                    ["tick_size"] = (double)(InstrumentInfo?.TickSize ?? 0m),
                    ["tz_offset_h"] = InstrumentInfo?.TimeZone ?? 0,
                    ["timeframe"] = ChartInfo?.TimeFrame?.ToString() ?? "",
                    ["chart_type"] = ChartInfo?.ChartType?.ToString() ?? "",
                    ["first_visible_bar"] = visFirst,
                    ["last_visible_bar"] = visLast,
                    ["bars_from"] = from,
                    ["current_bar"] = lastBar,
                    ["visible_from_utc"] = first.Time.ToString("o"),
                    ["visible_to_utc"] = last.LastTime.ToString("o"),
                    ["ticks_from_utc"] = Ticks ? tickFrom.ToString("o") : null,
                    ["ticks_to_utc"] = Ticks ? tickTo.ToString("o") : null,
                    ["ticks_cut"] = Ticks && cut,
                    ["hidden"] = hidden,
                };
                // pozice z viditelného úseku: od první viditelné svíčky do konce poslední
                var visTo = live ? DateTime.UtcNow : last.LastTime;
                var positions = CollectPositions(first.Time, visTo, out var posErr);
                if (posErr != null)
                    chart["positions_error"] = posErr;
                var payload = new Dictionary<string, object>
                {
                    ["id"] = id,
                    ["source"] = "atas",
                    ["chart"] = chart,
                    ["bars"] = bars,
                    ["positions"] = positions,
                };
                var posNote = posErr != null ? $" · pozice: {posErr}" : "";
                if (fpBar.Count > 0)
                    payload["footprint"] = new Dictionary<string, object>
                    {
                        ["bar"] = fpBar, ["t"] = fpT, ["price"] = fpP,
                        ["bid"] = fpB, ["ask"] = fpA, ["vol"] = fpV,
                    };

                var nBars = t.Count;
                SetStatus($"#{id}: posílám {nBars} svíček…", false);
                _ = Task.Run(async () =>
                {
                    // bez opakování: druhý /snap/chart by na serveru založil druhý graf
                    var (resp, err) = await Post<ChartResponse>("/snap/chart", payload).ConfigureAwait(false);
                    if (resp == null || !resp.Ok)
                    {
                        SetStatus($"#{id}: {resp?.Error ?? err}", true);
                        return;
                    }
                    var pos = Pozic(resp.Positions);
                    if (!Ticks)
                    {
                        SetStatus($"#{id}: {nBars} svíček, {pos}, footprint {resp.Footprint} ✓{posNote}",
                                  posErr != null);
                        return;
                    }
                    SetStatus($"#{id}: {nBars} svíček, {pos} ✓ · čekám na ticky…{posNote}", posErr != null);
                    RequestTicks(id, resp.Key, nBars, tickFrom, tickTo);
                });
            }
            catch (Exception ex)
            {
                SetStatus($"#{id}: {Trunc(ex.Message, 60)}", true);
            }
        }

        private void RequestTicks(int id, string key, int nBars, DateTime from, DateTime to)
        {
            var req = new CumulativeTradesRequest(from, to, 0, 0);
            var job = new TickJob { Id = id, Key = key, Bars = nBars };
            lock (_reqLock)
                _tickJobs[req] = job;
            RequestForCumulativeTrades(req);

            // ATAS na požadavek nemusí odpovědět (feed bez historie obchodů) —
            // dashboard by jinak u grafu ukazoval „ticky …" navždy
            _ = Task.Run(async () =>
            {
                await Task.Delay(TickTimeout).ConfigureAwait(false);
                bool mine;
                lock (_reqLock)
                    mine = _tickJobs.Remove(req);
                if (!mine)
                    return;
                await Post<ChartResponse>("/snap/ticks", new Dictionary<string, object>
                {
                    ["id"] = id, ["key"] = key, ["seq"] = 0, ["last"] = true,
                    ["error"] = "ATAS do 120 s neposlal ticky",
                }).ConfigureAwait(false);
                SetStatus($"#{id}: ATAS neposlal ticky", true);
            });
        }

        protected override void OnCumulativeTradesResponse(CumulativeTradesRequest request,
                                                           IEnumerable<CumulativeTrade> cumulativeTrades)
        {
            TickJob job;
            lock (_reqLock)
            {
                if (!_tickJobs.Remove(request, out job))
                    return;                         // cizí požadavek nebo už po timeoutu
            }
            var trades = new List<CumulativeTrade>(cumulativeTrades ?? Array.Empty<CumulativeTrade>());
            _ = Task.Run(() => SendTicks(job, trades));
        }

        private async Task SendTicks(TickJob job, List<CumulativeTrade> trades)
        {
            var t = new List<long>(); var p = new List<double>(); var v = new List<double>();
            var s = new List<int>(); var tr = new List<long>();
            var seq = 0;
            long total = 0;

            async Task Flush(bool last)
            {
                var body = new Dictionary<string, object>
                {
                    ["id"] = job.Id, ["key"] = job.Key, ["seq"] = seq, ["last"] = last,
                    ["t"] = t, ["p"] = p, ["v"] = v, ["s"] = s, ["tr"] = tr,
                };
                // Výpadek spojení (na Macu třeba dávka 16 ze ~70) se zkusí znovu se
                // stejným seq — server díl přepíše, nezdvojí. Odmítnutí serverem ne.
                for (var attempt = 1; ; attempt++)
                {
                    var (resp, err) = await Post<ChartResponse>("/snap/ticks", body).ConfigureAwait(false);
                    if (resp != null && resp.Ok)
                        break;
                    if (resp != null || attempt >= TickAttempts)
                        throw new InvalidOperationException(
                            resp?.Error ?? (attempt > 1 ? $"{err} ({attempt}× zkoušeno)" : err));
                    SetStatus($"#{job.Id}: ticky — dávka {seq}: {Trunc(err, 40)}, zkouším znovu…", false);
                    await Task.Delay(TimeSpan.FromSeconds(attempt)).ConfigureAwait(false);
                }
                seq++;
                t.Clear(); p.Clear(); v.Clear(); s.Clear(); tr.Clear();
            }

            try
            {
                for (var k = 0; k < trades.Count; k++)
                {
                    var ct = trades[k];
                    // jednotlivé printy, ze kterých se agresivní obchod složil;
                    // když je ATAS nedá, zůstane aspoň obchod jako celek
                    var ticks = ct.Ticks;
                    if (ticks != null && ticks.Count > 0)
                    {
                        foreach (var x in ticks)
                        {
                            t.Add(Us(x.Time)); p.Add((double)x.Price); v.Add((double)x.Volume);
                            s.Add(Side(x.Direction)); tr.Add(k);
                        }
                    }
                    else
                    {
                        t.Add(Us(ct.Time)); p.Add((double)ct.FirstPrice); v.Add((double)ct.Volume);
                        s.Add(Side(ct.Direction)); tr.Add(k);
                    }
                    if (t.Count >= TickChunk)
                    {
                        total += t.Count;
                        await Flush(false).ConfigureAwait(false);
                    }
                }
                total += t.Count;
                await Flush(true).ConfigureAwait(false);
                SetStatus($"#{job.Id}: {job.Bars} svíček, {total:N0} tiků ✓", false);
            }
            catch (Exception ex)
            {
                SetStatus($"#{job.Id}: ticky — {Trunc(ex.Message, 60)}", true);
            }
        }

        private static int Side(TradeDir d) => d == TradeDir.Buy ? 1 : d == TradeDir.Sell ? -1 : 0;

        // (odpověď, null) nebo (null, proč) — dřív se každá chyba hlásila jako
        // „appka neodpověděla" a nešlo poznat, jestli to byl timeout, spojení, nebo JSON
        private async Task<(T, string)> Post<T>(string path, object payload) where T : class
        {
            try
            {
                var json = JsonSerializer.Serialize(payload, JsonOpts);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await Upload.PostAsync(Url(path), content).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                try { return (JsonSerializer.Deserialize<T>(body, JsonOpts), null); }
                catch (JsonException) { return (null, $"divná odpověď (HTTP {(int)resp.StatusCode})"); }
            }
            catch (TaskCanceledException)
            {
                return (null, $"appka neodpověděla do {Upload.Timeout.TotalSeconds:0} s");
            }
            catch (Exception ex)
            {
                var e = ex.InnerException ?? ex;
                return (null, $"{e.GetType().Name}: {Trunc(e.Message, 50)}");
            }
        }

        private static string Pozic(int n)
            => n == 1 ? "1 pozice" : n is >= 2 and <= 4 ? $"{n} pozice" : $"{n} pozic";

        #endregion

        #region Pozice z grafu

        // Kresby nástrojem long/short (DrawingPosition). Oficiální SDK je indikátoru nedává —
        // IChart.DrawingObjectsListInfo má jen vodorovné čáry a kanály — takže se čtou
        // reflexí z vnitřku grafu: ChartInfo → ChartCore → ChartData.DrawingObjects
        // .GetAllObjects(Instrument), záloha ChartCore.ExportDrawingObjects(). Jména polí
        // jsou v ATASu obfuskovaná, hledá se proto podle jmen TYPŮ (ověřeno reflexí
        // v ATAS X). Když to nová verze ATASu rozbije, snímek jde bez pozic
        // a stav vedle tlačítka řekne proč — sběr svíček a tiků kvůli tomu nespadne.
        //
        // Ceny: True{First,Second,Third}Price jsou skutečné ceny od nejvyšší, vstup je
        // prostřední; long má TP nahoře a SL dole, short obráceně (ověřeno na všech
        // 19 pozicích z workspace — sedí i počty ticků). First/Second/ThirdPrice (double)
        // jsou v jiném měřítku (NQ 62846 místo 31423), ty se nepoužívají.

        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static object MemberOfType(object o, string typeName)
        {
            for (var t = o?.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var f in t.GetFields(AnyInstance))
                    if (f.FieldType.Name == typeName && f.GetValue(o) is { } v)
                        return v;
                foreach (var p in t.GetProperties(AnyInstance))
                {
                    if (p.PropertyType.Name != typeName || p.GetIndexParameters().Length > 0)
                        continue;
                    try
                    {
                        if (p.GetValue(o) is { } v)
                            return v;
                    }
                    catch (TargetInvocationException) { }
                }
            }
            return null;
        }

        // od nejodvozenějšího typu: vlastnost překrytá přes `new` by GetProperty bez
        // DeclaredOnly shodila na AmbiguousMatchException
        private static T Prop<T>(object o, string name)
        {
            for (var t = o.GetType(); t != null; t = t.BaseType)
                if (t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly) is { } p)
                    return p.GetValue(o) is T v ? v : default;
            return default;
        }

        // Kresby grafu (jeho instrumentu). null + error, když to tahle verze ATASu nedovolí.
        private IEnumerable DrawingObjects(out string error)
        {
            error = null;
            var core = MemberOfType(ChartInfo, "ChartCore");
            if (core == null)
            {
                error = "graf bez ChartCore (jiná verze ATASu?)";
                return null;
            }
            IEnumerable objs = null;
            var data = MemberOfType(core, "ChartData");
            var coll = data?.GetType().GetProperty("DrawingObjects")?.GetValue(data);
            var inst = MemberOfType(core, "Instrument");
            if (coll != null && inst != null)
                objs = coll.GetType().GetMethod("GetAllObjects", new[] { inst.GetType() })
                           ?.Invoke(coll, new[] { inst }) as IEnumerable;
            objs ??= core.GetType().GetMethod("ExportDrawingObjects", Type.EmptyTypes)
                         ?.Invoke(core, null) as IEnumerable;
            if (objs == null)
                error = "kresby grafu nejdou přečíst (jiná verze ATASu?)";
            return objs;
        }

        // kresba patří k symbolu grafu (záloha ExportDrawingObjects nemusí filtrovat)
        private static bool SameInstrument(string name, string sym)
            => name.Length == 0 || sym.Length == 0
               || name.Equals(sym, StringComparison.OrdinalIgnoreCase)
               || name.StartsWith(sym + "@", StringComparison.OrdinalIgnoreCase);

        private List<Dictionary<string, object>> CollectPositions(DateTime from, DateTime to, out string error)
        {
            error = null;
            var list = new List<Dictionary<string, object>>();
            try
            {
                var objs = DrawingObjects(out error);
                if (objs == null)
                    return list;

                var sym = InstrumentInfo?.Instrument ?? "";
                var seen = new HashSet<string>();
                foreach (var o in objs)
                {
                    if (o == null || o.GetType().Name != "DrawingPosition")
                        continue;
                    var name = Prop<string>(o, "InstrumentName") ?? "";
                    if (!SameInstrument(name, sym))
                        continue;
                    var a = Prop<DateTime>(o, "FirstTime");
                    var b = Prop<DateTime>(o, "SecondTime");
                    if (b < a)
                        (a, b) = (b, a);
                    if (b < from || a > to)
                        continue;                       // mimo viditelný úsek
                    var hi = Prop<decimal>(o, "TrueFirstPrice");
                    var mid = Prop<decimal>(o, "TrueSecondPrice");
                    var lo = Prop<decimal>(o, "TrueThirdPrice");
                    if (lo <= 0 || !(lo < mid && mid < hi))
                        continue;
                    var isLong = Prop<bool>(o, "LongPosition");
                    var id = Prop<object>(o, "Id")?.ToString() ?? $"{Us(a)}_{mid}";
                    if (!seen.Add(id))
                        continue;
                    list.Add(new Dictionary<string, object>
                    {
                        ["id"] = id,
                        ["long"] = isLong,
                        ["instrument"] = name.Length > 0 ? name : sym,
                        ["entry"] = (double)mid,
                        ["sl"] = (double)(isLong ? lo : hi),
                        ["tp"] = (double)(isLong ? hi : lo),
                        ["t_from"] = Us(a),
                        ["t_to"] = Us(b),
                        ["profit_ticks"] = Prop<int>(o, "ProfitTicks"),
                        ["stop_ticks"] = Prop<int>(o, "StopTicks"),
                    });
                }
            }
            catch (Exception ex)
            {
                error = Trunc((ex.InnerException ?? ex).Message, 50);
            }
            return list;
        }

        #endregion

        #region Spoušť z grafu

        // Obdélníky (RectangleObj) symbolu grafu: Id, ceny True… (FirstPrice je v ticku
        // grafu), časy jako u pozic (UTC), barva #AARRGGBB, text, globální/lokální.
        private List<Dictionary<string, object>> CollectRects(out string error)
        {
            var list = new List<Dictionary<string, object>>();
            try
            {
                var objs = DrawingObjects(out error);
                if (objs == null)
                    return null;
                var sym = InstrumentInfo?.Instrument ?? "";
                var seen = new HashSet<string>();
                foreach (var o in objs)
                {
                    if (o == null || o.GetType().Name != "RectangleObj")
                        continue;
                    var name = Prop<string>(o, "InstrumentName") ?? "";
                    if (!SameInstrument(name, sym))
                        continue;
                    var id = Prop<object>(o, "Id")?.ToString();
                    if (string.IsNullOrEmpty(id) || !seen.Add(id))
                        continue;
                    list.Add(new Dictionary<string, object>
                    {
                        ["id"] = id,
                        ["instrument"] = name.Length > 0 ? name : sym,
                        ["p1"] = (double)Prop<decimal>(o, "TrueFirstPrice"),
                        ["p2"] = (double)Prop<decimal>(o, "TrueSecondPrice"),
                        ["t1"] = Us(TimeOf(o, "FirstTime", "_firstTime")),
                        ["t2"] = Us(TimeOf(o, "SecondTime", "_secondTime")),
                        ["color"] = ColorText(Prop<object>(o, "Color")),
                        ["text"] = Trunc(Prop<string>(o, "Text") ?? "", 60),
                        ["visible"] = Prop<bool>(o, "Visible"),
                        ["global"] = Prop<bool>(o, "IsGlobal"),
                    });
                    if (TimeOf(o, "FirstTime", "_firstTime") == default)
                        list[^1]["tm"] = DateMembers(o);      // diagnostika: kde čas je
                }
            }
            catch (Exception ex)                       // kolekci může graf zrovna měnit — příště
            {
                error = Trunc((ex.InnerException ?? ex).Message, 50);
                return null;
            }
            return list;
        }

        // Čas kresby. DrawingPosition má veřejné FirstTime, obdélník ne: indikátor
        // posílal rok 1) — ve workspace je jeho čas pod jménem „_firstTime". Jména členů jsou
        // v ATASu obfuskovaná, proto se hledá i podle jména v atributu serializace (JsonProperty).
        private static DateTime TimeOf(object o, string prop, string json)
        {
            var v = DateValue(PropAny(o, prop));
            if (v != default)
                return v;
            for (var t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var m in t.GetMembers(AnyInstance))
                {
                    if (m is not FieldInfo && m is not PropertyInfo)
                        continue;
                    if (!string.Equals(m.Name, json, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(m.Name, prop, StringComparison.OrdinalIgnoreCase)
                        && !JsonNamed(m, json))
                        continue;
                    try
                    {
                        var val = m is FieldInfo f ? f.GetValue(o)
                            : ((PropertyInfo)m).GetIndexParameters().Length == 0 ? ((PropertyInfo)m).GetValue(o) : null;
                        v = DateValue(val);
                        if (v != default)
                            return v;
                    }
                    catch (Exception) { }
                }
            }
            return default;
        }

        private static object PropAny(object o, string name)
        {
            for (var t = o.GetType(); t != null; t = t.BaseType)
                if (t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly) is { } p
                    && p.GetIndexParameters().Length == 0)
                {
                    try { return p.GetValue(o); }
                    catch (Exception) { return null; }
                }
            return null;
        }

        private static DateTime DateValue(object v) => v switch
        {
            DateTime d => d,
            DateTimeOffset d => d.UtcDateTime,
            _ => default,
        };

        // [JsonProperty("_firstTime")] a podobné: jméno v argumentu atributu serializace
        private static bool JsonNamed(MemberInfo m, string json)
        {
            try
            {
                foreach (var a in m.CustomAttributes)
                {
                    if (!a.AttributeType.Name.Contains("Json") && !a.AttributeType.Name.Contains("DataMember"))
                        continue;
                    if (a.ConstructorArguments.Any(x => json.Equals(x.Value as string, StringComparison.OrdinalIgnoreCase))
                        || a.NamedArguments.Any(x => json.Equals(x.TypedValue.Value as string, StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        // Časové členy kresby (jméno:hodnota) — když čas nejde najít, dashboard je uvidí v souboru
        private static string DateMembers(object o)
        {
            var parts = new List<string>();
            for (var t = o.GetType(); t != null && t != typeof(object) && parts.Count < 12; t = t.BaseType)
            {
                foreach (var m in t.GetMembers(AnyInstance))
                {
                    Type ty = m is FieldInfo f ? f.FieldType : m is PropertyInfo pi && pi.GetIndexParameters().Length == 0 ? pi.PropertyType : null;
                    if (ty != typeof(DateTime) && ty != typeof(DateTime?) && ty != typeof(DateTimeOffset))
                        continue;
                    object val = null;
                    try { val = m is FieldInfo ff ? ff.GetValue(o) : ((PropertyInfo)m).GetValue(o); }
                    catch (Exception) { }
                    parts.Add($"{t.Name}.{m.Name}={val}");
                }
            }
            return Trunc(string.Join("; ", parts), 400);
        }

        // WPF Color dá „#AARRGGBB" sám, System.Drawing.Color ne — skládá se z A, R, G, B
        private static string ColorText(object c)
        {
            if (c == null)
                return "";
            var t = c.GetType();
            byte B(string n) => t.GetProperty(n)?.GetValue(c) is byte b ? b : (byte)0;
            if (t.GetProperty("R")?.PropertyType == typeof(byte))
                return $"#{B("A"):X2}{B("R"):X2}{B("G"):X2}{B("B"):X2}";
            return c.ToString();
        }

        private async Task PushRects(CancellationToken tok)
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _rectsAt) < 3000)
                return;
            Interlocked.Exchange(ref _rectsAt, now);
            var rects = CollectRects(out _);
            if (rects == null)
                return;
            var sig = JsonSerializer.Serialize(rects, JsonOpts);
            if (sig == _rectsSig && now - _rectsSentAt < 60_000)
                return;
            var payload = new Dictionary<string, object>
            {
                ["inst"] = _inst, ["sym"] = InstrumentInfo?.Instrument ?? "", ["chart"] = ChartLabel(), ["rects"] = rects,
            };
            var (resp, err) = await Post<PendingResponse>("/draw/rects", payload).ConfigureAwait(false);
            if (err == null && resp != null)
            {
                _rectsSig = sig;
                _rectsSentAt = now;
            }
        }

        private void StartSnap()
        {
            SetStatus("zakládám snímek…", false);
            var payload = new Dictionary<string, object>
            {
                ["source"] = "atas",
                ["instrument"] = InstrumentInfo?.Instrument ?? "",
                ["timeframe"] = ChartInfo?.TimeFrame?.ToString() ?? "",
            };
            _ = Task.Run(async () =>
            {
                var (r, err) = await Post<StartResponse>("/snap/start", payload).ConfigureAwait(false);
                if (r == null || !r.Ok)
                    SetStatus(r?.Error ?? $"appka neběží ({err})", true);
                // data pošle smyčka dotazování, stejně jako u klávesy v dashboardu
            });
        }

        // Myš nad grafem = na tenhle graf se koukám. Okno pod kurzorem se zjišťuje
        // nejvýš jednou za 300 ms; je to okno grafu, nebo celé okno ATASu, když graf
        // vlastní HWND nemá — dashboard pak vyřízne to.
        private void TrackMouse()
        {
            var now = Environment.TickCount64;
            Interlocked.Exchange(ref _mouseAt, now);
#if !ATASX
            if (now - Interlocked.Read(ref _hwndAt) < 300)
                return;
            Interlocked.Exchange(ref _hwndAt, now);
            if (GetCursorPos(out var p))
                Interlocked.Exchange(ref _hwnd, WindowFromPoint(p).ToInt64());
#endif
        }

#if !ATASX
        public override bool ProcessMouseMove(RenderControlMouseEventArgs e)
        {
            TrackMouse();
            return false;
        }
#endif

        public override bool ProcessMouseDown(RenderControlMouseEventArgs e)
        {
            TrackMouse();
            if (!ShowButton || e.Button != RenderControlMouseButtons.Left
                || _btn == Rectangle.Empty || !_btn.Contains(e.Location))
                return false;
            StartSnap();
            RedrawChart();
            return true;
        }

#if !ATASX
        public override bool ProcessKeyDown(WpfKeyEventArgs e)
        {
            if (SnapKey == WpfKey.None || e.Key != SnapKey)
                return false;
            StartSnap();
            return true;
        }
#endif

        #endregion

        #region Render

        protected override void OnRender(RenderContext context, DrawingLayouts layout)
        {
            var w = _want;
            if (w > 0 && TryClaim(w))
                Collect(w, hidden: false);

            if (ChartInfo == null)
                return;
            // tlačítko uprostřed horní hrany grafu (vlevo nahoře jsou názvy indikátorů),
            // stav vpravo vedle něj
            var region = ChartInfo.PriceChartContainer.Region;
            _btn = Rectangle.Empty;
            var x = region.Left + region.Width / 2;
            var y = region.Top + 6;
            if (ShowButton)
            {
                const string label = "SNAP";
                var sz = context.MeasureString(label, _fontBold);
                x -= (sz.Width + 16) / 2;
                _btn = new Rectangle(x, y, sz.Width + 16, 20);
                context.FillRectangle(Color.FromArgb(220, 16, 60, 70), _btn);
                context.DrawRectangle(new RenderPen(Color.FromArgb(220, 34, 211, 238), 1.5f), _btn);
                context.DrawString(label, _fontBold, Color.White, x + 8, y + (20 - sz.Height) / 2);
                x = _btn.Right + 8;
            }
            var st = _status;
            if (!string.IsNullOrEmpty(st))
            {
                var col = _statusErr ? Color.FromArgb(230, 255, 99, 71) : Color.FromArgb(170, 200, 210, 220);
                context.DrawString(st, _font, col, x, y + 3);
            }
        }

        private void SetStatus(string text, bool err)
        {
            _status = text;
            _statusErr = err;
            RedrawChart();
        }

        private static string Trunc(string s, int n)
            => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…");

        #endregion

        #region DTO

        private sealed class TickJob
        {
            public int Id;
            public string Key;
            public int Bars;
        }

        private sealed class PendingResponse
        {
            [JsonPropertyName("ok")] public bool Ok { get; set; }
            [JsonPropertyName("id")] public int? Id { get; set; }
        }

        private sealed class StartResponse
        {
            [JsonPropertyName("ok")]    public bool Ok { get; set; }
            [JsonPropertyName("id")]    public int? Id { get; set; }
            [JsonPropertyName("error")] public string Error { get; set; }
        }

        // pole podle SnapService.save_chart / save_ticks v backtest_controlling.py
        private sealed class ChartResponse
        {
            [JsonPropertyName("ok")]        public bool Ok { get; set; }
            [JsonPropertyName("key")]       public string Key { get; set; }
            [JsonPropertyName("bars")]      public int Bars { get; set; }
            [JsonPropertyName("footprint")] public int Footprint { get; set; }
            [JsonPropertyName("rows")]      public long Rows { get; set; }
            [JsonPropertyName("positions")] public int Positions { get; set; }
            [JsonPropertyName("error")]     public string Error { get; set; }
        }

        #endregion
    }
}
