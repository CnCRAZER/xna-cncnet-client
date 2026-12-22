using System.Text.Json;

using ClientCore.CnCNetAccounts;

using Xunit;

namespace ClientCore.Tests.CnCNetAccounts;

public class AccountSessionListTests
{
    private const string SALT = "9f3a51c2";

    private static readonly LobbyIdentity owner = new("ApocTank", "~YR.a1b2c3", "gamesurge-d3a0cd5b.res.example.com");

    [Fact]
    public void ComputeHash_MatchesTheValueInTheDocumentation()
    {
        // Docs/AccountSessions.md lists this value so that the server can be tested against it
        Assert.Equal("c0c0c4996edffe442c9820092c0b968b", AccountSessionList.ComputeHash(SALT, owner));
    }

    [Fact]
    public void FindAccount_FindsTheOwner()
    {
        AccountSessionList list = CreateList(owner, "ApocTank");

        Assert.Equal("ApocTank", list.FindAccount(owner));
    }

    [Theory]
    [InlineData("ApocTank", "~YR.a1b2c3", "gamesurge-11111111.res.example.com")]
    [InlineData("ApocTank", "~YR.ffffff", "gamesurge-d3a0cd5b.res.example.com")]
    [InlineData("OtherName", "~YR.a1b2c3", "gamesurge-d3a0cd5b.res.example.com")]
    [InlineData("ApocTank_", "~YR.a1b2c3", "gamesurge-d3a0cd5b.res.example.com")]
    public void FindAccount_IgnoresAnybodyElse(string nickname, string ident, string hostname)
    {
        AccountSessionList list = CreateList(owner, "ApocTank");

        Assert.Null(list.FindAccount(new LobbyIdentity(nickname, ident, hostname)));
    }

    [Fact]
    public void FindAccount_IgnoresTheCaseOfNicknameAndHostname()
    {
        AccountSessionList list = CreateList(owner, "ApocTank");

        Assert.Equal("ApocTank", list.FindAccount(new LobbyIdentity("apoctank", owner.Ident, "GAMESURGE-d3a0cd5b.RES.example.com")));
    }

    [Fact]
    public void FindAccount_KeepsThePlayerWhoWasRenamedApart()
    {
        // A guest took the name first, so the owner got an underscore
        var renamedOwner = new LobbyIdentity("ApocTank_", owner.Ident, owner.Hostname);
        var guest = new LobbyIdentity("ApocTank", "~YR.777777", "gamesurge-77777777.example.net");
        AccountSessionList list = CreateList(renamedOwner, "ApocTank");

        Assert.Equal("ApocTank", list.FindAccount(renamedOwner));
        Assert.Null(list.FindAccount(guest));
    }

    [Fact]
    public void FindAccount_ChecksEveryEntryWithTheSameNickname()
    {
        var other = new LobbyIdentity("ApocTank", "~YR.777777", "gamesurge-77777777.example.net");
        string json = $$"""{"sessions":[{{GetEntry(other, "Other")}},{{GetEntry(owner, "ApocTank")}}]}""";
        AccountSessionList list = AccountSessionList.Parse(json);

        Assert.Equal("ApocTank", list.FindAccount(owner));
        Assert.Equal("Other", list.FindAccount(other));
    }

    [Theory]
    [InlineData("""{"nick":"ApocTank","account":"ApocTank","salt":"9f3a51c2"}""")]
    [InlineData("""{"nick":"ApocTank","account":"ApocTank","salt":"9f3a51c2","hash":""}""")]
    [InlineData("""{"nick":"ApocTank","account":"","salt":"9f3a51c2","hash":"HASH"}""")]
    [InlineData("""{"nick":"ApocTank","account":"Two words","salt":"9f3a51c2","hash":"HASH"}""")]
    [InlineData("""{"nick":"ApocTank","account":"ThisNameIsFarTooLongForAnAccount","salt":"9f3a51c2","hash":"HASH"}""")]
    [InlineData("null")]
    public void Parse_SkipsInvalidEntries(string entry)
    {
        entry = entry.Replace("HASH", AccountSessionList.ComputeHash(SALT, owner));
        AccountSessionList list = AccountSessionList.Parse($$"""{"sessions":[{{entry}}]}""");

        Assert.Null(list.FindAccount(owner));
    }

    [Theory]
    [InlineData("<html></html>")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"sessions":5}""")]
    public void Parse_ThrowsWhenTheResponseIsNoList(string json)
        => Assert.Throws<JsonException>(() => AccountSessionList.Parse(json));

    [Fact]
    public void Parse_ReadsHowLongToWait()
    {
        Assert.Equal(90, AccountSessionList.Parse("""{"refresh_after":90,"sessions":[]}""").RefreshAfter?.TotalSeconds);
        Assert.Null(AccountSessionList.Parse("""{"sessions":[]}""").RefreshAfter);
    }

    internal static AccountSessionList CreateList(LobbyIdentity player, string account)
        => AccountSessionList.Parse($$"""{"sessions":[{{GetEntry(player, account)}}]}""");

    private static string GetEntry(LobbyIdentity player, string account)
        => $$"""{"nick":"{{player.Nickname}}","account":"{{account}}","salt":"{{SALT}}","hash":"{{AccountSessionList.ComputeHash(SALT, player)}}"}""";
}
