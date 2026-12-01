using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TrainerApp.Data;
using TrainerApp.Models;
using TrainerApp.Services;
using Xunit;

namespace TrainerApp.Tests;

public sealed class StravaIsolationTests : IDisposable
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly StubProvider provider = new();
    private readonly HttpClient http;
    private readonly StravaLogins logins = new();
    private readonly Factory factory;
    private readonly StravaService service;

    public StravaIsolationTests()
    {
        connection.Open();
        factory = new Factory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        using var db = factory.CreateDbContext();
        db.Database.EnsureCreated();
        http = new HttpClient(provider);
        service = new StravaService(http, Options.Create(new StravaSettings()), factory,
            new StravaRequestGate(), logins, new EphemeralDataProtectionProvider());
    }

    [Fact]
    public async Task LoginDoesNotSyncAndOnlyTheAuthenticatedAthletesRowsCanBeViewed()
    {
        var a = await Login("a");
        var b = await Login("b");
        Assert.Equal(0, provider.ViewRequests);
        Assert.Null(logins.Resolve(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, a.UserId.ToString())], "untrusted"))));
        Assert.Equal("activity-b", Assert.Single(await service.ReadActivitiesAsync(b, 1, default)).Name);
        provider.WrongAthlete = true;
        var failure = await Assert.ThrowsAsync<StravaException>(() => service.ReadActivitiesAsync(a, 1, default));
        Assert.Equal(StravaFailure.Unavailable, failure.Failure);
        using var db = factory.CreateDbContext();
        Assert.Empty(db.Activities);
        Assert.All(db.Users, u => Assert.DoesNotContain("access-", u.AccessToken));
        logins.End(a.Principal());
        Assert.Null(logins.Resolve(a.Principal()));
        Assert.Same(b, logins.Resolve(b.Principal()));
        Assert.Equal(0, provider.Deauthorizations);
    }

    [Fact]
    public async Task DailyExhaustionStopsAnotherAthleteBeforeARequestWithoutClearingTheirGrant()
    {
        var a = await Login("a");
        var b = await Login("b");
        provider.Limited = true;
        foreach (var login in new[] { a, b })
        {
            var failure = await Assert.ThrowsAsync<StravaException>(() => service.ReadActivitiesAsync(login, 1, default));
            Assert.Equal(StravaFailure.RateLimited, failure.Failure);
            Assert.Equal(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(1), failure.RetryAt?.UtcDateTime);
            Assert.True(login.Active);
        }
        Assert.Equal(1, provider.ViewRequests);
    }

    [Fact]
    public async Task RevokedRefreshEndsAllLoginsForThatAthleteWithoutDeletingManualGoals()
    {
        var a = await Login("a");
        var otherTab = await Login("a");
        var b = await Login("b");
        await SeedGoals(a, b);
        provider.Revoked = true;
        var failure = await Assert.ThrowsAsync<StravaException>(() => service.ReadActivitiesAsync(a, 1, default));
        Assert.Equal(StravaFailure.Reconnect, failure.Failure);
        Assert.False(a.Active);
        Assert.False(otherTab.Active);
        Assert.True(b.Active);
        using var db = factory.CreateDbContext();
        Assert.Equal("", db.Users.Single(u => u.Id == a.UserId).RefreshToken);
        Assert.NotEmpty(db.Users.Single(u => u.Id == b.UserId).RefreshToken);
        Assert.Equal(2, db.Goals.Count());
    }

    [Fact]
    public async Task FailedRevocationPreservesDiaryAndConfirmedDeletionOnlyCascadesForItsOwner()
    {
        var a = await Login("a");
        var b = await Login("b");
        await SeedGoals(a, b);
        provider.Unavailable = true;
        await Assert.ThrowsAsync<StravaException>(() => service.RevokeAndDeleteAsync(a, default));
        using (var before = factory.CreateDbContext()) Assert.Equal(2, before.Goals.Count());
        provider.Unavailable = false;
        await service.RevokeAndDeleteAsync(a, default);
        using var db = factory.CreateDbContext();
        Assert.Equal(b.UserId, Assert.Single(db.Users).Id);
        Assert.Equal(b.UserId, Assert.Single(db.Goals).UserId);
        Assert.False(a.Active);
        Assert.True(b.Active);
    }

    [Fact]
    public async Task HistoryReadsNewestFirstStopsAtTheCutoffAndOnlyDropsTheOldestWeeks()
    {
        var a = await Login("a");
        provider.HistoryRows = 300; // one run a day, newest first
        var today = DateTime.UtcNow.Date;
        var dates = new List<DateOnly>();
        var (rows, truncated) = await service.ReadHistoryAsync(a, DateOnly.FromDateTime(today).AddDays(-223), default, dates.Add);
        Assert.Equal(3, provider.Queries.Count);
        Assert.Equal(new[]{99,199,299}.Select(i=>DateOnly.FromDateTime(today.AddDays(-i))),dates);
        Assert.All(provider.Queries, q => { Assert.DoesNotContain("after=", q); Assert.Contains("before=", q); Assert.Contains("per_page=100", q); });
        Assert.False(truncated);
        Assert.Equal(224, rows.Count);
        Assert.Equal(today.AddDays(-223), rows.Min(r => r.LocalStart).Date);
        Assert.Equal(32, StravaHistory.Build(rows,today,false).Run.RegularWeeks);

        provider.HistoryRows = 1200;
        (rows, truncated) = await service.ReadHistoryAsync(a, DateOnly.FromDateTime(today).AddDays(-1100), default);
        Assert.True(truncated);
        Assert.Equal(13, provider.Queries.Count);
        Assert.Equal(1000, rows.Count);
        Assert.Equal(today, rows.Max(r => r.LocalStart).Date);

        provider.WrongAthlete = true;
        var failure = await Assert.ThrowsAsync<StravaException>(() =>
            service.ReadHistoryAsync(a, DateOnly.FromDateTime(today).AddDays(-30), default));
        Assert.Equal(StravaFailure.Unavailable, failure.Failure);
    }

    private Task<StravaLogins.Login> Login(string code) => service.SignInAsync(code, default);
    private async Task SeedGoals(params StravaLogins.Login[] owners)
    {
        using var db = factory.CreateDbContext();
        db.Goals.AddRange(owners.Select(owner => new Goal { UserId = owner.UserId, Name = "manual goal" }));
        await db.SaveChangesAsync();
    }

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private sealed class StubProvider : HttpMessageHandler
    {
        public bool WrongAthlete, Limited, Revoked, Unavailable;
        public int ViewRequests, Deauthorizations, HistoryRows;
        public readonly List<string> Queries = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            switch (request.RequestUri?.AbsolutePath)
            {
                case "/oauth/token":
                    string body = await request.Content!.ReadAsStringAsync(ct);
                    if (body.Contains("grant_type=refresh_token") && Revoked)
                        return Json(new { errors = new[] { new { field = "refresh_token", code = "invalid" } } }, HttpStatusCode.BadRequest);
                    string id = body.Contains("code=b") ? "b" : "a";
                    return Json(new { access_token = $"access-{id}", refresh_token = $"refresh-{id}",
                        expires_at = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds(),
                        athlete = new { id = id == "a" ? 11 : 22, firstname = id } });
                case "/api/v3/athlete/activities":
                    ViewRequests++;
                    if (Limited)
                    {
                        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                        limited.Headers.Add("X-ReadRateLimit-Limit", "100,1000");
                        limited.Headers.Add("X-ReadRateLimit-Usage", "4,1000");
                        return limited;
                    }
                    if (Revoked) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    if (HistoryRows > 0)
                    {
                        Queries.Add(request.RequestUri!.Query);
                        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                        int page = int.Parse(query["page"]!), size = int.Parse(query["per_page"]!);
                        var today = DateTime.UtcNow.Date;
                        return Json(Enumerable.Range((page - 1) * size, Math.Max(0, Math.Min(size, HistoryRows - (page - 1) * size)))
                            .Select(i => new { id = 100 + i, athlete = new { id = WrongAthlete ? 22 : 11 }, sport_type = "Run",
                                start_date_local = today.AddDays(-i).AddHours(9).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                                distance = 5000, moving_time = 1800 }).ToArray());
                    }
                    bool second = request.Headers.Authorization?.Parameter == "access-b";
                    return Json(new[] { new { id = 12, athlete = new { id = second || WrongAthlete ? 22 : 11 },
                        name = second ? "activity-b" : "activity-a", sport_type = "Run", start_date = "2030-07-14T09:00:00Z",
                        distance = 1234, moving_time = 321 } });
                case "/oauth/deauthorize":
                    Deauthorizations++;
                    return new HttpResponseMessage(Unavailable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
                default: throw new InvalidOperationException("Unexpected API call");
            }
        }
        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };
    }

    public void Dispose()
    {
        logins.EndAthlete(11);
        logins.EndAthlete(22);
        http.Dispose();
        connection.Dispose();
    }
}
