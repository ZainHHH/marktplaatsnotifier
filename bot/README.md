# 🛒 Marktplaats Bot (Discord)

A Discord version of [MarktplaatsNotifier](https://github.com/mustafagedikli616-hub/MarktplaatsNotifier).
It's a **deal sniper for gaming hardware**: it watches Marktplaats and posts new listings priced under the usual market price in `#marktplaats`, usually within a minute of them going online.

## What it snipes

| Group | Searches | Rules |
|---|---|---|
| 🖥️ Gaming PCs | RTX 4060, 4070, 4080, 4090, 5060, 5070, 5080, 5090 | Must name an i5/i7 13th gen or newer (incl. Core Ultra 5/7) or a Ryzen 5/7 (incl. X3D) |
| 🕹️ PS5 | PS5 (disc, digital, slim), PS5 Pro | Consoles only, no stands/skins/VR |
| 🎮 Controllers | DualSense, DualSense Edge | Genuine only: fakes, replicas and "compatible" ones are skipped |
| 🧠 DDR5 RAM | 16GB, 32GB, 64GB desktop kits | No laptop/server RAM, no DDR4 |
| 🖥️ Monitors | 1080p / 1440p / 4K 240Hz, 360Hz+, OLED 240Hz+ | |

Every search has a **deal limit** (about 15-20% under the typical asking price) and a **minimum price** (below it: accessories, empty boxes, scams). The full list with prices is in [searches.txt](searches.txt). Pickup listings count within the distance you set with `/setup`; anything further must offer shipping.

## What it does

- Rates every listing against the **usual Marktplaats price** for that search, re-measured every 6 hours from the newest ~200 listings:
  🔥 **Bargain** (35%+ under, **pings you**) · ✅ **Good deal** (20%+ under, no ping). Every find also has to be at least €40 under. Listings open to bids are only posted at 35%+ under
- 📉 **Price drops**: remembers every listing's price for 30 days (`prices.txt`). When a listing is re-priced into steal territory it's posted, with the old price crossed out
- **Full description check**: search results only show the start of a description, so after opening a listing the bot checks the whole text again (skip words, CPU, scam signs)
- **Paced like a person**: at least ~3 seconds between Marktplaats requests with a random spread, twice as slow at night. If Marktplaats blocks it, it pauses 3 minutes, doubles the wait and speeds up again slowly (matters on a cloud server)
- Skips titles that name a different GPU than the search (a "RTX 4070" PC is never posted as an RTX 5070 find)
- Flags 🏃 **motivated sellers** ("moet weg", "verhuizing", "vandaag ophalen"…) and 💬 **negotiable** prices (bieden, n.o.t.k.…)
- **Scam screening**: points for "too cheap to be true", a brand-new account, 0-1 photos, "WhatsApp / pay first / only shipping", and "new" at a very low price. 1-2 points = posted with ⚠️ warnings, 3+ = posted as 🚨 High risk without a ping (set `"BlockRisky": true` in settings.json to skip those instead)
- Skips broken, "for parts", trades, rentals, box-only, wanted, buying, repair and sold ads
- `/deals` ranks the finds three ways: **cheapest**, **best value** (% under market) and **biggest bargain** (€ under market). A ranking is posted every evening at 21:00
- Posts each listing as a card with the photo, exact title, price, usual price, place and distance, condition, delivery, views and saves, bids, seller info, and a **Bekijk advertentie** button
- 🚨 **URGENT** searches ping you for every new listing
- 🌙 **Quiet hours** (23:00–07:00 by default): normal listings arrive silently, while bargains and urgent ones still ping
- Never posts the same listing twice, even after a restart (`seen.txt`)
- Doesn't flood the channel: a new search's current listings are skipped, and so are the ones on the first check after a restart or `/resume`
- ⚠️ Posts a warning after 5 errors in a row, and ✅ when it works again. If Marktplaats says "too many requests", the bot waits 2 minutes by itself.

## Commands

All replies are private (only you see them). By default only people with **Manage Server** can use them.

| Command | What it does |
|---|---|
| `/setup` | Pick the listings channel, your postcode and pickup km. Optional: who to ping, a log channel for warnings, quiet hours |
| `/add` | Add a search: words, max price, category (pick from a list), skip words, urgent |
| `/remove` | Remove a search (suggests your searches as you type) |
| `/list` | Show all searches |
| `/deals` | Rank recent finds: cheapest, best value, biggest bargain (default: last 24 h) |
| `/test` | Post the newest listing for a search right now, to see that everything works |
| `/pause` / `/resume` | Stop and start watching |
| `/status` | Running or paused, last check, posts since start, errors |
| `/watching` | The listings you follow with the 👀 Watch button (and stop following one) |
| `/help` | Show the commands |

---

## Setup (about 5 minutes)

You need the **.NET 10 SDK** (free: https://dotnet.microsoft.com/download).

### 1. Make the bot on Discord

1. Go to https://discord.com/developers/applications and click **New Application**. Name it, for example `Marktplaats Bot`.
2. Open **Bot** in the left menu, click **Reset Token** and **copy** the token. Treat it like a password and never share it.
   - You don't need any of the "Privileged Gateway Intents". Leave them off.
3. Open **Installation** (or **OAuth2 → URL Generator**). Tick the scopes **bot** and **applications.commands**, and the permissions **View Channels, Send Messages, Embed Links, Read Message History, Mention Everyone**.
   Open the generated link and add the bot to **your server**.
   (When the bot runs, it also prints a ready-made invite link in its window.)

### 2. Make a channel for it

Create a text channel, for example `#marktplaats`.

### 3. Start the bot

Double-click **`start.bat`**, or run this in this folder:

```
dotnet run
```

On the first start it asks for the token and saves it to `token.txt`.

### 4. Set it up in Discord

In any channel of your server, type:

```
/setup channel:#marktplaats postcode:1234AB pickup_km:10
```

Then check it with `/test search:defect monitor`, and add your own searches with `/add`.

> 💡 **Notifications:** set `#marktplaats` to **All Messages** if you want a notification for every listing (silent at night), or to **Only @mentions** if you only care about super deals and urgent ones.

---

## searches.txt

One search per line. Only the first two parts are required:

```
name;max price;category;skip words;urgent;min=..;query=..;need=..;typical=..
ps5;500;2954;hoes,skin;;min=200;typical=600
1440p 240hz;200;336;;;min=80;query=240;need=240hz+1440p;typical=250
```

- `min=` cheaper than this is skipped (accessories, boxes, scams)
- `query=` what's typed into Marktplaats, if it differs from the name
- `need=` words that must be in the listing: `a,b` = a or b, `a+b` = a and b. "QHD", "2560x1440" and "2K" count as `1440p`, "240 Hz" as `240hz`, "PlayStation 5" as `ps5`, "2x16GB" as `32gb`
- `typical=` usual asking price, only used when there are too few listings for the bot to measure it

Categories: main categories `322` = Computers en Software, `356` = Spelcomputers en Games, and more. Subcategories: `328` = Desktop Pc's, `336` = Monitoren, `331` = RAM geheugen, `2954` = PlayStation 5, `2801` = PlayStation accessories. Several at once: `2801,2954`.

If you edit the file by hand, restart the bot to pick up the changes. `/add` and `/remove` update it while the bot runs.

## Files

| File | What it is |
|---|---|
| `Program.cs` | Start: token, Discord connection, registers the slash commands |
| `Watcher.cs` | The main loop: checks every search, filters, posts listings, handles errors |
| `Commands.cs` | All slash commands and buttons |
| `NewestReader.cs` | Finds the real new listings in a Marktplaats list, below the pushed-up ones (`lists.json` remembers where) |
| `Watching.cs` | The 👀 Watch button: followed listings (saved in `watching.json`) and what counts as news |
| `ListingMessage.cs` | What a listing card looks like |
| `Marktplaats.cs` | Fetches search results and extra listing-page info |
| `Listing.cs` | One Marktplaats listing |
| `Filters.cs` | Text matching, skips, and the bargain / motivated / negotiable / scam signals |
| `Deals.cs` | Deal rating and the `/deals` ranking (finds are kept for 7 days in `deals.json`) |
| `SearchList.cs` | Reads and writes `searches.txt` |
| `Settings.cs` | `/setup` settings, saved in `settings.json` |
| `RequestLimiter.cs`, `PriceHistory.cs` | Request pacing and the 30-day price memory (both ideas from the original project) |
| `token.txt`, `settings.json`, `seen.txt`, `posted.txt`, `deals.json`, `prices.txt` | Private, created by the bot, kept out of git |

## Running it 24/7

The bot only works while it's running. To keep it on all the time, run it on a PC that stays on, a mini PC, or a cheap VPS. On a server you can set the `DISCORD_TOKEN` environment variable instead of using `token.txt`.

## Note

This uses an unofficial Marktplaats endpoint, so it may change or break at any time. A full check takes about 1 second per search plus a 30-second rest, so keep the number of searches reasonable.
