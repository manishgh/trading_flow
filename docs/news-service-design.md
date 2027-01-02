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

Since 30 December 2026 the service also answers read-only questions of Market Predictor about older news, with versions, checks and gaps: [market-predictor-read-interface/README.md](market-predictor-read-interface/README.md).

Only on this computer, through a Windows named pipe, a direct connection between two programs, in the same way as the
[candle service](candle-service-design.md#how-readers-use-it) (chosen by the user on 23 December 2026 in place of a local web
connection; no access keys are needed). It is built in step 2. The browser address `127.0.0.1:10090` keeps showing only the
health page. All requests are read-only except registering a dataset.

| Request | Purpose |
|---|---|
| `GET /v1/health` | Running, last article per provider, open gaps, waiting scores |
| `GET /v1/tradingflow/stream?after=N` | Stories, scores and events as they arrive |
| `GET /v1/tradingflow/events` | Market events with filters |
| `GET /v1/headlines?stocks=&funds=` | Each stock's newest clearly good or bad headline of the last six days that names the company; for a fund, one filed under it |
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

**Every day is given out.** The service gives every reader all stored news and the live stream, whatever its date (user, 30 December 2026). A backtest
or training run chooses its own days after it has the data.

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

## One shared news store, stock lists and the bad-news flag (approved 23 December 2026)

What you asked for: news leaves both programs and lives in one place, it follows the selected stocks in the same way as candles, a bought stock keeps its
news until it is sold, and a sale because of bad news is possible.

### What is true today

| Question | Answer |
|---|---|
| Is the news service built? | Step 1 is. It has run beside the site since 23 December and saves news from Alpaca, Finviz, the SEC, the Federal Reserve, the US government and the UN. Neither program reads from it yet |
| Where is news stored? | In three places: the site's database (85,743 rows, latest text only), Market Predictor's archives (7.9 GB, July 2019 to July 2026) and the new service |
| Which stocks get news? | All of them. One request returns the news of every stock, so a stock that leaves a screen loses no Alpaca news. Finviz shows only its current list; news missed there is recorded as a gap |
| Can Market Predictor flag bad news? | Yes, `SELL_NEGATIVE_NEWS`. It is calculated **once a night**, from Alpaca news up to the 16:00 New York close. It is also set by a sharp one-day price fall, a downgrade or a lost contract alone |
| Does paper trading act on it? | The automatic buyer sells a stock it bought when that flag is set. News before the close is acted on the next trading day, news after the close one trading day later still. Most earnings news comes outside trading hours, so this delay matters |
| Can TradingFlow strategies sell on bad news? | The rule exists: a FinBERT score of -0.55 or lower within 24 hours **and** a price below the entry or the previous low. Only 1 of the 10 saved strategies uses it (21-EMA pullback 3.1.0, research only). It caused 13 sales in the test of May to October 2026; I found no saved comparison without the rule, so its benefit is unknown |

### One store

- **During the day:** the SQLite file `V:\trading_flow\data\news-service\news.db`. One program writes, many can read at the same time.
- **For training and backtests:** one Parquet file for each finished day, the same format as candles. Both programs already read Parquet.
- DuckDB was considered and not chosen as the live store, because it lets only one program at a time open the file for writing and then keeps others out.
  It remains useful for questions over the Parquet files.
- **Each daily file holds what was received that day**, so a late article never changes a finished file.
- **Old news is copied in**, marked `imported`, in files of its own. Text that was overwritten before cannot be recovered. The originals stay until you
  approve deleting them, dataset by dataset.
- **All months are copied.** Programs get live news through the service and open only the files it names.
- **When news counts as known.** Live news: when it was received, scored and flagged, whichever is latest. Old news: its published or updated time,
  whichever is later, plus a fixed delay, marked `modelled`. SEC filings always use the received time; without one they are left out of tests.

### How long to keep it

**Keep all text for good.** The first 4,625 articles take 5 MB, so a year is about 1.5 GB and 450 GB are free. Deleting minor news would save nothing and
make later tests impossible. What differs is how long news **counts**:

| Kind | Counts for (trading days) | Weight halves after |
|---|---|---|
| Upgrade, downgrade, other | 5 | 1.5 |
| Contract won or lost, merger, product, buyback | 15 | 5 |
| Earnings, guidance | 21 | 10 |
| Share sale, accounting trouble, lawsuit, regulator, drug trial, management | 60 | 40 |

