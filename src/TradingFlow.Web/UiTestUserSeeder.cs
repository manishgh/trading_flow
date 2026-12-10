using Microsoft.AspNetCore.Identity;
using TradingFlow.Data.Identity;

namespace TradingFlow.Web;

/// <summary>
/// Seeds isolated operator and administrator accounts when <c>TRADINGFLOW_UI_TEST_MODE=true</c> so browser
/// tests authenticate through the real login form against a test-scoped database.
/// </summary>
internal static class UiTestUserSeeder
{
    /// <summary>Creates the UI test operator and administrator accounts if they do not already exist; refuses execution unless UI test mode is active.</summary>
    public static async Task SeedAsync(IServiceProvider services)
    {
        if (!String.Equals(
                Environment.GetEnvironmentVariable("TRADINGFLOW_UI_TEST_MODE"),
                "true",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("UiTestUserSeeder may only run when TRADINGFLOW_UI_TEST_MODE=true.");
        }

        var testUserName = Environment.GetEnvironmentVariable("TRADINGFLOW_UI_TEST_USER") ?? "ui-operator";
        var testPassword = Environment.GetEnvironmentVariable("TRADINGFLOW_UI_TEST_PASSWORD")
            ?? "Ui-Test-Operator-1!";
        using var seedScope = services.CreateScope();
        var userManager = seedScope.ServiceProvider.GetRequiredService<UserManager<TradingFlowUser>>();
        if (await userManager.FindByNameAsync(testUserName) is null)
        {
            var seeded = new TradingFlowUser
            {
                Id = Guid.NewGuid(),
                UserName = testUserName,
                DisplayName = "UI test operator",
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            var seedResult = await userManager.CreateAsync(seeded, testPassword);
            if (!seedResult.Succeeded)
            {
                throw new InvalidOperationException(
                    "The UI test operator could not be seeded: " +
                    String.Join("; ", seedResult.Errors.Select(error => error.Description)));
            }
        }

        // A second, administrator test login covers the operator-override screens real administrators use.
        var testAdminName = Environment.GetEnvironmentVariable("TRADINGFLOW_UI_TEST_ADMIN") ?? "ui-admin";
        if (await userManager.FindByNameAsync(testAdminName) is null)
        {
            var roleManager = seedScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            if (!await roleManager.RoleExistsAsync(TradingFlowRoles.Administrator))
            {
                var roleResult = await roleManager.CreateAsync(new IdentityRole<Guid>(TradingFlowRoles.Administrator));
                if (!roleResult.Succeeded)
                {
                    throw new InvalidOperationException(
                        "The UI test administrator role could not be seeded: " +
                        String.Join("; ", roleResult.Errors.Select(error => error.Description)));
                }
            }

            var admin = new TradingFlowUser
            {
                Id = Guid.NewGuid(),
                UserName = testAdminName,
                DisplayName = "UI test administrator",
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            var adminResult = await userManager.CreateAsync(admin, testPassword);
            if (adminResult.Succeeded) adminResult = await userManager.AddToRoleAsync(admin, TradingFlowRoles.Administrator);
            if (!adminResult.Succeeded)
            {
                throw new InvalidOperationException(
                    "The UI test administrator could not be seeded: " +
                    String.Join("; ", adminResult.Errors.Select(error => error.Description)));
            }
        }
    }
}
