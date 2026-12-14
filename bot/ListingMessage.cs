using Discord;

// Turns a listing into a Discord card with the deal rating and a "Bekijk advertentie" button.
public static class ListingMessage
{
    static readonly Dictionary<string, (string Label, Color Color)> Grades = new Dictionary<string, (string, Color)>
    {
        { "STEAL", ("💎 STEAL", new Color(0xD946EF)) },
        { "BARGAIN", ("🔥 BARGAIN", new Color(0xEF4444)) },
        { "GOOD DEAL", ("✅ GOOD DEAL", new Color(0x22C55E)) },
        { "FAIR", ("👍 FAIR PRICE", new Color(0x3B82F6)) },
        { "UNDER MAX", ("👍 UNDER YOUR MAX", new Color(0x3B82F6)) },
        { "OFFER", ("💬 MAKE AN OFFER – motivated seller", new Color(0xA855F7)) },
        { "CHECK", ("⚠️ LOOKS CHEAP – check the warnings first", new Color(0xF59E0B)) },
        { "HIGH RISK", ("🚨 HIGH RISK – don't pay before you've checked it", new Color(0x991B1B)) },
        { "IN BUDGET", ("💻 IN YOUR BUDGET", new Color(0x3B82F6)) },
        { "BID", ("💬 BIDDING", new Color(0x14B8A6)) },
    };

    static string Cut(string text, int max)
    {
        return text.Length <= max ? text : text.Substring(0, max - 3) + "...";
    }

    // Discord refuses an empty field, so an empty value becomes "—" instead of crashing the post.
    static void AddSafe(EmbedBuilder embed, string name, string value, bool inline = false)
    {
        embed.AddField(name, string.IsNullOrWhiteSpace(value) ? "—" : Cut(value, 1024), inline);
    }

    // The seller changed the price after the post: same card, with the new price (old one crossed out).
    // Still a deal = the card stays coloured; not a deal anymore = grey. Back at the posted price = the original top line again.
    public static Embed WithNewPrice(Embed card, DealRecord record, PageState page, bool stillDeal)
    {
        bool raised = page.Price > record.Price;
        double under = record.Typical > 0 ? (1 - page.Price / record.Typical) * 100 : 0;
        string price = raised ? $"~~€{record.Price:0}~~ " : "";
        price += $"**€{page.Price:0.##}{(page.Bids ? " of bieden" : "")}**";
        if (record.Typical > 0)
        {
            price += (under >= 1 ? $" · **−{under:0}%** (€{record.Typical - page.Price:0} under)" : "") + $" · normal ~€{record.Typical:0}";
        }

        if (page.Bids && page.MinBid > 0 && page.MinBid < page.Price) { price += $" · bids from €{page.MinBid:0}"; }

        string[] lines = (card.Description ?? "").Split('\n');
        int at = Array.FindIndex(lines, l => l.StartsWith("💶"));
        if (at >= 0) { lines[at] = "💶 " + price; }

        (string label, Color color) = Grades.GetValueOrDefault(record.Grade, ("", new Color(0x3B82F6)));
        if (raised) { label = stillDeal ? "📈 PRICE WENT UP" : "📈 PRICE WENT UP – not a deal anymore"; }
        if (!stillDeal) { color = new Color(0x4B5563); }
        string author = label + (record.Product != "" ? " · " + record.Product : "");

        EmbedBuilder embed = card.ToEmbedBuilder().WithDescription(string.Join("\n", lines)).WithColor(color);
        return (author != "" ? embed.WithAuthor(Cut(author, 256)) : embed).Build();
    }

