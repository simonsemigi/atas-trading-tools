using System;
using System.Collections.Generic;
using System.Globalization;

namespace AtasTradingTools
{
    /// <summary>Kam patří úroveň přímo na close: k tělu svíčky.</summary>
    public enum CloseLevelSide
    {
        /// <summary>Býčí svíčka — tělo je pod close, úroveň jde do síly nahoru.</summary>
        Up,

        /// <summary>Medvědí svíčka — tělo je nad close, úroveň jde do síly dolů.</summary>
        Down,

        /// <summary>Doji (open = close) — tělo nemá stranu, úroveň se nepočítá nikam.</summary>
        None
    }

    public enum RowKind
    {
        Total,
        Push,
        Absorbed
    }

    /// <summary>Jeden řádek popisku u svíčky.</summary>
    public sealed class StrengthRow
    {
        public readonly RowKind Kind;
        public readonly double Value;

        public StrengthRow(RowKind kind, double value)
        {
            Kind = kind;
            Value = value;
        }
    }

    /// <summary>
    /// Síla svíčky z delty po cenových úrovních footprintu té svíčky, vůči close.
    ///
    /// Síla nahoru (kreslí se pod svíčku) z úrovní pod close:
    ///   buyeři pod close  = tlačící     (+), close nad buyerskou deltou
    ///   selleři pod close = absorbovaní (−), close nad sellerskou deltou
    /// Síla dolů (kreslí se nad svíčku) z úrovní nad close:
    ///   selleři nad close = tlačící     (+), close pod sellerskou deltou
    ///   buyeři nad close  = absorbovaní (−), close pod buyerskou deltou
    /// Celková síla = tlačící − absorbovaní, absorbovaní ji tedy zvětšují
    /// (197 − (−260) = 457), takže je vždy ≥ 0. Řádek absorbovaných zůstává záporný.
    /// Úroveň přímo na close patří k tělu (viz <see cref="CloseLevelSide"/>).
    ///
    /// Ceny jsou celá čísla (ticky / kroky cen), aby se úroveň na close dala poznat přesně.
    /// Bez n-tic, Array.Copy a podobně — DeepCharts dll s nimi odmítne načíst.
    /// </summary>
    public sealed class Strength
    {
        public double UpPush, UpAbsorbed, DownPush, DownAbsorbed;
        public int Levels;
        public long Open, Close;
        public CloseLevelSide CloseSide;

        public double Up => UpPush - UpAbsorbed;

        public double Down => DownPush - DownAbsorbed;

        /// <summary>Síla nahoru − síla dolů: přírůstek kumulativní síly.</summary>
        public double Net => Up - Down;

        /// <summary>
        /// Porovnání tlaku zdola a shora na škále −1 … +1: (nahoru − dolů) / (nahoru + dolů).
        /// +1 = všechen tlak zdola, −1 = všechen shora, 0 = vyrovnané nebo prázdná svíčka.
        /// Poměr, ne rozdíl — barva je tak srovnatelná mezi tichou a rušnou svíčkou a nepotřebuje práh.
        /// </summary>
        public double Balance
        {
            get
            {
                var sum = Up + Down;
                return sum > 0 ? (Up - Down) / sum : 0;
            }
        }

        /// <summary>Kanál barvy mezi neutrální (síla 0) a krajní (síla 1); síla = |Balance|.</summary>
        public static byte Blend(byte neutral, byte extreme, double strength)
        {
            var t = Math.Max(0, Math.Min(1, strength));
            return (byte)(neutral + (extreme - neutral) * t + 0.5);   // kladné, takže + 0,5 = zaokrouhlení
        }

        public static CloseLevelSide SideOfClose(long open, long close)
            => close > open ? CloseLevelSide.Up : close < open ? CloseLevelSide.Down : CloseLevelSide.None;

        public void Reset(long open, long close)
        {
            UpPush = UpAbsorbed = DownPush = DownAbsorbed = 0;
            Levels = 0;
            Open = open;
            Close = close;
            CloseSide = SideOfClose(open, close);
        }

