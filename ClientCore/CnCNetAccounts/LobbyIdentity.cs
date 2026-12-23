#nullable enable

namespace ClientCore.CnCNetAccounts;

/// <summary>Who a connection to the lobby's IRC server is, as everybody in the lobby sees it.</summary>
/// <param name="Nickname">Anybody can take it while it's free.</param>
/// <param name="Ident">Includes the "~" the server puts in front. The client chooses it, so it can be copied.</param>
/// <param name="Hostname">Or the server's mask for it. This is the only part that the client can't choose.</param>
public readonly record struct LobbyIdentity(string Nickname, string Ident, string Hostname);
