# BristolRentalScraper (Console, .NET 8)

**What it does**
- Fetches search-result pages from Rightmove, Zoopla, and OnTheMarket **without Chrome or Selenium**.
- Enforces a **minimum 30s gap** between HTTP requests (configurable).
- Parses result cards with AngleSharp, filters by **1 bed**, **£900–£1,200**, and tries to include **furnished** while excluding **house share / student / retirement / lodger / room only / studio** (toggle studios in config).
- Appends new (not previously seen) matches to `matches.txt`. Deduped via `seen.json`.

> ⚠️ Always review and respect each portal’s Terms of Use. This sample is for personal use at gentle request rates.

## Prerequisites
- Windows 10/11
- [.NET 8 SDK](https://dotnet.microsoft.com/download)
- Internet connection for NuGet restore (AngleSharp)

## Getting started
1. Unzip the folder.
2. Open a terminal in the project directory and run:
   ```bash
   dotnet restore
   dotnet build -c Release
   dotnet run -c Release
   ```
3. The app writes matches to `matches.txt`. It also records seen URLs in `seen.json` to avoid re-logging.

### Adjust filters
- Open `appsettings.json` and tweak:
  - `MinPricePcm` / `MaxPricePcm`
  - `Beds`
  - `IncludeKeywords` / `ExcludeKeywords`
  - `AllowStudios`
  - `MinSecondsBetweenRequests` (default 30 seconds)

### Add your own search URLs
Replace the sample search URLs under each source with the ones you actually use in your browser (Bristol, 1-bed, furnished, price 900–1200). The scraper parses the **result pages** and extracts cards/links using the selectors provided. If a portal changes its layout, update selectors for that source in `appsettings.json`.

## How throttling works
All HTTP GETs pass through a throttle that **guarantees at least N seconds between requests** globally (default 30s). Even across different portals, the gap is enforced.

## Running on a schedule
This is a one-shot console app. Use **Windows Task Scheduler** to run it every hour:
- Action: `dotnet`
- Arguments: `run -c Release`
- Start in: project folder

## Convert to Windows Service (optional)
If you want it to run continuously:
- Create a Worker Service or wrap this logic into a hosted service with a loop.
- Or use NSSM to run `dotnet BristolRentalScraper.dll` as a service.

## Notes
- Furnish status across portals is inconsistent. The app tries to infer via keywords. You can relax/strengthen rules via `IncludeKeywords`/`ExcludeKeywords`.
- No browser automation. Pure HTTP + HTML parsing via AngleSharp.
