using AxilRep.Application.Orders;

namespace AxilRep.Tests;

public class OrderStateMachineTests
{
    public static IEnumerable<object[]> AllPairs() => OrderStatus.All.SelectMany(f => OrderStatus.All.Select(t => new object[] { f, t }));

    // the lifecycle of the product, written out by hand so a mistake in the table cannot hide itself
    private static readonly HashSet<(string, string)> Legal =
    [
        ("preorder", "requested"), ("preorder", "cancelled"),
        ("requested", "awaiting"), ("requested", "accepted"), ("requested", "rejected"), ("requested", "cancelled"),
        ("awaiting", "requested"), ("awaiting", "rejected"), ("awaiting", "cancelled"),
        ("accepted", "preparing"), ("preparing", "ontheway"), ("ontheway", "delivered")
    ];

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void Only_the_agreed_moves_are_allowed(string from, string to) => Assert.Equal(Legal.Contains((from, to)), OrderStateMachine.CanMove(from, to));

    [Fact]
    public void Every_status_is_in_the_table_and_the_final_ones_lead_nowhere()
    {
        Assert.Equal(OrderStatus.All.OrderBy(x => x), OrderStateMachine.Moves.Keys.OrderBy(x => x));
        Assert.All(new[] { "delivered", "cancelled", "rejected" }, s => Assert.True(OrderStateMachine.IsFinal(s)));
        Assert.All(new[] { "preorder", "requested", "awaiting", "accepted", "preparing", "ontheway" }, s => Assert.False(OrderStateMachine.IsFinal(s)));
    }

    [Theory]
    [InlineData("preorder", true)]
    [InlineData("requested", true)]
    [InlineData("awaiting", true)]
    [InlineData("accepted", false)]
    [InlineData("preparing", false)]
    [InlineData("ontheway", false)]
    [InlineData("delivered", false)]
    [InlineData("cancelled", false)]
    [InlineData("rejected", false)]
    public void A_pharmacy_can_cancel_only_before_acceptance(string status, bool can) => Assert.Equal(can, OrderStateMachine.CanCancel(status));

    [Theory]
    [InlineData("preorder", false)]
    [InlineData("requested", true)]
    [InlineData("awaiting", true)]
    [InlineData("accepted", true)]
    [InlineData("preparing", true)]
    [InlineData("ontheway", false)]   // deducted when it goes out for delivery
    [InlineData("delivered", false)]
    [InlineData("cancelled", false)]
    [InlineData("rejected", false)]
    public void Stock_is_held_from_placement_until_the_order_goes_out(string status, bool holds) => Assert.Equal(holds, OrderStateMachine.HoldsStock(status));

    [Fact]
    public void An_unknown_status_has_no_moves()
    {
        Assert.False(OrderStateMachine.CanMove("nonsense", "accepted"));
        Assert.False(OrderStateMachine.CanMove("requested", "nonsense"));
        Assert.False(OrderStateMachine.IsFinal("nonsense"));
    }
}