        /// <summary>Jedna cenová úroveň svíčky, delta = nákupy na asku − prodeje na bidu.</summary>
        public void Add(long level, double delta)
        {
            bool up;

            if (level < Close)
                up = true;
            else if (level > Close)
                up = false;
            else if (CloseSide == CloseLevelSide.Up)
                up = true;
            else if (CloseSide == CloseLevelSide.Down)
                up = false;
            else
                return;

            Levels++;

            if (up)
            {
                if (delta > 0)
                    UpPush += delta;
                else
                    UpAbsorbed += delta;
            }
            else
            {
                if (delta < 0)
                    DownPush -= delta;
                else
                    DownAbsorbed -= delta;
            }
        }

        public static Strength Compute(long[] levels, double[] deltas, long open, long close)
        {
            if (levels.Length != deltas.Length)
                throw new ArgumentException("Úrovní a delt musí být stejně");

            var s = new Strength();
            s.Reset(open, close);

            for (var i = 0; i < levels.Length; i++)
                s.Add(levels[i], deltas[i]);

            return s;
        }

        public Strength Clone()
        {
            var c = new Strength();
            c.CopyFrom(this);
            return c;
        }

        public void CopyFrom(Strength o)
        {
            UpPush = o.UpPush;
            UpAbsorbed = o.UpAbsorbed;
            DownPush = o.DownPush;
            DownAbsorbed = o.DownAbsorbed;
            Levels = o.Levels;
            Open = o.Open;
            Close = o.Close;
            CloseSide = o.CloseSide;
        }

        public bool SameAs(Strength o)
            => o != null && UpPush == o.UpPush && UpAbsorbed == o.UpAbsorbed && DownPush == o.DownPush
               && DownAbsorbed == o.DownAbsorbed && Levels == o.Levels && Open == o.Open && Close == o.Close;

        /// <summary>
        /// Řádky popisku shora dolů. Celková síla je vždy nejblíž svíčce: pod svíčkou nahoře,
        /// nad svíčkou dole. Pak tlačící, nejdál absorbovaní.
        /// </summary>
        public List<StrengthRow> Rows(bool up, bool total, bool push, bool absorbed)
        {
            var rows = new List<StrengthRow>();

            if (up)
            {
                if (total)
                    rows.Add(new StrengthRow(RowKind.Total, Up));

                if (push)
                    rows.Add(new StrengthRow(RowKind.Push, UpPush));

                if (absorbed)
                    rows.Add(new StrengthRow(RowKind.Absorbed, UpAbsorbed));
            }
            else
            {
                if (absorbed)
                    rows.Add(new StrengthRow(RowKind.Absorbed, DownAbsorbed));

                if (push)
                    rows.Add(new StrengthRow(RowKind.Push, DownPush));

                if (total)
                    rows.Add(new StrengthRow(RowKind.Total, Down));
            }

            return rows;
        }

        /// <summary>Popis pro tooltip / detail.</summary>
        public string Describe(bool abbreviate)
        {
            var close = CloseSide == CloseLevelSide.Up ? "úroveň close patří k síle nahoru (býčí tělo)"
                : CloseSide == CloseLevelSide.Down ? "úroveň close patří k síle dolů (medvědí tělo)"
                : "doji: úroveň close se nepočítá";

            return "Síla nahoru " + Format(Up, abbreviate) + "  (tlačící buyeři " + Format(UpPush, abbreviate)
                   + ", absorbovaní selleři " + Format(UpAbsorbed, abbreviate) + ")\n"
                   + "Síla dolů " + Format(Down, abbreviate) + "  (tlačící selleři " + Format(DownPush, abbreviate)
                   + ", absorbovaní buyeři " + Format(DownAbsorbed, abbreviate) + ")\n"
                   + close;
        }

