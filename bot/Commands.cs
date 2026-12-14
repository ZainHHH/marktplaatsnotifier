using Discord;
using Discord.WebSocket;

// The slash commands: /setup, /add, /remove, /list, /test, /pause, /resume, /status, /help.
// (This replaces CheckCommands and the /add conversation from the Telegram version:
// Discord shows the fields and category choices itself, so no step-by-step chat is needed.)
public class Commands
{
    private readonly DiscordSocketClient discord;
    private readonly Settings settings;
    private readonly SearchList searchList;
    private readonly Watcher watcher;

    // Marktplaats category ID → name. "" = all of Marktplaats.
    public static readonly Dictionary<string, string> CategoryNames = new Dictionary<string, string>
    {
        { "322", "💻 Computers en Software" },
        { "31", "📺 Audio, Tv en Foto" },
        { "356", "🎮 Spelcomputers en Games" },
        { "820", "📱 Telecommunicatie" },
        { "2600", "🚗 Auto-onderdelen" },
        { "445", "🚲 Fietsen en Brommers" },
        { "537", "🧺 Witgoed en Apparatuur" },
        { "504", "🏠 Huis en Inrichting" },
        { "", "🔎 All of Marktplaats" }
    };

    const string HelpText =
        "**🛒 Marktplaats bot**\n" +
        "`/setup` – pick the listings channel, your postcode and pickup distance\n" +
        "`/add` – add a search (max price, category, skip words, urgent)\n" +
        "`/remove` – remove a search\n" +
        "`/list` – show all searches\n" +
        "`/test` – post the newest listing for a search right now, to check it works\n" +
        "`/pause` / `/resume` – stop and start watching\n" +
        "`/status` – is it running, when was the last check, errors, AI check\n\n" +
        "`/deals` – the best recent finds in one list (sold ones crossed out)\n" +
        "`/watching` – the listings you follow with the 👀 Watch button\n" +
        "`/price` – the normal used price of a product and what counts as a good deal\n\n" +
        "💎 **Steal**: 50%+ under the normal price of that exact product · 🔥 **Bargain**: 35%+ under (these ping you) · " +
        "✅ **Good deal**: 20%+ under (no ping) · 💻 **In your budget**: laptops, ping only at €300 or less · 💬 **Bidding**: open to bids, asking price 35%+ under, or a laptop in your budget (no ping). **Urgent** searches always ping.\n" +
        "A used product never counts as worth more than 90% of its shop price. Gone listings get greyed out as ❌ SOLD.\n" +
        "Likely scams (too cheap, new account, \"pay first\", reused photos…) are marked ⚠️ or 🚨 **High risk** and never ping: you decide.\n" +
        "🌙 Listings without a ping are silent during quiet hours (23:00–07:00 by default).";

    public Commands(DiscordSocketClient discord, Settings settings, SearchList searchList, Watcher watcher)
    {
        this.discord = discord;
        this.settings = settings;
        this.searchList = searchList;
        this.watcher = watcher;
    }

