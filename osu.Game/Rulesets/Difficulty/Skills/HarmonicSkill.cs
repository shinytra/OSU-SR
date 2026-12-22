// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Difficulty.Utils;
using osu.Game.Rulesets.Mods;

namespace osu.Game.Rulesets.Difficulty.Skills
{
    public abstract class HarmonicSkill : Skill
    {
        /// <summary>
        /// The sum of object weights, calculated during summation.
        /// Required for any calculations which need to normalise difficulty value.
        /// </summary>
        protected double ObjectWeightSum;

        /// <summary>
        /// Scaling factor applied as HarmonicScale / (1 + index) during weight calculations.
        /// A higher value will increase the influence of the hardest object difficulties during summation.
        /// </summary>
        protected virtual double HarmonicScale => 1.0;

        /// <summary>
        /// Exponent that controls the rate of which decay increases as the index increases.
        /// Values closer to 1 decay faster whilst lower values give more weight to lower object difficulties.
        /// </summary>
        protected virtual double DecayExponent => 0.9;

        protected HarmonicSkill(Mod[] mods)
            : base(mods)
        {
        }

        /// <summary>
        /// Returns the difficulty value of the current <see cref="DifficultyHitObject"/>. This value is calculated with or without respect to previous objects.
        /// </summary>
        protected abstract double ObjectDifficultyOf(DifficultyHitObject current);

        protected sealed override double ProcessInternal(DifficultyHitObject current)
            => ObjectDifficultyOf(current);

        /// <summary>
        /// Transforms the object difficulties specifically for final difficulty summation.
        /// This can be used to decrease weight of certain objects based on a skill-specific criteria.
        /// </summary>
        protected virtual List<double> GetTransformedDifficulties(List<double> difficulties) => difficulties;

        // OSU SR: the same powers are needed for every skill of every calculation (every skill has this exponent for now).
        private const double common_exponent = 0.9;

        private static readonly double[] common_powers = Enumerable.Range(0, 4096).Select(i => DiffUtils.Pow(i, common_exponent)).ToArray();

        private static double power(int index, double exponent)
            => exponent == common_exponent && index < common_powers.Length ? common_powers[index] : DiffUtils.Pow(index, exponent);

        public override double DifficultyValue()
        {
            ObjectWeightSum = 0;

            if (ObjectDifficulties.Count == 0)
                return 0;

            List<double> difficulties = GetTransformedDifficulties(ObjectDifficulties);

            double difficulty = 0;
            int index = 0;

            // Objects with 0 difficulty are excluded to avoid worst-case time complexity of the following sort (e.g. /b/2351871).
            // These objects will not contribute to the difficulty.
            // OSU SR: sorted as an array, which is several times faster than OrderDescending and gives the same numbers in the same order.
            double[] sorted = difficulties.Where(v => v > 0).ToArray();
            Array.Sort(sorted);

            double harmonicScale = HarmonicScale;
            double decayExponent = DecayExponent;

            for (int i = sorted.Length - 1; i >= 0; i--)
            {
                double obj = sorted[i];

                // Use a harmonic sum that considers each object of the map according to a predefined weight.
                double weight = (1 + (harmonicScale / (1 + index))) / (power(index, decayExponent) + 1 + (harmonicScale / (1 + index)));

                ObjectWeightSum += weight;

                difficulty += obj * weight;
                index += 1;
            }

            return difficulty;
        }

        /// <summary>
        /// Calculates the number of object difficulties weighted against the top object difficulty.
        /// </summary>
        public virtual double CountTopWeightedObjectDifficulties(double difficultyValue)
        {
            if (ObjectDifficulties.Count == 0)
                return 0.0;

            if (ObjectWeightSum == 0)
                return 0.0;

            double consistentTopObject = difficultyValue / ObjectWeightSum; // What would the top difficulty be if all object difficulties were identical

            if (consistentTopObject == 0)
                return 0;

            return ObjectDifficulties.Sum(d => DiffUtils.Logistic(d / consistentTopObject, 0.88, 10, 1.1));
        }

        public static double DifficultyToPerformance(double difficulty) => 4.0 * DiffUtils.Pow(difficulty, 3);
    }
}
