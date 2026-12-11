using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;

using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;

#if ATASX
using MColor = System.Drawing.Color;          // ATAS X (macOS): SDK bez WPF
#else
using MColor = System.Windows.Media.Color;
#endif

namespace AtasTradingTools
{
    /// <summary>
    /// Síla svíčky z delty po cenových úrovních footprintu té svíčky, vůči close.
    /// Pod svíčkou síla tlačící nahoru (delta pod close), nad svíčkou síla tlačící dolů
    /// (delta nad close s opačným znaménkem). Úroveň na close patří k tělu svíčky.
    /// Každá strana jde rozložit na tlačící a absorbované účastníky.
    ///
    /// Hlavní výstup je barva těla svíčky (paintbars): poměr tlaku zdola a shora na škále
    /// −1 … +1 (Strength.Balance), od barvy tlaku shora přes neutrální k barvě tlaku zdola.
    /// Čísla u svíčky jsou volitelná — z barvy se čte rychleji.
    ///
    /// Logika je ve StrengthEngine.cs (bez ATASu, s testy, sdílená s verzí pro DeepCharts).
    /// Tady je jen čtení footprintu a kreslení. Živá svíčka se přepočítává s každým obchodem.
    /// </summary>
    [DisplayName("Síla svíčky (delta)")]
    public class CandleStrength : Indicator
    {
        private readonly PaintbarsDataSeries _paint = new("PaintBars", "Barva svíčky") { IsHidden = true };

        #region State

        // OnCalculate a OnRender běží v různých vláknech — stav jen pod zámkem.
        private readonly object _sync = new();
        private readonly List<Strength> _bars = new();
        private readonly List<double> _cum = new();          // kumulativní síla (nahoru − dolů) do svíčky včetně
        private readonly List<DateTime> _days = new();       // den svíčky v čase grafu, pro nulování
        private readonly RowSums _rows = new();
        private decimal _tick;           // tick instrumentu
        private decimal _step;           // krok cen ve footprintu (tick grafu, u krypta často větší)

        private RenderFont _font, _bold;
        private float _fontFor;

        #endregion

        #region Settings — footprint

        private int _ticksPerRow = 1;

        [Display(Name = "Kroků ceny na řádek (jako footprint)", GroupName = "0. Footprint", Order = 50,
                 Description = "Kolik cenových kroků grafu dává footprint do jednoho řádku. Delta se nejdřív sečte " +
                               "po řádcích a teprve pak dělí na tlačící a absorbované, aby rozklad seděl s footprintem. " +
                               "1 = každá cena grafu zvlášť.")]
        [Range(1, 100000)]
        public int TicksPerRow
        {
            get => _ticksPerRow;
            set
            {
                _ticksPerRow = Math.Clamp(value, 1, 100000);
                RecalculateValues();
            }
        }

        #endregion

        #region Settings — barva těla

        private bool _colorBody = true;

        [Display(Name = "Zabarvit svíčku", GroupName = "1. Barva svíčky", Order = 60,
                 Description = "Poměr tlaku zdola a shora: (nahoru − dolů) / (nahoru + dolů). Plná barva tlaku zdola = " +
                               "všechen tlak zdola, plná barva tlaku shora = všechen shora, neutrální = vyrovnané.")]
        public bool ColorBody
        {
            get => _colorBody;
            set { _colorBody = value; RecalculateValues(); }
        }

        private MColor _bullColor = MColor.FromArgb(255, 34, 197, 94);

        [Display(Name = "Barva tlaku zdola (nahoru)", GroupName = "1. Barva svíčky", Order = 70)]
        public MColor BullColor
        {
            get => _bullColor;
            set { _bullColor = value; RecalculateValues(); }
        }

        private MColor _neutralColor = MColor.FromArgb(255, 120, 120, 120);

        [Display(Name = "Barva vyrovnaného tlaku", GroupName = "1. Barva svíčky", Order = 80)]
        public MColor NeutralColor
        {
            get => _neutralColor;
            set { _neutralColor = value; RecalculateValues(); }
        }

        private MColor _bearColor = MColor.FromArgb(255, 239, 68, 68);

