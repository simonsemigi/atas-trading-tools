using System;
using System.Collections.Generic;

namespace AtasTradingTools.Tests
{
    /// <summary>Testy StrengthEngine na ručně postavených svíčkách (ceny = celé ticky).</summary>
    internal static class Program
    {
        private static int _failed;

        private static int Main()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            Run(nameof(FourRules), FourRules);
            Run(nameof(CloseLevelBelongsToBody), CloseLevelBelongsToBody);
            Run(nameof(PushAndAbsorbedSplit), PushAndAbsorbedSplit);
            Run(nameof(TotalIsPushMinusAbsorbed), TotalIsPushMinusAbsorbed);
            Run(nameof(RowSumsMatchFootprintRows), RowSumsMatchFootprintRows);
            Run(nameof(RowsOrderNearestToCandleIsTotal), RowsOrderNearestToCandleIsTotal);
            Run(nameof(ResetClearsEverything), ResetClearsEverything);
            Run(nameof(Formatting), Formatting);
            Run(nameof(BalanceScale), BalanceScale);
            Run(nameof(NetIsUpMinusDown), NetIsUpMinusDown);

            Console.WriteLine(_failed == 0 ? "OK — všechny testy prošly" : $"SELHALO: {_failed}");
            return _failed == 0 ? 0 : 1;
        }

        /// <summary>
        /// Zadání, každé pravidlo na jedné úrovni mimo close:
        /// nad sellerskou − / nad buyerskou + / pod buyerskou − / pod sellerskou +.
        /// </summary>
        private static void FourRules()
        {
            // close 10, úroveň 5 pod close
            Eq(-30, Single(5, -30, 0, 10).UpAbsorbed, "close nad sellerskou deltou = záporná");
            Eq(30, Single(5, 30, 0, 10).UpPush, "close nad buyerskou deltou = kladná");

            // close 10, úroveň 15 nad close
            Eq(-30, Single(15, 30, 20, 10).DownAbsorbed, "close pod buyerskou deltou = záporná");
            Eq(30, Single(15, -30, 20, 10).DownPush, "close pod sellerskou deltou = kladná");

            // celková = tlačící − absorbovaní, i z absorbovaných je síla
            Eq(30, Single(5, -30, 0, 10).Up, "celková nahoru ze samých absorbovaných");
            Eq(30, Single(15, 30, 20, 10).Down, "celková dolů ze samých absorbovaných");

            // úroveň pod close se síly dolů nedotkne a naopak
            Eq(0, Single(5, -30, 0, 10).Down, "úroveň pod close nepatří do síly dolů");
            Eq(0, Single(15, 30, 20, 10).Up, "úroveň nad close nepatří do síly nahoru");
        }

        /// <summary>Úroveň na close: býčí svíčka → nahoru, medvědí → dolů, doji → nikam.</summary>
        private static void CloseLevelBelongsToBody()
        {
            var bull = Single(10, 40, 0, 10);
            Eq(40, bull.Up, "býčí: close úroveň do síly nahoru");
            Eq(0, bull.Down, "býčí: close úroveň ne do síly dolů");
            Check(bull.CloseSide == CloseLevelSide.Up, "býčí: strana Up");

            var bear = Single(10, 40, 20, 10);
            Eq(-40, bear.DownAbsorbed, "medvědí: buyeři na close jsou absorbovaní shora");
            Eq(40, bear.Down, "medvědí: celková dolů");
            Eq(0, bear.Up, "medvědí: close úroveň ne do síly nahoru");
            Check(bear.CloseSide == CloseLevelSide.Down, "medvědí: strana Down");

            var doji = Single(10, 40, 10, 10);
            Eq(0, doji.Up, "doji: nikam (nahoru)");
            Eq(0, doji.Down, "doji: nikam (dolů)");
            Eq(0, doji.Levels, "doji: úroveň se nepočítá");
        }

        private static void PushAndAbsorbedSplit()
        {
            // býčí svíčka open 2, close 6, high 9, low 0
            var levels = new long[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };
            var deltas = new double[] { 5, -3, 10, -7, 2, 0, -4, 6, -8, 1 };
            var s = Strength.Compute(levels, deltas, 2, 6);

            // pod close + close (býčí): 0..6
            Eq(5 + 10 + 2, s.UpPush, "tlačící buyeři pod close");
            Eq(-3 - 7 - 4, s.UpAbsorbed, "absorbovaní selleři pod close (včetně close úrovně)");

            // nad close: 7..9
            Eq(8, s.DownPush, "tlačící selleři nad close");
            Eq(-(6 + 1), s.DownAbsorbed, "absorbovaní buyeři nad close");
            Eq(10, s.Levels, "všechny úrovně započítané");

            Check(s.UpPush >= 0 && s.DownPush >= 0, "tlačící jsou vždy ≥ 0");
            Check(s.UpAbsorbed <= 0 && s.DownAbsorbed <= 0, "absorbovaní jsou vždy ≤ 0");
        }

