# News service design

Status: approved by the user on 23 December 2026, together with the candle design. Step 1 is being built.
Companion: `docs/candle-service-design.md` (candles, a separate service).

## Summary

A small program that is always running, collects all news and filings once, keeps every version of
every story, and feeds two very different readers:

- **TradingFlow** gets scored stories and "market events" (upgrade, contract, investment and so on).
- **Market Predictor** gets the plain article records its own rules expect, with no scores or event
  labels added by us, plus a statement of whether the requested period is complete.

It makes no price predictions and places no orders. Market events are information only.

What changes for you: a Market events view on the News page, a positive/negative count per stock on
the desk, SEC filings, and no lost Alpaca news when the site is off.

Decisions needed from you are at the end.

## What exists today

Read from the code and the databases on 22 December 2026.

| Finding | Evidence |
|---|---|
| News collection runs inside the web site, so it stops when the site stops | `RuntimeHostedServiceRegistration.cs:95-96` |
| A changed article replaces the earlier text and the earlier received time | `SqliteNewsFeedRepository.UpsertOnceAsync` |
| Missed Alpaca news is refilled only for followed and earnings stocks, 200 per pass, 25 articles each, 6 hours back | `NewsFeedService.LoadAlpacaNewsAsync`, `SelectNewsTargets` |
| SEC filings were never requested until 22 December, because the contact setting `SEC_USER_AGENT` was missing. It is now set and the site reads the feed successfully | `OfficialMarketNewsProvider.ReadSecAsync` |
| The site still keeps only filings of earnings-calendar stocks, in five form types, so its first successful read stored none | `ParseSecAtom`, `RelevantForms` |
| Event rules exist but the live site does not use them | `EconomicNewsRuleClassifier` |
| Market Predictor downloads its own Alpaca news every night, about 60 trading days each time | `alpaca_news_fetcher.py` |
| About 2,000-3,300 different headlines arrive on a normal weekday; half are stored within 1.4 minutes, 90% within 23 minutes | `NewsItems`, since 8 December |

The overwriting matters most. Training needs to know what was known at a given moment. Today a
corrected story erases what we had before the correction.

## Two readers, two formats

| | TradingFlow | Market Predictor |
|---|---|---|
| Unit | One row per stock and story | One record per stock and article |
| Text | Headline, summary | Headline, summary |
| Times | Published, received | Published, first observed, available |
| Positive/negative | FinBERT score | None from us; it has its own rules |
| Event type | Our market event types | Its own 16 categories (`taxonomy.py`) |
| Link to the stock | Ticker | Ticker plus `relation_channel`; only `direct_issuer` is used by default |
| Missing data | Shows a warning | Must stop and save nothing |
| Period | Last 72 hours | About 60 trading days nightly; years for training |

So the service stores one neutral record and builds each reader's format from it. Neither format is
derived from the other. Each has its own version number, so one can change without breaking the other.

## What is stored

