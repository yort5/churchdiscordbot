# churchdiscordbot

Discord bots for church communities and game groups: Barnabas (the church
server), a board-game group's bot, and the Dice Masters bot. One program runs
any number of bots. A **feature** is the command code (slash commands, their
handling, any background work); a **bot** is a token plus the list of
features it runs. The same feature can run in several bots.

**Running it:** [deploy/README.md](deploy/README.md). The bots run on an
always-on VM, and the "Verify with Discord" page runs on its own small
Cloud Run service.

| Feature id | Commands | What it does |
|---|---|---|
| `dicemasters` | `/card`, `/team`, `/trade`, `/scan-cards`, and **Find Dice Masters cards** in a message's Apps menu | Dice Masters cards from the community Google Sheet: look one up, list a Team Builder link's cards, find who has one for trade on DiceDex, or have Claude find the cards in a photo |
| `dicedex` | none | Sends DiceDex (dicedex.com) members their trade updates and friend requests as direct messages, when they've linked Discord there and turned it on |
| `radio` | none | Posts each new song a Live365 station plays to channels (not used now) |
| `members` | `/introduce`, `/verify`, `/whois` | Members give their real name (set as their nickname) and verify their email by signing in with Discord (or an emailed code), earning a role |
| `charities` | `/charity recommend · list · show · withdraw · remove` | Charities members recommend for giving, and who vouches for each |
| `game-library` | `/games add · remove · list · available · borrow · return · mine · sell · unsell · forsale · scan`, and **Find board games** in a message's Apps menu | Board games the members own, to lend and sell; Claude reads the games in a photo |

## Adding a bot