        [Display(Name = "Barva tlaku shora (dolů)", GroupName = "1. Barva svíčky", Order = 90)]
        public MColor BearColor
        {
            get => _bearColor;
            set { _bearColor = value; RecalculateValues(); }
        }

        #endregion

        #region Settings — poměr nad svíčkou

        [Display(Name = "Poměr nad svíčkou (−1 … +1)", GroupName = "2. Poměr nad svíčkou", Order = 91,
                 Description = "Totéž číslo, které řídí barvu svíčky: (nahoru − dolů) / (nahoru + dolů). " +
                               "+1 = všechen tlak zdola, −1 = všechen shora, 0 = vyrovnané. " +
                               "Nezávislé na „Čísla u svíčky“, takže může svítit samo.")]
        public bool ShowBalance { get; set; } = true;

        [Display(Name = "Poměr tučně", GroupName = "2. Poměr nad svíčkou", Order = 92)]
        public bool BoldBalance { get; set; } = true;

        #endregion

        #region Settings — co ukazovat

        [Display(Name = "Čísla u svíčky", GroupName = "3. Čísla", Order = 95,
                 Description = "Síla nahoru pod svíčkou, síla dolů nad svíčkou.")]
        public bool ShowNumbers { get; set; }

        [Display(Name = "Celková síla", GroupName = "3. Čísla", Order = 100,
                 Description = "Tlačící − absorbovaní: absorbovaní sílu zvětšují, celková je vždy ≥ 0. " +
                               "Kreslí se nejblíž svíčce, tučně.")]
        public bool ShowTotal { get; set; } = true;

        [Display(Name = "Tlačící účastníci", GroupName = "3. Čísla", Order = 110,
                 Description = "Pod svíčkou buyeři pod close, nad svíčkou selleři nad close. Vždy ≥ 0.")]
        public bool ShowPush { get; set; } = true;

        [Display(Name = "Absorbovaní účastníci", GroupName = "3. Čísla", Order = 120,
                 Description = "Pod svíčkou selleři pod close (prodávali a cena zavřela nad nimi), nad svíčkou buyeři " +
                               "nad close (nakupovali a cena zavřela pod nimi). Vždy ≤ 0.")]
        public bool ShowAbsorbed { get; set; } = true;

        [Display(Name = "Síla nahoru (pod svíčkou)", GroupName = "3. Čísla", Order = 130)]
        public bool ShowUp { get; set; } = true;

        [Display(Name = "Síla dolů (nad svíčkou)", GroupName = "3. Čísla", Order = 140)]
        public bool ShowDown { get; set; } = true;

        #endregion

        #region Settings — vzhled

        public enum NumberColoring
        {
            [Display(Name = "podle strany (nad / pod svíčkou)")]
            BySide,

            [Display(Name = "podle znaménka (+ / − / 0)")]
            BySign,
        }

        // Výchozí podle strany (převzato z verze pro DeepCharts): nahoře vždy
        // jedna barva, dole vždy druhá — podle znaménka se barvy u sousedních svíček střídaly.
        [Display(Name = "Barvit čísla", GroupName = "4. Vzhled čísel", Order = 195)]
        public NumberColoring Coloring { get; set; } = NumberColoring.BySide;

        [Display(Name = "Barva čísel nad svíčkou", GroupName = "4. Vzhled čísel", Order = 196)]
        public MColor AboveColor { get; set; } = MColor.FromArgb(230, 239, 68, 68);

        [Display(Name = "Barva čísel pod svíčkou", GroupName = "4. Vzhled čísel", Order = 197)]
        public MColor BelowColor { get; set; } = MColor.FromArgb(230, 34, 197, 94);

        [Display(Name = "Barva kladné hodnoty", GroupName = "4. Vzhled čísel", Order = 200)]
        public MColor PositiveColor { get; set; } = MColor.FromArgb(230, 34, 197, 94);

        [Display(Name = "Barva záporné hodnoty", GroupName = "4. Vzhled čísel", Order = 210)]
        public MColor NegativeColor { get; set; } = MColor.FromArgb(230, 239, 68, 68);