Location: `V:\trading_flow\data\news-service\`. One SQLite file, plus finished-day files for training.
Five tables. Articles, scores, stories and events are only ever added, never changed:

1. **Article version**: provider, provider article id, publisher, headline, summary, body when supplied,
   link, stocks named by the provider, published time, provider update time, **received time**, how it
   arrived (live, refill, imported), and a checksum of the text. A changed article adds a version.
2. **Score**: article version, model name and revision, score, scored time. A new model adds a row.
3. **Story**: which article versions tell the same story.
4. **Market event**: story, type, direction, companies with their role, sector, rule name and version,
   the words that matched, and the time it was made. A correction adds a new row that replaces the old
   one by reference.
5. **Coverage**: one row per unbroken period in which a provider's news was read completely. The row grows while reading
   continues. A hole between two rows is a gap, stored with its reason.

Every added article, score or event gets the next number in one increasing sequence. Readers use that
number to continue after a restart.

**Times are never improved after the fact.** An article refilled today for last Tuesday has today's
received time and is marked "refill".

Size: at an assumed 2 KB per article and about 4,000 articles a day, 8 MB a day or 3 GB a year.
V: has 456 GB free. The real size will be measured in the first step.

Existing news stays where it is: `NewsItems` in `tradingflow.db`, the raw provider files, and Market
Predictor's 7.9 GB of news archives. The service lists them so a caller can find them. It never moves
or rewrites them, and it states that `NewsItems` holds only the latest text.

## The four parts you asked for

### 1. One event per story

**Merging copies.** Two articles are one story when they have the same provider id, the same link, or the
same headline after removing case and punctuation (the site already does this last one). New: they also
merge when they name the same company, have the same event type, arrive within 24 hours, and share most of
their headline words. Every copy stays listed under the story, so a wrong merge is visible.

**Types**, built on the existing rules:

- Earnings beat, earnings miss, earnings reported; guidance raised, cut or confirmed
- Upgrade, downgrade, price target raised or cut, coverage started
- Contract won, partnership or product launch, **investment or stake** (new), merger or acquisition
- Share sale, buyback, dividend; regulator decision; lawsuit; management change; operating disruption
- Central bank, government or world event

Today's rules put contracts, partnerships and launches together, and all analyst actions together. They
would be split. The existing research version stays unchanged, because saved research refers to it; the
live rules get their own version.

**The investment rule needs care.** I tried a simple version on 30,110 headlines since 1 December. It found
141, including the right kind ("Nvidia takes stake in L&T's AI infrastructure unit"). It also found
"The average investor has forgotten how to invest" and companies investing in their own factories. The
rule therefore needs an investor **and** a different company or a stated stake, and rejects opinion
headlines and questions.

**Positive or negative**, in this order, with the reason shown:

1. Fixed by the type when the wording is clear: upgrade, beat, guidance raised, contract won are positive;
   downgrade, miss, guidance cut, share sale are negative.
2. Otherwise the local FinBERT score, using the site's existing limits (above 0.15, below -0.15).
3. Otherwise "unclear". It is never guessed.

About three quarters of headlines carry no recognised event. They stay in normal news and create no event.

### 2. Sector effect

- Alpaca and Finviz usually attach one stock to a story. Of 1,898 different Alpaca headlines on
  8 December, only six were stored for more than one stock. The second company must be found from its name
  in the headline.
- Company names come from the SEC's company list, with a short list of checked aliases (for example
  "Google" for Alphabet). A name that could mean two companies is left out.
- Each company gets a role: subject, investor, recipient, buyer, target or partner. NVIDIA investing in
  MRVL appears under both stocks.
- The sector comes from `FinvizSectorDirectory`, which uses each company's actual sector. It is
  today's sector and is saved with the event, so later changes do not rewrite history.
- A sector summary counts the events of its companies. It does **not** claim that good news for one company
  is good for its competitors; that is unproven.
- Federal Reserve, government and UN items appear as "whole market" unless a sector is named clearly.

### 3. Live "Market events" view

**News page**, new Market events tab, newest first. Filters: stock, sector, type, direction, time.

```text
16:42 New York  Investment   Positive   NVDA (investor), MRVL (recipient)   Technology
  NVIDIA takes $2 billion stake in Marvell                       3 sources
  Why: rule "strategic investment", matched "takes $2 billion stake in"
