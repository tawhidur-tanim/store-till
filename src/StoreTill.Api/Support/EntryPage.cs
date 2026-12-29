using Microsoft.AspNetCore.Components;

namespace StoreTill.Api.Support;

/// <summary>What the count and delivery pages share: the store, the form's id and what was typed into it.</summary>
public abstract class EntryPage : ComponentBase
{
    private const int Shown = 30;

    [Inject] protected StockReport Report { get; set; } = null!;
    [Inject] private Data.Tills Tills { get; set; } = null!;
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
    // Whether Save was pressed, and not Find.
    protected bool Saving;

    protected IFormCollection? Posted => HttpMethods.IsPost(Context.Request.Method) ? Context.Request.Form : null;

    protected override async Task OnInitializedAsync()
    {
        // Store codes are 10 characters at most, and a longer one would be cut to fit.
        Exists = Store.Length <= 10 && await Tills.HasStoreAsync(Store);
        if (!Exists)
            return;
        if (Posted is { } form)
        {
            FormId = Guid.TryParse(form["form"], out var sent) ? sent : Guid.Empty;
            At = form["at"].ToString();
            Lines = form["lines"].ToString();
            Search = form["q"].ToString().Trim() is { Length: > 0 and <= 100 } q ? q : null;
            Saving = form["do"] == "save";
            Boxes = form.Where(f => f.Key.StartsWith("n_", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(f.Value)).ToDictionary(f => f.Key[2..], f => f.Value.ToString());
        }
        var (found, total) = await Report.FindAsync(Store, Search, Shown, Context.CancelIfGone());
        // Items with a number typed stay on the page, whatever is searched for.
        var chosen = Boxes.Keys.Take(StockForm.MostItems).Concat(Item is null ? [] : [Item]).Where(b => b.Length <= 20).ToList();
        var first = chosen.Count == 0 ? [] : await Report.ItemsAsync(Store, chosen, Context.CancelIfGone());
        Rows = first.Concat(found.Where(f => first.All(c => c.Barcode != f.Barcode))).ToList();
        Total = total;
    }

    /// <summary>The number for each item, with anything wrong added to the problems.</summary>
    protected async Task<Dictionary<string, int>> ReadAsync(int least)
    {
        var typed = StockForm.Typed(Boxes, Lines);
        var barcodes = typed.Take(StockForm.MostItems).Select(t => t.Barcode).Where(b => b.Length <= 20).Distinct().ToList();
        var names = barcodes.Count == 0 ? [] : (await Report.ItemsAsync(Store, barcodes)).ToDictionary(i => i.Barcode, i => i.Name);
        var (items, problems) = StockForm.Read(typed, names, least);
        Problems.AddRange(problems);
        return items;
    }

    /// <summary>Back to the stock list. Going elsewhere also means a refresh doesn't send the form again.</summary>
    protected void Done(string what) => Navigation.NavigateTo($"/support/stores/{Uri.EscapeDataString(Store)}/stock?{what}");
}