    public static ApplicationCommandProperties[] Build()
    {
        SlashCommandOptionBuilder category = new SlashCommandOptionBuilder()
            .WithName("category")
            .WithDescription("Only search this category (default: all of Marktplaats)")
            .WithType(ApplicationCommandOptionType.String);
        foreach (KeyValuePair<string, string> pair in CategoryNames)
        {
            category.AddChoice(pair.Value, pair.Key == "" ? "all" : pair.Key);
        }

        List<SlashCommandBuilder> commands = new List<SlashCommandBuilder>
        {
            new SlashCommandBuilder().WithName("setup").WithDescription("Set the listings channel, postcode and pickup distance")
                .AddOption(new SlashCommandOptionBuilder().WithName("channel").WithDescription("Channel where listings are posted")
                    .WithType(ApplicationCommandOptionType.Channel).AddChannelType(ChannelType.Text).WithRequired(true))
                .AddOption("postcode", ApplicationCommandOptionType.String, "Your postcode, like 1234AB (without it: shipping-only listings)")
                .AddOption("pickup_km", ApplicationCommandOptionType.Integer, "How far you'll travel for pickup-only listings (0 = shipping only)",
                    minValue: 0, maxValue: 300)
                .AddOption("ping", ApplicationCommandOptionType.Mentionable, "Who to ping for SUPER DEAL / URGENT (default: you)")
                .AddOption(new SlashCommandOptionBuilder().WithName("log_channel").WithDescription("Where error warnings go (e.g. #bugs-and-fixes)")
                    .WithType(ApplicationCommandOptionType.Channel).AddChannelType(ChannelType.Text))
                .AddOption("quiet_from", ApplicationCommandOptionType.Integer, "Hour quiet time starts (default 23)", minValue: 0, maxValue: 23)
                .AddOption("quiet_until", ApplicationCommandOptionType.Integer, "Hour quiet time ends (default 7)", minValue: 0, maxValue: 23),

            new SlashCommandBuilder().WithName("add").WithDescription("Add a Marktplaats search")
                .AddOption("search", ApplicationCommandOptionType.String, "What you'd type in the Marktplaats search bar", isRequired: true, maxLength: 100)
                .AddOption("max_price", ApplicationCommandOptionType.Integer, "Max price in whole euros", isRequired: true, minValue: 0)
                .AddOption(category)
                .AddOption("category_id", ApplicationCommandOptionType.Integer, "A Marktplaats subcategory number, e.g. 328 = Desktop PCs (overrides category)", minValue: 1)
                .AddOption("min_price", ApplicationCommandOptionType.Integer, "Skip anything cheaper (accessories, boxes, scams)", minValue: 0)
                .AddOption("skip_words", ApplicationCommandOptionType.String, "Comma separated, e.g. barst,waterschade", maxLength: 300)
                .AddOption("urgent", ApplicationCommandOptionType.Boolean, "Ping for every new listing of this search, even at night"),

            new SlashCommandBuilder().WithName("remove").WithDescription("Remove a search")
                .AddOption("search", ApplicationCommandOptionType.String, "The search to remove", isRequired: true, isAutocomplete: true),

            new SlashCommandBuilder().WithName("list").WithDescription("Show all searches"),

            new SlashCommandBuilder().WithName("deals").WithDescription("The best recent finds in one list")
                .AddOption("hours", ApplicationCommandOptionType.Integer, "How far back to look (default 24)", minValue: 1, maxValue: 168),

            new SlashCommandBuilder().WithName("watching").WithDescription("The listings you follow with the Watch button"),

            new SlashCommandBuilder().WithName("test").WithDescription("Post the newest listing for a search right now (no filters)")
                .AddOption("search", ApplicationCommandOptionType.String, "One of your searches, or any search words", isRequired: true, isAutocomplete: true),

            new SlashCommandBuilder().WithName("pause").WithDescription("Stop watching Marktplaats"),
            new SlashCommandBuilder().WithName("resume").WithDescription("Start watching again (skips what was posted while paused)"),
            new SlashCommandBuilder().WithName("status").WithDescription("Show if the bot is running and when it last checked"),
            new SlashCommandBuilder().WithName("help").WithDescription("Show all commands"),

            new SlashCommandBuilder().WithName("price").WithDescription("Normal used price of a product on Marktplaats, and the deal limits")
                .AddOption("product", ApplicationCommandOptionType.String, "Start typing, e.g. 4070 ti, 7800x3d, ddr5 32, ps5", isRequired: true, isAutocomplete: true)
        };

        // Looking commands (/price, /deals, /status, /list, /help) are for everyone in the server.
        // Commands that change the bot (/setup, /add, /remove, /test, /pause, /resume) only for people with "Manage Server"
        // (you can change this in Server Settings → Integrations).
        string[] forEveryone = { "price", "deals", "watching","status", "list", "help" };
        return commands
            .Select(c => (ApplicationCommandProperties)(forEveryone.Contains(c.Name)
                ? c.Build()
                : c.WithDefaultMemberPermissions(GuildPermission.ManageGuild).Build()))
            .ToArray();
    }

    private static T Option<T>(SocketSlashCommand cmd, string name)
    {
        object value = cmd.Data.Options.FirstOrDefault(o => o.Name == name)?.Value;
        if (value == null)
        {
            return default;
        }

        if (value is T typed)
        {
            return typed;
        }

        return (T)Convert.ChangeType(value, typeof(T));
    }

    private static bool Has(SocketSlashCommand cmd, string name)
    {
        return cmd.Data.Options.Any(o => o.Name == name);
    }

