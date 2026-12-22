using System;
using System.Linq;

using ClientCore.CnCNetAccounts;

using Xunit;

namespace ClientCore.Tests.CnCNetAccounts;

public class NicknamePriorityTests
{
    private const int MAX_LENGTH = 15;

    [Fact]
    public void Guest_GivesUpTheNicknameOfAPlayerWhoIsLoggedIn()
        => Assert.Equal("ApocTank_", GetNewNickname("ApocTank", null, true, "ApocTank__"));

    [Fact]
    public void Guest_TakesTheNextFreeNickname()
        => Assert.Equal("ApocTank___", GetNewNickname("ApocTank", null, true, "ApocTank_", "APOCTANK__"));

    [Fact]
    public void Guest_SkipsNicknamesOfOtherAccounts()
        => Assert.Equal("Tank___", GetNewNickname("Tank", null, new[] { "Tank", "Tank_", "Tank__" }, Array.Empty<string>()));

    [Fact]
    public void Guest_KeepsANicknameThatNobodyIsLoggedInWith()
        => Assert.Null(GetNewNickname("ApocTank", null, false, "ApocTank_"));

    [Fact]
    public void Account_WaitsUntilTheGuestGivesUpTheNickname()
        => Assert.Null(GetNewNickname("ApocTank__", "ApocTank", false, "ApocTank"));

    [Fact]
    public void Account_TakesItsNicknameOnceItIsFree()
        => Assert.Equal("ApocTank", GetNewNickname("ApocTank__", "ApocTank", false, "ApocTank_"));

    [Fact]
    public void Account_KeepsItsNickname()
    {
        // The same account can be logged in on two computers
        Assert.Null(GetNewNickname("ApocTank", "ApocTank", true, "ApocTank__"));
    }

    [Fact]
    public void Account_GivesUpTheNicknameOfAnotherAccount()
        => Assert.Equal("Tank__", GetNewNickname("Tank_", "Tank", true, "Tank"));

    [Theory]
    [InlineData("Tank", "Tank_")]
    [InlineData("Tank_", "Tank__")]
    [InlineData("FifteenLetters1", "FifteenLetters_")]
    [InlineData("FifteenLetters_", "FifteenLetter__")]
    [InlineData("_______________", null)]
    public void AddUnderscore_StaysWithinTheMaximumLength(string nickname, string? expected)
        => Assert.Equal(expected, NicknamePriority.AddUnderscore(nickname, MAX_LENGTH));

    [Theory]
    [InlineData("Tank_", "Tank", true)]
    [InlineData("tank___", "Tank", true)]
    [InlineData("FifteenLetter__", "FifteenLetters1", true)]
    [InlineData("Tank", "Tank", false)]
    [InlineData("Tank", "Tank_", false)]
    [InlineData("Tanker_", "Tank", false)]
    public void IsAlternativeOf_FindsPlayersWhoWantedTheSameNickname(string nickname, string wantedNickname, bool expected)
        => Assert.Equal(expected, NicknamePriority.IsAlternativeOf(nickname, wantedNickname, MAX_LENGTH));

    [Theory]
    [InlineData("[Tank]", "{tank}", true)]
    [InlineData("Tank_", "Tank`", false)]
    [InlineData("Tank", "Tank_", false)]
    public void IsSameNickname_ComparesLikeTheServer(string nickname1, string nickname2, bool expected)
        => Assert.Equal(expected, NicknamePriority.IsSameNickname(nickname1, nickname2));

    private static string? GetNewNickname(string nickname, string? ownAccount, bool belongsToOtherPlayer, params string[] takenNicknames)
        => GetNewNickname(nickname, ownAccount, belongsToOtherPlayer ? new[] { nickname } : Array.Empty<string>(), takenNicknames);

    private static string? GetNewNickname(string nickname, string? ownAccount, string[] otherAccounts, string[] takenNicknames)
    {
        return NicknamePriority.GetNewNickname(nickname, ownAccount, name => Contains(otherAccounts, name),
            name => Contains(takenNicknames, name), MAX_LENGTH);
    }

    private static bool Contains(string[] nicknames, string nickname)
        => nicknames.Any(other => NicknamePriority.IsSameNickname(other, nickname));
}