        /// <summary>Screenshot: tlačící +197, absorbovaní −260 → celková 457.</summary>
        private static void TotalIsPushMinusAbsorbed()
        {
            var shot = new Strength();
            shot.Reset(20, 0);             // medvědí, close 0 na lowu
            shot.Add(5, -197);             // selleři nad close
            shot.Add(6, 260);              // buyeři nad close
            Eq(197, shot.DownPush, "tlačící");
            Eq(-260, shot.DownAbsorbed, "absorbovaní");
            Eq(457, shot.Down, "celková = 197 − (−260)");

            var rnd = new Random(7);

            for (var t = 0; t < 500; t++)
            {
                var n = rnd.Next(1, 40);
                var levels = new long[n];
                var deltas = new double[n];

                for (var i = 0; i < n; i++)
                {
                    levels[i] = i;
                    deltas[i] = rnd.Next(-50, 51);
                }

                long open = rnd.Next(0, n), close = rnd.Next(0, n);
                var s = Strength.Compute(levels, deltas, open, close);

                double below = 0, above = 0;

                for (var i = 0; i < n; i++)
                {
                    var toUp = levels[i] < close || (levels[i] == close && close > open);
                    var toDown = levels[i] > close || (levels[i] == close && close < open);

                    // celková = součet absolutních delt na své straně
                    if (toUp)
                        below += Math.Abs(deltas[i]);
                    else if (toDown)
                        above += Math.Abs(deltas[i]);
                }

                if (!Near(s.Up, below) || !Near(s.Down, above) || !Near(s.Up, s.UpPush - s.UpAbsorbed)
                    || !Near(s.Down, s.DownPush - s.DownAbsorbed))
                {
                    Check(false, $"náhodná svíčka {t}: up {s.Up} vs {below}, down {s.Down} vs {above}");
                    return;
                }
            }
        }

        /// <summary>Tick +50 a tick −30 v jednom řádku footprintu = řádek +20, ne tlačící 50 a absorbovaní −30.</summary>
        private static void RowSumsMatchFootprintRows()
        {
            var rows = new RowSums();
            var s = new Strength();

            // býčí svíčka, ticky 0..11, řádky po 4: [0..3] [4..7] [8..11], close 11 v řádku 2
            rows.Reset(0, 11, 4);
            rows.Add(0, 50);
            rows.Add(1, -30);
            rows.Add(5, -10);
            rows.Add(6, 4);
            rows.FillTo(s, 0, 11);

            Eq(20, s.UpPush, "řádek 0: +50 −30 = +20");
            Eq(-6, s.UpAbsorbed, "řádek 1: −10 +4 = −6");
            Eq(26, s.Up, "celková 20 − (−6)");

            // po 1 ticku jde rozklad po tickách
            rows.Reset(0, 11, 1);
            rows.Add(0, 50);
            rows.Add(1, -30);
            rows.FillTo(s, 0, 11);
            Eq(50, s.UpPush, "po tickách tlačící");
            Eq(-30, s.UpAbsorbed, "po tickách absorbovaní");

            // záporné ticky se dělí dolů, ne k nule
            Check(Strength.Row(-1, 4) == -1 && Strength.Row(-4, 4) == -1 && Strength.Row(-5, 4) == -2
                  && Strength.Row(3, 4) == 0, "Row pro záporné ticky");
        }

        private static void RowsOrderNearestToCandleIsTotal()
        {
            var s = Strength.Compute(new long[] { 0, 1, 3, 4 }, new double[] { 5, -2, -6, 3 }, 0, 2);

            var below = s.Rows(true, true, true, true);
            Check(below.Count == 3 && below[0].Kind == RowKind.Total && below[1].Kind == RowKind.Push
                  && below[2].Kind == RowKind.Absorbed, "pod svíčkou shora: celková, tlačící, absorbovaní");
            Eq(7, below[0].Value, "celková nahoru (5 tlačící − (−2) absorbovaní)");

            var above = s.Rows(false, true, true, true);
            Check(above.Count == 3 && above[0].Kind == RowKind.Absorbed && above[1].Kind == RowKind.Push
                  && above[2].Kind == RowKind.Total, "nad svíčkou shora: absorbovaní, tlačící, celková");
            Eq(9, above[2].Value, "celková dolů (6 tlačící − (−3) absorbovaní)");

            var only = s.Rows(true, false, true, false);
            Check(only.Count == 1 && only[0].Kind == RowKind.Push, "jen tlačící");
            Eq(0, s.Rows(false, false, false, false).Count, "nic zapnutého = žádný řádek");
        }

        private static void ResetClearsEverything()
        {
            var s = new Strength();
            s.Reset(0, 10);
            s.Add(5, 100);
            s.Add(15, -100);
            s.Reset(10, 0);
            Check(s.UpPush == 0 && s.UpAbsorbed == 0 && s.DownPush == 0 && s.DownAbsorbed == 0 && s.Levels == 0,
                  "Reset vynuluje součty");
            Check(s.CloseSide == CloseLevelSide.Down, "Reset přepočítá stranu close");

            var c = s.Clone();
            Check(c.SameAs(s), "Clone = SameAs");
            c.Add(3, 1);
            Check(!c.SameAs(s), "změna klonu není změna originálu");
        }

