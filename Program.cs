using System.Net;
using System.Text;
using System.Text.Json;
using System.Linq;
using AngleSharp;
using AngleSharp.Dom;

record ConfigGeneral(string OutputFile, string SeenFile, int MinSecondsBetweenRequests, int RequestTimeoutSeconds, string UserAgent);
record ConfigFilters(int MinPricePcm, int MaxPricePcm, int Beds, string[] IncludeKeywords, string[] ExcludeKeywords, bool AllowStudios);
record ConfigSource(string Name, string[] SearchUrls, string Domain, string[] CardSelectors, string[] TitleSelectors, string[] PriceSelectors, string[] LinkSelectors);
record AppConfig(ConfigGeneral General, ConfigFilters Filters, ConfigSource[] Sources);

record Listing(string Portal, string Url, string Title, int? PricePcm, bool? LooksFurnished, string Snippet);

class ThrottledHttp
{
    private readonly HttpClient _client;
    private readonly TimeSpan _minGap;
    private DateTime _last = DateTime.MinValue;
    private readonly object _gate = new();
    private readonly string _userAgent;

    public ThrottledHttp(HttpClient client, TimeSpan minGap, string userAgent)
    {
        _client = client;
        _minGap = minGap;
        _userAgent = userAgent;
    }

    public async Task<HttpResponseMessage> GetAsync(string url, string? referer = null, CancellationToken ct = default)
    {
        await EnsureGapAsync(ct);

        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(referer))
            req.Headers.Referrer = new Uri(referer);

        // Browser-y headers
        req.Headers.UserAgent.ParseAdd(_userAgent);
        req.Headers.AcceptLanguage.ParseAdd("en-GB,en;q=0.9");
        req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

        return await _client.SendAsync(req, ct);
    }

    private async Task EnsureGapAsync(CancellationToken ct)
    {
        TimeSpan wait;
        lock (_gate)
        {
            var next = _last + _minGap;
            var now = DateTime.UtcNow;
            wait = next > now ? next - now : TimeSpan.Zero;
            _last = now + wait;
        }
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, ct);
    }
}

class SeenStore
{
    private readonly string _path;
    private HashSet<string> _set = new();
    public SeenStore(string path)
    {
        _path = path;
        if (File.Exists(_path))
        {
            try
            {
                _set = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(_path)) ?? new();
            }
            catch { _set = new(); }
        }
    }

    public bool IsNew(string key)
    {
        if (_set.Contains(key)) return false;
        _set.Add(key);
        Save();
        return true;
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path)) ?? ".");
        File.WriteAllText(_path, JsonSerializer.Serialize(_set, new JsonSerializerOptions { WriteIndented = true }));
    }
}

class Parser
{
    private readonly IBrowsingContext _ctx;
    public Parser()
    {
        var config = Configuration.Default.WithCss();
        _ctx = BrowsingContext.New(config);
    }

    public async Task<IDocument> ParseAsync(string html)
        => await _ctx.OpenAsync(req => req.Content(html));
}

class Scraper
{
    private readonly AppConfig _cfg;
    private readonly ThrottledHttp _http;
    private readonly Parser _parser;
    private readonly TimeSpan _timeout;

    public Scraper(AppConfig cfg, ThrottledHttp http, Parser parser, TimeSpan timeout)
    {
        _cfg = cfg;
        _http = http;
        _parser = parser;
        _timeout = timeout;
    }