    public async Task Handle(SocketSlashCommand cmd)
    {
        try
        {
            // The bot belongs to one server: if someone else invites it, it ignores their commands.
            if (settings.GuildId != 0 && cmd.GuildId != settings.GuildId)
            {
                await cmd.RespondAsync("❌ This bot is set up for another server.", ephemeral: true);
                return;
            }

            switch (cmd.Data.Name)
            {
                case "setup": await Setup(cmd); break;
                case "add": await Add(cmd); break;
                case "remove":
                    string removeText = Option<string>(cmd, "search").Trim();
                    string removed = searchList.Remove(removeText);
                    watcher.Forget(removeText);
                    await cmd.RespondAsync(removed, ephemeral: true);
                    break;
                case "list": await List(cmd); break;
                case "test": await Test(cmd); break;
                case "pause":
                    settings.Paused = true;
                    settings.Save();
                    await cmd.RespondAsync("⏸️ Paused. Use `/resume` to start again.", ephemeral: true);
                    break;
                case "resume":
                    watcher.QuietNextRound();
                    settings.Paused = false;
                    settings.Save();
                    await cmd.RespondAsync("▶️ Watching again. Listings posted while paused are skipped.", ephemeral: true);
                    break;
                case "status": await cmd.RespondAsync(StatusText(), ephemeral: true); break;
                case "deals":
                    int hours = Has(cmd, "hours") ? Option<int>(cmd, "hours") : 24;
                    await cmd.RespondAsync(embed: watcher.Deals.BuildRanking(hours, $"🏆 Best finds, last {hours} h"), ephemeral: true);
                    break;
                case "help": await cmd.RespondAsync(HelpText, ephemeral: true); break;
                case "price": await Price(cmd); break;
                case "watching": await ShowWatching(cmd); break;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error in /{cmd.Data.Name}: {ex}");
            try
            {
                string error = $"❌ Something went wrong: {ex.Message}";
                if (cmd.HasResponded) { await cmd.FollowupAsync(error, ephemeral: true); }
                else { await cmd.RespondAsync(error, ephemeral: true); }
            }
            catch { }
        }
    }

    // ---------- 👀 Watch button ----------

    private async Task ShowWatching(SocketSlashCommand cmd)
    {
        (string text, MessageComponent menu) = WatchingText(watcher.Watching.For(cmd.User.Id));
        await cmd.RespondAsync(text, ephemeral: true, components: menu, allowedMentions: AllowedMentions.None, flags: MessageFlags.SuppressEmbeds);
    }

    // The list in words, and a menu to stop following one. Discord allows 2000 characters, so a very long list is cut.
    public static (string Text, MessageComponent Menu) WatchingText(List<WatchedAd> ads)
    {
        if (ads.Count == 0) { return ("You're not watching anything. Click 👀 **Watch** under a deal post.", null); }
        string text = $"👀 **You're watching {ads.Count} listing{(ads.Count == 1 ? "" : "s")}**";
        for (int i = 0; i < ads.Count; i++)
        {
            string line = $"\n• [{ads[i].Name.Replace("[", "(").Replace("]", ")")}](<{ads[i].Url}>) · {(ads[i].Known ? ads[i].NowText() : "not checked yet")}";
            if (text.Length + line.Length > 1900) { text += $"\n…and {ads.Count - i} more"; break; }
            text += line;
        }

        SelectMenuBuilder menu = new SelectMenuBuilder().WithCustomId("unwatch").WithPlaceholder("Stop watching…");
        foreach (WatchedAd ad in ads.Take(25)) { menu.AddOption(ad.Name.Length > 95 ? ad.Name.Substring(0, 95) : ad.Name, ad.Id); }
        return (text, new ComponentBuilder().WithSelectMenu(menu).Build());
    }

    // A click on 👀 Watch, "Stop watching", or the menu of /watching. The answer is only visible to who clicked.
    public async Task HandleComponent(SocketMessageComponent click)
    {
        try
        {
            if (settings.GuildId != 0 && click.GuildId != settings.GuildId) { return; }
            string id = click.Data.CustomId;
            if (id == ListingMessage.WatchButton)
            {
                await click.DeferLoadingAsync(ephemeral: true); // Discord wants an answer within 3 seconds, reading the page can take longer
                string url = Watcher.DealUrl(click.Message);
                if (url == "") { await click.FollowupAsync("❌ I can't find the listing of this post.", ephemeral: true); return; }

                Task<PageState> read = Marktplaats.CheckPage(url);
                PageState now = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(25))) == read ? await read : new PageState();
                if (now.Gone) { await click.FollowupAsync("❌ This listing is already gone (sold or removed).", ephemeral: true); return; }

                DealRecord deal = watcher.Deals.Find(url);
                string name = deal != null && deal.Product != "" ? deal.Product : click.Message.Embeds.First(e => e.Url == url).Title ?? "Listing";
                if (name.Length > 80) { name = name.Substring(0, 77) + "..."; }
                string answer = watcher.Watching.Add(url, name, click.Channel.Id, click.Message.Id, click.User.Id, now);
                WatchedAd ad = watcher.Watching.For(click.User.Id).FirstOrDefault(a => a.Url == url);
                MessageComponent stop = new ComponentBuilder().WithButton("Stop watching", "unwatch:" + WatchedAd.IdOf(url), ButtonStyle.Secondary).Build();
                string text = answer switch
                {
                    "already" => $"👀 You're already watching **{Format.Sanitize(name)}**.",
                    "full" => $"❌ The list is full ({WatchList.MaxPerUser} per person). Stop watching one first with `/watching`.",
                    _ => $"👀 Watching **{Format.Sanitize(name)}**{(ad != null && ad.Known ? $" · now {ad.NowText()}" : "")}\n" +
                         "I ping you here when the price drops, someone bids, or it's reserved or gone."
                };
                await click.FollowupAsync(text, ephemeral: true, components: answer == "full" ? null : stop, allowedMentions: AllowedMentions.None);
            }
            else if (id.StartsWith("unwatch"))
            {
                string which = id == "unwatch" ? click.Data.Values.FirstOrDefault() ?? "" : id.Substring("unwatch:".Length);
                string name = watcher.Watching.Remove(which, click.User.Id);
                await click.RespondAsync(name == "" ? "You're not watching this one (anymore)." : $"✅ Stopped watching **{Format.Sanitize(name)}**.", ephemeral: true, allowedMentions: AllowedMentions.None);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error in a button click: {ex.Message}");
            try
            {
                if (click.HasResponded) { await click.FollowupAsync("❌ Something went wrong, try again.", ephemeral: true); }
                else { await click.RespondAsync("❌ Something went wrong, try again.", ephemeral: true); }
            }
            catch { }
        }
    }