```

(Example only, not a real story.) Opening a row shows every headline, publisher, link, and the published
and received times in UTC, New York and Berlin.

**Desk**: one short line per stock, for example `Events 24 h: 3 positive, 1 negative`, opening the list.
Events are not added together into a buy or sell score.

If the service is not running, the site says so with the time of the last event and still shows stored news.

### 4. Fill the gaps

- **SEC filings:** read the current-filings feed for all listed companies, not only earnings stocks. Forms:
  8-K, 10-Q, 10-K, 6-K, 20-F, plus the 13D and 13G forms that report large stakes. An 8-K's item
  number gives its type (for example 1.01 "material agreement", 2.02 "results"). The SEC asks for a contact in
  every request ([SEC access rules](https://www.sec.gov/search-filings/edgar-search-assistance/accessing-edgar-data)).
  It is set on this PC as `SEC_USER_AGENT`. The feed's newest 100 entries covered only 25 minutes when tested, so the
  service asks for each needed form separately, every minute.
- **Alpaca after downtime:** ask for all news since the last complete minute, not stock by stock. Alpaca's
  page lists the stock filter as optional and allows 50 articles a page
  ([reference](https://docs.alpaca.markets/us/reference/news-3)). It does not state exactly what an unfiltered
  request returns, so step 1 tested this first: on 23 December it returned every
  article the site had stored for the same two hours, and more. The refill repeats a short overlap and ignores duplicates.
- **Finviz** offers only its current list. News missed there during downtime cannot be recovered. The
  coverage table records that gap instead of hiding it.

## How the readers use it

Only on this computer, through a Windows named pipe, a direct connection between two programs, in the same way as the
[candle service](candle-service-design.md#how-readers-use-it) (chosen by the user on 23 December 2026 in place of a local web
connection; no access keys are needed). It is built in step 2. The browser address `127.0.0.1:10090` keeps showing only the
health page. All requests are read-only except registering a dataset.

| Request | Purpose |
|---|---|
| `GET /v1/health` | Running, last article per provider, open gaps, waiting scores |
| `GET /v1/tradingflow/stream?after=N` | Stories, scores and events as they arrive |
| `GET /v1/tradingflow/events` | Market events with filters |
| `GET /v1/market-predictor/stream?after=N` | Plain article records as they arrive |
| `POST /v1/market-predictor/articles` | Records for a list of stocks and a period, with coverage |
| `GET /v1/datasets`, `GET /v1/datasets/{id}` | Which stored files exist, where, and what is missing |
| `POST /v1/datasets` | Fix a period and list of files under a permanent id |

The stream is one open pipe connection in the form already used by the site (`OperationalStreamEndpoints.cs`). A reader
that was away reconnects with the last number it handled and receives what it missed.

**Market Predictor record** (matches its `NewsArticleRecord`):

```json
{ "event_id": "alpaca:48211930", "ticker": "MRVL", "headline": "...", "summary": "...",
  "source": "benzinga", "relation_channel": "direct_issuer",
  "published_at_utc": "2026-12-22T21:41:10Z", "provider_updated_at_utc": "2026-12-22T21:41:10Z",
  "first_observed_utc": "2026-12-22T21:41:52Z", "available_at_utc": "2026-12-22T21:41:52Z",
  "article_version": 1, "arrival": "live" }
