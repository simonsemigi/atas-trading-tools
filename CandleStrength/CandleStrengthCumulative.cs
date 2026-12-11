using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

using ATAS.Indicators;

#if ATASX
using MColor = System.Drawing.Color;          // ATAS X (macOS): SDK bez WPF
#else
using MColor = System.Windows.Media.Color;
#endif

namespace AtasTradingTools
{
    /// <summary>
    /// Kumulativní síla svíčky ve vlastním panelu pod grafem: součet
    /// (síla nahoru − síla dolů) svíčku po svíčce, v kontraktech — silné objemové svíčky váží víc.
    /// Síla se počítá stejně jako v indikátoru Síla svíčky (StrengthEngine.cs, footprint té svíčky
    /// vůči close). Samostatný indikátor, protože suita ani Síla svíčky panel mít nemůžou — zabere
    /// tedy jedno místo na grafu. Do suite nepatří (prepare.py bere jen CandleStrength.cs).
    /// </summary>
    [DisplayName("Síla svíčky – kumulativní")]
    public class CandleStrengthCumulative : Indicator
    {
        public enum ResetMode
        {
            [Display(Name = "Nikdy (od začátku grafu)")] Never,
            [Display(Name = "Každý den")] Day
        }

        protected readonly ValueDataSeries _cum = new("Cumulative", "Kumulativní síla")
        {
            VisualType = VisualMode.Line,
            Width = 2,
            ShowZeroValue = true,
            ShowCurrentValue = true
        };

        // „udělej mi sílu kumulativní taky na svíčky“ — O = součet před svíčkou,
        // C = po ní, H/L = O + síla nahoru / O − síla dolů (obě složky svíčky, net je mezi nimi).
        protected readonly CandleDataSeries _candles = new("StrengthCandles", "Kumulativní síla – svíčky")
        {
            UpCandleColor = MColor.FromArgb(255, 34, 197, 94),
            DownCandleColor = MColor.FromArgb(255, 239, 68, 68),
            BorderColor = MColor.FromArgb(255, 150, 150, 150),
            ShowCurrentValue = true
        };

        private readonly LineSeries _zero = new("Zero", "0") { Value = 0m, Width = 1 };

        protected readonly List<Strength> _bars = new();
        protected readonly List<DateTime> _days = new();
        private readonly RowSums _rows = new();
        private decimal _tick;
        private decimal _step;

        #region Settings

        private int _ticksPerRow = 1;

        [Display(Name = "Kroků ceny na řádek (jako footprint)", GroupName = "1. Výpočet", Order = 10,
                 Description = "Nastav stejně jako v indikátoru Síla svíčky, jinak se síla může lišit od čísel na grafu.")]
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

        private ResetMode _reset = ResetMode.Never;

        [Display(Name = "Nulovat", GroupName = "1. Výpočet", Order = 20,
                 Description = "Každý den = součet začíná od nuly první svíčkou dne (čas grafu).")]
        public ResetMode Reset
        {
            get => _reset;
            set
            {
                _reset = value;
                RecalculateValues();
            }
        }

        public enum ViewMode
        {
            [Display(Name = "Svíčky")] Candles,
            [Display(Name = "Čára")] Line
        }

        private ViewMode _view = ViewMode.Candles;

        [Display(Name = "Zobrazení", GroupName = "2. Vzhled", Order = 10)]
        public ViewMode View
        {
            get => _view;
            set
            {
                _view = value;
                ApplyView();
            }
        }

        protected virtual void ApplyView()
        {
            var candles = _view == ViewMode.Candles;
            _cum.VisualType = candles ? VisualMode.Hide : VisualMode.Line;
            _cum.ShowCurrentValue = !candles;
            _candles.IsHidden = !candles;
            _candles.ShowCurrentValue = candles;
        }

        #endregion

        public CandleStrengthCumulative() : base(true)
        {
            Panel = IndicatorDataProvider.NewPanel;

            _cum.Color = MColor.FromArgb(255, 45, 212, 191);
            _zero.Color = MColor.FromArgb(160, 128, 128, 128);

            DataSeries[0] = _cum;
            DataSeries.Add(_candles);
            LineSeries.Add(_zero);
            ApplyView();
        }

        protected override void OnCalculate(int bar, decimal value)
        {
            if (bar == 0)
            {
                _bars.Clear();
                _days.Clear();
                _tick = InstrumentInfo?.TickSize ?? 0m;
                _step = DetectStep();
            }

            // Předchozí svíčka ještě jednou: její poslední obchody mohly přijít až s otevřením další.
            var from = Math.Max(0, Math.Min(_bars.Count, bar) - 1);

            for (var b = from; b <= bar; b++)
            {
                if (Compute(b))
                    from = 0;           // jemnější krok = přepočítané všechny svíčky
            }

            for (var b = from; b <= bar && b < _bars.Count; b++)
            {
                var start = b == 0 || (Reset == ResetMode.Day && _days[b] != _days[b - 1]);
                Accumulate(b, start);
            }
        }

        /// <summary>Přírůstek svíčky b do kumulativní řady; start = první svíčka (dne).</summary>
        protected virtual void Accumulate(int b, bool start)
        {
            var s = _bars[b];
            var o = start ? 0 : (double)_cum[b - 1];
            var c = o + s.Net;
            _cum[b] = (decimal)c;
            var h = Math.Max(o + Math.Max(s.Up, 0), Math.Max(o, c));
            var l = Math.Min(o - Math.Max(s.Down, 0), Math.Min(o, c));
            _candles[b] = new Candle { Open = (decimal)o, High = (decimal)h, Low = (decimal)l, Close = (decimal)c };
        }

        /// <summary>Síla svíčky b; true = zjemnil se krok a dřívější svíčky se přepočítaly.</summary>
        private bool Compute(int b)
        {
            var c = GetCandle(b);
            var refined = RefineStep(c);

            if (refined)
            {
                for (var i = 0; i < b && i < _bars.Count; i++)
                    Fill(_bars[i], GetCandle(i));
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

        // Čtení footprintu stejně jako v CandleStrength.cs (tam beze změny kvůli suite).
        private void Fill(Strength s, IndicatorCandle c)
        {
            s.Reset(Steps(c.Open), Steps(c.Close));
            var levels = c.GetAllPriceLevels();

            if (levels == null)
                return;

            _rows.Reset(Steps(c.Low), Steps(c.High), TicksPerRow);

            foreach (var lv in levels)
                _rows.Add(Steps(lv.Price), (double)(lv.Ask - lv.Bid));

            _rows.FillTo(s, Steps(c.Open), Steps(c.Close));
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

        private decimal Snap(decimal min)
        {
            if (_tick <= 0)
                return min > 0 ? min : 1m;

            if (min <= _tick)
                return _tick;

            return _tick * Math.Max(1, Math.Round(min / _tick));
        }
    }
}
