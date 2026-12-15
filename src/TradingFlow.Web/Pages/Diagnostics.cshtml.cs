using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradingFlow.Web.Services;

namespace TradingFlow.Web.Pages;

/// <summary>
/// Read-only unified operator diagnostic page inspecting capital &amp; symbol isolation,
/// Market Predictor 3-cohort candidates, the sealed after-close technical screen, and active paper jobs.
/// </summary>
[Authorize]
public sealed class DiagnosticsModel(
    SystemDiagnosticsReadService diagnostics,
    TradingEnvironmentService environments) : PageModel
{
    /// <summary>Selected account environment query parameter preserved across navigation.</summary>
    [BindProperty(SupportsGet = true)] public string? Env { get; set; }

    public TradingEnvironmentState EnvironmentState => environments.GetState(environments.Parse(Env));

    public SystemDiagnosticsReport? Report { get; private set; }

    /// <summary>Loads the read-only system diagnostics report for this HTTP GET request.</summary>
    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Report = await diagnostics.ReadAsync(cancellationToken);
    }

    /// <summary>Formats a timestamp using the application's operator local/trading display convention.</summary>
    public string FormatLocalTime(DateTimeOffset timestamp) => UiDisplayFormatter.FormatLocalTime(timestamp);
}
