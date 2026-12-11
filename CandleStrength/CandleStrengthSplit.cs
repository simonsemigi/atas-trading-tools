using System.ComponentModel;

using ATAS.Indicators;

#if ATASX
using MColor = System.Drawing.Color;          // ATAS X (macOS): SDK bez WPF
#else
using MColor = System.Windows.Media.Color;
#endif

namespace AtasTradingTools
{
    /// <summary>
    /// Kumulativní síla svíčky rozdělená na tlačící a absorbované.
    /// Celková síla = tlačící + absorbovaní; tady jde každá složka zvlášť:
    ///   tlačící     = Σ (buyeři pod close − selleři nad close)        — agrese, kterou cena pustila;
    ///   absorbovaní = Σ (selleři pod close − buyeři nad close)        — agrese, kterou cena pohltila
    ///                 (kladné = absorbovaní selleři pod close, býčí).
    /// Na ZEC 1H (1 910 svíček) jdou tlačící skoro s CVD (korelace 0,84), absorbovaní jsou na CVD
    /// skoro nezávislí (−0,23) — to je ta nová informace. Výpočet beze změny z CandleStrengthCumulative.
    /// </summary>
    [DisplayName("Síla svíčky – tlačící a absorbovaní")]
    public class CandleStrengthSplit : CandleStrengthCumulative
    {
        // Čtyři složky: býčí nad nulou, medvědí pod nulou, tlačící plná
        // barva, absorbovaní světlejší odstín. Čisté řady (tlačící, absorbovaní) jsou schované,
        // dají se zapnout v nastavení řad.
        private readonly ValueDataSeries _bullPush = Line("BullPush", "Býčí tlačící – buyeři pod close", 255, 34, 197, 94);
        private readonly ValueDataSeries _bullAbs = Line("BullAbsorbed", "Býčí absorbovaní – selleři pod close", 255, 163, 230, 53);
        private readonly ValueDataSeries _bearPush = Line("BearPush", "Medvědí tlačící – selleři nad close", 255, 239, 68, 68);
        private readonly ValueDataSeries _bearAbs = Line("BearAbsorbed", "Medvědí absorbovaní – buyeři nad close", 255, 255, 159, 67);
        private readonly ValueDataSeries _push = Line("Push", "Tlačící čistě (kumulativně)", 255, 45, 212, 191);
        private readonly ValueDataSeries _absorbed = Line("Absorbed", "Absorbovaní čistě (kumulativně)", 255, 200, 200, 200);

        private static ValueDataSeries Line(string id, string name, byte a, byte r, byte g, byte b)
            => new(id, name)
            {
                VisualType = VisualMode.Line,
                Width = 2,
                ShowZeroValue = true,
                ShowCurrentValue = true,
                Color = MColor.FromArgb(a, r, g, b)
            };

        protected override void ApplyView()
        {
            _cum.VisualType = VisualMode.Hide;   // tady jsou čtyři složky, souhrn ani svíčky ne
            _cum.ShowCurrentValue = false;
            _candles.IsHidden = true;
            _candles.ShowCurrentValue = false;
        }

        public CandleStrengthSplit()
        {
            _cum.VisualType = VisualMode.Hide;
            _cum.ShowCurrentValue = false;
            _push.VisualType = VisualMode.Hide;
            _push.ShowCurrentValue = false;
            _absorbed.VisualType = VisualMode.Hide;
            _absorbed.ShowCurrentValue = false;

            DataSeries.Add(_bullPush);
            DataSeries.Add(_bullAbs);
            DataSeries.Add(_bearPush);
            DataSeries.Add(_bearAbs);
            DataSeries.Add(_push);
            DataSeries.Add(_absorbed);
        }

        private static void Add(ValueDataSeries ser, int b, bool start, double v)
            => ser[b] = (decimal)((start ? 0 : (double)ser[b - 1]) + v);

        protected override void Accumulate(int b, bool start)
        {
            base.Accumulate(b, start);
            var s = _bars[b];
            // UpAbsorbed a DownAbsorbed jsou v Strength záporné, DownPush kladné.
            Add(_bullPush, b, start, s.UpPush);
            Add(_bullAbs, b, start, -s.UpAbsorbed);
            Add(_bearPush, b, start, -s.DownPush);
            Add(_bearAbs, b, start, s.DownAbsorbed);
            Add(_push, b, start, s.UpPush - s.DownPush);
            Add(_absorbed, b, start, s.DownAbsorbed - s.UpAbsorbed);
        }
    }
}