```

- Stocks we found from names, not from the provider, are marked `named_in_headline`. Its default filter
  ignores them, so its results do not change unless you decide so there.
- Every answer states `complete: true` or lists the gaps. Its nightly run stops when data is incomplete, so
  an empty list must never look like "no news".

**The available time needs a decision.** Its nightly run treats an article as available at the later of
published and updated time. The honest live time is when we received it, usually a minute later. The
service sends both. I recommend that Market Predictor keeps its present rule until the two are compared,
because its model was built with it.

**Training files.** Each finished day becomes one Parquet file (a compact table format both languages read)
with all article versions. Large history is read directly from those files, not through the service. A
dataset id lists exact files and checksums, so a training run can be repeated on the same data.

**Sealed periods.** TradingFlow keeps January 2024 to October 2025 unseen; Market Predictor keeps 29 May 2024
to 8 July 2026 unseen. The service refuses a dataset that touches the asking project's sealed period. Neither
app's existing checks are removed. Decision 3 in `docs/candle-service-design.md` (Market Predictor's use of January to
May 2024) applies to news as well, so both services follow the same rule.

## How it is built

One new C# project, `src/TradingFlow.NewsService`. No new database server, message system or paid AI.

| Moved from `TradingFlow.Web` | Change |
|---|---|
| `AlpacaNewsStreamService`, `ArticleTextFetcher`, `NewsSentimentAnalyzer` | Store the article first, score it after |
| `OfficialMarketNewsProvider` (both files) | All companies, more SEC forms |
| Collecting half of `NewsFeedService` | Unfiltered Alpaca refill, coverage rows |

| Added | Job |
|---|---|
| Article store | The five tables and the sequence number |
| Story grouping and live event rules | Part 1 |
| Company name finder | Part 2 |
| One format builder per reader | The two formats above |
| Daily file writer | Training files and dataset ids |

**In TradingFlow** a small receiver reads the stream and writes stories into the existing `NewsItems` table.
The News page, desk, charts, earnings and discovery already read that table, so they keep working,
also while the service is down. Earnings results found in headlines are still handled in TradingFlow.

**In Market Predictor** a reader of about one file replaces the download inside `alpaca_news_fetcher.py`. That
project has its own rules, so this is a separate change there.

**Running it.** A Windows scheduled task starts it at sign-in and restarts it after a crash. It waits if drive
V: is not connected, and never writes to C: instead. It asks for new work only as fast as it can store it.
Target memory is under 300 MB, to be measured; the FinBERT helper stays a separate program as now. If FinBERT is
down, articles still arrive unscored and are scored later.

**Safety.** Market events reach no strategy, order or position code, and a test enforces this. The two places
where news already affects trading rules keep their present inputs: news discovery and the strategies'
declared news rules. Keys are never written to logs.

## Order of work

Each step can be undone by starting the previous build.

1. **Collect beside the site.** Test the unfiltered Alpaca request, store articles, refill gaps, read SEC
   filings. Alpaca often allows only one live connection per address
   ([streaming page](https://docs.alpaca.markets/us/docs/streaming-market-data)), so the service polls once a minute
   while the site keeps the live connection. Check: over two trading days the service must hold every article
   the site has, or explain the difference.
2. **Switch the site over.** The service takes the live connection; the site receives from it. The site's own
   collectors are turned off.
3. **Market events and sector links**, then the News tab and the desk line.
4. **Training files and the Market Predictor format**, then the change in that project. Its nightly download
   runs beside the new reader for five nights and must return the same articles before it is turned off.

### Step 1 as built (23 December 2026)

Installed beside the site; the comparison over two trading days is still running.

- Coverage grows as one unbroken period per source. A computer clock that ran ahead is corrected by the next read. If it was
  wrong for more than 30 minutes, news from that time can be missing without a recorded gap.
- The service has its own readers for the SEC and the public feeds. The site's versions are deleted in step 2. Finviz is read
  every 2 minutes until then. No raw provider files are saved; the text is in the database.
- **SEC evening filings:** most filings accepted after 17:30 New York are released at about 06:00 on the next business day and still
  show the evening time. The service reads back over them each morning. Readers must use the received time for SEC
  filings: the published time can be up to a night, a weekend or a holiday too early. Step 4 must respect this.
- The SEC list reaches back 2 to 3 business days. Filings by companies without a ticker are left out and not counted.
- Scores, stories and events come with the steps that need them.

**Reviews.** Two independent reviewers read the code. The code reviewer had 6 findings that had to be fixed, among them the drive
dropping out, a locked file and one odd SEC entry stopping all filings. The plan reviewer had 8, among them false coverage
after a clock change, SEC evening filings, hidden gaps and stock corrections. All were fixed. A second look by the plan reviewer
found 2 more, a one-sided Finviz list and an empty list for a rare SEC form; both are fixed with tests, but no
reviewer has read those last two fixes. Known and left: Finviz lines too damaged to read are not counted.

## Checks

- Focused tests: versions are kept, received time is never moved back, restart continues without loss or
  duplicates, refill overlap, incomplete coverage is reported, each reader's exact format, sealed periods.
- Market Predictor's format is tested in both languages against the same sample file.
- **Accuracy of the event rules:** 300 headlines drawn at random, including some with no event, labelled by hand
  before the rules are tuned. A type is shown only if at least 90 of 100 labelled hits are right; others
  stay hidden until fixed. Rare types need extra examples.
- **Does it help?** After the candle service exists, a nightly job records each event's price move after one
  hour, one day and five days, compared with its sector, starting from the received time. Results are
  reported per type and month. No strategy uses events before you review this.
- Two independent reviews per step: one against this plan, one for code and design.

## Limits

- Finviz and Alpaca do not carry every story, and a price often moves before any headline arrives.
- Rules miss unusual wording. They are explainable and free, but not complete.
- One collector for two apps means one failure affects both. The restart, refill and coverage record reduce this;
  they do not remove it.

## Decisions for you

1. Approve this design, starting with step 1.
2. Market Predictor's available time: keep its present rule for now (recommended) or use the received time.
