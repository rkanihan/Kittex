namespace SampleCorpus;

public sealed record OrderLine(string Sku, int Quantity, decimal UnitPrice);

public static class OrderProcessor
{
    public static decimal ComputeSubtotal(IReadOnlyList<OrderLine> lines)
    {
        decimal total = 0m;
        foreach (var line in lines)
        {
            if (line.Quantity > 0 && line.UnitPrice >= 0m)
                total += line.Quantity * line.UnitPrice;
        }

        return total;
    }
}