    public async IAsyncEnumerable<Listing> ScrapeAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var src in _cfg.Sources)
        {
            foreach (var url in src.SearchUrls)
            {
                var html = await FetchAsync(url, ct);
                if (html is null) continue;

                var doc = await _parser.ParseAsync(html);
                var cards = QueryAny(doc, src.CardSelectors).ToList();

                foreach (var card in cards)
                {
                    var title = FirstText(card, src.TitleSelectors) ?? card.TextContent.Trim();
                    var priceStr = FirstText(card, src.PriceSelectors);
                    var price = TryParsePcm(priceStr);

                    var link = FirstHref(card, src.LinkSelectors);
                    if (link is null) continue;

                    // make absolute if needed
                    if (link.StartsWith("/"))
                        link = $"https://www.{src.Domain}{link}";

                    // strip fragment (#...) to avoid 404s on some servers
                    try
                    {
                        var u = new Uri(link, UriKind.Absolute);
                        var ub = new UriBuilder(u) { Fragment = string.Empty };
                        link = ub.Uri.ToString();
                    }
                    catch { }

                    // Price gate
                    if (price.HasValue && (price.Value < _cfg.Filters.MinPricePcm || price.Value > _cfg.Filters.MaxPricePcm))
                        continue;

                    // keyword blob (from card)
                    var blob = (title + " " + card.TextContent).ToLowerInvariant();

                    // Exclusions
                    if (_cfg.Filters.ExcludeKeywords.Any(k => blob.Contains(k.ToLowerInvariant())))
                        continue;

                    // 1-bed check (more tolerant)
                    if (!ContainsOneBed(blob)) continue;

                    // furnished hint from card
                    bool? looksFurnished = LooksFurnished(blob, _cfg.Filters);

                    var listing = new Listing(src.Name, link, title.Trim(), price, looksFurnished, card.TextContent.Trim());

                    // If Zoopla and we don't yet know furnished, follow detail page to confirm.
                    if (src.Name.Equals("Zoopla", StringComparison.OrdinalIgnoreCase) &&
                        (listing.LooksFurnished is null || !listing.PricePcm.HasValue))
                    {
                        listing = await EnrichZooplaFromDetailAsync(listing, ct);
                    }

                    yield return listing;
                }
            }
        }
    }

    private static bool ContainsOneBed(string text)
    {
        // Handle variations: "1 bed", "1 beds", "1-bed", "1-bedroom", "1 bedroom", "one bedroom"
        text = text.Replace('\u00A0', ' ');           // nbsp
        text = text.Replace('\u2011', '-');           // non-breaking hyphen
        text = text.ToLowerInvariant();
        return text.Contains("1 bed")
            || text.Contains("1 beds")
            || text.Contains("1-bed")
            || text.Contains("1-bedroom")
            || text.Contains("1 bedroom")
            || text.Contains("one bedroom");
    }

    private static bool? LooksFurnished(string text, ConfigFilters f)
    {
        var t = text.ToLowerInvariant();
        if (t.Contains("unfurnished") || t.Contains("part-furnished") || t.Contains("part furnished")) return false;
        if (f.IncludeKeywords.Any(k => t.Contains(k.ToLowerInvariant()))) return true;
        return null; // unknown
    }

    // --- Zoopla detail-page enrichment (confirm Furnished, recover price if needed) ---
    private async Task<Listing> EnrichZooplaFromDetailAsync(Listing listing, CancellationToken ct)
    {
        try
        {
            var html = await FetchAsync(listing.Url, ct);
            if (html is null) return listing;

            var doc = await _parser.ParseAsync(html);

            // Key-features list under section#about
            var aboutSection = doc.QuerySelector("section#about");
            var featuresText = aboutSection?.TextContent ?? string.Empty;

            // Long description block (id="detailed-desc")
            var desc = doc.QuerySelector("#detailed-desc")?.TextContent ?? string.Empty;

            var blob = (featuresText + " " + desc).ToLowerInvariant();

            bool? furnished = listing.LooksFurnished;
            if (blob.Contains("unfurnished") || blob.Contains("part-furnished") || blob.Contains("part furnished"))
                furnished = false;
            else if (blob.Contains("fully furnished") || blob.Contains("furnished"))
                furnished = true;

            // Recover price if missing
            int? price = listing.PricePcm;
            if (!price.HasValue)
            {
                var p = doc.QuerySelector("[data-testid='listing-price']")?.TextContent ?? "";
                price = TryParsePcm(p);
            }

            return listing with { LooksFurnished = furnished, PricePcm = price };
        }
        catch
        {
            return listing;
        }
    }

    private async Task<string?> FetchAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);

        HttpResponseMessage resp;
        try
        {
            // Use the site root as referer (helps with Zoopla 403)
            string referer = new Uri(url).GetLeftPart(UriPartial.Authority);
            resp = await _http.GetAsync(url, referer, cts.Token);
        }
        catch (TaskCanceledException)
        {
            Console.WriteLine($"Timeout fetching: {url}");
            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error fetching: {url} :: {ex.Message}");
            return null;
        }

        if (!resp.IsSuccessStatusCode)
        {
            Console.WriteLine($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} for {url}");
            if ((int)resp.StatusCode >= 400 && (int)resp.StatusCode < 500)
            {
                Console.WriteLine("Hint: 40x often means the site blocked the request. Ensure User-Agent, Accept-Language, and Referrer are set (they are). Try running again or increasing MinSecondsBetweenRequests.");
            }
            return null;
        }

        return await resp.Content.ReadAsStringAsync();
    }

    private static IEnumerable<IElement> QueryAny(IDocument doc, string[] selectors)
    {
        foreach (var sel in selectors)
        {
            var nodes = doc.QuerySelectorAll(sel);
            if (nodes.Length > 0) return nodes;
        }
        // fallback: everything that looks like a card
        return doc.QuerySelectorAll("article,li,div");
    }

    private static string? FirstText(IElement root, string[] selectors)
    {
        foreach (var sel in selectors)
        {
            var n = root.QuerySelector(sel);
            if (n != null)
            {
                var txt = n.TextContent?.Trim();
                if (!string.IsNullOrWhiteSpace(txt))
                    return txt;
            }
        }
        return null;
    }

    private static string? FirstHref(IElement root, string[] selectors)
    {
        foreach (var sel in selectors)
        {
            var n = root.QuerySelector(sel);
            if (n != null)
            {
                var href = n.GetAttribute("href");
                if (!string.IsNullOrWhiteSpace(href))
                    return WebUtility.HtmlDecode(href);
            }
        }
        return null;
    }

    private static int? TryParsePcm(string? priceText)
    {
        if (string.IsNullOrWhiteSpace(priceText)) return null;
        var digits = new string(priceText.Where(char.IsDigit).ToArray());
        if (int.TryParse(digits, out var n))
            return n;
        return null;
    }
}