        [Display(Name = "Barva nuly", GroupName = "4. Vzhled čísel", Order = 220)]
        public MColor ZeroColor { get; set; } = MColor.FromArgb(200, 150, 150, 150);

        private int _fontSize = 8;

        [Display(Name = "Velikost písma", GroupName = "4. Vzhled čísel", Order = 230)]
        [Range(5, 24)]
        public int FontSize
        {
            get => _fontSize;
            set => _fontSize = Math.Clamp(value, 5, 24);
        }

        [Display(Name = "Celkovou sílu tučně", GroupName = "4. Vzhled čísel", Order = 240)]
        public bool BoldTotal { get; set; } = true;

        [Display(Name = "Zkracovat čísla (12.3k)", GroupName = "4. Vzhled čísel", Order = 250,
                 Description = "Od 10 000 v tisících, od milionu v milionech.")]
        public bool Abbreviate { get; set; } = true;

        private int _gap = 3;

        [Display(Name = "Odstup od svíčky (px)", GroupName = "4. Vzhled čísel", Order = 260)]
        [Range(0, 100)]
        public int Gap
        {
            get => _gap;
            set => _gap = Math.Clamp(value, 0, 100);
        }

        private int _hideAbove;

        [Display(Name = "Schovat při víc svíčkách na obrazovce (0 = nikdy)", GroupName = "4. Vzhled čísel", Order = 270,
                 Description = "Při oddálení se čísla sousedních svíček slévají.")]
        [Range(0, 100000)]
        public int HideAboveBars
        {
            get => _hideAbove;
            set => _hideAbove = Math.Max(0, value);
        }

        #endregion

        #region Settings — kumulativní síla (pruh dole)

        public enum CumStripResetMode
        {
            [Display(Name = "Nikdy (od začátku grafu)")]
            Never,

            [Display(Name = "Každý den")]
            Day,
        }

        // kumulativní síla jako pruh dole v grafu — v suite nejde
        // samostatný panel (na ten je indikátor Síla svíčky – kumulativní).
        [Display(Name = "Kumulativní síla – pruh dole", GroupName = "5. Kumulativní síla (pruh dole)", Order = 300,
                 Description = "Součet (síla nahoru − síla dolů) svíčku po svíčce, v kontraktech, jako čára v pruhu u spodního " +
                               "okraje grafu. Měřítko podle viditelných svíček, nula čárkovaně. Nad nulou barva kladné " +
                               "hodnoty, pod nulou záporné (4. Vzhled čísel). Vpravo hodnota poslední viditelné svíčky.")]
        public bool ShowCumStrip { get; set; } = true;

        private CumStripResetMode _cumStripReset = CumStripResetMode.Never;

        [Display(Name = "Nulovat", GroupName = "5. Kumulativní síla (pruh dole)", Order = 310,
                 Description = "Každý den = součet začíná od nuly první svíčkou dne (čas grafu).")]
        public CumStripResetMode CumStripReset
        {
            get => _cumStripReset;
            set { _cumStripReset = value; RecalculateValues(); }
        }

        private int _cumStripHeight = 15;

        [Display(Name = "Výška pruhu (% grafu)", GroupName = "5. Kumulativní síla (pruh dole)", Order = 320)]
        [Range(5, 50)]
        public int CumStripHeightPct
        {
            get => _cumStripHeight;
            set => _cumStripHeight = Math.Clamp(value, 5, 50);
        }

        private int _cumStripOffset = 2;

        [Display(Name = "Odsazení od spodního okraje (px)", GroupName = "5. Kumulativní síla (pruh dole)", Order = 330,
                 Description = "Když má Auction VP v suite zapnutý pruh dole, posuň pruh síly nad něj.")]
        [Range(0, 2000)]
        public int CumStripOffset
        {
            get => _cumStripOffset;
            set => _cumStripOffset = Math.Clamp(value, 0, 2000);
        }

        [Display(Name = "Podklad pruhu", GroupName = "5. Kumulativní síla (pruh dole)", Order = 340)]
        public MColor CumStripBack { get; set; } = MColor.FromArgb(200, 18, 18, 22);

