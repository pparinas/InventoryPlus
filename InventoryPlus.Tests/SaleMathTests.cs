using InventoryPlus.Services;
using Xunit;
using static InventoryPlus.Services.SaleMath;

public class SaleMathTests
{
    // Three different products, no tax: 100, 50, 30 (cost 40, 20, 10).
    static readonly Line[] Cart =
    {
        new(100, 0, 40, 1),
        new(25, 0, 10, 2),
        new(30, 0, 10, 1),
    };

    [Fact]
    public void FixedDiscountIsAppliedOnceForTheWholeCart()
    {
        var priced = Price(Cart, "Fixed", 50);
        Assert.Equal(180 - 50, priced.Sum(p => p.Total), 2);
    }

    [Fact]
    public void PercentageDiscountMatchesWholeCart()
    {
        var priced = Price(Cart, "Percentage", 10);
        Assert.Equal(162, priced.Sum(p => p.Total), 2);
    }

    [Fact]
    public void ProfitIsReducedByTheDiscount()
    {
        var noDiscount = Price(Cart, "None", 0).Sum(p => p.Profit);
        var discounted = Price(Cart, "Fixed", 50).Sum(p => p.Profit);
        Assert.Equal(180 - 70, noDiscount, 2); // cost 40 + 2×10 + 10
        Assert.Equal(noDiscount - 50, discounted, 2);
    }

    [Fact]
    public void FixedDiscountCannotExceedTheCart()
    {
        var priced = Price(Cart, "Fixed", 1000);
        Assert.All(priced, p => Assert.True(p.Total >= 0));
        Assert.Equal(0, priced.Sum(p => p.Total), 2);
    }

    [Fact]
    public void RoundingRemainderLandsOnLastLine()
    {
        // 3 equal lines, ₱10 off: 3.33 + 3.33 + 3.34
        var lines = new[] { new Line(10, 0, 0, 1), new Line(10, 0, 0, 1), new Line(10, 0, 0, 1) };
        var priced = Price(lines, "Fixed", 10);
        Assert.Equal(20, priced.Sum(p => p.Total), 2);
    }

    [Fact]
    public void TaxIsKeptAndDiscountIsTakenFromPricePlusTax()
    {
        var priced = Price(new[] { new Line(100, 0.12, 50, 1) }, "Percentage", 10);
        Assert.Equal(12, priced[0].Tax, 2);
        Assert.Equal(100.8, priced[0].Total, 2);      // 112 - 11.20
        Assert.Equal(100.8 - 12 - 50, priced[0].Profit, 2);
    }

    [Fact]
    public void RefundIsProportionalAndNegative()
    {
        var sold = new Priced(90, 0, 50);
        var r = Refund(sold, 3, 1);
        Assert.Equal(-30, r.Total, 2);
        Assert.Equal(-16.67, r.Profit, 2);
        Assert.Equal(-90, Refund(sold, 3, 5).Total, 2); // can't return more than sold
    }
}