1. In the [Discord developer portal](https://discord.com/developers/applications),
   create an application, add a Bot, and copy its token. Invite it with the
   `bot` and `applications.commands` scopes. It needs no privileged intents. The church bot
   (members) also needs the Manage Nicknames and Manage Roles permissions.
2. Add an entry under `DiscordBots` in `src/ChurchDiscordBot.Worker/appsettings.json`:

   ```json
   "boardgames": {
     "Features": [ "game-library" ],
     "GameLibrary": { "LibraryId": "boardgames", "ManagerRoleIds": [ 123456789012345678 ] }
   }
   ```

3. Set the token on the VM - never in the repo - as
   `DiscordBots__boardgames__Token` in `/etc/churchdiscordbot/bot.env`
   (deploy/README.md). A bot without a token is skipped.

Commands register everywhere the bot is installed, which Discord can take up
to an hour to show. While trying things out, add `"DevGuildId": <server id>`
to register in that one server instantly.

## Feature settings

- **radio** - `"Radio": { "PollSeconds": 65, "Stations": [ { "Name": "...", "Url": "https://api.live365.com/station/<id>", "Channels": [ <channel id> ] } ] }`
- **game-library** - `"GameLibrary": { "LibraryId": "...", "ManagerRoleIds": [ ... ], "ScanDailyLimit": 10 }`.
  Every game is one member's copy: they add it, can list it for sale, and
  answer borrow requests with the Lend / Not now buttons the bot posts
  (pinging them). The borrower or the owner marks it returned. Game names
  link to a BoardGameGeek search. Bots naming the same `LibraryId` share one
  library (default: the bot's name). Managers (Manage Server or a manager
  role) can remove anyone's game or listing and mark any loan returned.
  Libraries are saved in the bucket (`Storage:Bucket`) as
  `discord/libraries/<id>.json`.

  **Photo scans:** `/games scan photo:` - or right-click a message with
  photos → Apps → **Find board games** - sends the photo(s) to Claude
  (`BoardGamePhotoReader.cs`), which lists the games it can see. Only the
  person who scanned sees the answer: each game, ticked if it's already
  on their list, with a menu to pick the ones to add and a one-click button
  for the ones Claude is sure of. Adding is announced in the channel.
  Each scan is a paid Claude API call (a few cents), so members get
  `ScanDailyLimit` a day (default 10; 0 = no limit; a failed scan doesn't
  count). Needs an Anthropic API key on the VM as `ANTHROPIC_API_KEY`
  (or `Claude__ApiKey`), never in the repo; without one, scanning says it
  isn't set up. The model is `"Claude": { "Model": "claude-opus-5-5" }` at
  the top level of the Worker's appsettings (shared by every bot). Set a monthly spend
  limit in the Anthropic Console too. Scans and today's counts are kept
  in memory: a restart only means an old scan's menu stops working.

- **members** - `"Members": { "VerifiedRoleId": <role id>, "ManagerRoleIds": [ ... ], "SetNickname": true, "ServerName": "...", "Smtp": { "Host": "smtp.gmail.com", "Port": 587, "UserName": "...", "From": "...", "FromName": "Barnabas" } }`.
  `/introduce` opens a form for a real name, which becomes their server
  nickname. Then **Verify with Discord** (`DiscordLogin.cs`): they approve
  sharing their Discord account's email, Discord sends them back to
  `<PublicUrl>/discord/<bot>/verify`, and that page records the email (only
  if Discord has verified it, and only for the account that ran
  `/introduce`) and gives them `VerifiedRoleId`; make private channels
  require that role. It needs, on the bot (not under Members):
  `"PublicUrl": "https://<the verify service>"` and the application's **OAuth2 client
  secret** as `DiscordBots__<bot>__ClientSecret` (Developer Portal → the
  app → OAuth2 → Client Secret; never in the repo), plus that page's
  address added under OAuth2 → **Redirects**, exactly
  `<PublicUrl>/discord/<bot>/verify`.

  Another address: with SMTP set up, **Use a different email** emails a
  6-digit code (15 minutes, 5 tries, one resend a minute), entered with
  **Enter code** or `/verify`. Without SMTP, they're told to ask the first
  manager role (or a server admin), who can just give them the role. Set
  the SMTP password on the server as
  `DiscordBots__<bot>__Members__Smtp__Password` (for Gmail, an
  [app password](https://myaccount.google.com/apppasswords)). With neither
  set up, `/introduce` only sets the nickname.

  `/whois` (Manage Nicknames, Manage Server or a manager role) shows what
  someone gave. The bot's role needs **Manage Nicknames** and **Manage
  Roles** and must sit above the members' roles and the verified role;
  Discord never lets a bot rename the server owner. Saved as
  `discord/members/<server id>.json` in the bucket (`Storage:Bucket`).

## Adding a feature

Implement `IBotFeature` (`BotFeature.cs`) in `Features/`, register it in
`DiscordBotsRegistration.AddDiscordBots`, and list its `Id` in a bot's
`Features`. Read settings from `bot.Settings.GetSection("<YourFeature>")`.

- **charities** - `"Charities": { "ManagerRoleIds": [ ... ] }` (the Members
  feature's manager roles count too). `/charity recommend name: [link:]
  [why:]` adds a charity, or adds you as another voucher for one already
  listed (the same name, ignoring case and punctuation); recommending again
  updates your reason. Additions are announced in the channel. `/charity
  list [search:]` shows them most-vouched-for first, linked, with who
  recommends each; `show` has everyone's reasons; `withdraw` takes back your
  own (a charity nobody recommends any more leaves the list); managers can
  `remove` one. Saved per server as `discord/charities/<server id>.json`.

- **dicemasters** - `"DiceMasters": { "TeamBuilderUrl": "https://rollinthunder.xyz/teambuilder/", "ScanDailyLimit": 10 }`.
  The cards come from the community's Google Sheet of card stats (the
  source of truth), read when the bot starts - every set tab its `SetInfo`
  tab lists. A copy is saved in the bucket (`dicemasters/cards.json`) and
  used if the sheet can't be reached at a start. `/card` finds a card by id
  (`IG058`), Team Builder code (`58ig`) or name, and shows it in full:
  rarity, cost, energy, affiliation, level stats, ability, picture, and an
  **Open in DiceDex** link to the card on DiceDex (the `dicedex` feature's
  `"DiceDex": { "BaseUrl" }`, `https://dicedex.com` if it isn't set).
  `/trade card:` finds the card the same way, then asks DiceDex who has it
  on a public Trade list: each member with their copies (and how many are
  foil), a link to their DiceDex profile and one to their Trade list. It
  needs the `dicedex` feature's DiceDex key (`DiceDex:ApiKey`); without one
  it says the bot isn't connected to DiceDex.
  `/scan-cards photo:` (optional `team_name:`) or **Find Dice Masters
  cards** on a message: Claude copies what's printed on each card, the bot
  matches it to the sheet (set and number, else name, subtitle and cost;
  unsure matches are marked with the alternatives), then offers **Comma-
  separated list** (ids), **Team Builder link** (dice counts from the photo,
  1 where none) or **Card details**. A card the sheet also has as a promo
  printing (PROMO tab, number first: `143FUS` for `FUS143` - alt art or
  foil) is taken as the set card, and a menu asks which ones are the promo
  version; those then use the promo's id. Scans use the Claude key and count
  against the same daily allowance as board-game scans.

- **dicedex** - `"DiceDex": { "BaseUrl": "https://dicedex.com", "PollSeconds": 20 }`, and the key DiceDex gave as
  `DiscordBots__dicefight__DiceDex__ApiKey` (a setting on the VM, never committed; without it the feature does nothing). Every 20 seconds
  it asks DiceDex (`POST /api/bot/outbox/claim`) for messages waiting to be sent, direct-messages each member with a button that opens it
  on DiceDex, and reports how it went (`POST /api/bot/outbox/{id}/result`). DiceDex never gets the bot's token. Members choose this in
  DiceDex's Settings, which is also where they see it when Discord wouldn't deliver (they need to share a server with the bot and allow
  direct messages from its members). A test copy can use `https://dev.dicedex.com` with that site's own key.

## Layout

| Path | What |
|---|---|
| `src/ChurchDiscordBot.Bots` | The bots: hosting (`BotHost`, `DiscordBots.cs`), storage (`BotDataStore.cs`), and the features (`Features/`) |
| `src/ChurchDiscordBot.DiceMasters` | `/card`, `/team` and `/scan-cards`, with the cards read from the Google Sheet (`DiceMastersCards.cs`) |
| `src/ChurchDiscordBot.Worker` | The program the VM runs (all the bots) |
| `src/ChurchDiscordBot.Verify` | The "Verify with Discord" page (Cloud Run) |
| `tests/ChurchDiscordBot.Tests` | `dotnet test ChurchDiscordBot.slnx` |

These moved here from Dice Kingdom's repo on 2026-12-08, where they had
lived since 2026-11-02 to share its hosting. Their history up to then is in
that repo (`src/DiceFight.DiscordBot`). The original radio-only bot is in
this repo's history before that date.

To run the bots locally: set the token(s) with `dotnet user-secrets` or
environment variables, then run `dotnet run --project src/ChurchDiscordBot.Worker`.
Without `Storage:Bucket`, data is kept in memory only.