    private async Task Setup(SocketSlashCommand cmd)
    {
        string postcode = settings.Postcode;
        if (Has(cmd, "postcode"))
        {
            postcode = Settings.CleanPostcode(Option<string>(cmd, "postcode"));
            if (postcode == "")
            {
                await cmd.RespondAsync("❌ That's not a Dutch postcode. Use 4 numbers and 2 letters, like 1234AB.", ephemeral: true);
                return;
            }
        }

        ITextChannel channel = Option<IChannel>(cmd, "channel") as ITextChannel;
        if (channel == null)
        {
            await cmd.RespondAsync("❌ Pick a normal text channel.", ephemeral: true);
            return;
        }

        settings.GuildId = cmd.GuildId ?? 0;
        settings.ChannelId = channel.Id;
        settings.Postcode = postcode;
        if (Has(cmd, "pickup_km")) { settings.PickupKm = Option<int>(cmd, "pickup_km"); }

        if (Has(cmd, "ping"))
        {
            IMentionable ping = Option<IMentionable>(cmd, "ping");
            settings.PingIsRole = ping is IRole;
            settings.PingId = ping is IRole role ? role.Id : ((IUser)ping).Id;
        }
        else if (settings.PingId == 0)
        {
            settings.PingId = cmd.User.Id;
            settings.PingIsRole = false;
        }

        if (Has(cmd, "log_channel")) { settings.LogChannelId = Option<IChannel>(cmd, "log_channel").Id; }
        if (Has(cmd, "quiet_from")) { settings.QuietFrom = Option<int>(cmd, "quiet_from"); }
        if (Has(cmd, "quiet_until")) { settings.QuietUntil = Option<int>(cmd, "quiet_until"); }
        settings.Save();

        // Check the bot can actually post there.
        string warnings = "";
        SocketGuild guild = discord.GetGuild(cmd.GuildId ?? 0);
        if (guild != null)
        {
            warnings += MissingPermissions(guild, channel);
            if (settings.LogChannelId != 0 && guild.GetChannel(settings.LogChannelId) is ITextChannel logChannel)
            {
                warnings += MissingPermissions(guild, logChannel);
            }

            if (settings.PingIsRole && guild.GetRole(settings.PingId) is SocketRole pingRole && !pingRole.IsMentionable &&
                !guild.CurrentUser.GuildPermissions.MentionEveryone)
            {
                warnings += $"\n⚠️ I can't ping {pingRole.Mention}: make the role mentionable, or give me \"Mention @everyone, @here and All Roles\".";
            }
        }

        string reply = $"✅ Set up!\n" +
                       $"📢 Listings go to {channel.Mention}\n" +
                       (settings.Postcode == ""
                           ? "📍 No postcode: only listings that can be shipped\n"
                           : $"📍 Postcode {settings.Postcode}, pickup up to {settings.PickupKm} km\n") +
                       $"🚨 Pings: {settings.PingMention()}\n" +
                       $"⚠️ Warnings go to {(settings.LogChannelId != 0 ? $"<#{settings.LogChannelId}>" : channel.Mention)}\n" +
                       $"🌙 Quiet {settings.QuietFrom}:00–{settings.QuietUntil}:00\n" +
                       $"🔍 Watching {searchList.Count} searches." +
                       (searchList.Count == 0 ? " Use `/add` to add your first one." : "") +
                       warnings;

        await cmd.RespondAsync(reply, ephemeral: true, allowedMentions: AllowedMentions.None);
    }

