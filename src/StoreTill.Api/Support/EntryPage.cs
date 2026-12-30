using Microsoft.AspNetCore.Components;

namespace StoreTill.Api.Support;

public abstract class EntryPage : ComponentBase
{
    private const int Shown = 30;

    [Inject] protected StockReport Report { get; set; } = null!;
    [Inject] private Data.TillRepository Tills { get; set; } = null!;
    [Inject] protected NavigationManager Navigation { get; set; } = null!;
    [CascadingParameter] private HttpContext Context { get; set; } = null!;
    [Parameter] public string Store { get; set; } = "";
    [SupplyParameterFromQuery] private string? Item { get; set; }

    protected bool Exists;
    protected Guid FormId = Guid.NewGuid();
    protected string At = StockForm.Now;
    protected string Lines = "";
    protected string? Search;
    protected Dictionary<string, string> Boxes = [];
    protected List<StockRow> Rows = [];
    protected int Total;
    protected List<string> Problems = [];
    protected bool Saving;

    protected IFormCollection? Posted => HttpMethods.IsPost(Context.Request.Method) ? Context.Request.Form : null;

    protected override async Task OnInitializedAsync()
    {
        Exists = await Tills.HasStoreAsync(Store);
        if (!Exists)
            return;
        if (Posted is { } form)
        {
            FormId = Guid.TryParse(form["form"], out var sent) ? sent : Guid.Empty;
            At = form["at"].ToString();
            Lines = form["lines"].ToString();
            Search = form["q"].ToString().Trim() is { Length: > 0 and <= 100 } q ? q : null;
            Saving = form["do"] == "save";
            var filled = form.Where(f => f.Key.StartsWith("n_", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(f.Value));
            Boxes = filled.ToDictionary(f => f.Key[2..], f => f.Value.ToString());
        }
        var (found, total) = await Report.FindAsync(Store, Search, Shown, Context.CancelIfGone());
        var chosen = Boxes.Keys.Take(StockForm.MostItems).Concat(Item is null ? [] : [Item]).Where(b => b.Length <= 20).ToList();
        var first = chosen.Count == 0 ? [] : await Report.ItemsAsync(Store, chosen, Context.CancelIfGone());
        Rows = first.Concat(found.Where(f => first.All(c => c.Barcode != f.Barcode))).ToList();
        Total = total;
    }

    protected async Task<Dictionary<string, int>> ReadAsync(int least)
    {
        var typed = StockForm.Typed(Boxes, Lines);
        var barcodes = typed.Take(StockForm.MostItems).Select(t => t.Barcode).Where(b => b.Length <= 20).Distinct().ToList();
        var names = barcodes.Count == 0 ? [] : (await Report.ItemsAsync(Store, barcodes)).ToDictionary(i => i.Barcode, i => i.Name);
        var (items, problems) = StockForm.Read(typed, names, least);
        Problems.AddRange(problems);
        return items;
    }

    protected void Done(string what) => Navigation.NavigateTo($"/support/stores/{Uri.EscapeDataString(Store)}/stock?{what}");
}
