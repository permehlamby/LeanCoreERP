using FinanceCore.Core.Masters;

namespace FinanceCore.Core.Tests;

/// <summary>The consistency of the unit conversions of a tenant (10, 3.4), checked without a database.</summary>
public class UnitConversionConsistencyTests
{
    private static UnitConversionConsistency.Edge E(string from, string to, decimal factor) => new(from, to, factor);

    // 1 t = 1000 kg and 1 kg = 1000 g
    private static readonly UnitConversionConsistency.Edge[] Base = [E("TNE", "KGM", 1000m), E("KGM", "GRM", 1000m)];

    [Fact]
    public void OneTonneCannotBeTenGramsWhenItIsAThousandKilogramsAndAKilogramIsAThousandGrams()
    {
        var c = UnitConversionConsistency.Check(Base, "TNE", "GRM", 10m);
        Assert.NotNull(c);
        Assert.Equal("1000000", c!.ImpliedFactor);
        Assert.Equal(["TNE", "KGM", "GRM"], c.Path);
    }

    [Theory]
    [InlineData("TNE", "GRM", "1000000")]
    [InlineData("TNE", "GRM", "1000000.0000000000")]
    [InlineData("GRM", "TNE", "0.000001")]
    [InlineData("KGM", "TNE", "0.001")]
    public void TheConsistentValueIsAccepted(string from, string to, string factor) =>
        Assert.Null(UnitConversionConsistency.Check(Base, from, to, decimal.Parse(factor, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void ARowThatRepeatsAConnectedPairInTheOtherDirectionWithTheWrongFactorIsRefused()
    {
        var c = UnitConversionConsistency.Check(Base, "GRM", "TNE", 0.00001m);
        Assert.NotNull(c);
        Assert.Equal("0.000001", c!.ImpliedFactor);
    }

    [Fact]
    public void ItWorksWhicheverWayTheExistingRowsPoint()
    {
        UnitConversionConsistency.Edge[] rows = [E("KGM", "TNE", 0.001m), E("GRM", "KGM", 0.001m)];
        Assert.Null(UnitConversionConsistency.Check(rows, "TNE", "GRM", 1000000m));
        Assert.NotNull(UnitConversionConsistency.Check(rows, "TNE", "GRM", 10m));
    }

    [Fact]
    public void UnitsThatAreNotConnectedYetAreNotJudged()
    {
        Assert.Null(UnitConversionConsistency.Check(Base, "LTR", "MLT", 1000m));
        Assert.Null(UnitConversionConsistency.Check(Base, "TNE", "LTR", 5m));
        Assert.Null(UnitConversionConsistency.Check([], "TNE", "GRM", 10m));
    }

    [Fact]
    public void ItIsExactAThirdIsNotTheTenDecimalApproximation()
    {
        UnitConversionConsistency.Edge[] rows = [E("AAA", "BBB", 3m)];
        var c = UnitConversionConsistency.Check(rows, "BBB", "AAA", 0.3333333333m);
        Assert.NotNull(c);
        Assert.Equal("1/3", c!.ImpliedFactor);
    }

    [Fact]
    public void ACycleThatMultipliesOutIsFineAndOneThatDoesNotIsNot()
    {
        UnitConversionConsistency.Edge[] rows = [E("A", "B", 2m), E("B", "C", 3m)];
        Assert.Null(UnitConversionConsistency.Check(rows, "A", "C", 6m));
        Assert.NotNull(UnitConversionConsistency.Check(rows, "C", "A", 0.1666666667m));   // 1/6 has no ten-digit decimal: only an exact fraction can agree
        Assert.NotNull(UnitConversionConsistency.Check(rows, "A", "C", 7m));
    }

    [Fact]
    public void TheAnswerDoesNotDependOnTheOrderOfTheRows()
    {
        UnitConversionConsistency.Edge[] a = [E("TNE", "KGM", 1000m), E("KGM", "GRM", 1000m), E("TNE", "GRM", 1000000m)];
        var reversed = a.Reverse().ToArray();
        foreach (var rows in new[] { a, reversed })
        {
            Assert.Null(UnitConversionConsistency.Check(rows.Where(r => r.To != "GRM" || r.From != "TNE"), "TNE", "GRM", 1000000m));
            Assert.Equal("1000000", UnitConversionConsistency.Check(rows.Where(r => r.To != "GRM" || r.From != "TNE"), "TNE", "GRM", 5m)!.ImpliedFactor);
        }
    }

    [Fact]
    public void RowsWithoutMeaningAreIgnored()
    {
        Assert.Null(UnitConversionConsistency.Check([E("A", "A", 2m), E("A", "B", 0m)], "A", "B", 3m));
        Assert.Null(UnitConversionConsistency.Check(Base, "KGM", "KGM", 1m));
    }

    [Fact]
    public void TheStandardSetOfApplyCoreHasNoContradiction()
    {
        (string From, string To, decimal Factor)[] standard =
        [
            ("GRM", "KGM", 0.001m), ("GRM", "TNE", 0.000001m), ("KGM", "TNE", 0.001m),
            ("MLT", "LTR", 0.001m), ("MLT", "MTQ", 0.000001m), ("LTR", "MTQ", 0.001m),
            ("MMT", "CMT", 0.1m), ("MMT", "MTR", 0.001m), ("MMT", "KMT", 0.000001m),
            ("CMT", "MTR", 0.01m), ("CMT", "KMT", 0.00001m), ("MTR", "KMT", 0.001m),
        ];
        // each row against all the others
        for (int i = 0; i < standard.Length; i++)
        {
            var others = standard.Where((_, j) => j != i).Select(s => E(s.From, s.To, s.Factor)).ToArray();
            Assert.Null(UnitConversionConsistency.Check(others, standard[i].From, standard[i].To, standard[i].Factor));
        }
    }
}
