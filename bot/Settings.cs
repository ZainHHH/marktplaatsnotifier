using System.Text.Json;

// Everything set with /setup. Saved to settings.json next to the bot.
public class Settings
{
    const string FileName = "settings.json";

    public ulong GuildId { get; set; }          // the server from the first /setup; other servers are ignored
    public ulong ChannelId { get; set; }        // where listings are posted
    public ulong LogChannelId { get; set; }     // where warnings go (0 = same as ChannelId)
    public ulong PingId { get; set; }           // user or role pinged for SUPER DEAL / URGENT
    public bool PingIsRole { get; set; }
    public string Postcode { get; set; } = "";
    public int PickupKm { get; set; }
    public int QuietFrom { get; set; } = 23;
    public int QuietUntil { get; set; } = 7;
    public bool Paused { get; set; }
    public bool TestOnStart { get; set; }       // post the snipe list on the next start
    public int MinDiscount { get; set; } = 35;  // 🔥 Bargain (pings): at least this % under the normal price
    public int PostDiscount { get; set; } = 20; // ✅ Good deal (posted, no ping): at least this % under the normal price
    public bool PostBids { get; set; } = true;    // also post listings open to bids when the asking price is a deal (never pings)
    public int BidDiscount { get; set; } = 35;    // listings open to bids: the asking price must be this % under normal (bidding pushes it up)
    public int MinEurosUnder { get; set; } = 40; // every find must also save at least this many euros (no €10-off SSDs)
    // Risky finds (scam signs, or the AI thinks it's broken or the wrong product): false = post them as 🚨 High risk without a ping,
    // so the user decides (their choice, 13 Dec 2026); true = skip them like before.
    public bool BlockRisky { get; set; } = false;
    public bool AiEnabled { get; set; } = true; // the AI check runs only when ai_key.txt (a free Gemini key) exists too
    public string AiModel { get; set; } = "gemini-4-hydrogen";
    public int AiDailyLimit { get; set; } = 40; // max AI checks a day
    public bool AutoClean { get; set; }         // keep #marktplaats clean: delete the bot's outdated messages (off until switched on)
    public int CleanAfterDays { get; set; } = 14; // deal posts older than this are deleted when cleaning
    public bool CleanOnce { get; set; }         // clean #marktplaats once after the next round, then switch this off again
    public bool CleanDeals { get; set; }        // also delete deal posts (sold, removed or old) when cleaning. Off: deal posts are always kept
    public ulong IntroMessageId { get; set; }   // the "how this channel works" message (replaced, never piled up)
    public ulong SummaryMessageId { get; set; } // the latest evening summary (replaced every evening)
    public ulong StatusMessageId { get; set; }  // the live "Sniper is running" message in the listings channel

    // No postcode is fine: then only listings that can be shipped are posted (distance is unknown).
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsReady => ChannelId != 0;

    public string PingMention()
    {
        if (PingId == 0)
        {
            return "";
        }

        return PingIsRole ? $"<@&{PingId}>" : $"<@{PingId}>";
    }

    public static Settings Load()
    {
        if (!File.Exists(FileName))
        {
            return new Settings();
        }

        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FileName)) ?? new Settings();
        }
        catch (JsonException) when (File.Exists(FileName + ".bak"))
        {
            Console.WriteLine("settings.json is damaged: using the backup (settings.json.bak).");
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FileName + ".bak")) ?? new Settings();
        }
    }

    public void Save()
    {
        string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        SafeFile.WriteText(FileName, json);
        try { SafeFile.WriteText(FileName + ".bak", json); } catch { }
    }

    // Same check as the original: 4 numbers and 2 letters, like 1234AB.
    public static string CleanPostcode(string input)
    {
        string postcode = input.Trim().ToUpper().Replace(" ", "");
        bool valid = postcode.Length == 6 && int.TryParse(postcode.Substring(0, 4), out _)
                     && char.IsLetter(postcode[4]) && char.IsLetter(postcode[5]);
        return valid ? postcode : "";
    }
}
