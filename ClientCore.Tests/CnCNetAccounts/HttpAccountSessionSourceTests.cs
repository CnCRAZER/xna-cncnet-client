using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using ClientCore.CnCNetAccounts;

using Xunit;

namespace ClientCore.Tests.CnCNetAccounts;

public class HttpAccountSessionSourceTests
{
    private static readonly LobbyIdentity player = new("Tanya_", "~YR.d4e5f6", "local.example.com");

    private readonly FakeHandler handler = new();
    private string? token = "token1";

    [Theory]
    [InlineData("https://lobby.example.com/api", true)]
    [InlineData("http://127.0.0.1:8100/", true)]
    [InlineData("http://localhost:8100/", true)]
    [InlineData("http://lobby.example.com/api", false)]
    [InlineData("lobby.example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidUrl_NeedsAnEncryptedConnection(string? url, bool expected)
        => Assert.Equal(expected, HttpAccountSessionSource.IsValidUrl(url));

    [Fact]
    public async Task GetSessions_SendsNoLogin()
    {
        handler.Body = """{"refresh_after":45,"sessions":[]}""";

        AccountSessionList? list = await CreateSource().GetSessionsAsync(CancellationToken.None);

        Assert.Equal(45, list?.RefreshAfter?.TotalSeconds);
        Assert.Equal("GET https://lobby.example.com/api/sessions", handler.Request);
        Assert.Null(handler.Authorization);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "<html></html>")]
    [InlineData(HttpStatusCode.Redirect, "")]
    [InlineData(HttpStatusCode.NotFound, """{"sessions":[]}""")]
    [InlineData(HttpStatusCode.InternalServerError, """{"sessions":[]}""")]
    public async Task GetSessions_ReturnsNullWithoutAList(HttpStatusCode statusCode, string body)
    {
        handler.StatusCode = statusCode;
        handler.Body = body;

        Assert.Null(await CreateSource().GetSessionsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetSessions_ReturnsNullWhenTheConnectionFails()
    {
        handler.Exception = new HttpRequestException("No connection");

        Assert.Null(await CreateSource().GetSessionsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CheckIn_SendsTheConnectionWithTheLogin()
    {
        handler.Body = """{"refresh_after":200,"expires_in":600}""";

        CheckInResult result = await CreateSource().CheckInAsync(player, "Tanya", CancellationToken.None);

        Assert.Equal(CheckInStatus.Accepted, result.Status);
        Assert.Equal(200, result.RefreshAfter?.TotalSeconds);
        Assert.Equal(600, result.ExpiresIn?.TotalSeconds);
        Assert.Equal("POST https://lobby.example.com/api/session", handler.Request);
        Assert.Equal("Bearer token1", handler.Authorization);
        Assert.Equal("""{"nick":"Tanya_","account":"Tanya","ident":"~YR.d4e5f6","host":"local.example.com"}""", handler.RequestBody);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, CheckInStatus.Unavailable)]
    [InlineData(HttpStatusCode.Unauthorized, CheckInStatus.LoginExpired)]
    [InlineData(HttpStatusCode.Forbidden, CheckInStatus.Refused)]
    [InlineData(HttpStatusCode.Conflict, CheckInStatus.Refused)]
    [InlineData((HttpStatusCode)422, CheckInStatus.Refused)]
    [InlineData((HttpStatusCode)429, CheckInStatus.Unavailable)]
    [InlineData(HttpStatusCode.NotFound, CheckInStatus.Unavailable)]
    [InlineData(HttpStatusCode.Redirect, CheckInStatus.Unavailable)]
    [InlineData(HttpStatusCode.BadGateway, CheckInStatus.Unavailable)]
    public async Task CheckIn_UnderstandsTheStatusCode(HttpStatusCode statusCode, CheckInStatus expected)
    {
        handler.StatusCode = statusCode;

        Assert.Equal(expected, (await CreateSource().CheckInAsync(player, "Tanya", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task CheckIn_PassesOnTheReasonForARefusal()
    {
        handler.StatusCode = HttpStatusCode.Conflict;
        handler.Body = """{"message":"This nickname belongs to another account."}""";

        Assert.Equal("This nickname belongs to another account.",
            (await CreateSource().CheckInAsync(player, "Tanya", CancellationToken.None)).Message);
    }

    [Fact]
    public async Task CheckIn_TriesAgainLaterWhenTheLoginWasRenewedMeanwhile()
    {
        handler.StatusCode = HttpStatusCode.Unauthorized;
        handler.OnRequest = () => token = "token2";

        Assert.Equal(CheckInStatus.Unavailable, (await CreateSource().CheckInAsync(player, "Tanya", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task CheckIn_NeedsALogin()
    {
        token = null;

        Assert.Equal(CheckInStatus.LoginExpired, (await CreateSource().CheckInAsync(player, "Tanya", CancellationToken.None)).Status);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task EndSession_UsesTheLoginFromTheTimeOfTheCall()
    {
        Task task = CreateSource().EndSessionAsync(player);
        token = null;
        await task;

        Assert.Equal("DELETE https://lobby.example.com/api/session", handler.Request);
        Assert.Equal("Bearer token1", handler.Authorization);
        Assert.Equal("""{"nick":"Tanya_","ident":"~YR.d4e5f6","host":"local.example.com"}""", handler.RequestBody);
    }

    private HttpAccountSessionSource CreateSource()
        => new("https://lobby.example.com/api", () => token, () => Task.FromResult(token), handler);

    private sealed class FakeHandler : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = string.Empty;
        public Exception? Exception { get; set; }
        public Action? OnRequest { get; set; }

        public string? Request { get; private set; }
        public string? Authorization { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = $"{request.Method} {request.RequestUri}";
            Authorization = request.Headers.Authorization?.ToString();
            OnRequest?.Invoke();

            if (request.Content != null)
                RequestBody = await request.Content.ReadAsStringAsync();

            if (Exception != null)
                throw Exception;

            return new HttpResponseMessage(StatusCode) { Content = new StringContent(Body) };
        }
    }
}