    public static Embed BuildEmbed(Listing ad, string alert, DealInfo deal = null)
    {
        (string label, Color color) = Grades.GetValueOrDefault(deal?.Grade ?? "", ("", new Color(0x3B82F6)));
        if (alert == "URGENT") { color = new Color(0xF59E0B); }
        if (alert == "TEST") { color = new Color(0x8B5CF6); }

        EmbedBuilder embed = new EmbedBuilder()
            .WithTitle(Cut(ad.Title, 256))
            .WithUrl(ad.Url)
            .WithColor(color);

        // Top line: the grade and the exact product ("🔥 BARGAIN · RTX 4070 Super"). How far under is shown once, in the price line.
        if (label != "")
        {
            string author = label;
            if (ad.OldPrice > 0)
            {
                author = "📉 PRICE DROP · " + author;
            }

            if (ad.Product != "" && deal.Grade is not ("CHECK" or "HIGH RISK"))
            {
                author += " · " + ad.Product;
            }

            embed.WithAuthor(Cut(author, 256));
        }

        // A compact card: a few short lines instead of many boxes, a small thumbnail instead of a big photo.
        List<string> lines = new List<string>();

        // 💶 price vs the normal price
        string price = ad.OldPrice > 0 ? $"~~€{ad.OldPrice:0}~~ **{ad.PriceText}**" : $"**{ad.PriceText}**";
        if (deal != null && deal.Typical > 0 && deal.Price > 0)
        {
            string source = deal.MarketCount > 0 ? $"{deal.MarketCount} listings" : "estimate";
            string under = deal.PercentBelow >= 1
                ? $" · **−{deal.PercentBelow:0}%** (€{deal.EurosBelow:0} under)"
                : "";
            price += $"{under} · normal ~€{deal.Typical:0} ({source})";
        }

        if (ad.PriceType == "MIN_BID" && ad.MinBid > 0 && ad.MinBid < ad.Price) { price += $" · bids from €{ad.MinBid:0}"; }
        if (ad.BidCount > 0) { price += $" · 💰 {ad.BidCount} bids, top €{ad.HighestBid:0}"; }
        else if (deal?.Grade == "BID" && ad.HasFullDescription) { price += " · no bids yet"; }
        lines.Add("💶 " + price);

        // 🏷️ brand and condition (the product itself is already in the top line; a "check first" card names it here)
        List<string> what = new List<string>();
        if (ad.Product != "" && (label == "" || deal?.Grade is "CHECK" or "HIGH RISK")) { what.Add("🎯 " + ad.Product); }
        if (ad.Brand != "") { what.Add(ad.Brand); }
        if (ad.Condition != "") { what.Add(ad.Condition); }
        if (what.Count > 0)
        {
            string line = string.Join(" · ", what);
            lines.Add(line.StartsWith("🎯") ? line : "🏷️ " + line);
        }

        // 📍 where, and how to get it
        string place = $"📍 {ad.City}{(ad.DistanceKm >= 0 ? $" ({ad.DistanceKm} km)" : "")}";
        if (ad.Delivery != "") { place += $" · 📦 {ad.Delivery}"; }
        lines.Add(place);

        // 👤 seller, and how long it's been online
        string seller = "👤 " + (ad.SellerName == "" ? "Unknown seller" : Format.Sanitize(ad.SellerName)) + (ad.SellerVerified ? " ✓" : "");
        if (ad.SellerYears >= 0) { seller += $" · {ad.SellerYears} yr"; }
        if (ad.ReviewCount > 0) { seller += $" · ⭐ {ad.ReviewScore:0.0} ({ad.ReviewCount})"; }
        else if (ad.ReviewCount == 0) { seller += " · no reviews"; }
        if (ad.SellerType == "CONSUMER") { seller += " · private"; }
        else if (ad.SellerType != "") { seller += " · business"; }
        if (ad.PostedAt != DateTime.MinValue)
        {
            int minutes = Math.Max(0, (int)(DateTime.Now - ad.PostedAt).TotalMinutes);
            seller += minutes < 60 ? $" · online {minutes} min" : minutes < 48 * 60 ? $" · online {minutes / 60} h" : $" · online {minutes / 1440} days";
            embed.WithTimestamp(new DateTimeOffset(ad.PostedAt));
        }

        lines.Add(seller);

        // A short bit of the seller's own text.
        if (ad.Description != "")
        {
            lines.Add("> " + Format.Sanitize(Cut(ad.Description.Replace('\n', ' ').Trim(), 160)));
        }

        embed.WithDescription(Cut(string.Join("\n", lines), 4000));

        if (deal != null && deal.Note != "")
        {
            AddSafe(embed, "🧮 How this PC is valued", deal.Note);
        }

        if (deal != null)
        {
            List<string> signals = new List<string>();
            if (ad.TrustedSeller) { signals.Add($"✅ Trusted seller: ⭐ {ad.ReviewScore:0.0} from {ad.ReviewCount} reviews"); }
            if (ad.RepostFirstSeen != DateTime.MinValue && !ad.RepostOtherAccount)
            {
                string was = ad.RepostPrice > 0 ? $" at €{ad.RepostPrice:0}" : "";
                signals.Add($"🔁 Relisted: first posted {ad.RepostFirstSeen:d MMM}{was}");
            }

            if (deal.Motivated) { signals.Add("🏃 Motivated seller"); }
            if (deal.Negotiable) { signals.Add("💬 Negotiable, try an offer"); }
            if (ad.Business) { signals.Add("🏪 Probably a shop or refurbisher"); }
            if (ad.PhotoFirstSeen != DateTime.MinValue && !ad.PhotoOtherAccount) { signals.Add($"🖼️ Same photo as an earlier listing ({ad.PhotoFirstSeen:d MMM})"); }
            if (ad.AiVerdict != "")
            {
                string verdict = ad.AiVerdict switch { "BUY" => "✅ looks good", "SKIP" => "❌ doubts", _ => "🤔 maybe" };
                signals.Add($"🤖 AI check: {verdict}{(ad.AiReason != "" ? $" – {ad.AiReason}" : "")}");
            }
            signals.AddRange(deal.Warnings.Select(w => $"⚠️ {w}"));
            if (signals.Count > 0)
            {
                AddSafe(embed, deal.Grade == "HIGH RISK" ? "🚨 Why it's risky" : deal.Warnings.Count > 0 ? "⚠️ Check first" : "🧭 Good to know", Cut(string.Join("\n", signals), 1024));
            }
        }

        if (ad.Photo != "")
        {
            embed.WithThumbnailUrl(ad.Photo);
        }

        // Footer: deal score and scam risk, then how many photos.
        string footer = "";
        if (deal != null && ad.DealScore >= 0)
        {
            string risk = deal.Warnings.Count == 0 ? "low" : deal.Grade == "HIGH RISK" ? "HIGH" : deal.Grade == "CHECK" || deal.Warnings.Count >= 2 ? "medium" : "some signs";
            footer = $"Deal score {ad.DealScore}/100 · scam risk {risk} · ";
        }

        footer += $"{ad.PhotoCount} photo{(ad.PhotoCount == 1 ? "" : "s")}";
        if (ad.IsBumped)
        {
            footer += " · Dagtopper (paid to the top, may be old)";
        }

        embed.WithFooter(Cut(footer, 2048));
        return embed.Build();
    }

    public const string WatchButton = "watch"; // the button's ID; the listing is read from the card it's under

    public static MessageComponent BuildButtons(string url)
    {
        return new ComponentBuilder()
            .WithButton("Bekijk advertentie", style: ButtonStyle.Link, url: url, emote: new Emoji("🔗"))
            .WithButton("Watch", WatchButton, ButtonStyle.Secondary, new Emoji("👀"))
            .Build();
    }
}
