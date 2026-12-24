// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.


using System;
using System.Collections.Generic;

namespace osu.Game.Rulesets.Osu.OsuSR
{
    /// <summary>Prefix sums of a skillset's difficulty per second along the grid.</summary>
    internal class StepRates
    {
        private readonly IReadOnlyList<double> edges;
        private readonly double[] sum;
        private readonly double[] squares;

        public StepRates(IReadOnlyList<double> edges, double[] rates)
        {
            this.edges = edges;
            sum = new double[rates.Length + 1];
            squares = new double[rates.Length + 1];

            for (int i = 0; i < rates.Length; i++)
            {
                double length = edges[i + 1] - edges[i];
                sum[i + 1] = sum[i] + rates[i] * length;
                squares[i + 1] = squares[i] + rates[i] * rates[i] * length;
            }
        }

        /// <summary>
        /// The difficulty per second between two edges, less when it is uneven: the mean, times the mean over the root mean square (1 when every step is as hard,
        /// 0.7 when half of them have nothing). Ten hard seconds beat one very hard bar in ten seconds with as much in all.
        /// </summary>
        public double Sustained(int from, int to)
        {
            double length = edges[to] - edges[from];
            double mean = (sum[to] - sum[from]) / length;
            double square = (squares[to] - squares[from]) / length;
            return square > 1e-12 && mean > 0 ? mean * Math.Min(1, mean / Math.Sqrt(square)) : 0;
        }
    }
}