        private static void Formatting()
        {
            Str("0", Strength.Format(0, true));
            Str("0", Strength.Format(0.001, true));
            Str("+12", Strength.Format(12, true));
            Str("-250", Strength.Format(-250, true));
            Str("+9999", Strength.Format(9999, true));
            Str("+12.3k", Strength.Format(12345, true));
            Str("+12345", Strength.Format(12345, false));
            Str("-123k", Strength.Format(-123456, true));
            Str("+1.23M", Strength.Format(1234567, true));
            Str("+0.53", Strength.Format(0.534, true));
            Str("-12.5", Strength.Format(-12.46, true));

            // barva jde podle SignOf — musí sedět na to, co ukáže text
            Check(Strength.SignOf(0.004) == 0 && Strength.Format(0.004, true) == "0", "pod 0,005 je nula i barvou");
            Check(Strength.SignOf(-0.006) == -1 && Strength.Format(-0.006, true) == "-0.01", "-0,006 je záporné i barvou");
        }

        /// <summary>Barva svíčky: poměr tlaku zdola a shora na −1 … +1.</summary>
        // Kumulativní síla sčítá nahoru − dolů, v kontraktech.
        private static void NetIsUpMinusDown()
        {
            // pod close: buyeři +150, selleři −30 → nahoru 180; nad close: selleři −197, buyeři +260 → dolů 457
            var s = Strength.Compute(new long[] { 0, 1, 8, 9 }, new double[] { 150, -30, -197, 260 }, 0, 5);
            Eq(180, s.Up, "nahoru");
            Eq(457, s.Down, "dolů");
            Eq(-277, s.Net, "nahoru − dolů");

            // kumulace dvou svíček
            var t = Strength.Compute(new long[] { 0 }, new double[] { 300 }, 0, 5);
            Eq(23, s.Net + t.Net, "součet");
        }

        private static void BalanceScale()
        {
            // jen zdola
            var up = Strength.Compute(new long[] { 0, 1 }, new double[] { 10, -5 }, 0, 5);
            Eq(1, up.Balance, "všechno pod close = +1");

            // jen shora
            var down = Strength.Compute(new long[] { 8, 9 }, new double[] { -10, 5 }, 9, 5);
            Eq(-1, down.Balance, "všechno nad close = −1");

            // 197 + 260 = 457 shora, 150 zdola → (150 − 457) / 607
            var mix = new Strength();
            mix.Reset(20, 10);
            mix.Add(15, -197);
            mix.Add(16, 260);
            mix.Add(5, 150);
            Eq((150.0 - 457) / 607, mix.Balance, "poměr ze screenshotu + tlak zdola");

            Eq(0, new Strength().Balance, "prázdná svíčka = 0, ne dělení nulou");

            var even = Strength.Compute(new long[] { 0, 9 }, new double[] { 7, -7 }, 0, 5);
            Eq(0, even.Balance, "stejně zdola i shora = 0");

            Check(Strength.Blend(120, 34, 0) == 120 && Strength.Blend(120, 34, 1) == 34
                  && Strength.Blend(120, 34, 0.5) == 77, "míchání kanálu");
            Check(Strength.Blend(0, 255, 2) == 255 && Strength.Blend(0, 255, -1) == 0, "síla mimo 0..1 se ořízne");

            // Text nad svíčkou: vždy dvě desetinná místa, aby čísla nad sebou neposkakovala.
            Check(Strength.FormatBalance(up.Balance) == "+1.00", "+1 se pise jako +1.00");
            Check(Strength.FormatBalance(down.Balance) == "-1.00", "-1 se pise jako -1.00");
            Check(Strength.FormatBalance(0.4237) == "+0.42", "zaokrouhleni na dve mista");
            Check(Strength.FormatBalance(-0.4237) == "-0.42", "zaporne se znamenkem");
            Check(Strength.FormatBalance(0) == "0.00", "nula bez znamenka");
            // Pod prahem SignOf je to nula a nesmi se objevit "-0.00".
            Check(Strength.FormatBalance(-0.004) == "0.00", "sum se nekresli jako -0.00");
            Check(Strength.FormatBalance(mix.Balance).Length == 5, "sirka textu je stejna pro vsechny hodnoty");
        }

        #region Pomocné

        private static Strength Single(long level, double delta, long open, long close)
            => Strength.Compute(new[] { level }, new[] { delta }, open, close);

        private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;

        private static void Run(string name, Action test)
        {
            var before = _failed;

            try
            {
                test();
            }
            catch (Exception e)
            {
                _failed++;
                Console.WriteLine($"  výjimka: {e.Message}");
            }

            Console.WriteLine($"{(_failed == before ? "ok  " : "FAIL")} {name}");
        }

        private static void Check(bool ok, string what)
        {
            if (ok)
                return;

            _failed++;
            Console.WriteLine($"  neplatí: {what}");
        }

        private static void Eq(double expected, double actual, string what)
            => Check(Near(expected, actual), $"{what} (čekáno {expected}, je {actual})");

        private static void Str(string expected, string actual)
            => Check(expected == actual, $"formát: čekáno „{expected}“, je „{actual}“");

        #endregion
    }
}
