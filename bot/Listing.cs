using System.Text.Json;


public class Listing
{
    public string Title { get; set; } = "";
    public string Id { get; set; } = "";
    public string CategoryId { get; set; } = "";   // the subcategory, like 328 = Desktop Pc's
    public bool HasFullDescription { get; set; }   // true once the whole description was read from the listing page
    public double OldPrice { get; set; }           // > 0 when the price just dropped: the price before
    public int ReviewCount { get; set; } = -1;     // the seller's number of reviews (-1 = unknown)
    public double ReviewScore { get; set; }        // the seller's average review score, out of 5

    public bool TrustedSeller => ReviewCount >= 10 && ReviewScore >= 4.5;

    public string SellerId { get; set; } = "";
    public DateTime RepostFirstSeen { get; set; } = DateTime.MinValue; // when the same item was first seen before (MinValue = not a repost)
    public double RepostPrice { get; set; }
    public bool RepostOtherAccount { get; set; }                       // the earlier one came from a different account

    public string Product { get; set; } = "";       // the exact product, like "RTX 4070 Ti Super" ("" = not identified)
    public string Brand { get; set; } = "";         // "MSI", "Sapphire"... from the title
    public List<string> PhotoUrls { get; set; } = new List<string>();
    public DateTime PhotoFirstSeen { get; set; } = DateTime.MinValue; // the same photo was seen before (MinValue = no)
    public bool PhotoOtherAccount { get; set; }
    public double MentionedPrice { get; set; }      // > 0 when the text asks a higher price than the listed one
    public bool Business { get; set; }              // probably a shop or refurbisher
    public string AiVerdict { get; set; } = "";     // BUY, MAYBE, SKIP ("" = not checked)
    public string AiReason { get; set; } = "";
    public string AiScamRisk { get; set; } = "";
    public string AiProblem { get; set; } = "";     // what the AI says is wrong: not the product, broken or box only ("" = nothing)
    public int DealScore { get; set; } = -1;        // 0-100
    public string Url => "https://www.marktplaats.nl" + Link;
    public string PriceText { get; set; } = "";
    public double Price { get; set; } = 0;
    public string City { get; set; } = "";
    public int DistanceKm { get; set; } = -1;
    public bool CanShip { get; set; } = false;
    public string Date { get; set; } = "";
    public string Link { get; set; } = "";
    public string Description { get; set; } = "";
    public string Photo { get; set; } = "";

    public bool IsBumped { get; set; } = false;

    public string Condition { get; set; } = "";
    
    public string Delivery { get; set; } = "";
    
    public string SellerName { get; set; } = "";
    
    public bool SellerVerified { get; set; } = false;
    
    public int PhotoCount { get; set; } = 0;
    
    public string MatchedSearch { get; set; } = "";
    
    public string PriceType { get; set; } = "";
    
    public int Views { get; set; } = -1;
    
    public int Saves { get; set; } = -1;
    
    public DateTime PostedAt { get; set; } = DateTime.MinValue;
    
    public int BidCount { get; set; } = 0;
    
    public double HighestBid { get; set; } = 0;

    public double MinBid { get; set; } = 0;         // MIN_BID listings: the lowest bid Marktplaats accepts (0 = unknown)
    
    public int SellerYears { get; set; } = -1;
    
    public string SellerType { get; set; } = "";
    public bool PageFailed { get; set; }        // the listing page couldn't be opened (internet or Marktplaats problem)
    public bool Gone { get; set; }              // the listing page says it's sold, removed or expired
    public int Tries { get; set; }              // how often it was put back to try again (see Watcher.TryLater)

    public static Listing FromJson(JsonElement json)
    {
        Listing ad = new Listing(); // grab a blank form

        ad.Id = json.GetProperty("itemId").GetString();
        ad.Title = json.GetProperty("title").GetString();

        if (json.TryGetProperty("categoryId", out JsonElement categoryElement) && categoryElement.ValueKind == JsonValueKind.Number)
        {
            ad.CategoryId = categoryElement.GetInt32().ToString();
        }

        if (json.TryGetProperty("description", out JsonElement descriptionElement))
        {
            ad.Description = descriptionElement.GetString() ?? "";
        }

        if (json.TryGetProperty("priorityProduct", out JsonElement priorityElement))
        {
            ad.IsBumped = priorityElement.GetString() != "NONE";
        }


        int priceCents = json.GetProperty("priceInfo").GetProperty("priceCents").GetInt32();
        ad.Price = priceCents / 100.0;
        string priceType = json.GetProperty("priceInfo").GetProperty("priceType").GetString();
        ad.PriceType = priceType;
        ad.PriceText = $"€{ad.Price}";
        if (priceType == "FAST_BID")
        {
            ad.PriceText = "Bieden";
        }
        else if (priceType == "MIN_BID" && ad.Price == 0)
        {
            ad.PriceText = "Bieden";
        }
        else if (priceType == "MIN_BID")
        {
            ad.PriceText = $"€{ad.Price} of bieden"; // the asking price; bidding starts lower (MinBid)
        }
        else if (priceType == "FREE")
        {
            ad.PriceText = "Gratis";
        }
        else if (priceType == "SEE_DESCRIPTION")
        {
            ad.PriceText = "Zie omschrijving";
        }


        ad.City = "Onbekend";
        JsonElement location = json.GetProperty("location");
        if (location.TryGetProperty("distanceMeters", out JsonElement distanceElement))
        {
            ad.DistanceKm = distanceElement.GetInt32() / 1000;
        }

        if (location.TryGetProperty("cityName", out JsonElement cityElement))
        {
            ad.City = cityElement.GetString();
        }
        if (json.TryGetProperty("sellerInformation", out JsonElement seller))
        {
            if (seller.TryGetProperty("sellerName", out JsonElement nameElement))
            {
                ad.SellerName = nameElement.GetString() ?? "";
            }

            if (seller.TryGetProperty("sellerId", out JsonElement sellerIdElement))
            {
                ad.SellerId = sellerIdElement.ToString();
            }

            if (seller.TryGetProperty("isVerified", out JsonElement verifiedElement))
            {
                ad.SellerVerified = verifiedElement.GetBoolean();
            }
        }


        if (json.TryGetProperty("date", out JsonElement dateElement))
        {
            ad.Date = dateElement.GetString();
        }

        ad.Link = json.GetProperty("vipUrl").GetString();
        if (json.TryGetProperty("attributes", out JsonElement attributes))
        {
            foreach (JsonElement attribute in attributes.EnumerateArray())
            {
                string key = attribute.GetProperty("key").GetString();
                string value = attribute.GetProperty("value").GetString();
                if (key == "delivery" && value.Contains("Verzenden"))
                {
                    ad.CanShip = true;
                }
                if (key == "condition")
                {
                    ad.Condition = value;
                }

                if (key == "delivery")
                {
                    ad.Delivery = value;
                }
            }
            
        }


        if (json.TryGetProperty("imageUrls", out JsonElement images) && images.GetArrayLength() > 0)
        {
            ad.Photo = "https:" + images[0].GetString();
            ad.Photo = ad.Photo.Replace("$_82", "$_85");
            ad.PhotoCount = images.GetArrayLength();
            foreach (JsonElement image in images.EnumerateArray().Take(3))
            {
                string url = image.GetString() ?? "";
                if (url != "") { ad.PhotoUrls.Add("https:" + url.Replace("$_82", "$_85")); }
            }
        }


        return ad;
    }
}