using Discord;
using Discord.WebSocket;

// Marktplaats Notifier for Discord.
// Based on the Telegram version: https://github.com/mustafagedikli616-hub/MarktplaatsNotifier
Console.OutputEncoding = System.Text.Encoding.UTF8;

// Low priority, however it's started: games and everything else on the PC always come first.
try
{
    System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal;
}
catch { }

// Started by the "Start Marktplaats Bot" shortcut: no window and no keyboard, so never wait for Enter.
bool background = Environment.GetEnvironmentVariable("MARKTPLAATS_BACKGROUND") == "1";

void WaitForEnter()
{
    if (!background)
    {
        Console.WriteLine("Press Enter to close.");
        Console.ReadLine();
    }
}

AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
{
    Exception error = (Exception)e.ExceptionObject;
    Console.WriteLine("Something went wrong: " + error.Message);
    WaitForEnter();
};

void StopWithError(string message)
{
    Console.WriteLine(message);
    WaitForEnter();
    Environment.Exit(1);
}

// The "Stop Marktplaats Bot" shortcut creates stop.request (watched further down).
if (File.Exists("stop.request"))
{
    File.Delete("stop.request");
}

SearchList searchList = new SearchList();
string loadError = searchList.Load();
if (loadError != "")
{
    StopWithError(loadError);
}

// The exact products the bot knows, with their researched normal used prices.
string catalogError = Catalog.Load();
if (catalogError != "")
{
    StopWithError(catalogError);
}

PcValue.Load(); // typical build per gaming PC class, to adjust PC prices for CPU, RAM and storage

Settings settings = Settings.Load();

// Test mode: judge today's real listings once, print what would be posted, never touch Discord, then close.
if (Environment.GetEnvironmentVariable("MARKTPLAATS_DRYRUN") == "1")
{
    Console.WriteLine($"TEST MODE: {searchList.Count} searches, {Catalog.Count} products. Nothing is posted.");
    Watcher test = new Watcher(new DiscordSocketClient(), settings, searchList) { DryRun = true };
    await test.TestRound();
    return;
}

// Website mode: one round, the finds go to a file for the website, then close (see WebSite.cs). Never touches Discord.
string webFile = Environment.GetEnvironmentVariable("MARKTPLAATS_WEB") ?? "";
if (webFile != "")
{
    settings.BlockRisky = true; // a public page never shows listings with strong warning signs
    settings.AiEnabled = false;
    Watcher web = new Watcher(new DiscordSocketClient(), settings, searchList) { Web = true };
    await web.WebRound(webFile);
    return;
}

// The same website on this PC, checked every minute for as long as the window is open.
string webLive = Environment.GetEnvironmentVariable("MARKTPLAATS_WEB_LIVE") ?? "";
if (webLive != "")
{
    settings.BlockRisky = true;
    settings.AiEnabled = false;
    int.TryParse(Environment.GetEnvironmentVariable("MARKTPLAATS_WEB_PORT"), out int webPort);
    Watcher live = new Watcher(new DiscordSocketClient(), settings, searchList) { Web = true };
    await live.WebLive(webLive, webPort > 0 ? webPort : 8080);
    return;
}

// Shadow mode (MARKTPLAATS_SHADOW=minutes): run like the live bot for that long, print WOULD POST, never touch Discord.
// Used to test a change in a copy of the bot folder next to the live bot.
string shadowMinutes = Environment.GetEnvironmentVariable("MARKTPLAATS_SHADOW") ?? "";
if (int.TryParse(shadowMinutes, out int shadowFor) && shadowFor > 0)
{
    Watcher shadow = new Watcher(new DiscordSocketClient(), settings, searchList) { Shadow = true };
    Console.WriteLine($"SHADOW MODE for {shadowFor} min: feeds {(shadow.UseFeeds ? "on" : "off")}, {searchList.Count} searches. Nothing is posted.");
    await Task.WhenAny(shadow.RunForever(), Task.Delay(TimeSpan.FromMinutes(shadowFor)));
    Console.WriteLine($"SHADOW DONE: {shadow.SentSinceStart} listings would have been posted.");
    return;
}

// Research mode: measure the normal used price of the products in a list file, print it, then close.
string researchFile = Environment.GetEnvironmentVariable("MARKTPLAATS_RESEARCH") ?? "";
if (researchFile != "")
{
    Watcher research = new Watcher(new DiscordSocketClient(), settings, searchList) { DryRun = true };
    await research.ResearchRound(researchFile);
    return;
}

// Only one live bot at a time: two would post everything twice.
using Mutex onlyOne = new Mutex(false, "MarktplaatsBot-live", out bool first);
if (!first)
{
    StopWithError("The bot is already running.");
}

// The bot token: from the DISCORD_TOKEN environment variable, or token.txt (asked once on the first start).
string token = (Environment.GetEnvironmentVariable("DISCORD_TOKEN") ?? "").Trim();
if (token == "" && File.Exists("token.txt"))
{
    token = File.ReadAllText("token.txt").Trim();
}

if (token == "" && background)
{
    StopWithError("No bot token: token.txt is missing. Start MarktplaatsBot.exe by double-clicking it once and paste the token.");
}

