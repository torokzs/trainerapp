using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TrainerApp.Data;
using TrainerApp.Models;
using TrainerApp.Services;
using Xunit;

namespace TrainerApp.Tests;

public sealed class GiftTests : IDisposable
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly Factory factory;

    public GiftTests()
    {
        connection.Open();
        factory = new Factory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        using var db = factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    [Fact]
    public async Task OnlyRecipientsSeeTheLayerAndTheirSwitchSticks()
    {
        var gifts = Service(new GiftSettings { StravaAthleteIds = "42; 7" });
        var listed = await AddUser(42, "Anna");
        var other = await AddUser(99, "Bob");

        Assert.Null(await gifts.GetAsync(other));
        Assert.Equal(new GiftState(true, false, "Anna", "a Te Mikulásod"), await gifts.GetAsync(listed));

        await gifts.MarkWelcomedAsync(listed);
        Assert.True((await gifts.GetAsync(listed))!.Welcomed);

        await gifts.SetEnabledAsync(listed, false);
        var off = await gifts.GetAsync(listed);
        Assert.False(off!.Enabled);
        Assert.True(off.Welcomed);

        await gifts.ClaimAsync(other);
        Assert.Equal(new GiftState(true, false, "Bob", "a Te Mikulásod"), await gifts.GetAsync(other));
    }

    [Fact]
    public async Task ConfiguredNameAndSenderOverrideStrava()
    {
        var gifts = Service(new GiftSettings { StravaAthleteIds = "5", Name = " Zsófi ", From = "Péter" });
        var user = await AddUser(5, "Zsofia");
        Assert.Equal(new GiftState(true, false, "Zsófi", "Péter"), await gifts.GetAsync(user));
    }

    [Theory]
    [InlineData(null, "abcdefghijkl", false)]
    [InlineData("short-code", "short-code", false)]
    [InlineData("abcdefghijkl", "abcdefghijkx", false)]
    [InlineData("abcdefghijkl", "", false)]
    [InlineData("abcdefghijkl", " abcdefghijkl ", true)]
    public void ClaimCodeNeedsALongExactMatch(string? configured, string? code, bool expected) =>
        Assert.Equal(expected, Service(new GiftSettings { ClaimCode = configured }).IsClaimCode(code));

    [Fact]
    public void MikulasDayLeadsWithTheGreetingAndSummerHasNoWinterNotes()
    {
        var mikulas = GiftContent.Messages(new DateOnly(2026, 12, 6), "Anna");
        Assert.Equal("Boldog Mikulást, Anna! Ez az ajándék minden edzéseden veled lesz.", mikulas[0]);
        Assert.Contains(mikulas, m => m.Contains("Ho-ho-ho"));

        var june = GiftContent.Messages(new DateOnly(2027, 6, 10), "Anna");
        Assert.DoesNotContain(june, m => m.Contains("Mikulás") || m.Contains("Ho-ho-ho"));
        Assert.Contains(june, m => m.Contains("Anna"));
        Assert.DoesNotContain(june, m => m.Contains("{0}"));
    }

    private GiftService Service(GiftSettings settings) => new(factory, Options.Create(settings));

    private async Task<int> AddUser(long athleteId, string firstName)
    {
        await using var db = factory.CreateDbContext();
        var user = new AppUser { StravaAthleteId = athleteId, FirstName = firstName };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    public void Dispose() => connection.Dispose();

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