        /// <summary>
        /// Číslo se znaménkem. Zkrácené: od 10 000 jako 12.3k, od milionu 1.23M. Malé hodnoty
        /// (krypto v kusech coinu) dostanou desetinná místa, celé kontrakty zůstanou celé.
        /// </summary>
        public static string Format(double v, bool abbreviate)
        {
            var sign = SignOf(v);

            if (sign == 0)
                return "0";

            var a = Math.Abs(v);
            string num;

            if (abbreviate && a >= 1e6)
                num = (a / 1e6).ToString("0.##", CultureInfo.InvariantCulture) + "M";
            else if (abbreviate && a >= 1e4)
                num = (a / 1e3).ToString(a >= 1e5 ? "0" : "0.#", CultureInfo.InvariantCulture) + "k";
            else if (a >= 100)
                num = a.ToString("0", CultureInfo.InvariantCulture);
            else if (a >= 10)
                num = a.ToString("0.#", CultureInfo.InvariantCulture);
            else
                num = a.ToString("0.##", CultureInfo.InvariantCulture);

            return (sign > 0 ? "+" : "-") + num;
        }

        /// <summary>
        /// Znaménko tak, jak ho ukáže <see cref="Format"/>: co se zaokrouhlí na 0 (pod 0,005),
        /// je nula — barva pak sedí na zobrazený text.
        /// </summary>
        public static int SignOf(double v) => v >= 0.005 ? 1 : v <= -0.005 ? -1 : 0;

        /// <summary>
        /// <see cref="Balance"/> jako text: vždy dvě desetinná místa se znaménkem — „+0.42“,
        /// „-1.00“, „0.00“. Pevný počet míst schválně, aby čísla nad svíčkami měla stejnou
        /// šířku a při čtení grafu neposkakovala. Rozsah je z definice −1 … +1, takže se na
        /// rozdíl od <see cref="Format"/> nezkracuje ani neřeší tisíce.
        /// </summary>
        public static string FormatBalance(double v)
        {
            var sign = SignOf(v);
            var text = Math.Abs(v).ToString("0.00", CultureInfo.InvariantCulture);
            return sign > 0 ? "+" + text : sign < 0 ? "-" + text : text;
        }

        /// <summary>Řádek footprintu, do kterého tick patří (po N tickách, zarovnané na násobky N).</summary>
        public static long Row(long tick, int ticksPerRow)
        {
            long n = Math.Max(1, ticksPerRow);
            return tick >= 0 ? tick / n : (tick - n + 1) / n;
        }
    }

    /// <summary>
    /// Delta po tickách složená do řádků po N tickách, jak je ukazuje footprint. Na tlačící
    /// a absorbované se dělí až řádky: tick +50 a tick −30 v jednom řádku footprint ukáže
    /// jako +20, a tak to musí počítat i indikátor — po tickách by vyšlo tlačící 50
    /// a absorbovaní −30, celková síla stejná, ale rozklad by s grafem neseděl.
    /// </summary>
    public sealed class RowSums
    {
        private double[] _sum = new double[0];
        private long _lo;
        private int _n, _tpr = 1;

        public void Reset(long lowTick, long highTick, int ticksPerRow)
        {
            _tpr = Math.Max(1, ticksPerRow);
            _lo = Strength.Row(lowTick, _tpr);
            _n = (int)Math.Max(1, Strength.Row(highTick, _tpr) - _lo + 1);

            if (_sum.Length < _n)
                _sum = new double[_n];

            for (var i = 0; i < _n; i++)
                _sum[i] = 0;
        }

        public void Add(long tick, double delta)
        {
            var r = Strength.Row(tick, _tpr) - _lo;

            if (r >= 0 && r < _n)
                _sum[r] += delta;
        }

        /// <summary>Řádky do síly svíčky; open a close jdou do řádků stejně jako úrovně.</summary>
        public void FillTo(Strength s, long openTick, long closeTick)
        {
            s.Reset(Strength.Row(openTick, _tpr), Strength.Row(closeTick, _tpr));

            for (var i = 0; i < _n; i++)
                s.Add(_lo + i, _sum[i]);
        }
    }
}