if (token == "")
{
    Console.WriteLine("First start! Get a bot token from https://discord.com/developers/applications (see README.md).");
    while (token == "")
    {
        Console.Write("Paste your Discord bot token: ");
        string input = Console.ReadLine();
        if (input == null)
        {
            // No keyboard (running as a service): don't wait forever.
            StopWithError("No bot token. Set DISCORD_TOKEN (on the server: in the .env file) or create token.txt.");
        }

        token = input.Trim();
    }

    File.WriteAllText("token.txt", token);
}

// Only the Guilds intent: slash commands don't need to read messages, so no privileged intents.
DiscordSocketClient discord = new DiscordSocketClient(new DiscordSocketConfig
{
    GatewayIntents = GatewayIntents.Guilds,
    LogLevel = LogSeverity.Warning
});
discord.Log += message =>
{
    Console.WriteLine(message.ToString());
    return Task.CompletedTask;
};

Watcher watcher = new Watcher(discord, settings, searchList);

// The icon by the clock. It goes away when the bot closes, so nothing is left running.
Tray tray = Tray.Start(watcher, settings);
AppDomain.CurrentDomain.ProcessExit += (sender, e) => tray.Close();

// Clean stop: when stop.request appears, show "Sniper is off" in Discord, save the memory and close.
_ = Task.Run(async () =>
{
    while (true)
    {
        await Task.Delay(2000);
        if (!File.Exists("stop.request"))
        {
            continue;
        }

        File.Delete("stop.request");
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} Stop requested: saving and closing.");
        await Task.WhenAny(watcher.ShowStopped(), Task.Delay(8000));
        tray.Close();
        Environment.Exit(0); // runs the ProcessExit handlers, which save the price history
    }
});
Commands commands = new Commands(discord, settings, searchList, watcher);
ApplicationCommandProperties[] commandList = Commands.Build();

// Guild commands show up instantly (global ones can take up to an hour).
async Task RegisterCommands(SocketGuild guild)
{
    try
    {
        await guild.BulkOverwriteApplicationCommandAsync(commandList);
        Console.WriteLine($"Slash commands ready in \"{guild.Name}\".");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Couldn't add slash commands to \"{guild.Name}\": {ex.Message}");
    }
}

bool started = false;
discord.Ready += () =>
{
    _ = Task.Run(async () =>
    {
        foreach (SocketGuild guild in discord.Guilds)
        {
            await RegisterCommands(guild);
        }

        if (started)
        {
            return; // Ready fires again after every reconnect
        }

        started = true;
        Console.WriteLine($"Logged in as {discord.CurrentUser.Username}, in {discord.Guilds.Count} server(s).");
        Console.WriteLine("Invite link: https://discord.com/oauth2/authorize?client_id=" + discord.CurrentUser.Id +
                          "&scope=bot+applications.commands&permissions=216064");

        if (!settings.IsReady)
        {
            Console.WriteLine("Not set up yet: type /setup in your Discord server.");
        }
        else
        {
            // No "bot started" notice any more: the status message in #marktplaats shows it (it said 🔴 off, now 🟡 starting).
            await watcher.ShowStarting(searchList.Count);

            if (settings.TestOnStart)
            {
                await watcher.PostStartTest();
            }
        }

        await watcher.CleanChannelIfDue(); // a one-time clean (CleanOnce) runs right at start
        await watcher.RunForever();
    });
    return Task.CompletedTask;
};

discord.JoinedGuild += guild =>
{
    _ = Task.Run(() => RegisterCommands(guild));
    return Task.CompletedTask;
};

discord.SlashCommandExecuted += command =>
{
    _ = Task.Run(() => commands.Handle(command));
    return Task.CompletedTask;
};

// 👀 Watch, Stop watching, and the menu in /watching.
Func<SocketMessageComponent, Task> clicked = click =>
{
    _ = Task.Run(() => commands.HandleComponent(click));
    return Task.CompletedTask;
};
discord.ButtonExecuted += clicked;
discord.SelectMenuExecuted += clicked;

discord.AutocompleteExecuted += interaction =>
{
    _ = Task.Run(() => commands.Autocomplete(interaction));
    return Task.CompletedTask;
};

try
{
    await discord.LoginAsync(TokenType.Bot, token);
    await discord.Rest.GetApplicationInfoAsync(); // LoginAsync alone doesn't check the token, this does
}
catch (Discord.Net.HttpException ex) when (ex.HttpCode != System.Net.HttpStatusCode.Unauthorized)
{
    StopWithError($"Couldn't reach Discord ({ex.Message}). Check your internet and start the bot again.");
}
// Only when Discord really says the token is wrong is it thrown away. No internet or a timeout never deletes token.txt
// (it used to: then the bot stayed off until the token was pasted again). The auto-restart tries again within 10 minutes.
catch (Exception ex) when (ex is not Discord.Net.HttpException && ex is not ArgumentException)
{
    StopWithError($"Couldn't reach Discord ({ex.Message}). Check your internet and start the bot again.");
}
catch (Exception ex)
{
    if (File.Exists("token.txt"))
    {
        File.Delete("token.txt");
    }

    StopWithError($"Discord didn't accept the token ({ex.Message}).\ntoken.txt was deleted: start the bot again and paste a fresh token.");
}

await discord.StartAsync();
await Task.Delay(Timeout.Infinite);
GC.KeepAlive(onlyOne);