        #endregion

        public CandleStrength() : base(true)
        {
            Panel = IndicatorDataProvider.CandlesPanel;
            DenyToChangePanel = true;
            DataSeries[0] = _paint;

            EnableCustomDrawing = true;
            SubscribeToDrawingEvents(DrawingLayouts.Final);
            DrawAbovePrice = true;
        }

        #region Calculation

        protected override void OnCalculate(int bar, decimal value)
        {
            lock (_sync)
            {
                if (bar == 0)
                {
                    _bars.Clear();
                    _cum.Clear();
                    _days.Clear();
                    _tick = InstrumentInfo?.TickSize ?? 0m;
                    _step = DetectStep();
                }

                // Předchozí svíčka ještě jednou: její poslední obchody mohly přijít až s otevřením další.
                var from = Math.Max(0, Math.Min(_bars.Count, bar) - 1);
                var cumFrom = from;

                for (var b = from; b <= bar; b++)
                {
                    if (Compute(b))
                        cumFrom = 0;

                    Paint(b);
                }

                Accumulate(cumFrom, bar);
            }
        }

        /// <summary>Síla svíčky b; true = zjemnil se krok a dřívější svíčky se přepočítaly.</summary>
        private bool Compute(int b)
        {
            var c = GetCandle(b);

            // Jemnější krok, než se našel na začátku = dosavadní svíčky přepočítat s ním.
            var refined = RefineStep(c);

            if (refined)
            {
                for (var i = 0; i < b && i < _bars.Count; i++)
                {
                    Fill(_bars[i], GetCandle(i));
                    Paint(i);
                }
            }

            while (_bars.Count <= b)
            {
                _bars.Add(new Strength());
                _days.Add(DateTime.MinValue);
            }

            Fill(_bars[b], c);
            _days[b] = c.Time.AddHours(InstrumentInfo?.TimeZone ?? 0).Date;
            return refined;
        }

        /// <summary>Kumulativní síla svíček from..to: předchozí (nebo 0 na začátku / novém dni) + nahoru − dolů.</summary>
        private void Accumulate(int from, int to)
        {
            while (_cum.Count < _bars.Count)
                _cum.Add(0);

            for (var b = Math.Max(0, from); b <= to && b < _bars.Count; b++)
            {
                var start = b == 0 || (CumStripReset == CumStripResetMode.Day && _days[b] != _days[b - 1]);
                _cum[b] = (start ? 0 : _cum[b - 1]) + _bars[b].Net;
            }
        }

        private void Fill(Strength s, IndicatorCandle c)
        {
            s.Reset(Steps(c.Open), Steps(c.Close));
            var levels = c.GetAllPriceLevels();

            if (levels == null)
                return;

            // Delta se sčítá po řádcích footprintu, až pak se dělí na tlačící a absorbované.
            _rows.Reset(Steps(c.Low), Steps(c.High), TicksPerRow);

            foreach (var lv in levels)
                _rows.Add(Steps(lv.Price), (double)(lv.Ask - lv.Bid));

            _rows.FillTo(s, Steps(c.Open), Steps(c.Close));
        }

        /// <summary>Barva svíčky na škále neutrální → barva strany, podle poměru tlaků.</summary>
        private void Paint(int b)
        {
            if (!ColorBody || b >= _bars.Count)
            {
                _paint[b] = null;
                return;
            }

            var balance = _bars[b].Balance;
            var end = balance >= 0 ? BullColor : BearColor;
            var t = Math.Abs(balance);
            var n = NeutralColor;

            _paint[b] = MColor.FromArgb(Strength.Blend(n.A, end.A, t), Strength.Blend(n.R, end.R, t),
                                        Strength.Blend(n.G, end.G, t), Strength.Blend(n.B, end.B, t));
        }

        private long Steps(decimal price) => (long)Math.Round(price / _step, MidpointRounding.AwayFromZero);

