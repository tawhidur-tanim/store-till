namespace StoreTill.Core;

public enum SaleResult { Stored, AlreadyStored, NotAccepted, DifferentSale, Invalid }

public record SaleReply(Guid Id, SaleResult Result, string? Problem = null)
{
    public bool IsAccepted => Result is SaleResult.Stored or SaleResult.AlreadyStored;
    // NotAccepted isn't refused: the money is already paid out, so head office notes it for support.
    public bool IsRefused => Result is SaleResult.DifferentSale or SaleResult.Invalid;
}