    private static string MissingPermissions(SocketGuild guild, ITextChannel channel)
    {
        ChannelPermissions perms = guild.CurrentUser.GetPermissions(channel);
        List<string> missing = new List<string>();
        if (!perms.ViewChannel) { missing.Add("View Channel"); }
        if (!perms.SendMessages) { missing.Add("Send Messages"); }
        if (!perms.EmbedLinks) { missing.Add("Embed Links"); }

        return missing.Count == 0 ? "" : $"\n⚠️ I'm missing **{string.Join(", ", missing)}** in {channel.Mention}. Fix that in the channel's permissions.";
    }

    private async Task Add(SocketSlashCommand cmd)
    {
        string text = Option<string>(cmd, "search").Trim();
        string skipText = Option<string>(cmd, "skip_words") ?? "";
        if (text == "" || text.Contains(';') || skipText.Contains(';'))
        {
            await cmd.RespondAsync("❌ Search words and skip words can't be empty or contain `;`.", ephemeral: true);
            return;
        }

        string categoryId = Option<string>(cmd, "category") ?? "all";
        if (categoryId == "all") { categoryId = ""; }
        if (Has(cmd, "category_id")) { categoryId = Option<long>(cmd, "category_id").ToString(); }

        Search search = new Search
        {
            Text = text,
            MaxPrice = Option<int>(cmd, "max_price"),
            Category = categoryId,
            SkipWords = skipText.ToLower().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            Urgent = Option<bool>(cmd, "urgent"),
            MinPrice = Has(cmd, "min_price") ? Option<int>(cmd, "min_price") : 0
        };

        watcher.Forget(search.Text);
        await cmd.RespondAsync(searchList.Add(search) + "\n" + Describe(search), ephemeral: true);
    }

    private static string Describe(Search search)
    {
        string category = CategoryNames.GetValueOrDefault(search.Category, $"category {search.Category}");
        string line = $"• **{search.Text}** – €{search.MinPrice}–{search.MaxPrice} · {category}";
        if (search.Need != "") { line += $" · needs: {(search.Need.Length > 60 ? search.Need.Substring(0, 57) + "…" : search.Need).Replace(",", ", ").Replace("+", " + ")}"; }
        if (search.SkipWords.Length > 0) { line += $" · skip: {string.Join(", ", search.SkipWords)}"; }
        if (search.Urgent) { line += " · 🚨 urgent"; }
        return line;
    }

    private async Task List(SocketSlashCommand cmd)
    {
        List<Search> searches = searchList.Snapshot();
        if (searches.Count == 0)
        {
            await cmd.RespondAsync("📋 No searches yet. Use `/add` to add one.", ephemeral: true);
            return;
        }

        // Discord messages max out at 2000 characters, so long lists are split.
        List<string> chunks = new List<string>();
        string current = $"📋 **Your searches ({searches.Count})**\n";
        foreach (Search search in searches)
        {
            string line = Describe(search) + "\n";
            if (current.Length + line.Length > 1900)
            {
                chunks.Add(current);
                current = "";
            }

            current += line;
        }

        chunks.Add(current);

        await cmd.RespondAsync(chunks[0], ephemeral: true);
        foreach (string chunk in chunks.Skip(1))
        {
            await cmd.FollowupAsync(chunk, ephemeral: true);
        }
    }

