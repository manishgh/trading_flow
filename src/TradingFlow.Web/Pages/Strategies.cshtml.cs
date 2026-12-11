using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradingFlow.Web.Services;

namespace TradingFlow.Web.Pages;

/// <summary>
/// Read-only Strategy Catalog &amp; Lifecycle workspace showing active strategies, paper-ready sleeve candidates,
/// active authorization grants, lineage, and on-disk paper sleeve configurations.
/// </summary>
public sealed class StrategiesModel(StrategyCatalogViewService catalogView) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string Filter { get; set; } = "paper_ready";

    public StrategyCatalogView Catalog { get; private set; } = new(0, 0, 0, 0, [], []);
    public IReadOnlyList<StrategyCatalogRow> VisibleStrategies { get; private set; } = [];

    /// <summary>Loads the immutable strategy catalog projection and applies the requested lifecycle filter.</summary>
    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Catalog = await catalogView.ReadAsync(cancellationToken);
        Filter = NormalizeFilter(Filter);
        VisibleStrategies = Filter switch
        {
            "paper_ready" => Catalog.Strategies.Where(row => !row.IsDisabled && (row.HasPaperSleeveConfig || row.ActiveAuthorizations.Count > 0)).ToArray(),
            "disabled" => Catalog.Strategies.Where(row => row.IsDisabled).ToArray(),
            "all" => Catalog.Strategies,
            _ => Catalog.Strategies.Where(row => !row.IsDisabled).ToArray()
        };
    }

    // Normalizes unknown query parameters back to the default paper-enabled catalog view.
    private static string NormalizeFilter(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "active" => "active",
        "disabled" => "disabled",
        "all" => "all",
        _ => "paper_ready"
    };
}
