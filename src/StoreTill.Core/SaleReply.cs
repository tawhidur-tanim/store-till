namespace StoreTill.Core;

public enum SaleResult { Stored, AlreadyStored, KeptAsException, DifferentSale, Invalid }

/// <summary>What head office did with one sale in a batch.</summary>
public record SaleReply(Guid Id, SaleResult Result, string? Problem = null)
{
    public bool IsKept => Result is SaleResult.Stored or SaleResult.AlreadyStored or SaleResult.KeptAsException;
}
