# Koopjesradar

A website that shows used gaming hardware on Marktplaats priced well under its normal price.
It's the Marktplaats Discord bot with a website instead of Discord. It runs on GitHub, so your PC can be off.

About every 15 minutes GitHub starts the bot (`bot/`). It reads the newest listings, judges them with the same rules as the Discord bot,
writes the finds to a file, and puts the page (`site/`) online.

## Put it online

1. Make a free account on https://github.com and install GitHub Desktop: https://desktop.github.com
2. Unzip this folder somewhere you'll keep it, for example in Documents.
3. In GitHub Desktop: **File > Add local repository**, choose this folder, click **create a repository**, then **Create repository**.
4. Click **Publish repository** and untick **Keep this code private**. (Free GitHub Pages only works with public code.)
5. On github.com, open your new repository: **Settings > Pages**, and set **Source** to **GitHub Actions**.
6. Open the **Actions** tab, choose **Check Marktplaats and update the site**, and click **Run workflow**.

The first run started by itself in step 4 and fails at the last step, because Pages wasn't on yet. That's fine.
A run takes up to about 15 minutes. When it has a green tick, your site is at `https://YOUR-NAME.github.io/REPOSITORY-NAME/`.

## Change things

| What | Where |
|---|---|
| What it looks for | `bot/searches.txt` (the top of the file explains it) |
| Normal prices | `bot/products.txt` |
| How often it checks | the `cron` line in `.github/workflows/update-site.yml` |
| The look of the page | `site/index.html`, `site/style.css`, `site/app.js` |

You can edit a file on github.com with the pencil button. After **Commit changes** the bot runs again by itself.

## Good to know

- **Marktplaats can block GitHub.** The bot uses an unofficial Marktplaats address, and sites often refuse requests from data centers.
  The bot then stops straight away and the page says the last check was refused. Earlier finds stay for up to 7 days.
  If every run is refused, GitHub can't do the checking. Please don't try to get around a block.
- **Check the rules yourself.** Marktplaats's terms limit automated reading of the site, and GitHub's terms limit what Actions may be used for.
  Keep the pace slow and the page small.
- **It isn't instant.** It's set to check every 15 minutes, but GitHub often starts late or skips a check. Every minute isn't possible on
  GitHub: 5 minutes is its shortest schedule, and one check takes several minutes.
- **If Marktplaats starts refusing it,** check less often first: change the `cron` line to `"23 * * * *"` for once an hour.
- **What's public:** the code and the finds. The page has no seller names, no distances and no postcode, and listings with strong
  warning signs are left out.
- **GitHub pauses the schedule** after 60 days without a change to the repository. The Actions tab then shows a button to turn it on again.
- The bot's memory is kept in GitHub's cache. If GitHub clears it, the next run starts fresh.
- Never put `token.txt` or `ai_key.txt` in this folder. The website doesn't need them.

## Credit

Based on https://github.com/mustafagedikli616-hub/MarktplaatsNotifier. `bot/ImageHasher.cs` is MIT licensed: keep the notice at the top of that file.
Not connected to Marktplaats.
