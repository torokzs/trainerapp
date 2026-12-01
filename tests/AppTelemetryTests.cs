using Microsoft.AspNetCore.Http;
using TrainerApp.Services;
using Xunit;

namespace TrainerApp.Tests;

public sealed class AppTelemetryTests
{
    [Theory]
    [InlineData("/plan?week=2026-12-07&token=abc", "/plan")]
    [InlineData("/Goals/Race/42/", "/goals/race/{id}")]
    [InlineData("", "/")]
    public void PageViewsKeepOnlyTheRoute(string path, string expected) =>
        Assert.Equal(expected, AppTelemetry.NormalizePath(path));

    [Theory]
    [InlineData("/", true)]
    [InlineData("/goals/race", true)]
    [InlineData("/strava/callback", true)]
    [InlineData("/_blazor", true)]
    [InlineData("/_blazor/negotiate", false)]
    [InlineData("/_framework/blazor.server.js", false)]
    [InlineData("/css/site.css", false)]
    public void OnlyPagesSignInAndTheLiveConnectionAreTracked(string path, bool tracked) =>
        Assert.Equal(tracked, AppTelemetrySetup.IsWorthTracking(new PathString(path)));
}