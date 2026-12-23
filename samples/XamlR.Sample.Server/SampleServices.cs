using System.Security.Cryptography;
using XamlR.Server;

namespace XamlR.Sample.Server;

/// <summary>A catalog item. Prices live on the server only.</summary>
/// <param name="Index">1-based position, used in value keys (<c>name1</c>, <c>price1</c>, <c>qty1</c>).</param>
/// <param name="Name">Display name.</param>
/// <param name="Price">Unit price.</param>
public sealed record CartItem(int Index, string Name, decimal Price);

/// <summary>Catalog and pricing.</summary>
public interface ICartService
{
    /// <summary>Items shown in the cart (indexes 1..3).</summary>
    IReadOnlyList<CartItem> Items { get; }

    /// <summary>Largest quantity per item.</summary>
    int MaxQuantity { get; }

    /// <summary>Quantities a new cart starts with.</summary>
    IReadOnlyList<int> DefaultQuantities { get; }

    /// <summary>Computes the total from server prices; client totals are never trusted.</summary>
    /// <param name="quantities">Quantity per item, in item order.</param>
    decimal Total(IReadOnlyList<int> quantities);
}

/// <summary>Fixed demo catalog.</summary>
public sealed class CartService : ICartService
{
    /// <inheritdoc />
    public IReadOnlyList<CartItem> Items { get; } =
    [
        new(1, "Coffee beans 1 kg", 12.50m),
        new(2, "Milk frother", 39.90m),
        new(3, "Ceramic mug", 8.00m),
    ];

    /// <inheritdoc />
    public int MaxQuantity => 99;

    /// <inheritdoc />
    public IReadOnlyList<int> DefaultQuantities { get; } = [1, 0, 2];

    /// <inheritdoc />
    public decimal Total(IReadOnlyList<int> quantities)
    {
        ArgumentNullException.ThrowIfNull(quantities);
        decimal total = 0;
        for (var i = 0; i < Items.Count && i < quantities.Count; i++)
        {
            total += Items[i].Price * Math.Clamp(quantities[i], 0, MaxQuantity);
        }

        return total;
    }
}

/// <summary>An order created at checkout.</summary>
/// <param name="Number">Order number.</param>
/// <param name="Total">Server-computed total.</param>
/// <param name="Paid">Payment state.</param>
public sealed record Order(string Number, decimal Total, bool Paid);

/// <summary>Creates orders.</summary>
public interface IOrderService
{
    /// <summary>Creates an unpaid order.</summary>
    /// <param name="total">Server-computed total.</param>
    Order Create(decimal total);

    /// <summary>https URL of the order's receipt.</summary>
    /// <param name="order">The order.</param>
    string ReceiptUrl(Order order);
}

/// <summary>Demo order numbering.</summary>
public sealed class OrderService : IOrderService
{
    /// <inheritdoc />
    public Order Create(decimal total) => new("TN-" + RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture), total, false);

    /// <inheritdoc />
    public string ReceiptUrl(Order order) => "https://example.com/receipts/" + Uri.EscapeDataString(order.Number);
}
