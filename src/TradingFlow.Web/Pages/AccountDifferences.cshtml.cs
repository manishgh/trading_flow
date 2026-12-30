using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradingFlow.Domain.Persistence;
using TradingFlow.Engine.Execution;

namespace TradingFlow.Web.Pages;

/// <summary>Shows where Alpaca's account and TradingFlow's records differ, and lets the operator confirm having checked it.</summary>
[Authorize]
public sealed class AccountDifferencesModel(
    IReconciliationRepository records,
    IAccountReconciliationService reconciliation) : PageModel
{
    public Guid? OutstandingId { get; private set; }
    public DateTimeOffset? FoundAtUtc { get; private set; }
    public IReadOnlyList<ReconciliationDifference> Differences { get; private set; } = [];
    public string? Message { get; private set; }
    [BindProperty] public Guid ReconciliationId { get; set; }
    [BindProperty] public string Reason { get; set; } = "";

    // Read the one unconfirmed comparison without changing it.
    public async Task OnGetAsync(CancellationToken token) => await LoadAsync(token);

    // Confirm exactly the comparison that was on screen; a newer one is refused and shown instead.
    public async Task<IActionResult> OnPostAsync(CancellationToken token)
    {
        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (String.IsNullOrWhiteSpace(actor)) return Forbid();
        Reason = (Reason ?? "").ReplaceLineEndings("\n").Trim();
        if (Reason.Length is 0 or > 1000)
        {
            Message = "Write what you checked, in at most 1,000 characters, before you confirm.";
        }
        else
        {
            try
            {
                await reconciliation.AcknowledgeAsync(ReconciliationId, actor, Reason, token);
                Message = "Confirmed. Buys resume once no other check blocks them.";
            }
            catch (InvalidOperationException)
            {
                Message = "The differences changed while this page was open. Check the new list and confirm again.";
            }
        }
        await LoadAsync(token);
        return Page();
    }

    // Fill the page from the stored comparison that still needs a confirmation.
    private async Task LoadAsync(CancellationToken token)
    {
        var outstanding = await records.GetOutstandingAsync(token);
        OutstandingId = outstanding?.ReconciliationId;
        FoundAtUtc = outstanding?.CompletedAtUtc;
        Differences = outstanding is null
            ? []
            : JsonSerializer.Deserialize<ReconciliationDifference[]>(outstanding.DiffJson, JsonSerializerOptions.Web) ?? [];
        ReconciliationId = OutstandingId ?? Guid.Empty;
        ModelState.Remove(nameof(ReconciliationId));
    }
}
