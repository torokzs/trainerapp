using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using TrainerApp.Services;

namespace TrainerApp.Shared;

/// <summary>Keeps the app usable after a page failure and reports the exception to Application Insights.</summary>
public sealed class TrackedErrorBoundary : ErrorBoundary
{
    [Inject] private AppTelemetry Telemetry { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    protected override Task OnErrorAsync(Exception exception)
    {
        Telemetry.Exception(exception, "page", ("page", AppTelemetry.NormalizePath(new Uri(Navigation.Uri).AbsolutePath)));
        return Task.CompletedTask;
    }
}