        private decimal DetectStep()
        {
            decimal min = 0;

            try
            {
                var n = Math.Min(CurrentBar, 300);

                for (var i = 0; i < n; i++)
                    min = MinGap(GetCandle(i), min);
            }
            catch (Exception)
            {
            }

            return Snap(min);
        }

        private bool RefineStep(IndicatorCandle c)
        {
            var step = Snap(MinGap(c, 0));

            if (step <= 0 || step >= _step)
                return false;

            _step = step;
            return true;
        }

        private static decimal MinGap(IndicatorCandle c, decimal min)
        {
            var levels = c?.GetAllPriceLevels();

            if (levels == null)
                return min;

            var prices = new List<decimal>();

            foreach (var lv in levels)
                prices.Add(lv.Price);

            prices.Sort();

            for (var k = 1; k < prices.Count; k++)
            {
                var d = prices[k] - prices[k - 1];

                if (d > 0 && (min == 0 || d < min))
                    min = d;
            }

            return min;
        }

        /// <summary>Krok zaokrouhlený na celé ticky; bez ticku a bez dat 1.</summary>
        private decimal Snap(decimal min)
        {
            if (_tick <= 0)
                return min > 0 ? min : 1m;

            if (min <= _tick)
                return _tick;

            return _tick * Math.Max(1, Math.Round(min / _tick));
        }

        #endregion

        #region Rendering

        protected override void OnRender(RenderContext context, DrawingLayouts layout)
        {
            if (layout != DrawingLayouts.Final)
                return;

            lock (_sync)
                Render(context);
        }

        private void Render(RenderContext ctx)
        {
            if (ChartInfo == null || _bars.Count == 0)
                return;

            var first = Math.Max(0, FirstVisibleBarNumber);
            var last = Math.Min(LastVisibleBarNumber, _bars.Count - 1);

            if (last < first)
                return;

            EnsureFonts();
            RenderNumbers(ctx, first, last);

            // Pruh až po číslech, ať leží nad nimi; při oddálení zůstává (HideAboveBars je jen pro čísla).
            if (ShowCumStrip)
                DrawCumStrip(ctx, first, Math.Min(last, _cum.Count - 1));
        }

        private void RenderNumbers(RenderContext ctx, int first, int last)
        {
            // Poměr je na detailních číslech nezávislý — může svítit sám, i když je
            // „Čísla u svíčky“ vypnuté. Proto dvě podmínky, ne jedna.
            var kresliRadky = ShowNumbers && (ShowUp || ShowDown)
                              && (ShowTotal || ShowPush || ShowAbsorbed);

            if ((!kresliRadky && !ShowBalance) || (HideAboveBars > 0 && last - first + 1 > HideAboveBars))
                return;

            var region = ChartInfo.PriceChartContainer.Region;
            var lineH = ctx.MeasureString("0", _font).Height;

            // Půl výšky cenové úrovně v pixelech: text začíná za hranou high / low, ne za jeho středem.
            var probe = GetCandle(last).Close;
            var half = Math.Abs((int)ChartInfo.GetYByPrice(probe, false) - (int)ChartInfo.GetYByPrice(probe + _step, false)) / 2;

            ctx.SetClip(region);

            for (var b = first; b <= last; b++)
            {
                var s = _bars[b];
                var c = GetCandle(b);
                var x = ChartInfo.GetXByBar(b, false);

                // Nad svíčkou se skládá shora dolů: poměr, pak síla dolů, pak teprve high.
                // Proto se napřed spočítá, kolik řádků to celkem je.
                var dolu = kresliRadky && ShowDown
                    ? s.Rows(false, ShowTotal, ShowPush, ShowAbsorbed)
                    : null;
                var nad = (dolu?.Count ?? 0) + (ShowBalance ? 1 : 0);

                if (nad > 0)
                {
                    var y = (int)ChartInfo.GetYByPrice(c.High, false) - half - Gap - nad * lineH;

                    if (ShowBalance)
                    {
                        var text = Strength.FormatBalance(s.Balance);
                        var font = BoldBalance ? _bold : _font;
                        var w = ctx.MeasureString(text, font).Width;
                        ctx.DrawString(text, font, ColorOf(s.Balance, true), x - w / 2, y);
                        y += lineH;
                    }

                    if (dolu != null)
                        DrawRows(ctx, dolu, x, y, lineH, true);
                }

                if (kresliRadky && ShowUp)
                {
                    var rows = s.Rows(true, ShowTotal, ShowPush, ShowAbsorbed);
                    var y = (int)ChartInfo.GetYByPrice(c.Low, false) + half + Gap;
                    DrawRows(ctx, rows, x, y, lineH, false);
                }
            }

            ctx.ResetClip();
        }

