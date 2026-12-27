using System.Net;
using Chronicle.Plugin.GoogleBooks;
using Chronicle.Plugins;
using static Chronicle.Plugin.GoogleBooks.Tests.FakeGoogle;

namespace Chronicle.Plugin.GoogleBooks.Tests;

public class ClientTests
{
    private static string Error(string reason, string message = "no") =>
        "{\"error\":{\"message\":\"" + message + "\",\"errors\":[{\"reason\":\"" + reason + "\"}]}}";

    [Fact]
    public async Task TheKey_TravelsInAHeader_NeverInTheAddress()
    {
        var fake = new FakeGoogle(_ => Json(FakeGoogle.Empty));
        await fake.Client().SearchAsync("intitle:dune", 0, default);
        Assert.DoesNotContain("SECRET", fake.Requests[0].RequestUri!.ToString());
        Assert.Equal("test-key-SECRET", fake.Requests[0].Headers.GetValues("X-goog-api-key").Single());
    }

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task AFailingCall_KeepsTheKeyOutOfTheError(int status)
    {
        const string secretKey = "AIza-very-secret";
        var fake = new FakeGoogle(_ => Json("{}", (HttpStatusCode)status));
        var error = await Record.ExceptionAsync(() => fake.Client(key: secretKey).SearchAsync("x", 0, default));
        Assert.DoesNotContain(secretKey, error!.ToString());
    }

    [Fact]
    public async Task ARefusedKey_CostsOneRequest_AndTheMessageDoesNotCarryIt()
    {
        var fake = new FakeGoogle(_ => FromFixture("bad_key", HttpStatusCode.BadRequest));
        var client = fake.Client();
        var first = await Assert.ThrowsAsync<PluginAuthException>(() => client.SearchAsync("x", 0, default));
        await Assert.ThrowsAsync<PluginAuthException>(() => client.SearchAsync("y", 0, default));
        Assert.Single(fake.Requests);
        Assert.DoesNotContain("SECRET", first.ToString());

        fake.Now += TimeSpan.FromMinutes(16);   // the latch expires: one probe
        await Assert.ThrowsAsync<PluginAuthException>(() => client.SearchAsync("z", 0, default));
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public async Task AUsedUpDailyQuota_PausesUntilMidnightPacific_WithoutFurtherRequests()
    {
        var fake = new FakeGoogle(_ => Json(Error("dailyLimitExceeded"), HttpStatusCode.Forbidden));
        var client = fake.Client();
        var first = await Assert.ThrowsAsync<HttpRequestException>(() => client.SearchAsync("x", 0, default));
        Assert.Equal(HttpStatusCode.TooManyRequests, first.StatusCode);
        // 20:00 UTC is 12:00 in Los Angeles: twelve hours to go.
        Assert.InRange((TimeSpan)first.Data["RetryAfter"]!, TimeSpan.FromHours(12), TimeSpan.FromHours(12.1));

        var second = await Assert.ThrowsAsync<HttpRequestException>(() => client.SearchAsync("y", 0, default));
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Single(fake.Requests);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(500)]
    [InlineData(400)]
    public async Task ServerErrorsAndRejectedRequests_ArePauses_NeverEmptyResults(int status)
    {
        var fake = new FakeGoogle(_ => Json(Error("backendFailed"), (HttpStatusCode)status));
        var ex = await Assert.ThrowsAnyAsync<HttpRequestException>(() => fake.Client().SearchAsync("x", 0, default));
        Assert.Null(ex.StatusCode);
    }

    [Fact]
    public async Task ABlockPage_HoldsEveryCaller()
    {
        var fake = new FakeGoogle(_ => Json("<html>Verifying your browser</html>"));
        var client = fake.Client();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SearchAsync("x", 0, default));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SearchAsync("y", 0, default));
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task AVolumeThatKeepsFailing_WhileOthersSucceed_IsGivenUp()
    {
        var fake = new FakeGoogle(r => r.RequestUri!.ToString().Contains("/volumes?")
            ? Json(FakeGoogle.Empty)
            : FromFixture("volume_missing", HttpStatusCode.ServiceUnavailable));
        var client = fake.Client();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetVolumeAsync("AAAAAAAAAAAA", default));
        await client.SearchAsync("x", 0, default);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetVolumeAsync("AAAAAAAAAAAA", default));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.GetVolumeAsync("AAAAAAAAAAAA", default));
    }

    [Fact]
    public async Task DuringAnOutage_NoVolumeIsGivenUp()
    {
        var client = new FakeGoogle(_ => Json("{}", HttpStatusCode.ServiceUnavailable)).Client();
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetVolumeAsync("AAAAAAAAAAAA", default));
    }
}
