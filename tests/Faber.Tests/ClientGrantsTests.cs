using Faber.Serve;

namespace Faber.Tests;

public sealed class ClientGrantsTests : IDisposable
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-grants-");
    private readonly TestClock clock = new();

    public void Dispose() => home.Delete(recursive: true);

    [Fact]
    public void Code_expires_after_five_minutes_and_failed_attempts_are_limited()
    {
        var grants = new ClientGrants(home.FullName, clock);
        var pairing = grants.Issue("bench");
        Assert.Equal(clock.Now.AddMinutes(5).UtcDateTime, pairing.ExpiresAt);
        clock.Now = clock.Now.AddMinutes(5);
        Assert.Null(grants.Exchange(pairing.Code, out _));
        var fresh = grants.Issue("phone");
        for (int i = 1; i < 30; i++) Assert.Null(grants.Exchange("invalid", out _));
        Assert.Null(grants.Exchange(fresh.Code, out int delay));
        Assert.Equal(60, delay);
        clock.Now = clock.Now.AddSeconds(delay);
        Assert.NotNull(grants.Exchange(fresh.Code, out _));
    }

    [Fact]
    public async Task Concurrent_redemption_persists_only_one_grant_and_no_plaintext_secret()
    {
        var grants = new ClientGrants(home.FullName, clock);
        var pairing = grants.Issue("bench");
        var attempts = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => grants.Exchange(pairing.Code, out _), CancellationToken.None)));
        var auth = Assert.Single(attempts.OfType<Authorization>());
        string data = await File.ReadAllTextAsync(Path.Combine(home.FullName, "clients.json"), CancellationToken.None);
        Assert.DoesNotContain(auth.AccessToken, data, StringComparison.Ordinal);
        Assert.DoesNotContain(pairing.Code, data, StringComparison.Ordinal);
        var restarted = new ClientGrants(home.FullName, clock);
        Assert.Equal(auth.ClientId, restarted.Authorize(auth.AccessToken, () => { }));
        Assert.Null(restarted.Exchange(pairing.Code, out _));
    }

    [Fact]
    public void Revocation_aborts_only_live_requests_for_that_grant_and_survives_restart()
    {
        var grants = new ClientGrants(home.FullName, clock);
        var first = grants.Exchange(grants.Issue("A").Code, out _)!;
        var second = grants.Exchange(grants.Issue("B").Code, out _)!;
        var aborted = new List<string>();
        void Completed() => aborted.Add("completed");
        grants.Authorize(first.AccessToken, Completed);
        grants.Release(first.ClientId, Completed);
        grants.Authorize(first.AccessToken, () => aborted.Add("A"));
        grants.Authorize(second.AccessToken, () => aborted.Add("B"));
        Assert.True(grants.Revoke(first.ClientId));
        Assert.False(grants.Revoke(first.ClientId));
        Assert.Equal(["A"], aborted);
        var restarted = new ClientGrants(home.FullName, clock);
        Assert.Null(restarted.Authorize(first.AccessToken, Completed));
        Assert.Equal(second.ClientId, restarted.Authorize(second.AccessToken, Completed));
        Assert.Equal("B", Assert.Single(restarted.Clients()).ClientName);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