    private async Task Test(SocketSlashCommand cmd)
    {
        if (!settings.IsReady)
        {
            await cmd.RespondAsync("❌ Run `/setup` first.", ephemeral: true);
            return;
        }

        await cmd.DeferAsync(ephemeral: true);

        string text = Option<string>(cmd, "search").Trim();
        Search search = searchList.Get(text) ?? new Search { Text = text, MaxPrice = int.MaxValue };

        List<Listing> ads = await Marktplaats.FetchListings(Marktplaats.SearchUrl(search, settings.Postcode, limit: 5));
        if (ads.Count == 0)
        {
            await cmd.FollowupAsync($"🤷 Marktplaats has no listings for **{text}** right now.", ephemeral: true);
            return;
        }

        Listing ad = ads[0];
        ad.MatchedSearch = search.Text;
        await Marktplaats.AddPageDetails(ad);
        ad.Product = search.Kind != "" ? Identifier.Identify(search.Kind, ad) ?? "" : "";
        ad.Brand = Identifier.BrandIn(ad.Title);

        bool sent = await watcher.PostListing(ad, "TEST", silent: true,
            text: $"🧪 **Test:** newest listing for **{Format.Sanitize(search.Text)}** (filters not applied)",
            deal: watcher.Rate(ad, search));

        await cmd.FollowupAsync(sent
            ? $"✅ Posted in <#{settings.ChannelId}>."
            : "❌ Couldn't post it. Check that I can send messages and embed links in that channel.", ephemeral: true);
    }

    private string StatusText()
    {
        string state;
        if (!settings.IsReady) { state = "⚙️ Not set up yet, run `/setup`"; }
        else if (settings.Paused) { state = "⏸️ Paused"; }
        else if (watcher.PausedUntil > DateTime.Now) { state = $"🐢 Marktplaats asked me to slow down, waiting until {watcher.PausedUntil:HH:mm}"; }
        else { state = "🟢 Running"; }

        string lastRound = watcher.LastRoundAt == DateTime.MinValue
            ? "not finished yet"
            : $"<t:{new DateTimeOffset(watcher.LastRoundAt).ToUnixTimeSeconds()}:R> (took {watcher.LastRoundSeconds:0} s)";

        return $"{state}\n" +
               $"🔍 {searchList.Count} searches\n" +
               $"🕒 Last full check: {lastRound}\n" +
               $"📨 Posted since start: {watcher.SentSinceStart} (📉 {watcher.PriceDropsSent} price drops)\n" +
               $"🐢 {Marktplaats.Limiter.DelayMs / 1000.0:0.#} s between Marktplaats requests\n" +
               $"📦 {Catalog.Count} products known\n" +
               $"🤖 AI check: {(watcher.Ai.IsReady ? $"on, {watcher.Ai.CallsToday}/{settings.AiDailyLimit} checks today{(watcher.Ai.Problem != "" ? $" · ⚠️ {watcher.Ai.Problem}" : "")}" : "off (put a free Gemini key in ai_key.txt to turn it on)")}\n" +
               $"🚨 Risky listings: {(settings.BlockRisky ? "blocked" : "posted with a warning, you decide")}\n" +
               $"👀 Watched listings: {watcher.Watching.Count}\n" +
               $"🔎 Self-check: {watcher.PatrolText()}\n" +
               $"⚠️ Errors in a row: {watcher.ErrorsInARow}\n" +
               $"⏱️ Running since <t:{new DateTimeOffset(watcher.StartedAt).ToUnixTimeSeconds()}:R>";
    }

    // Products whose name contains every typed word ("4070 ti" -> RTX 4070 Ti, RTX 4070 Ti Super, PC with RTX 4070 Ti...).
    private static List<Product> FindProducts(string typed)
    {
        string[] words = Identifier.Norm(typed).Split(new[] { ' ', '-', '/' }, StringSplitOptions.RemoveEmptyEntries);
        return Catalog.All()
            .Where(p => words.All(w => Identifier.Norm(p.Name).Contains(w)))
            .OrderBy(p => p.Name.StartsWith("PC with") ? 1 : 0)
            .ThenBy(p => p.Name.Length)
            .ToList();
    }

