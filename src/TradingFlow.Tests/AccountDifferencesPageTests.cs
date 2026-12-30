using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Moq;
using TradingFlow.Domain.Persistence;
using TradingFlow.Engine.Execution;
using TradingFlow.Web.Pages;

namespace TradingFlow.Tests;

public sealed class AccountDifferencesPageTests
{
    private static readonly Guid Outstanding = Guid.NewGuid();

    // The operator sees the stored differences and confirms exactly that comparison under their own identity.
    [Fact]
    public async Task Confirm_AcknowledgesTheShownComparison()
    {
        var records = new Mock<IReconciliationRepository>();
        records.SetupSequence(item => item.GetOutstandingAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Record())
            .ReturnsAsync((ReconciliationRecord?)null);
        var reconciliation = new Mock<IAccountReconciliationService>();
        var page = CreatePage(records, reconciliation);

        await page.OnGetAsync(default);
        Assert.Equal("ABNB", Assert.Single(page.Differences).Key);
        Assert.Equal(Outstanding, page.ReconciliationId);

        page.Reason = " Compared with Alpaca. ";
        await page.OnPostAsync(default);

        reconciliation.Verify(item => item.AcknowledgeAsync(Outstanding, "operator-1", "Compared with Alpaca.", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Null(page.OutstandingId);
    }

    // An empty reason or a changed comparison confirms nothing and leaves the current list on screen.
    [Theory]
    [InlineData("")]
    [InlineData("Compared with Alpaca.")]
    public async Task Confirm_WithoutReasonOrWithStaleComparison_KeepsTheListOpen(string reason)
    {
        var records = new Mock<IReconciliationRepository>();
        records.Setup(item => item.GetOutstandingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Record());
        var reconciliation = new Mock<IAccountReconciliationService>();
        reconciliation.Setup(item => item.AcknowledgeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("not the active mismatch"));
        var page = CreatePage(records, reconciliation);
        page.ReconciliationId = Guid.NewGuid();
        page.Reason = reason;

        await page.OnPostAsync(default);

        Assert.Equal(Outstanding, page.ReconciliationId);
        Assert.NotNull(page.Message);
        reconciliation.Verify(item => item.AcknowledgeAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            reason.Length == 0 ? Times.Never() : Times.Once());
    }

    // One stored comparison with a single share difference.
    private static ReconciliationRecord Record() => new()
    {
        ReconciliationId = Outstanding,
        CompletedAtUtc = DateTimeOffset.UnixEpoch,
        DiffJson = """[{"kind":"position_quantity","key":"ABNB","detail":"Broker quantity=15; ledger quantity=0."}]"""
    };

    // A page bound to a signed-in operator.
    private static AccountDifferencesModel CreatePage(
        Mock<IReconciliationRepository> records, Mock<IAccountReconciliationService> reconciliation) =>
        new(records.Object, reconciliation.Object)
        {
            PageContext = new PageContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "operator-1")], "test"))
                }
            }
        };
}
