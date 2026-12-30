using TradingFlow.Contracts.V1;
using TradingFlow.Mobile.Resources.Styles;
using TradingFlow.Mobile.Services;

namespace TradingFlow.Mobile.Pages;

/// <summary>Shows how the candle service and the news service are doing. Pull down to ask again.</summary>
public sealed class ServicesPage : ContentPage
{
    private readonly VerticalStackLayout rows = new() { Padding = 16, Spacing = 14 };
    private readonly RefreshView refresh;
    private CancellationTokenSource? lifetime;

    /// <summary>Builds the empty page; the services are asked when it appears.</summary>
    public ServicesPage()
    {
        Title = "Candles and news";
        refresh = new RefreshView { Content = new ScrollView { Content = rows } };
        refresh.Refreshing += async (_, _) => await LoadAsync();
        Content = refresh;
    }

    /// <summary>Asks the services each time the page is opened.</summary>
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    /// <summary>Stops a request whose answer nobody sees any more.</summary>
    protected override void OnDisappearing()
    {
        lifetime?.Cancel();
        base.OnDisappearing();
    }

    // The newest request replaces an older one; without an answer from the site its error is shown instead of old states.
    private async Task LoadAsync()
    {
        lifetime?.Cancel();
        var own = lifetime = new CancellationTokenSource();
        try
        {
            var services = await AppServices.Api.Workflow.LocalServicesAsync(own.Token);
            if (own.IsCancellationRequested) return;
            rows.Clear();
            foreach (var service in services) rows.Add(Card(service));
        }
        catch (Exception error) when (!own.IsCancellationRequested)
        {
            rows.Clear();
            rows.Add(new Label { Text = error.Message });
        }
        catch (Exception)
        {
            // The page was left or asked again, so nobody waits for this answer.
        }
        finally
        {
            if (lifetime == own) refresh.IsRefreshing = false;
        }
    }

    // One service: its name, state and what it reports, with the time of the check on this phone's clock.
    private static Border Card(LocalServiceStatus service) => new()
    {
        Padding = 12,
        Content = new VerticalStackLayout
        {
            Spacing = 4,
            Children =
            {
                new Label { Text = service.Name, FontAttributes = FontAttributes.Bold, FontSize = 16 },
                new Label { Text = service.State, TextColor = service.State switch
                {
                    "Running" => ThemePalette.Positive, "Preparing" or "Off" => ThemePalette.TextSecondary, _ => ThemePalette.Negative
                } },
                new Label { Text = service.Detail, FontSize = 13 },
                new Label { Text = $"Checked {service.CheckedAtUtc.LocalDateTime:HH:mm}", FontSize = 12, TextColor = ThemePalette.TextSecondary }
            }
        }
    };
}
