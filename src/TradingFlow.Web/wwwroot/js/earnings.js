/* The earnings monitor.

   Everything rendered here comes from EarningsCalendarResponse. The three
   attention lanes are derivations over fields the API already returns plus the
   operator's open positions; nothing on this screen invents a value.

   The monitor runs server-side whether or not the page is open, so Refresh is a
   read and never a trigger. */
(() => {
    const refreshButton = document.getElementById("earnings-refresh");
    const status = document.getElementById("earnings-status");
    const updated = document.getElementById("earnings-updated");
    const nextDay = document.getElementById("earnings-next-day");
    const countLabel = document.getElementById("earnings-count");
    const feed = document.getElementById("earnings-feed");
    const newsFeed = document.getElementById("earnings-news-feed");
    const newsCount = document.getElementById("earnings-news-count");
    const newsCaption = document.getElementById("earnings-news-caption");
    const newsScopeClear = document.getElementById("earnings-news-scope-clear");
    const emptyTemplate = document.getElementById("earnings-empty-template");
    const lanesRoot = document.getElementById("earnings-lanes");
    const sessionFilters = document.getElementById("earnings-session-filters");
    const capFilters = document.getElementById("earnings-cap-filters");
    const assessmentFilters = document.getElementById("earnings-assessment-filters");
    const dateScope = document.getElementById("earnings-date-scope");
    const onlyHeldToggle = document.getElementById("earnings-only-held");
    const hasNewsToggle = document.getElementById("earnings-has-news");
    const minSurpriseInput = document.getElementById("earnings-min-surprise");
    const sortInput = document.getElementById("earnings-sort");

    const held = new Set((lanesRoot?.dataset.heldTickers || "")
        .split(",").map(value => value.trim().toUpperCase()).filter(Boolean));

    const serverFilters = { session: "all", marketCap: "all", dateScope: "today" };
    // These refinements are sent to the API; only attention lanes filter the returned cards locally.
    const clientFilters = { assessment: "all", onlyHeld: false, hasNews: false, minSurprise: null, sort: "breakout" };
    let activeLane = null;
    let newsScopeTicker = null;
    let latestPayload = null;
    let loadSequence = 0, inFlight = null;
    const initial = new URLSearchParams(location.search);
    for (const key of ['session','marketCap']) if (initial.has(key)) serverFilters[key] = initial.get(key);
    if (['yesterdayPostMarket', 'today', 'nextBusinessDay', 'week'].includes(initial.get('scope'))) serverFilters.dateScope = initial.get('scope');
    for (const key of ['assessment','sort']) if (initial.has(key)) clientFilters[key] = initial.get(key);
    for (const key of ['onlyHeld','hasNews']) clientFilters[key] = initial.get(key) === 'true';
    if (initial.has('minSurprise')) clientFilters.minSurprise = Number(initial.get('minSurprise'));
    if (minSurpriseInput) minSurpriseInput.value = initial.get('minSurprise') || '';
    if (sortInput) sortInput.value = clientFilters.sort;
    const searchInput = document.getElementById('earnings-search');
    const sectorInput = document.getElementById('earnings-sector');
    // Sector choices arrive with each response; keep the requested one until its option exists.
    let requestedSector = initial.get('sector') || '';
    searchInput.value = initial.get('search') || '';
    onlyHeldToggle?.setAttribute('aria-pressed', String(clientFilters.onlyHeld));
    hasNewsToggle?.setAttribute('aria-pressed', String(clientFilters.hasNews));
    markStrip(assessmentFilters, 'data-assessment-value', clientFilters.assessment);
    markStrip(dateScope, 'data-scope-value', serverFilters.dateScope);

    // Build requests only from visible refinements; legacy URLs cannot reapply removed controls.
    function queryState() {
        const query = new URLSearchParams({ session: serverFilters.session, marketCap: serverFilters.marketCap, scope: serverFilters.dateScope });
        for (const [key,value] of Object.entries(clientFilters)) if (value !== null) query.set(key, String(value));
        if (searchInput.value) query.set('search', searchInput.value);
        const sector = requestedSector || sectorInput.value;
        if (sector) query.set('sector', sector);
        const visibleQuery = new URLSearchParams(query);
        for (const [key,value] of Object.entries({session:'all',marketCap:'all',scope:'today',assessment:'all',onlyHeld:'false',hasNews:'false',sort:'breakout'}))
            if (visibleQuery.get(key) === value) visibleQuery.delete(key);
        const url = new URL(location.href); url.search = visibleQuery.toString(); history.replaceState(null, '', url);
        if (serverFilters.dateScope === 'week') {
            const range = currentExchangeWeek();
            query.delete('scope');
            query.set('from', range.from);
            query.set('to', range.to);
        } else if (serverFilters.dateScope === 'yesterdayPostMarket') {
            const previousDay = previousExchangeWeekday();
            query.delete('scope');
            query.set('from', previousDay);
            query.set('to', previousDay);
            if (serverFilters.session === 'all') query.set('session', 'afterMarketClose');
        }
        return query;
    }

    // Previous New York weekday (Monday -> Friday; Tue–Fri -> prior day) for post-market drift review.
    function previousExchangeWeekday() {
        const day = new Date(`${exchangeDate(Date.now())}T12:00:00Z`);
        do { day.setUTCDate(day.getUTCDate() - 1); } while (day.getUTCDay() === 0 || day.getUTCDay() === 6);
        return day.toISOString().slice(0, 10);
    }

    // Derive Monday through Sunday from New York's current date, regardless of the device timezone.
    function currentExchangeWeek() {
        const start = new Date(`${exchangeDate(Date.now())}T12:00:00Z`);
        start.setUTCDate(start.getUTCDate() - (start.getUTCDay() + 6) % 7);
        const from = start.toISOString().slice(0, 10);
        start.setUTCDate(start.getUTCDate() + 6);
        return { from, to: start.toISOString().slice(0, 10) };
    }

    function exchangeDate(value) {
        const parts = new Intl.DateTimeFormat('en-US', { timeZone:'America/New_York', year:'numeric', month:'2-digit', day:'2-digit' }).formatToParts(new Date(value));
        const part = name => parts.find(x => x.type === name).value;
        return `${part('year')}-${part('month')}-${part('day')}`;
    }
    /* --- in-place updates --------------------------------------------------
       Every refresh, filter change and ten-second poll patches the existing
       list: unchanged cards stay in the page, so open disclosures, focus,
       selection and scroll position survive, and the list never goes dim. */

    function syncChildren(parent, nodes) {
        nodes.forEach((node, index) => { if (parent.childNodes[index] !== node) parent.insertBefore(node, parent.childNodes[index] ?? null); });
        while (parent.childNodes.length > nodes.length) parent.lastChild.remove();
    }

    const emptyNotes = new Map();
    // Builds a concise 1-line empty state stating what will appear and the next scheduled reporting day when available.
    function emptyNote(container) {
        if (!emptyNotes.has(container)) emptyNotes.set(container, emptyTemplate.content.firstElementChild.cloneNode(true));
        const note = emptyNotes.get(container);
        const observation = latestPayload?.status;
        if (container === newsFeed) {
            note.textContent = 'No stored news matches this view. See source refresh evidence for coverage.';
            return note;
        }
        const nextLabel = latestPayload?.nextBusinessDateLabel;
        const nextSuffix = nextLabel ? ` Next scheduled reporting day: ${nextLabel}.` : '';
        note.textContent = observation?.windowCovered
            ? `No earnings reports match this view — scheduled reports, EPS/revenue results, and breakout checks appear here.${nextSuffix}`
            : `No stored earnings reports match this view (calendar coverage unconfirmed) — scheduled reports and results appear here.${nextSuffix}`;
        return note;
    }

    const daySections = new Map();
    function daySection(key, title, summary) {
        let day = daySections.get(key);
        if (!day) {
            const section = text('section', undefined, 'earnings-day');
            const header = text('header', undefined, 'earnings-day-head');
            day = { section, header, heading: text('h2'), note: text('span', undefined, 'earnings-day-summary') };
            header.append(day.heading, day.note); section.append(header);
            daySections.set(key, day);
        }
        if (day.heading.textContent !== title) day.heading.textContent = title;
        if (day.note.textContent !== summary) day.note.textContent = summary;
        day.note.hidden = !summary;
        return day;
    }

    /* --- formatting ------------------------------------------------------- */

    function text(tag, value, className) {
        const element = document.createElement(tag);
        element.textContent = value;
        if (className) element.className = className;
        return element;
    }

    function number(value, digits = 2) {
        if (value === null || value === undefined) return "—";
        return Number(value).toLocaleString(undefined, { minimumFractionDigits: digits, maximumFractionDigits: digits });
    }

    function price(value) {
        return value === null || value === undefined ? "—" : `$${number(value)}`;
    }

    // Direction is glyph, sign and colour together. U+2212 keeps figures aligned
    // in tabular numerals.
    function signedPercent(value) {
        if (value === null || value === undefined) return "—";
        const amount = Number(value);
        const sign = amount > 0 ? "+" : amount < 0 ? "−" : "";
        return `${sign}${number(Math.abs(amount))}%`;
    }

    function signedClass(value) {
        if (value === null || value === undefined) return "value-signed flat";
        const amount = Number(value);
        return amount > 0 ? "value-signed up" : amount < 0 ? "value-signed down" : "value-signed flat";
    }

    function marketCap(value) {
        if (value === null || value === undefined) return "cap unknown";
        const millions = Number(value);
        if (millions >= 1_000_000) return `$${number(millions / 1_000_000)}T cap`;
        return millions >= 1000 ? `$${number(millions / 1000, 1)}B cap` : `$${number(millions, 0)}M cap`;
    }

    function localDateTime(value, includeSeconds = false) {
        if (!value) return "—";
        return new Date(value).toLocaleString(undefined, {
            weekday: "short", month: "short", day: "numeric",
            hour: "2-digit", minute: "2-digit",
            ...(includeSeconds ? { second: "2-digit" } : {})
        });
    }

    // A New York wall-clock time such as "Wed 4 Nov, 16:00", or "16:00" without the date.
    function newYorkTime(value, withDay = true) {
        if (!value) return "—";
        return new Date(value).toLocaleString("en-GB", {
            timeZone: "America/New_York", hour: "2-digit", minute: "2-digit", hourCycle: "h23",
            ...(withDay ? { weekday: "short", day: "numeric", month: "short" } : {})
        });
    }

    // One instant on the three clocks the audit screens use: New York with its date, UTC, and this device's time.
    function threeClocks(value) {
        if (!value) return "—";
        const date = new Date(value);
        const clock = timeZone => date.toLocaleString("en-GB", { timeZone, hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
        const deviceZone = Intl.DateTimeFormat().resolvedOptions().timeZone || "";
        const deviceName = deviceZone.split("/").pop().replace(/_/g, " ") || "your time";
        return `${newYorkTime(value)} New York · ${clock("UTC")} UTC · ${clock(undefined)} ${deviceName}`;
    }

    // "just now", "4 min ago" or "2 h ago" for a past instant; recomputed by the one-second tick.
    function ago(value) {
        const minutes = Math.max(0, Math.round((Date.now() - new Date(value).getTime()) / 60000));
        return minutes < 1 ? "just now" : minutes < 90 ? `${minutes} min ago` : `${Math.round(minutes / 60)} h ago`;
    }

    // The instant a given number of minutes after another, as ISO text. Bars are stamped at their start.
    function plusMinutes(value, minutes) {
        return new Date(new Date(value).getTime() + minutes * 60000).toISOString();
    }

    // Percent change from a reference price to a later one, or null when either is missing.
    function percentFrom(reference, later) {
        if (reference === null || reference === undefined || later === null || later === undefined || Number(reference) === 0) return null;
        return (Number(later) - Number(reference)) / Number(reference) * 100;
    }

    /* --- lanes ------------------------------------------------------------
       Recomputed on every render and on the one-second tick, because two of the
       three depend on wall clock. The tick never re-fetches. */

    function minutesUntil(value) {
        if (!value) return null;
        return (new Date(value).getTime() - Date.now()) / 60000;
    }

    function isBreakoutLane(item) {
        return String(item.epsOutcome || "").toLowerCase() === "beat" &&
            String(item.breakoutAssessment || "").toLowerCase().includes("confirm") &&
            !String(item.breakoutAssessment || "").toLowerCase().includes("not");
    }

    function isImminentLane(item) {
        if (item.epsActual !== null && item.epsActual !== undefined) return false;
        const minutes = minutesUntil(item.scheduledAtUtc);
        return minutes !== null && minutes > 0 && minutes <= 30;
    }

    function isHeldLane(item) {
        return held.has(String(item.ticker || "").toUpperCase());
    }

    const laneTests = { breakout: isBreakoutLane, imminent: isImminentLane, held: isHeldLane };

    function renderLanes(items) {
        for (const button of lanesRoot.querySelectorAll("[data-lane]")) {
            const lane = button.dataset.lane;
            const matches = items.filter(laneTests[lane]);
            button.querySelector("[data-lane-count]").textContent = String(matches.length);
            button.querySelector("[data-lane-tickers]").textContent =
                matches.length ? matches.map(item => item.ticker).join(" · ") : "None";
            button.classList.toggle("is-active", activeLane === lane);
            button.classList.toggle("is-live", matches.length > 0);
            button.setAttribute("aria-pressed", String(activeLane === lane));
        }
    }

    /* --- event card -------------------------------------------------------- */

    // The left rule states the server's own assessment. Awaiting and
    // insufficient-data are their own state, not a muted negative.
    function ruleClass(item) {
        switch (String(item.resultAssessment || "").toLowerCase()) {
            case "positive": return "is-positive";
            case "negative": return "is-negative";
            case "mixed": return "is-mixed";
            default: return "is-awaiting";
        }
    }

    function cellStrip(cells) {
        const strip = document.createElement("div");
        strip.className = "cell-strip earnings-strip";
        for (const [label, value, className] of cells) {
            const cell = document.createElement("div");
            cell.append(text("span", label, "cell-label"));
            cell.append(text("span", value, `cell-value ${className || ""}`.trim()));
            strip.append(cell);
        }
        return strip;
    }

    function badge(label, className) {
        return text("span", label, `tag ${className}`);
    }

    const eventCache = new Map();
    function eventCard(item) {
        const signature = JSON.stringify(item), old = eventCache.get(item.id);
        if (old?.signature === signature) { showExpectedMove(old.card, item); return old.card; }
        const card = renderEvent(item);
        if (old) [...card.querySelectorAll('details')].forEach((detail,index) => { detail.open = old.card.querySelectorAll('details')[index]?.open || false; });
        showExpectedMove(card, item);
        eventCache.set(item.id, { signature, card });
        return card;
    }

    function renderEvent(item) {
        const card = document.createElement("article");
        card.className = `earnings-event ${ruleClass(item)}`;

        const header = document.createElement("header");
        header.className = "earnings-event-head";

        const identity = document.createElement("div");
        identity.className = "earnings-identity";
        const line = document.createElement("div");
        line.className = "earnings-identity-line";
        // Selecting the stock shows only its news (both providers) in the news list and brings that list into view.
        const heading = document.createElement("h3");
        const tickerButton = text("button", item.ticker, "earnings-ticker-news");
        tickerButton.type = "button";
        tickerButton.title = `Show only ${item.ticker} news`;
        tickerButton.addEventListener("click", () => showNewsFor(item.ticker));
        heading.append(tickerButton);
        line.append(heading);
        line.append(text("span", item.companyName, "earnings-company"));
        line.append(text("span", marketCap(item.marketCapMillions), "earnings-cap"));
        identity.append(line);
        const firstSign = firstResultSign(item);
        if (firstSign) identity.append(text("div",
            `Results out · first seen ${threeClocks(firstSign)}${item.releasedWithoutFigures ? " · figures not yet published" : ""}`,
            "earnings-meta earnings-released"));
        const providerName = item.provider === "finviz" ? "Finviz" : item.provider;
        identity.append(text("div",
            `${providerName} slot · ${item.releaseWindowLabel} · ${threeClocks(item.scheduledAtUtc)} · ` +
            (item.isScheduleEstimate ? "estimated by the provider" : "confirmed by the provider"),
            "earnings-meta"));
        if (item.resultSeenBeforeSlot && firstSign) {
            const hours = (new Date(item.scheduledAtUtc) - new Date(firstSign)) / 3600000;
            identity.append(text("div",
                `The results came out before this slot: first seen ${hours >= 1 ? `${number(hours, 0)} h` : `${number(hours * 60, 0)} min`} earlier.`,
                "earnings-meta earnings-slot-warning"));
        }

        const badges = document.createElement("div");
        badges.className = "earnings-badges";
        if (isHeldLane(item)) badges.append(badge("HELD", "tag-accent"));
        const minutes = minutesUntil(item.scheduledAtUtc);
        if (isImminentLane(item)) {
            const countdown = badge(`IN ${Math.max(1, Math.round(minutes))} MIN`, "tag-accent");
            countdown.dataset.countdownFor = item.scheduledAtUtc;
            badges.append(countdown);
        }
        badges.append(badge(item.releaseWindowLabel, "tag-neutral"));
        badges.append(badge(item.epsOutcomeLabel || "AWAITING",
            String(item.epsOutcome || "").toLowerCase() === "beat" ? "tag-accent" : "tag-neutral"));
        if (item.breakoutAssessment) {
            badges.append(badge(
                item.breakoutAssessment.replace(/([a-z])([A-Z])/g, "$1 $2").toUpperCase(),
                isBreakoutLane(item) ? "tag-accent" : "tag-outline"));
        }
        const side = document.createElement("div");
        side.className = "earnings-head-side";
        side.append(renderQuote(item, Boolean(firstSign)), badges);
        header.append(identity, side);

        // Unreported actuals read "awaiting", never 0 and never a bare dash: the
        // two say different things and only one of them is true here.
        const awaiting = value => (value === null || value === undefined ? "awaiting" : null);
        // "0.40 → 0.48", or "0.40 → awaiting" before the actual is reported.
        const estimateToActual = (estimate, actual, digits) =>
            `${number(estimate, digits)} → ${awaiting(actual) || number(actual, digits)}`;
        const results = cellStrip([
            ["EPS, estimate → actual", estimateToActual(item.epsEstimate, item.epsActual, 2), awaiting(item.epsActual) ? "unknown" : null],
            ["EPS surprise", signedPercent(item.epsSurprisePercent), signedClass(item.epsSurprisePercent)],
            ["Revenue in millions, estimate → actual", estimateToActual(item.revenueEstimateMillions, item.revenueActualMillions, 0), awaiting(item.revenueActualMillions) ? "unknown" : null],
            ["Revenue surprise", signedPercent(item.revenueSurprisePercent), signedClass(item.revenueSurprisePercent)]
        ]);

        // Every move here is measured from the same price: the last regular-session close before the release.
        const reference = item.preReleaseReferenceClose;
        const highMove = percentFrom(reference, item.postReleaseHigh);
        const aboveHigh = item.latestClose != null && item.preReleaseReferenceHigh != null
            ? (Number(item.latestClose) > Number(item.preReleaseReferenceHigh) ? " · now above" : " · not above")
            : "";
        const reaction = cellStrip([
            [firstSign ? "Close before release" : "Last regular close",
                item.preReleaseReferenceAtUtc
                    ? `${price(reference)} · ${newYorkTime(plusMinutes(item.preReleaseReferenceAtUtc, 5))}`
                    : price(reference)],
            ["Highest since", item.postReleaseHigh == null ? "—"
                : `${price(item.postReleaseHigh)} ${signedPercent(highMove)} · ${newYorkTime(item.postReleaseHighAtUtc)}`,
                item.postReleaseHigh == null ? null : signedClass(highMove)],
            ["Last completed 5-min bar", `${price(item.latestClose)} ${signedPercent(item.eventReturnPercent)}`, signedClass(item.eventReturnPercent)],
            ["Pre-release high (breakout line)", `${price(item.preReleaseReferenceHigh)}${aboveHigh}`]
        ]);
        reaction.classList.add("is-butted");

        // Indicators the assessment reports for context only; none of them decides the breakout.
        // The same-time volume ratio is now always empty (the monitor keeps 5 days of bars); older saved
        // analyses may still carry one.
        const context = text("p", "For context: " + [
            item.slotRelativeVolume == null ? null : `volume ${number(item.slotRelativeVolume)}× the usual for this time of day`,
            `EMA 10 / 20 ${number(item.ema10)} / ${number(item.ema20)}`,
            `MACD histogram ${number(item.macdHistogram, 4)}`,
            item.latestCompletedBarAtUtc ? `last completed bar ended ${newYorkTime(plusMinutes(item.latestCompletedBarAtUtc, 5), false)} New York` : "no completed bar yet"
        ].filter(Boolean).join(" · "), "earnings-context");

        card.append(header, results, reaction, context);

        if (isHeldLane(item)) {
            card.append(text("p",
                `You hold ${item.ticker}. Confirm the protection on this position predates the print.`,
                "callout earnings-held-note"));
        }

        card.append(renderProvenance(item));
        card.append(renderActions(item));
        return card;
    }

    // Puts the expected move below the card's context line. Only this line changes when a prediction arrives, so
    // open details and keyboard focus on the card stay.
    function showExpectedMove(card, item) {
        const next = renderExpectedMove(item), shown = card.querySelector(":scope > .earnings-expected");
        if (shown?.textContent === next?.textContent && shown?.title === next?.title) return;
        shown?.remove();
        if (next) card.querySelector(":scope > .earnings-context").after(next);
    }

    // Market Predictor's expected size of the move. The numbers belong to one report, so a card for another date
    // says so; a card whose result is already out shows nothing unless the numbers were for that same report.
    function renderExpectedMove(item) {
        const expected = window.TradingFlowPredictions.get(item.ticker)?.earnings;
        const problem = window.TradingFlowPredictions.problem();
        const resultOut = item.isReported || Boolean(firstResultSign(item));
        if (!expected) return problem && !resultOut ? text("p", `Expected move unavailable: ${problem}`, "earnings-context earnings-expected") : null;
        const sameReport = expected.reportDate !== null && expected.reportDate === exchangeDate(item.scheduledAtUtc);
        if (resultOut && !sameReport) return null;
        let summary = expected.summary;
        if (expected.status === "predicted" && !sameReport)
            summary += expected.reportDate
                ? ` · made for a report on ${expected.reportDateLabel}, not this card's date`
                : " · the prediction data has no report date yet";
        const block = text("p", summary, "earnings-context earnings-expected");
        block.title = expected.detail;
        if (expected.status !== "predicted") block.append(` · ${expected.detail}`);
        return block;
    }

    // The earliest sign the result was out, as the server's shared watch-window rule decided it (the provider
    // showing a result, or a matched results headline, with or without figures). Null before then.
    function firstResultSign(item) {
        return item.firstResultSignAtUtc || null;
    }

    /* The price block at the top right: the latest trade when the monitor has one, otherwise the last completed
       bar's close; its move from the close before the release; and how old that price is. The age line is
       refreshed by the one-second tick through data-ago-for. */
    function renderQuote(item, resultOut) {
        const quote = document.createElement("div");
        quote.className = "earnings-quote";
        const hasTrade = item.latestTradePrice !== null && item.latestTradePrice !== undefined;
        quote.append(text("div", price(hasTrade ? item.latestTradePrice : item.latestClose), "earnings-quote-price"));
        const move = hasTrade ? item.latestTradeMovePercent : item.eventReturnPercent;
        if (move !== null && move !== undefined) {
            quote.append(text("div",
                `${signedPercent(move)} ${resultOut ? "since the close before release" : "since the last regular close"}`,
                `earnings-quote-move ${signedClass(move)}`));
        }

        const priceTime = hasTrade ? item.latestTradeAtUtc : item.latestCompletedBarAtUtc && plusMinutes(item.latestCompletedBarAtUtc, 5);
        if (priceTime) {
            const age = text("div", undefined, "earnings-quote-age");
            age.append(`${hasTrade ? "last trade" : "bar ended"} ${newYorkTime(priceTime, false)} New York · `);
            const relative = text("span", ago(priceTime));
            relative.dataset.agoFor = priceTime;
            age.append(relative);
            quote.append(age);
        }

        return quote;
    }

    function factList(pairs) {
        const list = document.createElement("dl");
        list.className = "fact-list";
        for (const [term, value] of pairs) {
            list.append(text("dt", term));
            list.append(text("dd", value));
        }
        return list;
    }

    function renderProvenance(item) {
        const details = document.createElement("details");
        details.className = "earnings-provenance";
        details.append(text("summary", "Provenance and previous quarter"));

        const body = document.createElement("div");
        body.className = "earnings-provenance-body";
        body.append(factList([
            ["Provider", `${item.provider} · reaction from Alpaca SIP completed bars; live price from Alpaca's latest trade`],
            ["Received", localDateTime(item.providerReceivedAtUtc, true)],
            ["Result first seen", item.resultFirstSeenAtUtc ? threeClocks(item.resultFirstSeenAtUtc) : "Not yet observable"],
            ["Close before release", item.preReleaseReferenceAtUtc ? threeClocks(plusMinutes(item.preReleaseReferenceAtUtc, 5)) : "—"],
            ["Latest trade", item.latestTradeAtUtc ? threeClocks(item.latestTradeAtUtc) : "None read yet"],
            ["Latest completed bar", localDateTime(item.latestCompletedBarAtUtc, true)],
            ["Bar session", item.latestMarketSession || "session unknown"],
            ["How it was assessed", item.analysisReason]
        ]));

        const previous = item.previousEarnings;
        body.append(previous
            ? factList([
                ["Prior quarter", String(previous.reportDateExchange)],
                ["Prior EPS", `${number(previous.epsActual)} vs ${number(previous.epsEstimate)} est`],
                ["Prior surprise", signedPercent(previous.epsSurprisePercent)],
                ["Prior 1-day move", signedPercent(previous.oneDayPriceReactionPercent)],
                ["Outcome then", previous.epsOutcomeLabel]
            ])
            : text("p", "No previous quarter is on file for this symbol.", "note"));

        details.append(body);
        return details;
    }

    // Keep price history, evidence and reviewed order setup independently navigable.
    function renderActions(item) {
        const actions = document.createElement("div");
        actions.className = "earnings-actions";

        const inspect = text("a", "Inspect on desk", "btn btn-secondary btn-md");
        inspect.href = `/Desk?search=${encodeURIComponent(item.ticker)}`;
        actions.append(inspect);
        const chart = window.TradingFlow.stockChartLink(item.ticker, "Open chart");
        if (chart) {
            chart.className = "btn btn-secondary btn-md";
            actions.append(chart);
        }
        if (document.getElementById('groupActionDialog')) {
            const add = text('button', 'Add to group', 'btn btn-secondary btn-sm');
            add.type = 'button'; add.dataset.groupAction = 'add'; add.dataset.tickers = item.ticker;
            actions.append(add);
            const order = text('a', 'Review trade setup', 'btn btn-secondary btn-sm');
            order.href = `/Desk?search=${encodeURIComponent(item.ticker)}&order=buy`;
            actions.append(order);
        }

        const evidence = text("button", `${item.ticker} news`, "btn btn-secondary btn-md");
        evidence.type = "button";
        evidence.addEventListener("click", () => showNewsFor(item.ticker));
        actions.append(evidence);

        // The review link navigates to a separate authenticated ticket; this calendar cannot route.
        return actions;
    }

    /* --- timeline ---------------------------------------------------------- */

    // Each reporting day is its own list. Headings take their dates from the response, never from a card.
    const namedDays = new Set(['today', 'nextBusinessDay']);
    function dayKey(item) {
        return namedDays.has(item.dayGroup) ? item.dayGroup : exchangeDate(item.scheduledAtUtc);
    }

    function exchangeDateLabel(date, options) {
        return new Date(`${date}T12:00:00Z`).toLocaleDateString(undefined, { timeZone: 'UTC', ...options });
    }

    function dayTitle(key, payload) {
        if (key === "today") return `Today · ${exchangeDateLabel(exchangeDate(payload.generatedAtUtc), { weekday: "short", day: "2-digit", month: "short", year: "numeric" })}`;
        if (key === "nextBusinessDay") return `Next reporting day · ${payload.nextBusinessDateLabel}`;
        return exchangeDateLabel(key, { weekday: "long", month: "long", day: "numeric" });
    }

    // Group the selected dates into New York reporting days while retaining existing card nodes.
    function renderTimeline(items, payload, totalForGroup) {
        feed.dataset.empty = items.length ? 'false' : 'true';
        if (!items.length) { syncChildren(feed, [emptyNote(feed)]); return []; }

        const groups = new Map();
        for (const item of items) {
            const key = dayKey(item);
            if (!groups.has(key)) groups.set(key, []);
            groups.get(key).push(item);
        }

        const used = [];
        syncChildren(feed, [...groups].map(([key, groupItems]) => {
            const reported = groupItems.filter(item => item.epsActual !== null && item.epsActual !== undefined).length;
            const summary = `${groupItems.length} of ${totalForGroup.get(key) ?? groupItems.length} events · ${reported} reported`;
            const day = daySection('t:' + key, dayTitle(key, payload), summary); used.push('t:' + key);
            syncChildren(day.section, [day.header, ...dayCards('t:' + key, groupItems)]);
            return day.section;
        }));
        return used;
    }

    /* Reported events (isReported: an hour past their first result sighting) go into one collapsed section at
       the end of their day, so upcoming reports stay on top. The section is kept per day, so one the operator
       opened stays open across the ten-second polls. With a lane chosen every match is shown openly. */
    const reportedSections = new Map();
    function dayCards(key, items) {
        const reported = activeLane ? [] : items.filter(item => item.isReported);
        const hidden = new Set(reported);
        const active = items.filter(item => !hidden.has(item)).map(eventCard);
        if (!reported.length) return active;

        let section = reportedSections.get(key);
        if (!section) {
            section = { details: text("details", undefined, "earnings-reported"), summary: text("summary", undefined, "earnings-reported-summary") };
            reportedSections.set(key, section);
        }
        const label = `${reported.length} reported more than an hour ago`;
        if (section.summary.textContent !== label) section.summary.textContent = label;
        syncChildren(section.details, [section.summary, ...reported.map(eventCard)]);
        return [...active, section.details];
    }

    /* --- evidence rail ------------------------------------------------------ */

    // Narrows the news list to one stock and scrolls it into view; "All news" returns to every listed stock.
    function showNewsFor(ticker) {
        newsScopeTicker = ticker.toUpperCase();
        render();
        // Bring the start of the news column into view unless it already sits in the upper half of the screen, so a
        // visible column is not moved; reduced-motion users get an instant jump.
        const rail = newsFeed.closest("aside");
        const top = rail?.getBoundingClientRect().top;
        if (rail && (top < 0 || top > window.innerHeight / 2)) {
            const reduceMotion = window.matchMedia?.("(prefers-reduced-motion: reduce)").matches;
            rail.scrollIntoView({ behavior: reduceMotion ? "auto" : "smooth", block: "start" });
        }
    }

    // Shows news for one selected stock, or for every stock the current filters list, from both providers.
    function renderNews(items, visibleItems) {
        // A selected stock that the filters no longer list falls back to all listed stocks.
        if (newsScopeTicker && visibleItems && !visibleItems.some(item => item.ticker.toUpperCase() === newsScopeTicker)) {
            newsScopeTicker = null;
        }
        let scoped = items;
        if (newsScopeTicker) {
            scoped = items.filter(item => window.TradingFlowNews.symbols(item.tickers).includes(newsScopeTicker.toUpperCase()));
        } else if (visibleItems) {
            const visibleTickers = new Set(visibleItems.map(i => i.ticker.toUpperCase()));
            scoped = items.filter(item => {
                if (!item.tickers) return false;
                const newsTickers = String(item.tickers).toUpperCase().split(',').map(t => t.trim());
                return newsTickers.some(t => visibleTickers.has(t));
            });
        }

        newsCount.textContent = newsScopeTicker ? `${newsScopeTicker} · ${scoped.length}` : String(scoped.length);
        newsScopeClear.setAttribute("aria-pressed", String(!newsScopeTicker));
        newsScopeClear.title = newsScopeTicker
            ? `Showing ${newsScopeTicker} only. Show news for every listed stock.`
            : "Showing news for every stock the filters list.";
        if (!scoped.length) { syncChildren(newsFeed, [emptyNote(newsFeed)]); return; }

        // A story that arrives after the page first loaded flashes and says NEW for a minute; changing filters never re-flashes old ones.
        const firstLoad = seenNews === null, wanted = new Set();
        seenNews ??= new Set();
        const articles = scoped.map(item => {
            const key = newsKey(item), signature = JSON.stringify(item);
            wanted.add(key);
            let entry = newsCards.get(key);
            if (entry?.signature !== signature) {
                const article = window.TradingFlowNews.create(item);
                article.classList.add('earnings-news-item');
                if (!firstLoad && !seenNews.has(key)) {
                    const marker = text('span', 'NEW', 'earnings-news-new');
                    article.classList.add('earnings-news-flash');
                    article.prepend(marker);
                    setTimeout(() => { marker.remove(); article.classList.remove('earnings-news-flash'); }, 60000);
                }
                entry = { signature, article };
                newsCards.set(key, entry);
            }
            return entry.article;
        });
        for (const item of items) seenNews.add(newsKey(item));
        for (const key of newsCards.keys()) if (!wanted.has(key)) newsCards.delete(key);
        syncChildren(newsFeed, articles);
    }
    const newsCards = new Map();
    let seenNews = null;
    function newsKey(item) { return (item.headline || '') + '|' + item.publishedAtUtc; }

    /* --- filtering --------------------------------------------------------- */

    function applyClientFilters(items) {
        let result = items.filter(item => !activeLane || laneTests[activeLane](item));

        return result;
    }

    // Patch the timeline and evidence rail without disturbing open cards or keyboard focus.
    // Keep counts explicitly tied to stored rows until the calendar coverage is established.
    function render() {
        if (!latestPayload) return;
        const all = latestPayload.items || [];
        const filtered = applyClientFilters(all);
        const focused = feed.contains(document.activeElement) ? document.activeElement : null;

        const totals = new Map();
        for (const item of all) totals.set(dayKey(item), (totals.get(dayKey(item)) ?? 0) + 1);

        renderLanes(all);
        const used = new Set(renderTimeline(filtered, latestPayload, totals));
        for (const key of daySections.keys()) if (!used.has(key)) daySections.delete(key);
        for (const key of reportedSections.keys()) if (!used.has(key)) reportedSections.delete(key);
        if (focused?.isConnected && document.activeElement !== focused) focused.focus({ preventScroll: true });
        const visible = new Set(filtered.map(item => item.id));
        for (const id of eventCache.keys()) if (!visible.has(id)) eventCache.delete(id);
        renderNews(latestPayload.news || [], filtered);
        void window.TradingFlowPredictions.load(filtered.map(item => item.ticker));
        countLabel.textContent = filtered.length || latestPayload.status?.windowCovered
            ? `${filtered.length} of ${latestPayload.totalMatching ?? all.length} matching stored events${latestPayload.truncated ? " · first 2000 shown" : ""}`
            : 'Current event count unconfirmed';
        window.dispatchEvent(new CustomEvent('tradingflow:earnings-symbols-changed', {
            detail: {
                symbols: filtered.slice(0, 6).map(item => item.ticker).filter(Boolean),
                search: searchInput?.value || '',
                activeLane
            }
        }));
    }

    // Name the latest analysis result and show separately when Finviz and each news source were read.
    function renderObservation(payload) {
        const reading = payload.status;
        const heading = document.getElementById("earnings-observation");
        const completed = reading?.latestAttempt?.completedAtUtc;
        const label = reading?.state === 'failed' ? 'Analysis failed'
            : reading?.state === 'partial' ? 'Results are partial'
            : reading?.state === 'success' ? (payload.items?.length ? 'Results updated' : 'No events match this window')
            : payload.monitoringActive ? 'First analysis pending' : 'No analysis has run on this host';
        heading.textContent = label + (completed ? ' · ' + localDateTime(completed, true) : '');
        document.getElementById("earnings-next-action").textContent = [reading?.detail, reading?.nextAction].filter(Boolean).join(' ');
        const calendar = reading?.calendar;
        document.getElementById("earnings-calendar-evidence").textContent = calendar
            ? `Finviz calendar · ${calendar.fromExchangeDate} through ${calendar.toExchangeDate} New York · ${calendar.eventCount} events received · ${localDateTime(calendar.receivedAtUtc, true)}`
            : 'Finviz calendar coverage not yet observed.';
        document.getElementById("earnings-news-evidence").replaceChildren(...(payload.newsRefresh?.sources || []).map(source =>
            text('li', source.source + ' · ' + source.state + ' · ' + (source.attemptedAtUtc ? localDateTime(source.attemptedAtUtc, true) : 'not queried') + ' · ' + source.detail)));
    }

    function markStrip(container, attribute, value) {
        for (const button of container.querySelectorAll(`button[${attribute}]`)) {
            const selected = button.getAttribute(attribute) === value;
            if (selected) {
                button.setAttribute("aria-current", "page");
            } else {
                button.removeAttribute("aria-current");
            }
        }
    }

    function renderSectorOptions(options) {
        if (!sectorInput || !options) return;
        const selected = requestedSector || sectorInput.value;
        const choices = options.filter(option => option.value !== 'all');
        if (selected && !choices.some(option => option.value === selected)) choices.push({ value: selected, label: selected, count: 0 });
        sectorInput.replaceChildren(new Option(`All sectors (${options.find(option => option.value === 'all')?.count ?? 0})`, ''),
            ...choices.map(option => new Option(`${option.label} (${option.count})`, option.value)));
        sectorInput.value = selected;
        requestedSector = '';
    }

    function updateCounts(container, options) {
        const byValue = new Map((options || []).map(option => [option.value, option]));
        for (const button of container.querySelectorAll("button[data-filter-value]")) {
            const option = byValue.get(button.dataset.filterValue);
            if (!option) continue;
            button.replaceChildren(
                document.createTextNode(option.label),
                text("span", String(option.count), "count"));
        }
    }

    /* --- loading ------------------------------------------------------------ */

    async function readError(response, fallback) {
        try {
            return (await response.text()) || fallback;
        } catch {
            return fallback;
        }
    }

    /* --- EPS-beat alerts ----------------------------------------------------
       Each event alerts once on this device, the first time a poll shows it as an EPS beat. On a device with no
       alert history the first poll records the beats already on screen without alerting, so opening the page
       does not raise a burst. After that, a beat whose result was first seen in the last two hours alerts even
       if it arrived while the page was closed. Alerts follow the page's session, cap and date filters, use the
       shared Alerts switch, and go to a desktop notification when the tab is hidden or a toast when it is shown. */
    const BEAT_HISTORY_KEY = "tradingflow.earnings.epsBeatsAlerted";
    const BEAT_ALERT_WINDOW_MS = 2 * 3600000;
    let alertedBeats = null;
    let beatHistoryExisted = false;

    // Reads the ids of events already alerted on this device and notes whether any history was stored.
    function loadBeatHistory() {
        try {
            const raw = window.localStorage.getItem(BEAT_HISTORY_KEY);
            beatHistoryExisted = raw !== null;
            return new Set(raw === null ? [] : JSON.parse(raw));
        } catch {
            // No storage: remember for this page only, and alert from the second poll on.
            return new Set();
        }
    }

    // "SONY beat EPS: 0.48 vs 0.40 estimate (+20.62%), +6.31% since the close before release."
    function epsBeatMessage(item) {
        const move = item.latestTradePrice != null ? item.latestTradeMovePercent : item.eventReturnPercent;
        return `${item.ticker} beat EPS: ${number(item.epsActual)} vs ${number(item.epsEstimate)} estimate ` +
            `(${signedPercent(item.epsSurprisePercent)})` +
            (move === null || move === undefined ? "." : `, ${signedPercent(move)} since the close before release.`);
    }

    // Records every new EPS beat in the history and alerts the recent ones, as described above.
    function alertNewEpsBeats(items) {
        const firstPoll = alertedBeats === null;
        alertedBeats ??= loadBeatHistory();
        const silent = firstPoll && !beatHistoryExisted;
        const fresh = [];
        for (const item of items) {
            if (String(item.epsOutcome || "").toLowerCase() !== "beat" || alertedBeats.has(item.id)) continue;
            alertedBeats.add(item.id);
            const sign = firstResultSign(item);
            if (!silent && sign && Date.now() - new Date(sign).getTime() <= BEAT_ALERT_WINDOW_MS) fresh.push(item);
        }
        try {
            window.localStorage.setItem(BEAT_HISTORY_KEY, JSON.stringify([...alertedBeats].slice(-500)));
            beatHistoryExisted = true;
        } catch {
            /* Storage refused: the in-page history still prevents repeats. */
        }
        if (!fresh.length || !window.TradingFlow) return;
        if (document.hidden) {
            for (const item of fresh) window.TradingFlow.notify(`${item.ticker} beat EPS`, epsBeatMessage(item));
        } else if (window.TradingFlow.alertsEnabled()) {
            window.TradingFlow.toast(fresh.length === 1 ? "EPS beat" : `${fresh.length} EPS beats`, fresh.map(epsBeatMessage).join(" "));
        }
    }

    // The ten-second poll is silent and never interrupts a load the operator started. An operator
    // change cancels the request it replaces, so the newest choice always wins, and the list stays
    // usable throughout: only the small "Updating" marker shows while a request is out.
    async function loadCalendar(forceRefresh = false, { background = false } = {}) {
        if (background && inFlight) return;
        inFlight?.abort();
        const controller = inFlight = new AbortController(), sequence = ++loadSequence;
        const spinner = document.getElementById("earnings-spinner");
        if (!background && spinner) spinner.hidden = false;
        try {
            if (forceRefresh) {
                const refreshResponse = await window.tradingFlowFetch("/api/earnings/refresh", { method: "POST", signal: controller.signal });
                if (!refreshResponse.ok) throw new Error(await readError(refreshResponse, `Refresh failed (${refreshResponse.status}).`));
            }

            const query = queryState();
            const endpoint = serverFilters.dateScope === "week" || serverFilters.dateScope === "yesterdayPostMarket"
                ? "calendar" : "today-next-business-day";
            const response = await window.tradingFlowFetch(`/api/earnings/${endpoint}?${query}`, {
                headers: { Accept: "application/json" },
                cache: "no-store",
                signal: controller.signal
            });
            if (!response.ok) throw new Error(await readError(response, `Calendar request failed (${response.status}).`));
            const payload = await response.json();
            if (sequence !== loadSequence) return;

            latestPayload = payload;
            updateCounts(sessionFilters, latestPayload.filters?.sessions);
            markStrip(sessionFilters, "data-filter-value", serverFilters.session);
            updateCounts(capFilters, latestPayload.filters?.marketCaps);
            renderSectorOptions(latestPayload.filters?.sectors);
            markStrip(capFilters, "data-filter-value", serverFilters.marketCap);

            const seconds = latestPayload.monitoringIntervalSeconds;
            const cadence = seconds >= 60 && seconds % 60 === 0 ? `${seconds / 60} min` : `${seconds} s`;
            status.textContent = latestPayload.monitoringActive ? `Running · every ${cadence}` : "Offline";
            status.classList.toggle("accent-note", !latestPayload.monitoringActive);
            updated.textContent = latestPayload.lastAnalysisUtc ? localDateTime(latestPayload.lastAnalysisUtc, true) : "never";
            newsCaption.textContent = `${latestPayload.newsWindowLabel}. Times display in your device timezone; stored timestamps remain UTC.`;
            document.getElementById("earnings-news-window").textContent = latestPayload.newsWindowLabel;
            nextDay.textContent = latestPayload.nextBusinessDateLabel;

            renderObservation(latestPayload);
            render();
            alertNewEpsBeats(latestPayload.items || []);
        } catch (error) {
            if (controller.signal.aborted || sequence !== loadSequence) return;
            status.textContent = error instanceof Error ? error.message : "Unable to load earnings data.";
            status.classList.add("accent-note");
            document.getElementById("earnings-observation").textContent = forceRefresh ? "Refresh failed" : "Unable to read earnings status";
            document.getElementById("earnings-next-action").textContent = "Existing rows may be older. Retry the read.";
        } finally {
            if (sequence === loadSequence) {
                inFlight = null;
                if (spinner) spinner.hidden = true;
            }
        }
    }

    /* --- wiring ------------------------------------------------------------- */

    refreshButton.addEventListener("click", () => loadCalendar(false));

    lanesRoot.addEventListener("click", event => {
        const button = event.target.closest("[data-lane]");
        if (!button) return;
        // A lane intersects with the other filters rather than replacing them.
        activeLane = activeLane === button.dataset.lane ? null : button.dataset.lane;
        render();
    });

    sessionFilters.addEventListener("click", event => {
        const button = event.target.closest("button[data-filter-value]");
        if (!button || serverFilters.session === button.dataset.filterValue) return;
        serverFilters.session = button.dataset.filterValue;
        markStrip(sessionFilters, "data-filter-value", serverFilters.session);
        loadCalendar(false);
    });

    capFilters?.addEventListener("click", event => {
        const button = event.target.closest("button[data-filter-value]");
        if (!button || serverFilters.marketCap === button.dataset.filterValue) return;
        serverFilters.marketCap = button.dataset.filterValue;
        markStrip(capFilters, "data-filter-value", serverFilters.marketCap);
        loadCalendar(false);
    });

    assessmentFilters.addEventListener("click", event => {
        const button = event.target.closest("button[data-assessment-value]");
        if (!button) return;
        clientFilters.assessment = button.dataset.assessmentValue;
        markStrip(assessmentFilters, "data-assessment-value", clientFilters.assessment);
        loadCalendar(false);
    });

    // Each preset owns its date window; loadCalendar cancels the request replaced by this choice.
    dateScope.addEventListener("click", event => {
        const button = event.target.closest("button[data-scope-value]");
        if (!button) return;
        serverFilters.dateScope = button.dataset.scopeValue;
        markStrip(dateScope, "data-scope-value", serverFilters.dateScope);
        loadCalendar(false);
    });

    function bindToggle(button, key) {
        button?.addEventListener("click", () => {
            clientFilters[key] = !clientFilters[key];
            button.setAttribute("aria-pressed", String(clientFilters[key]));
            loadCalendar(false);
        });
    }
    bindToggle(onlyHeldToggle, "onlyHeld");
    bindToggle(hasNewsToggle, "hasNews");

    minSurpriseInput?.addEventListener("change", () => {
        const value = Number(minSurpriseInput.value);
        clientFilters.minSurprise = minSurpriseInput.value === "" || Number.isNaN(value) ? null : value;
        loadCalendar(false);
    });
    sortInput?.addEventListener("change", () => {
        clientFilters.sort = sortInput.value;
        loadCalendar(false);
    });
    newsScopeClear?.addEventListener("click", () => {
        newsScopeTicker = null;
        render();
    });

    /* The countdown badge and the imminent lane both depend on wall clock, so
       they are recomputed on a one-second tick rather than re-fetched. Only
       those two things are touched: a full re-render every second would close an
       open provenance disclosure and take focus out of the rail. */
    function tick() {
        if (!latestPayload) return;
        renderLanes(latestPayload.items || []);
        for (const badgeNode of feed.querySelectorAll("[data-countdown-for]")) {
            const minutes = minutesUntil(badgeNode.dataset.countdownFor);
            badgeNode.textContent = minutes !== null && minutes > 0
                ? `IN ${Math.max(1, Math.round(minutes))} MIN`
                : "REPORTING NOW";
        }
        for (const node of feed.querySelectorAll("[data-ago-for]")) {
            const label = ago(node.dataset.agoFor);
            if (node.textContent !== label) node.textContent = label;
        }
    }

    sectorInput?.addEventListener('change', () => loadCalendar(false));
    let searchTimer = null;
    searchInput?.addEventListener('input', () => { clearTimeout(searchTimer); searchTimer = setTimeout(() => loadCalendar(false), 300); });
    window.addEventListener('tradingflow:predictions-changed', render);
    loadCalendar();
    window.setInterval(tick, 1000);
    window.setInterval(() => loadCalendar(false, { background: true }), 10000);
})();