    // /price: what a product normally sells for, where that number comes from, and the deal limits.
    private async Task Price(SocketSlashCommand cmd)
    {
        string typed = Option<string>(cmd, "product") ?? "";
        Product product = Catalog.Get(typed) ?? FindProducts(typed).FirstOrDefault();
        if (product == null)
        {
            await cmd.RespondAsync($"🤷 I don't know **{Format.Sanitize(typed)}**. Start typing and pick one of the suggestions " +
                                   "(graphics cards, PCs, CPUs, RAM, boards, SSDs, monitors, consoles, controllers, parts).", ephemeral: true);
            return;
        }

        (double typical, int count) = watcher.ProductPrice(product.Name);
        var seen = watcher.MarketStats(product.Name);

        EmbedBuilder embed = new EmbedBuilder().WithTitle($"💶 {product.Name}").WithColor(new Color(0x10B981));
        if (typical <= 0)
        {
            int needed = seen.High >= 500 ? 10 : 6;
            embed.WithDescription($"**No normal price yet.** I've seen {seen.Count} priced listing{(seen.Count == 1 ? "" : "s")} in the last 30 days " +
                                  $"and need {needed} before I trust a price. Until then this product is never posted.");
        }
        else
        {
            int good = settings.PostDiscount, bargain = settings.MinDiscount;
            string research = product.Researched > 0 ? $"research of 1 Dec: €{product.Researched:0} from {product.ResearchCount} listings" : "no research price";
            string own = seen.Count > 0 ? $"my own: {seen.Count} listings ({seen.Fixed} fixed price)" : "my own: none yet";
            string shop = product.ShopPrice > 0 ? $"\n🏬 New in a shop from ~€{product.ShopPrice:0}, so used counts as at most €{product.UsedCap:0}" : "";
            embed.AddField("📊 Normal used price", $"**~€{typical:0}**\n{research} · {own}{shop}");
            embed.AddField("🎯 Deal limits (fixed price)",
                $"✅ Good deal ≤ **€{typical * (1 - good / 100.0):0}** · 🔥 Bargain ≤ **€{typical * (1 - bargain / 100.0):0}** · 💎 Steal ≤ **€{typical * 0.5:0}**");
            if (seen.Count > 0)
            {
                embed.AddField("📈 Range I've seen (30 days)", $"€{seen.Low:0} – €{seen.High:0}");
            }

            if (product.Kind == "pc")
            {
                embed.AddField("🖥️ Note", "This is for a typical PC with this card. For a listed PC I adjust it for its own CPU, RAM (DDR4 or DDR5) and storage.");
            }
            else if (product.Kind is "mb" or "monitor" or "ssd" or "other")
            {
                embed.AddField("ℹ️ Note", "Priced by type, not by exact model, so treat it as a rough guide.");
            }
        }

        embed.WithFooter("Asking prices on Marktplaats (working items, outliers left out), not final sale prices.");
        await cmd.RespondAsync(embed: embed.Build(), ephemeral: true);
    }

    // Suggests your searches while typing in /remove and /test.
    public async Task Autocomplete(SocketAutocompleteInteraction interaction)
    {
        try
        {
            if (settings.GuildId != 0 && interaction.GuildId != settings.GuildId)
            {
                await interaction.RespondAsync(Array.Empty<AutocompleteResult>());
                return;
            }

            string typed = interaction.Data.Current.Value?.ToString() ?? "";
            if (interaction.Data.CommandName == "price")
            {
                await interaction.RespondAsync(FindProducts(typed).Take(25).Select(p =>
                {
                    double typical = watcher.ProductPrice(p.Name).Typical;
                    return new AutocompleteResult(typical > 0 ? $"{p.Name} · ~€{typical:0}" : $"{p.Name} · no price yet", p.Name);
                }));
                return;
            }

            IEnumerable<AutocompleteResult> results = searchList.Snapshot()
                .Where(s => s.Text.Contains(typed, StringComparison.OrdinalIgnoreCase))
                .Take(25)
                .Select(s => new AutocompleteResult($"{s.Text} (max €{s.MaxPrice})", s.Text));
            await interaction.RespondAsync(results);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Autocomplete error: {ex.Message}");
        }
    }
}
