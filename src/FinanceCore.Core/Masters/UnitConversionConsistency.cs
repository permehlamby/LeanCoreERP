using System.Globalization;
using System.Numerics;

namespace FinanceCore.Core.Masters;

/// <summary>
/// The consistency of the tenant's unit conversions (10, 3.4). A row says: 1 `from` = `factor` `to`. If 1 t = 1000 kg and 1 kg = 1000 g, then 1 t = 1,000,000 g, so a row that
/// says 1 t = 10 g contradicts them. The lookup does not chain, so a contradiction never gives a wrong quantity today, but the master data would contradict itself and any
/// later route (a new row, a chain) could pick either answer. A write that would create a contradiction is refused.
/// Exact: the factors are decimals of at most 10 fraction digits and are compared as fractions of BigInteger, never as floating point.
/// </summary>
public static class UnitConversionConsistency
{
    /// <summary>An active row of unit_conversion.</summary>
    public sealed record Edge(string From, string To, decimal Factor);

    /// <param name="Path">The units that connect `from` and `to` through the existing rows, for example ["TNE", "KGM", "GRM"].</param>
    /// <param name="ImpliedFactor">What 1 `from` is worth in `to` according to the existing rows, as an exact decimal, or "n/d" when it has none.</param>
    public sealed record Conflict(IReadOnlyList<string> Path, string ImpliedFactor);

    /// <summary>
    /// Null when the new or changed row agrees with the existing rows, or when its two units are not connected through them yet. `existing` are the ACTIVE rows other than the
    /// one being written. If the existing rows contradict each other already, the answer follows the first route found from `from`.
    /// </summary>
    public static Conflict? Check(IEnumerable<Edge> existing, string from, string to, decimal factor)
    {
        if (from == to || factor <= 0) return null;
        var adjacent = new Dictionary<string, List<(string Unit, Fraction Ratio)>>(StringComparer.Ordinal);
        void Add(string a, string b, Fraction ratio)
        {
            if (!adjacent.TryGetValue(a, out var list)) adjacent[a] = list = [];
            list.Add((b, ratio));
        }
        foreach (Edge e in existing)
        {
            if (e.From == e.To || e.Factor <= 0) continue;
            Fraction f = Fraction.Of(e.Factor);
            // 1 from = f to  =>  size(from) = f * size(to)
            Add(e.From, e.To, f.Inverse());
            Add(e.To, e.From, f);
        }
        if (!adjacent.ContainsKey(from) || !adjacent.ContainsKey(to)) return null;

        // walk from `from` (size 1) in order of the units, so that the answer does not depend on the order of the rows
        var size = new Dictionary<string, Fraction>(StringComparer.Ordinal) { [from] = Fraction.One };
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        var queue = new Queue<string>(new[] { from });
        while (queue.Count > 0)
        {
            string u = queue.Dequeue();
            foreach (var (unit, ratio) in adjacent[u].OrderBy(x => x.Unit, StringComparer.Ordinal))
            {
                if (size.ContainsKey(unit)) continue;
                size[unit] = size[u].Times(ratio);
                parent[unit] = u;
                queue.Enqueue(unit);
            }
        }
        if (!size.TryGetValue(to, out Fraction sizeTo)) return null;

        // 1 from = (size(from) / size(to)) to, and size(from) is 1
        Fraction implied = sizeTo.Inverse();
        if (implied.Equals(Fraction.Of(factor))) return null;
        var path = new List<string> { to };
        for (string x = to; parent.TryGetValue(x, out string? p); x = p) path.Add(p);
        path.Reverse();
        return new Conflict(path, implied.ToText());
    }

    /// <summary>A positive fraction in lowest terms.</summary>
    private readonly record struct Fraction(BigInteger N, BigInteger D)
    {
        public static readonly Fraction One = new(BigInteger.One, BigInteger.One);

        public static Fraction Of(decimal value)
        {
            int[] bits = decimal.GetBits(value);
            int scale = (bits[3] >> 16) & 0xFF;
            BigInteger mantissa = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
            return Reduce(mantissa, BigInteger.Pow(10, scale));
        }

        private static Fraction Reduce(BigInteger n, BigInteger d)
        {
            BigInteger g = BigInteger.GreatestCommonDivisor(n, d);
            return g.IsOne || g.IsZero ? new(n, d) : new(n / g, d / g);
        }

        public Fraction Inverse() => new(D, N);
        public Fraction Times(Fraction o) => Reduce(N * o.N, D * o.D);

        /// <summary>An exact decimal when there is one ("1000000", "0.01"), otherwise "n/d".</summary>
        public string ToText()
        {
            BigInteger d = D;
            int twos = 0, fives = 0;
            while ((d % 2).IsZero) { d /= 2; twos++; }
            while ((d % 5).IsZero) { d /= 5; fives++; }
            if (!d.IsOne) return N.ToString(CultureInfo.InvariantCulture) + "/" + D.ToString(CultureInfo.InvariantCulture);
            int k = Math.Max(twos, fives);
            string digits = (N * BigInteger.Pow(10, k) / D).ToString(CultureInfo.InvariantCulture).PadLeft(k + 1, '0');
            string text = k == 0 ? digits : digits[..^k] + "." + digits[^k..];
            return text.Contains('.') ? text.TrimEnd('0').TrimEnd('.') : text;
        }
    }
}