class Program
{
    // Load already-written URLs from the output file so we never re-add them.
    static HashSet<string> LoadExistingUrls(string filePath)
    {
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(filePath)) return urls;

        foreach (var line in File.ReadLines(filePath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("-")) continue; // skip separators
            var parts = line.Split('\t');
            var url = parts.Length > 0 ? parts[^1].Trim() : "";
            if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                urls.Add(url);
        }
        return urls;
    }

    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var configPath = args.FirstOrDefault(a => a.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                         ?? "appsettings.json";
        if (!File.Exists(configPath))
        {
            Console.WriteLine($"Config not found: {configPath}");
            return 2;
        }

        var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(configPath))
                  ?? throw new InvalidOperationException("Invalid configuration");

        // HttpClient with cookies and redirects (browser-like)
        var cookieJar = new CookieContainer();
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
            CookieContainer = cookieJar,
            UseCookies = true
        };

        using var client = new HttpClient(handler);
        client.Timeout = TimeSpan.FromSeconds(cfg.General.RequestTimeoutSeconds);

        var throttled = new ThrottledHttp(client,
            TimeSpan.FromSeconds(cfg.General.MinSecondsBetweenRequests),
            cfg.General.UserAgent);

        // Warm up domains (pick up consent / AB cookies)
        try { await throttled.GetAsync("https://www.zoopla.co.uk/", "https://www.zoopla.co.uk/"); } catch { }
        try { await throttled.GetAsync("https://www.onthemarket.com/", "https://www.onthemarket.com/"); } catch { }
        try { await throttled.GetAsync("https://www.rightmove.co.uk/", "https://www.rightmove.co.uk/"); } catch { }

        var parser = new Parser();
        var scraper = new Scraper(cfg, throttled, parser, TimeSpan.FromSeconds(cfg.General.RequestTimeoutSeconds));

        var seen = new SeenStore(cfg.General.SeenFile);

        var matchesPath = cfg.General.OutputFile;
        Console.WriteLine($"Output file: {matchesPath}");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(matchesPath)) ?? ".");

        // Read already-present URLs so we do not duplicate
        var existingUrls = LoadExistingUrls(matchesPath);

        // Stage new lines for this run (and avoid dupes within the run too)
        var staged = new List<string>();
        var inRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (s, e) => { e.Cancel = true; cts.Cancel(); };

        // Single pass run (console app). You can schedule with Task Scheduler.
        await foreach (var item in scraper.ScrapeAllAsync(cts.Token))
        {
            // skip if we've already written this URL before (file) or staged it this run
            if (existingUrls.Contains(item.Url) || !inRun.Add(item.Url))
                continue;

            // keep seen-store up to date (won't write if already known)
            seen.IsNew(item.Url);

            // Require furnished=true if we were able to infer "unfurnished"
            if (item.LooksFurnished == false)
                continue;

            var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z\t{item.Portal}\t£{item.PricePcm?.ToString() ?? "?"}/pcm\t{item.Title}\t{item.Url}";
            Console.WriteLine(line);
            staged.Add(line);
        }

        // Only append if we actually found new ones; add a separator first.
        if (staged.Count > 0)
        {
            using var writer = new StreamWriter(
                new FileStream(matchesPath, FileMode.Append, FileAccess.Write, FileShare.Read),
                Encoding.UTF8
            );

            await writer.WriteLineAsync("----------------");
            foreach (var l in staged)
                await writer.WriteLineAsync(l);
            await writer.FlushAsync();

            Console.WriteLine($"Appended {staged.Count} new link(s).");
        }
        else
        {
            Console.WriteLine("No new links. Nothing appended.");
        }

        Console.WriteLine("Done.");
        return 0;
    }
}
