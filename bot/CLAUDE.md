# Marktplaats Bot

A Discord bot (C#, .NET 10, Discord.Net) that watches Marktplaats for gaming hardware and posts listings that are far under the normal used price.
This is a clean copy: the person you're helping got it from someone else and has to set up their own bot. Assume they may not be a programmer: short, plain steps, one at a time.

## Setting it up
Follow "Setup" in README.md. In short: install the .NET 10 SDK, create their own Discord application and bot, invite it, run `start.bat`, paste the token in the bot's own window, then `/setup` in Discord.

- **Secrets:** the user enters the bot token (`token.txt`) and the optional Gemini key (`ai_key.txt`) themselves. Never ask for them in chat, print them or commit them.
- The bot answers to one server: the one where `/setup` was used first.
- `/setup` sets the channel, postcode and pickup distance. Without a postcode only listings that can be shipped are posted.
- The AI check is optional. Without `ai_key.txt` it's simply off.
- Run only ONE live copy per bot token, or everything is posted twice.

## How it works
| File | What it does |
|---|---|
| `Watcher.cs` | The main loop: read, filter, judge, post |
| `Marktplaats.cs`, `Listing.cs` | Everything that depends on the website (unofficial endpoint, can change) |
| `RequestLimiter.cs` | Keeps 2.5+ seconds between requests and backs off when blocked. Keep this |
| `Products.cs` + `products.txt` | The known products and their normal used prices in euros (measured December 2026, so they get old) |
| `MarketHistory.cs` | Learns normal prices from the listings it sees (`market.txt`, starts empty) |
| `Filters.cs` | Skip words and scam signs (Dutch and English) |
| `searches.txt` | What it looks for |
| `Settings.cs` | All settings and their defaults, saved in `settings.json` |

Rules by default: posted at 20%+ under normal, pinged at 35%+, at least 40 euros under, bids only at 35%+. Risky listings are posted as High risk (`BlockRisky: true` skips them).

## Testing a change without posting
Copy the folder WITHOUT `token.txt`, then set one of these before `dotnet run -c Release`:
- `MARKTPLAATS_DRYRUN=1`: judges today's listings once and prints what would be posted
- `MARKTPLAATS_SHADOW=10`: runs like the live bot for 10 minutes and only prints

## Running it all day
Windows: `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true`, with the .txt files next to the exe.
Linux server: the same with `-r linux-x64`, with the token in the `DISCORD_TOKEN` environment variable.

## Credit
Based on https://github.com/mustafagedikli616-hub/MarktplaatsNotifier. `ImageHasher.cs` is MIT licensed: keep the notice at the top of that file.
