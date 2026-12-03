using backend_stockpilot.Controllers;
using backend_stockpilot.Models;

namespace StockPilot.UnitTests;

public class InventoryControllerTests
{
    [Theory]
    [InlineData(0, 5, "OutOfStock")]
    [InlineData(-3, 5, "OutOfStock")]
    [InlineData(0, 0, "OutOfStock")]
    [InlineData(1, 5, "Low")]
    [InlineData(5, 5, "Low")]
    [InlineData(6, 5, "InStock")]
    [InlineData(1, 0, "InStock")]
    public void StockStatus_ClassifiesOnHandAgainstReorderLevel(int onHand, int reorder, string expected)
    {
        Assert.Equal(expected, InventoryController.StockStatus(onHand, reorder));
    }

    [Theory]
    [InlineData("OutOfStock", 0)]
    [InlineData("Low", 1)]
    [InlineData("InStock", 2)]
    [InlineData("Inactive", 3)]
    [InlineData("Anything else", 3)]
    public void StatusRank_OrdersMostUrgentFirst(string status, int expected)
    {
        Assert.Equal(expected, InventoryController.StatusRank(status));
    }

    [Theory]
    [InlineData(MovementType.Receive, "Stock received")]
    [InlineData(MovementType.Return, "Returned to inventory")]
    [InlineData(MovementType.Damage, "Damaged goods")]
    [InlineData(MovementType.Missing, "Missing stock")]
    [InlineData(MovementType.Correction, "Manual correction")]
    [InlineData(MovementType.Opening, "Manual correction")]
    [InlineData(MovementType.Refund, "Manual correction")]
    public void Label_DescribesEachMovementType(MovementType type, string expected)
    {
        Assert.Equal(expected, InventoryController.Label(type));
    }
}
