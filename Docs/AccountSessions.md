# Account sessions

The CnCNet lobby can show which players are logged in to a CnCNet account. Those players have a check after their nickname in the player list, and they have priority over guests who use the same nickname.

The IRC server doesn't know about accounts, and other clients can't be trusted to tell the truth about themselves. The client therefore needs a server that knows who is logged in: the **lobby API**. This page describes what that server has to provide, and what the client does with it.

## Turning it on

Set the base URL in `ClientDefinitions.ini`:

```ini
[Settings]
CnCNetLobbyApiUrl=https://example.org/api/v1/lobby
```

It's empty by default. The client then sends no requests, shows no checks and doesn't change nicknames.

The URL must start with `https://`, because the requests carry the account login and the client trusts the answers. `http://` works only for a server on the same computer, for testing.

Guests see the checks too. Checking in needs an account login, so it also needs `UseCnCNetAPI=yes`.

## How it works

1. A player logs in to their account and connects to the lobby with one of the account's nicknames.
2. When the client has joined the lobby channel, it reports its own connection to the lobby API: nickname, ident and hostname, as the IRC server shows them. It repeats this every few minutes and after each nickname change. This is called a *check-in*.
3. The lobby API makes sure that the nickname belongs to the account, and puts the connection on a public list for a few minutes.
4. Every client reads that list about once a minute. A user gets the check only if their nickname, ident **and** hostname match an entry.

All three have to match, because a nickname can be taken by anybody while it's free, and the ident is chosen by the client. Only the hostname comes from the IRC server.

## API

All bodies are JSON in UTF-8. The client ignores properties it doesn't know. It doesn't follow redirects, waits 10 seconds for an answer, and accepts at most 2 MB.

### `GET {base}/sessions`

The list of players who are logged in and connected to the lobby. It needs no login.

```json
{
  "refresh_after": 60,
  "sessions": [
    {
      "nick": "ApocTank",
      "account": "ApocTank",
      "salt": "9f3a51c2",
      "hash": "c0c0c4996edffe442c9820092c0b968b"
    }
  ]
}
```

| Property | Description |
|----------|-------------|
| `refresh_after` | Seconds until the client reads the list again. The client keeps this between 30 seconds and 10 minutes. |
| `nick` | The nickname in the lobby right now. |
| `account` | The nickname that the account owns. It differs from `nick` while somebody else has the nickname. |
| `salt` | A random text without spaces. Use a new one for each entry. |
| `hash` | The connection, see below. |

The hash is the first 16 bytes of a SHA-256 hash, as 32 lower case hexadecimal digits. Its input is the salt, nickname, ident and hostname in UTF-8, with one space between them. The letters A to Z in the nickname and hostname are made lower case first. The ident stays as it is, including the `~` in front.

```
input: 9f3a51c2 apoctank ~YR.a1b2c3 gamesurge-d3a0cd5b.res.example.com
hash:  c0c0c4996edffe442c9820092c0b968b
```

The hash keeps the list from publishing everybody's hostname in plain text. It isn't a secret: anybody in the lobby can see the same details on IRC.

The list can be cached for a few seconds, but not longer. A client that asks early does so because it wants to know about a player who has just joined.

### `POST {base}/session`

Checks in. It needs the account login as `Authorization: Bearer {token}`, with the token from the ladder API.

```json
{
  "nick": "ApocTank__",
  "account": "ApocTank",
  "ident": "~YR.a1b2c3",
  "host": "gamesurge-d3a0cd5b.res.example.com"
}
```

| Answer | Meaning for the client |
|--------|------------------------|
| `200` | Accepted. `{"refresh_after": 300, "expires_in": 720}` says in how many seconds to check in again, and when the entry disappears without that. The client keeps the first between 30 seconds and 10 minutes. |
| `401` | The login has expired. The client asks the player to log in again and stops checking in. |
| `403`, `409`, `422` | Refused. The client shows the player the text in `message`, if there is one, and stops checking in. |
| Anything else | Try again later. The player isn't told. |

### `DELETE {base}/session`

Takes a connection off the list when the player logs out or disconnects. It needs the login too. The body has `nick`, `ident` and `host`. The client doesn't wait for the answer. It doesn't send this when the player closes the client or loses the connection to the internet, so entries have to expire as well.

## Rules for the server

- Accept `account` only if it belongs to the account that is logged in. The same nickname can belong to different accounts on different ladders. Accept only the account that registered it **first on any ladder**, or two people could have the same check.
- Accept `nick` only if it's the same as `account`, apart from underscores at its end. When a nickname is taken, the client adds underscores, or replaces the last characters with them if the nickname can't get longer (16 characters by default and 15 in the YR package, see `MaxNameLength` in `ClientDefinitions.ini`).
- Keep one entry per account and ident. A new check-in replaces the old one. Limit the number of entries per user, for example to 3.
- Remove entries after 12 minutes without a check-in.
- Require a confirmed email address, and don't accept banned users.
- Don't require the nickname to be active on a ladder this month. Many lobby players don't play ranked games.
- Limit the number of requests per user and address.

The server can't see the IRC connection, so it has to believe the ident and hostname that the client reports. A player can only use this to give the check for **their own** nickname to somebody else.

## Priority for the account's nickname

If a guest and a logged-in player want the same nickname, the logged-in player gets it. Only IRC operators can rename somebody else, so each client follows these rules for its own user:

- **The logged-in player** connects as `ApocTank__` while a guest has `ApocTank`. As soon as that nickname is free, their client takes it. The version with one underscore is left for the guest.
- **The guest's client** sees on the list that `ApocTank` belongs to somebody else in the lobby, changes its nickname to `ApocTank_`, and tells the player why.

This takes a few seconds, or up to a minute if the client has just read the list.

It's not done while the player is in a game room, the LAN lobby or a game, because these keep track of players by nickname. It happens after they leave.

When a logged-in player changes their nickname, the check stays only if the new nickname is their account's or a version of it with underscores.

### Limits

- Both clients need a version that supports this and `CnCNetLobbyApiUrl`. A guest with an older or changed client keeps the nickname, but has no check.
- An IRC channel can forbid nickname changes. Then the guest keeps the nickname until they connect again.
- A guest who saved a multiplayer game can only load it under the nickname they had in it.
- Two connections with the same nickname, ident and hostname look the same to everybody. Somebody in the same household who copies the ident could have the check until the owner's entry expires.
