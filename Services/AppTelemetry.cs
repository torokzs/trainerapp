using System.Diagnostics;
using System.Globalization;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;
using OpenTelemetry.Instrumentation.AspNetCore;

namespace TrainerApp.Services;

public static class AppTelemetrySetup
{
    /// <summary>
    /// Application Insights for requests, dependencies, ILogger warnings/errors (including Blazor circuit failures)
    /// and the app's own events. Only active where a connection string is configured (the App Service sets one).
    /// </summary>
    public static IServiceCollection AddAppTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<AppTelemetry>();
        var connection = configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"] ?? configuration["ApplicationInsights:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connection)) return services;
        services.AddApplicationInsightsTelemetry(options => options.ConnectionString = connection);
        services.Configure<AspNetCoreTraceInstrumentationOptions>(options =>
        {
            // Every Blazor click is a SignalR hub call; recording each as a request would drown the real page loads.
            options.EnableAspNetCoreSignalRSupport = false;
            options.RecordException = true;
            options.Filter = context => IsWorthTracking(context.Request.Path);
        });
        return services;
    }

    /// <summary>Ties requests (and failures logged under them) to the pseudonymous user, as the events are. Place after authentication.</summary>
    public static IApplicationBuilder UseTelemetryUser(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (Activity.Current is { Recorded: true } activity
            && context.RequestServices.GetService<StravaLogins>()?.Resolve(context.User) is { } login)
            activity.SetTag("enduser.id", "u" + login.UserId.ToString(CultureInfo.InvariantCulture));
        return next();
    });

    /// <summary>Page loads, sign-in and the long-lived Blazor connection; not static files or framework plumbing.</summary>
    public static bool IsWorthTracking(PathString path)
    {
        var value = path.Value ?? "/";
        if (Path.HasExtension(value)) return false;
        if (path.StartsWithSegments("/_framework")) return false;
        return !path.StartsWithSegments("/_blazor") || value.TrimEnd('/').Equals("/_blazor", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Product telemetry for one Blazor circuit (or one Razor Page request). Events carry only the pseudonymous
/// app user ID and a per-circuit session ID: never names, e-mail addresses, Strava tokens or free text.
/// Without an Application Insights connection string nothing is sent; failures are then written to the log.
/// </summary>
public sealed class AppTelemetry(UserSessionService session, IServiceProvider services, ILogger<AppTelemetry> log)
{
    private readonly TelemetryClient? client = services.GetService<TelemetryClient>();
    private readonly string sessionId = Guid.NewGuid().ToString("N")[..16];

    public bool Enabled => client != null;

    public void Event(string name, params (string Key, object? Value)[] properties) => EventFor(session.CurrentUserId, name, properties);

    public void EventFor(int? userId, string name, params (string Key, object? Value)[] properties)
    {
        if (client == null) return;
        try
        {
            var item = new EventTelemetry(name);
            Stamp(item.Context, item.Properties, userId, properties);
            Send(() => client.TrackEvent(item));
        }
        catch (Exception ex) { log.LogDebug(ex, "Telemetry event {Name} was not sent", name); }
    }

    public void PageView(string path) => Event("PageView", ("page", NormalizePath(path)));

    public void Exception(Exception exception, string where, params (string Key, object? Value)[] properties)
    {
        if (client == null)
        {
            log.LogError(exception, "Unhandled failure in {Where}", where);
            return;
        }
        try
        {
            var item = new ExceptionTelemetry(exception) { SeverityLevel = SeverityLevel.Error };
            Stamp(item.Context, item.Properties, session.CurrentUserId, [("where", where), .. properties]);
            Send(() => client.TrackException(item));
        }
        catch (Exception ex) { log.LogError(exception, "Unhandled failure in {Where} (telemetry failed: {Reason})", where, ex.GetType().Name); }
    }

    /// <summary>
    /// Events are log records; one written under a request trace that sampling dropped would be dropped with it.
    /// Product events and failures must always arrive, so they detach from an unrecorded trace.
    /// </summary>
    private static void Send(Action track)
    {
        var ambient = Activity.Current;
        if (ambient is { Recorded: false }) Activity.Current = null;
        try { track(); }
        finally { Activity.Current = ambient; }
    }

    private void Stamp(TelemetryContext context, IDictionary<string, string> target, int? userId, (string Key, object? Value)[] properties)
    {
        var user = userId is int id ? "u" + id.ToString(CultureInfo.InvariantCulture) : null;
        if (user != null)
        {
            context.User.AuthenticatedUserId = user;
            context.User.Id = user;
            target["userId"] = user;
        }
        context.Session.Id = sessionId;
        target["session"] = sessionId;
        foreach (var (key, value) in properties)
        {
            if (value is null) continue;
            var text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(text)) target[key] = text.Length > 200 ? text[..200] : text;
        }
    }

    /// <summary>Route only, without query strings or record IDs, so page views group well and leak nothing.</summary>
    public static string NormalizePath(string path)
    {
        var clean = path.Split('?', '#')[0].TrimEnd('/');
        if (clean.Length == 0) return "/";
        var parts = clean.Split('/').Select(p => p.Length > 0 && p.All(char.IsDigit) ? "{id}" : p.ToLowerInvariant());
        return string.Join('/', parts);
    }
}