These are Market Predictor's present values (`catalyst_decay.py`), not new ones. They would move to one shared file with a version number that
both programs read. Market Predictor can force a sale only in the first 5 trading days, whatever the kind.
Published studies support only the general shape: prices keep drifting after earnings for up to about 60 trading days
([review](https://jkatz.caltech.edu/documents/28622/peads.pdf)), and bad news works more slowly than good news
([CFA Institute](https://rpc.cfainstitute.org/research/financial-analysts-journal/2017/news-moves-stocks)). I found no study that gives exact days for each kind.

### Stock lists

The site sends the news service the same lists as the candle service: all lists on the desk's short group list, other groups and Finviz screens once opened, and held stocks. The news service also gets the 12 sector funds of `configs/desk-sector-funds.json`. Held stocks
are never refused for size, and while the account cannot be read no stock is taken off. Market Predictor registers its own stocks. All news is still saved
for every stock. A listed stock additionally gets:

1. its FinBERT score first,
2. a check once an hour that no article was missed, and the last 60 trading days of news when it is new,
3. the bad-news check within a minute of arrival. For a held stock this goes on until it is sold.

### The bad-news flag

One flag, made in one place. Market Predictor only records it until a comparison with its own rules was reviewed. It names the stock, the kind, the headline, the source and the received time.

- **Serious:** guidance cut, earnings miss, share sale, accounting trouble, regulator decision against the company, failed drug trial, chief executive or
  finance chief leaving suddenly. Clear wording is needed.
- **Minor:** downgrade, lost contract, or only a negative FinBERT score. Shown, never a reason to sell by itself.

**I advise against selling on every bad headline.** One study found that prices keep moving in the same direction after earnings, but move back by a similar
amount after other kinds of news ([Harvard working paper](https://scholar.harvard.edu/sites/scholar.harvard.edu/files/johnnytang/files/stocknews.pdf)).
Selling every time would often sell at the low. The flag covers bought stocks only, not short positions. So:

1. **Show it first.** The desk marks held stocks with the flag and says what a sale rule would have done. No order is sent.
2. **Measure it.** For each flag: the price after one hour, one day and five days, by kind, starting at the next price at which a sale was possible.
3. **Test it.** Three versions on a period you choose: no news sale, the existing FinBERT rule, and the new rule. The new rule sells when the flag is
   serious **and** the price fell after the flag was known. The existing price condition, "below the entry or the previous low", is too weak: a losing
   stock meets it before any news arrives. The event rules, the size of the fall and the smallest number of sales are fixed before the test; with fewer
   sales the answer is "not proven".
4. **Switch it on** for paper trading only if the test shows a benefit and you approve. It would use the existing way of selling, which first deals with the
   stop order at Alpaca, so shares cannot be sold twice.

Until then the automatic buyer keeps its present nightly rule, which also sells on a downgrade, a lost contract or a sharp fall alone. Whether to change
that is a separate decision for you.

The strategy decision stays in TradingFlow. The news service only reports; it can send no order. The safety rule
that market events reach no order code stays until you approve point 4.

### Order of work

| Step | Content | Check |
|---|---|---|
| 2 | The site reads news from the service; its own collectors are switched off. Stock lists | Two trading days without a missing article (already running) |
| 3 | Market events, the bad-news flag, shown on the desk | At least 90 of 100 checked flags are right, for each kind; missed serious events are counted too |
| 4 | Refill the last 61 trading days from Alpaca for all stocks; daily Parquet files; Market Predictor reads from the service | Five nights compared with its own download, using the latest text and the same closing time; every difference explained |
| 5 | Copy the old news into the store | Row counts and text compared with the originals |
| 6 | Test of the sale rule, then your decision | The three versions, month by month |

One independent reviewer checked this proposal against the code of both programs; 8 points had to be corrected and are.

### Step 2 as built (23 December 2026)

**Installed and switched over on 29 December 2026, about 10:50 Berlin.** The site reads its news from the service; its own collection is off.

| Part | How it works |
|---|---|
| Stock lists | The site sends opened groups, opened Finviz screens and held stocks to the news and the candle service with the same code (`StockListSender`). This is on |
| New listed stock | Its Alpaca news of the last 60 trading days is read once. All listed stocks are asked for again once an hour; what the minute reading had missed is stored and counted on the health page |
| Scores | FinBERT scores the articles of the last five days, listed stocks first. If FinBERT does not answer, the word list scores at once and FinBERT replaces it later |
| Site receives | Over the Windows pipe `tradingflow-news`. An article is sent once it has a score, a correction replaces the row, and after a break the site continues at the last article |

**The switch is one file**, `C:\project\tradingflow-site\news-from-service.on`, read by both start scripts. While it exists the service holds Alpaca's one live news
connection, reads Finviz every minute and scores articles, and the site stores what it receives instead of collecting. Both programs must be restarted after
creating or deleting it. Without the file everything works as before.

**What changes for you after the switch**

- An Alpaca article appears under every stock it names; today only under the first.
- SEC filings of all companies appear on the News page. For paper discovery only filings of stocks about to report count, as today.
- Older news (more than five days, for example the 60-day history) is stored but has no score and is not shown on the site.
- If a correction takes a stock off an article, that stock keeps the old headline, because stored news is never deleted.

**Not part of this step:** the check for bad news within a minute, and naming the company in the headline. Both belong to step 3.

**Found while testing:** Alpaca often names the analyst's firm instead of the company. "Stifel Adjusts Price Target on Casey's General Stores" carries
only the stock SF (Stifel). A bad-news flag built on Alpaca's stock names alone would mark the wrong company, so step 3 must find the company in the text.
Market Predictor uses the same names and is affected too.

**Measured on 23 December**

- Midnight to 13:25 UTC: all 472 Alpaca articles of the site were in the service. Two of 355 Finviz articles looked missing, because Finviz had replaced its own
  temporary links; both articles were there.
- FinBERT scored 230 articles in 52 seconds on a test copy. The whole five-day backlog was not run to its end.
- The service used 107 MB after the installation, 109 to 116 MB while scoring.

**Two independent reviews.** The plan reviewer found 5 points that had to be fixed, the code reviewer 3; three were the same: a corrected headline could get too early a
received time, a changed stock list could show an article twice, and an earnings result could be lost after an error. The other two: SEC pages were opened without
the required contact, and discovery ignored all SEC filings. All are fixed, as are the smaller points. The code reviewer read the fixes again and found 5 more points. The important one: the
site would have shown a working connection to a service that had not taken over; now it is refused and the site says so. These last five fixes have tests where
possible but were not read again.

**Tests on the final code:** 1,206 passed and 2 were skipped (news and candles 689, discovery, pages and start-up 268 and 249). The full suite was not run. The live connection inside the service has only a test of its message format; it can be
tried for real only at the switch, because Alpaca allows one connection.

### Step 3 as built (23 December 2026)

**Installed. The desk shows downgrades, earnings misses, guidance cuts and share sales (the last three since 24 December); no order is sent.** The other five kinds
are recognised and stored, but stay hidden, because fewer than 100 examples of each could be checked.

| Part | How it works |
|---|---|
| Making a flag | The news service reads each new headline within seconds with fixed wording rules and finds the company in the text (SEC list of names and tickers). It does not trust the provider's stock alone. An SEC 8-K filing with item 4.02 counts as accounting trouble |
| Same story | Same stock, kind and New York day is one flag. Serious headlines of one kind within a week of each other are one flag too, for at most two weeks and counted from the first; a share sale, for example, is announced one day and priced the next. A corrected headline takes its flag back. All share classes of a company have the flag |
| Desk | Held stocks get a label at the foot of the row; the stock's panel names headline, source, received time and what a sale rule would do. For serious kinds the price since the news comes from the candle service |
| Honest gaps | The panel says which kinds are not checked, which past period has no news, and when the check does not work. "Nothing found" is never called safe |

**Accuracy.** Rules written on November 2026 headlines (34,122), then run once on December (30,162):

| Kind | Right of checked | Shown |
|---|---|---|
| Downgrade | 100 of 100 drawn; a reviewer read all 247 and found 1 wrong | yes |
| Share sale | 65 of 67 | no |
| Guidance cut | 17 of 20 | no |
| Earnings miss | 14 of 16 | no |
| Regulator against the company | 8 of 9 | no |
| Chief leaves suddenly | 9 of 12 | no |
| Failed trial | 4 of 5 | no |
| Accounting trouble | 14 of 14 | no |
| Contract lost (minor) | 2 of 2 | no |

After that run the wording was corrected and slightly widened, and the additions of both months were read. December is therefore no longer unseen; the next check needs
other months.

**Missed events in December.** I read the headlines that had matching words but no flag. This is a rough count of headlines by one reader: about 8 guidance cuts, 12 earnings
misses, 20 share sales, 6 departures of a chief, 5 regulator decisions and 4 failed trials were missed. For earnings misses and failed trials that is
about as many as were found. Headlines without any matching word are not in this count.

**Two independent reviews.** The plan reviewer had 11 findings (2 had to be fixed), the code reviewer 10 (1 had to be fixed). Most important: a repeated
headline got a later time, "no bad news" was shown although days of news were missing, and "Nvidia rival AMD downgraded" marked Nvidia. All are fixed except one: the end
of the counting period uses weekdays, not exchange holidays, so the text says "about". The code reviewer read the fixes again and found 3 more points
("Delta rival United downgraded" marked Delta, a headline naming GOOG was missed, and flags could vanish when the SEC changes its order); they are fixed and tested, but were not read again.

**Second check on 2023 (24 December 2026; the user chose the year).** The rules ran unchanged on all 78,352 Alpaca headlines of 2023 in Market Predictor's archive,
which holds S&P 500 stocks only:

| Kind | Flags in 2023 | Right of checked | With December | Shown |
|---|---|---|---|---|
| Downgrade | 868 | 100 of 100 drawn | 200 of 200 | yes |
| Earnings miss | 279 | 99 of 100 drawn | 113 of 116 | yes, new |
| Guidance cut | 61 | 60 of 61 | 77 of 81 | no, 19 examples short |
| Share sale | 5 | 3 of 5 | 68 of 72 | no |
| Regulator against the company | 16 | 15 of 16 | 23 of 25 | no |
| Chief leaves suddenly | 16 | 10 of 16 | 19 of 28 | no, also too often wrong |
| Failed trial | 8 | 6 of 8 | 10 of 13 | no, also too often wrong |
| Accounting trouble | 2 | 1 of 2 | 15 of 16 | no |

- **Earnings misses:** nearly all of the 100 had one wording, "EPS $1 Misses $2 Estimate". In other wording 60 of 65 were right (2023 and December). The reviewer judged
  98 of 100 in a separate draw. December's headlines used only other wording, November's mostly the usual one.
- **Missed:** in the usual wording 35 of about 313 real earnings misses had no flag. Ten were companies the SEC spells differently (Exxon Mobil, J.B. Hunt, VF, W.R. Berkley,
  Labcorp, International Flavors); these names were added. Nearly all of the others are companies that are no longer listed.
  For the other kinds a sample of the left-out headlines suggests that the rules find only about half to two thirds of the guidance cuts, and fewer than half of the regulator
  decisions, failed trials and departures.
- **Corrected afterwards** (rules "bad-news-3"): "Startup CEO" no longer marks the company named first, "stepping down", "drops after share offering" and "FTC orders" are recognised,
  and "Q2" is no longer read as the company Q2 Holdings. Every flag of 2023, November and December that changed was read. 2023 is therefore used up as well.
- **Reviews:** the accuracy reviewer found no error that blocks showing earnings misses. The code reviewer found 3 points: a remark about last quarter's miss could swallow the next one, a miss
  with a weak forecast in the same headline was dropped, and a stock split would have looked like a price fall. All are fixed and tested, but were not read again.
- **Tests:** 829 passed, 2 skipped (news 699, desk, predictions, lists and start-up 130); after the added company names the 111 tests of the flag and the news service again.

**Third check on 9 July to 31 October 2026 (24 December 2026; the user chose the period).** First the rules were widened for the wordings missed before (version "bad-news-4") and
frozen. Then they ran once on 141,772 unread Alpaca headlines of all stocks, fetched with the news module's own reader. Alpaca no longer gives news of 2020 to 2023.

| Kind | Flags | Right of checked, this period | All three checks | Shown |
|---|---|---|---|---|
| Downgrade | 1,045 | 100 of 100 drawn | 300 of 300 | yes |
| Share sale | 201 | 97 of 100 drawn | 165 of 172 | yes, new |
| Guidance cut | 69 | 62 of 69 | 139 of 150 | yes, new |
| Earnings miss | 15 | 13 of 15 | 126 of 131 | yes |
| Chief leaves suddenly | 85 | 79 of 85 | 98 of 113 | no |
| Regulator against the company | 28 | 25 of 28 | 48 of 53 | no |
| Failed trial | 23 | 19 of 23 | 29 of 36 | no |
| Accounting trouble | 21 | 20 of 21 | 35 of 37 | no |
| Contract lost (minor) | 3 | 3 of 3 | 5 of 5 | no |

- **Guidance cuts are the closest case.** Five of the seven wrong ones are late stories of law firms about a real cut. With the newest rules alone it is 62 of 69 (90%), below 100 examples;
  only together with the older checks are there 150. The reviewer calls showing them defensible, but only just.
- **Missed:** about one plainly worded guidance cut in six and 20 to 45 share sales against about 200 found (the reviewer's rough estimate, before the last additions). A company's
  private sale of shares to chosen investors is not looked for.
- **Corrected afterwards:** law-firm stories, sales by holders and managers, requests for information by the FTC, "Beta Bionics" read as Beta Technologies, "D.R. Horton", which the SEC writes
  "HORTON D R", and the European companies IAG and UCB, whose tickers belong to other stocks in the US. Every changed flag of all four periods was read. July to October is therefore used up as well.
- **Known errors left:** "Prices Underwritten Offering" without saying what is sold can be a bond.

- **Reviews:** the accuracy reviewer judged the same 62 of 69 guidance cuts and, in a separate draw, 97 of 100 share sales, and called showing both defensible. The code reviewer found that
  "reduces net loss and lifts guidance" counted as a cut, that "Western Digital falls after Seagate lowers guidance" marked Western Digital, and that weekly remarks could hide the next event. All
  findings are fixed except one: a foreign company with the name of a US stock (Castellum) can still be mixed up.
  Its second look at the fixes found that Moody's own cuts were lost, that "after disappointing guidance cut" was missed and that a rival's earnings miss was still blamed on the company named
  first. These are fixed and tested; the last corrections had no further review and changed none of the 4,386 flags of the four checked periods.
- **Tests:** the full suite ran on the installed code on 24 December: 4,967 passed, 6 skipped, 1 failed. The failure, `GoldenFixture_MatchesPublishedHashAndLocalProducerCopy`,
  is known: Market Predictor removed its sample file.

**Not built:** the minor flag from a negative FinBERT score (the service has no scores before the switch-over), and the measurement of the price after one hour, one day
and five days (point 2 above).

**Tests on the final code:** 1,066 passed, 2 skipped (news, candles and lists 845; desk, pages, predictions and start-up 221); after the last three fixes the 94 tests of the flag and the news service again. The full suite was not run. The row labels were checked on
a test page with sample flags; the signed-in desk was not opened, because that needs the user's sign-in.

### Good news and article text (approved and written 30 December 2026, not installed)

- `GoodNewsRules` reads headlines for eight kinds of good news, for stocks sold short. `ArticleTextRules` reads an article's text sentence by sentence with both sets of rules, when the article is scored.
- Findings go to the table `rule_findings`, not to `flags`: Market Predictor receives every flag, and the agreed categories are bad news only.
- `GET /v1/good-news?symbols=` gives only kinds that passed the hand check (90 right of at least 100) and names the others in `notShown`. None has passed yet. Findings from article text are not given out.
  With `&everyKind=true` it gives every kind of the last three months, also news that no longer counts, and `notShown` names the unchecked ones (2 January 2027, for the catalyst on the Desk).
- `GET /v1/articles/{number}/worst-sentence` gives the sentence FinBERT judges worst, at -0.5 or lower, or nothing. It is computed when asked. The article's own `score` does not change.

### Original provider pages (written by Codex, reviewed by Claude on 2 January 2027)

Both services answer `POST /v1/market-data` on their pipes, for both programs. The library `src/TradingFlow.MarketData` holds the code once, because the candle service needs the same request for other data.
It passes one page of a provider on unchanged, with its SHA-256 value, the time it was received and the provider's HTTP status. Nothing is stored. The caller names a dataset, never an address, and never sees a key.

- **News service:** `alpaca_news`, `alpaca_corporate_actions`, `fred`, `cboe_vix`, `sec_tickers`, `sec_submissions`, `sec_submission_history`, `sec_companyfacts`, `sec_filing_document`, `finviz_screener`, `finra_short_volume`, `finra_short_interest`, `spy_holdings`, `fed_press`.
- **Candle service:** `alpaca_bars`, `alpaca_quotes`, `alpaca_trades`, `alpaca_opra_snapshots`.
- **Refused:** an unknown dataset or parameter, a page over its size limit (16 to 64 MB), and a fifth request at the same time (503, ask again). No day or period is refused.
- **Economic data without a FRED key:** the public file is read, which has no older states of a number; a request for those is answered with 503.
- **Changed in the review:** TradingFlow may read too; prices corrected for splits only or dividends only are passed on; the public FRED file gets the asked first and last day.
  The first real requests showed two more faults: Cboe answers with a redirect, which is now followed, and .NET gets no answer from FRED's public file, so TradingFlow's own FRED reader is used (Windows' curl first).

## Checks

- Focused tests: versions are kept, received time is never moved back, restart continues without loss or
  duplicates, refill overlap, incomplete coverage is reported, each reader's exact format.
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