        /// <summary>
        /// Kumulativní síla jako čára v pruhu u spodního okraje cenového grafu. Měřítko z viditelných
        /// svíček (nula se kreslí, jen když do něj padne), úsek čáry má barvu podle znaménka hodnoty
        /// na jeho konci. Vpravo hodnota poslední viditelné svíčky.
        /// </summary>
        private void DrawCumStrip(RenderContext ctx, int first, int last)
        {
            if (last < first)
                return;

            var region = ChartInfo.PriceChartContainer.Region;
            var h = Math.Max(16, region.Height * CumStripHeightPct / 100);
            var bottom = region.Bottom - CumStripOffset;
            var top = bottom - h;

            if (top < region.Top)
                return;

            double min = double.MaxValue, max = double.MinValue;

            for (var b = first; b <= last; b++)
            {
                min = Math.Min(min, _cum[b]);
                max = Math.Max(max, _cum[b]);
            }

            var pad = (max - min) * 0.08;

            if (pad <= 0)
                pad = Math.Max(1, Math.Abs(max) * 0.1);

            min -= pad;
            max += pad;

            double Y(double v) => bottom - 2 - (v - min) / (max - min) * (h - 4);

            ctx.FillRectangle(CumStripBack.Convert(), new Rectangle(region.Left, top, region.Width, h));

            if (min < 0 && max > 0)
            {
                var y0 = (int)Math.Round(Y(0));
                ctx.DrawLine(new RenderPen(Color.FromArgb(150, 140, 140, 140), 1, System.Drawing.Drawing2D.DashStyle.Dash),
                             region.Left, y0, region.Right, y0);
            }

            var plus = new RenderPen(PositiveColor.Convert(), 2);
            var minus = new RenderPen(NegativeColor.Convert(), 2);
            int px = 0, py = 0;

            for (var b = first; b <= last; b++)
            {
                var x = ChartInfo.GetXByBar(b, false);
                var y = (int)Math.Round(Y(_cum[b]));

                if (b > first)
                    ctx.DrawLine(_cum[b] >= 0 ? plus : minus, px, py, x, y);

                px = x;
                py = y;
            }

            var v = _cum[last];
            var text = "kum. " + Strength.Format(v, true);
            var size = ctx.MeasureString(text, _bold);
            var color = (v >= 0 ? PositiveColor : NegativeColor).Convert();
            ctx.DrawString(text, _bold, color, region.Right - size.Width - 6, top + 2);
        }

        private void DrawRows(RenderContext ctx, List<StrengthRow> rows, int x, int y, int lineH, bool above)
        {
            foreach (var r in rows)
            {
                var text = Strength.Format(r.Value, Abbreviate);
                var font = r.Kind == RowKind.Total && BoldTotal ? _bold : _font;
                var w = ctx.MeasureString(text, font).Width;
                ctx.DrawString(text, font, ColorOf(r.Value, above), x - w / 2, y);
                y += lineH;
            }
        }

        private Color ColorOf(double v, bool above)
        {
            if (Coloring == NumberColoring.BySide)
                return (above ? AboveColor : BelowColor).Convert();

            var sign = Strength.SignOf(v);
            return (sign > 0 ? PositiveColor : sign < 0 ? NegativeColor : ZeroColor).Convert();
        }

        private void EnsureFonts()
        {
            if (_font != null && _fontFor == FontSize)
                return;

            _fontFor = FontSize;
            _font = new RenderFont("Arial", FontSize);
            _bold = new RenderFont("Arial", FontSize, FontStyle.Bold);
        }

        #endregion
    }
}
