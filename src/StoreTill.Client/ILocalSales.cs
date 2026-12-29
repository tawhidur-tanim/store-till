using StoreTill.Core;

namespace StoreTill.Client;

/// <summary>Sales still to upload, and sales head office turned down.</summary>
public enum SaleState { Waiting, Refused }

/// <summary>What the till keeps on its own disk.</summary>
public interface ILocalSales
{
    Sale Save(Sale sale);
    Sale? Last();
    List<Sale> Waiting(int most);
    List<Sale> Recent(DateOnly since);
    void Mark(IEnumerable<SaleReply> replies);
    int Count(SaleState state);
    bool AnyRefused(DateOnly day);

    Product? Find(string barcode);
    List<Product> BestSellers(DateOnly since, int most);
    List<Product> Search(string part, int most);
    void ReplaceProducts(IEnumerable<Product> products);

    bool HasStaff();
    StaffMember? FindStaff(int number);
    void ReplaceStaff(IEnumerable<StaffMember> staff);
    WrongPins? WrongPins(int number);
    void SaveWrongPins(int number, WrongPins? wrong);
}
