(() => {
    const root = document.querySelector('[data-trading-positions]');
    if (!root) return;
    const body = root.querySelector('[data-position-body]');
    const status = root.querySelector('[data-position-status]');
    const empty = root.querySelector('[data-position-empty]');
    const emptyAction = root.querySelector('.positions-empty-action');
    const region = root.querySelector('.table-scroll');
    const count = root.querySelector('[data-position-count]');
    const protection = root.querySelector('[data-position-protection-summary]');
    const summary = root.querySelector('[data-positions-summary]');
    const accountDetail = root.querySelector('[data-account-detail]');
    const portfolio = document.querySelector('[data-orders-portfolio]');
    const dialog = document.getElementById('ExitReviewDialog');
    const canReview = root.dataset.canReview === 'true';
    const source = root.dataset.source || 'all';
    // Read-only symbol -> PaperExperiment and ML Cohort sleeve maps serialized by Orders.cshtml so live polling preserves sleeve attribution.
    let externalSleeves = {};
    let cohortSleeves = {};
    try {
        if (root.dataset.externalSleeves) {
            externalSleeves = JSON.parse(root.dataset.externalSleeves) || {};
        }
    } catch {
        externalSleeves = {};
    }
    try {
        if (root.dataset.cohortSleeves) {
            cohortSleeves = JSON.parse(root.dataset.cohortSleeves) || {};
        }
    } catch {
        cohortSleeves = {};
    }
    const lookupMap = (map, ticker) => {
        if (!ticker) return null;
        const key = String(ticker).trim().toUpperCase();
        for (const [symbol, sleeve] of Object.entries(map)) {
            if (symbol.toUpperCase() === key) return sleeve;
        }
        return null;
    };
    const lookupExternalSleeve = ticker => lookupMap(externalSleeves, ticker);
    const lookupCohortSleeve = ticker => lookupMap(cohortSleeves, ticker);
    let loading = false;
    let readAt = root.dataset.readAt || null;
    let activeRequest;
    let stopped = false;
    const maximumAgeMs = 30000;
    const requestTimeoutMs = 8000;

    // Keep absent or non-numeric broker fields unknown, and distinguish positive and negative P/L explicitly.
    const money = value => value == null || value === '' || !Number.isFinite(Number(value))
        ? 'Unavailable'
        : Number(value).toLocaleString(undefined, { style: 'currency', currency: 'USD' });
    const quantity = value => Number(value).toLocaleString(undefined, { maximumFractionDigits: 4 });
    const signedMoney = value => value == null ? 'Unavailable' : (value > 0 ? '+' : value < 0 ? '−' : '') + money(Math.abs(value));
    const signedPercent = value => value == null ? 'Unavailable' : (value > 0 ? '+' : value < 0 ? '−' : '') + Math.abs(value).toFixed(2) + '%';
    const signedClass = value => value == null ? 'unknown' : `value-signed ${value > 0 ? 'up' : value < 0 ? 'down' : 'flat'}`;
    const sourceLabel = value => ({ wishlist: 'Wishlist', stockpulse: 'Stock Pulse', manual: 'Manual', account: 'Account holding', multiple: 'Multiple runs' })[value] || value;

    // Carry the journal's view into the existing reviewed sell ticket without stale ticket inputs.
    function reviewUrl(symbol) {
        const url = new URL(window.location.href);
        url.searchParams.set('ticker', symbol);
        url.searchParams.set('side', 'sell');
        url.searchParams.delete('limitPrice');
        url.searchParams.delete('quantity');
        url.searchParams.delete('handler');
        if (root.dataset.env) url.searchParams.set('env', root.dataset.env);
        return url.pathname + url.search;
    }

    // Create text-only table cells so provider values cannot inject markup.
    function cell(row, value, className = '') {
        const td = document.createElement('td');
        td.textContent = value;
        td.className = className;
        row.append(td);
        return td;
    }

    // Populates and opens the reviewed paper-exit modal for a tracked run or automation position.
    function openExitReview(button) {
        if (!dialog) return;
        dialog.querySelector('[data-exit-close-kind]').value = button.dataset.closeKind || '';
        dialog.querySelector('[data-exit-job-id]').value = button.dataset.jobId || '';
        dialog.querySelector('[data-exit-session-id]').value = button.dataset.sessionId || '';
        dialog.querySelector('[data-exit-ticker]').value = button.dataset.ticker || '';
        dialog.querySelector('[data-exit-summary]').textContent =
            `Close ${button.dataset.quantity} share(s) of ${button.dataset.ticker} near ${money(button.dataset.currentPrice)}?`;
        dialog.querySelector('[data-exit-protection]').textContent = button.dataset.protection || 'Not reported';
        dialog.showModal();
    }

    root.addEventListener('click', event => {
        const button = event.target.closest('[data-review-exit]');
        if (button && !button.disabled) openExitReview(button);
    });
    dialog?.querySelector('[data-exit-cancel]')?.addEventListener('click', () => dialog.close());

    // Preserve prior observations while withdrawing every position review and exit button on a failed or old read.
    function stale(detail) {
        root.dataset.state = 'stale';
        status.dataset.state = 'stale';
        status.textContent = detail + (readAt ? ` Last successful account read: ${readAt}. Displayed values may be stale.` : ' Account holdings are unknown; this does not mean there are no positions.');
        count.textContent = 'Unknown';
        if (!body.children.length) {
            empty.hidden = false;
            empty.textContent = 'Account holdings are unavailable. This does not mean the account has no positions.';
            if (emptyAction) emptyAction.hidden = true;
        }
        root.querySelectorAll('[data-position-review]').forEach(link => {
            link.removeAttribute('href');
            link.setAttribute('aria-disabled', 'true');
            link.title = 'Refresh account holdings before reviewing this position.';
        });
        root.querySelectorAll('[data-review-exit]').forEach(button => {
            button.disabled = true;
            button.title = 'Refresh account holdings before reviewing an exit.';
        });
        protection.textContent = 'Broker protection is unknown while account updates are unavailable.';
        if (portfolio && source === 'all') {
            portfolio.dataset.state = readAt ? 'stale' : 'unavailable';
            portfolio.querySelector('.micro-label').textContent = readAt ? 'Portfolio · stale' : 'Portfolio · unavailable';
            portfolio.title = status.textContent;
        }
    }

    // Sum actual signed holdings, leaving totals unknown when any component was not reported.
    function sumKnown(values) {
        return values.some(value => value == null || !Number.isFinite(Number(value))) ? null : values.reduce((total, value) => total + Number(value), 0);
    }

    // Updates the 5 book-wide risk KPIs from full-account totals regardless of the active source filter.
    function updateRiskSummary(snapshot) {
        if (!summary) return;
        const total = summary.querySelector('[data-total-pl]');
        if (total) {
            total.textContent = signedMoney(snapshot.totalUnrealizedPl);
            total.className = `metric-value ${signedClass(snapshot.totalUnrealizedPl)}`;
        }
        const tradeCount = summary.querySelector('[data-trade-count]');
        if (tradeCount) tradeCount.textContent = snapshot.slotsUsed == null ? 'Unknown' : snapshot.slotsUsed;
        const exposure = summary.querySelector('[data-gross-exposure]');
        if (exposure) exposure.textContent = money(snapshot.grossExposure);
        const unprotected = summary.querySelector('[data-unprotected-count]');
        if (unprotected) {
            unprotected.textContent = snapshot.unprotectedCount ?? 'Unknown';
            unprotected.closest('div')?.classList.toggle('is-attention', Number(snapshot.unprotectedCount) > 0);
        }
        const unknown = summary.querySelector('[data-unknown-protection]');
        if (unknown) {
            unknown.textContent = (snapshot.unknownProtectionCount ?? 'Unknown') + ' unknown';
            unknown.hidden = !(snapshot.unknownProtectionCount > 0);
        }
        const slots = summary.querySelector('[data-slots-used]');
        const hasValidCap = Number(snapshot.maxConcurrentPositions) > 0;
        const slotsOverCap = hasValidCap && snapshot.slotsUsed != null && Number(snapshot.slotsUsed) > Number(snapshot.maxConcurrentPositions);
        if (slots) {
            slots.textContent = snapshot.slotsUsed == null
                ? 'Unknown'
                : `${snapshot.slotsUsed} of ${hasValidCap ? snapshot.maxConcurrentPositions : 'unknown'}`;
            slots.closest('div')?.classList.toggle('is-attention', slotsOverCap);
        }
        const slotsOverCapNote = summary.querySelector('[data-slots-over-cap]');
        if (slotsOverCapNote) slotsOverCapNote.hidden = !slotsOverCap;
        if (accountDetail) {
            accountDetail.textContent = `${snapshot.detail} · ${snapshot.readAtUtc}. Source filters change the rows, not account totals.`;
        }
    }

    // Refresh the header from the same full-account response as the position rows when viewing all sources.
    function updatePortfolio(snapshot) {
        if (!portfolio || source !== 'all') return;
        const marketValue = sumKnown(snapshot.trades.map(trade => trade.holding?.marketValue));
        const cost = sumKnown(snapshot.trades.map(trade => trade.holding?.costBasis));
        const pl = snapshot.totalUnrealizedPl ?? null;
        const percentage = pl != null && cost != null && cost !== 0 ? pl / cost * 100 : null;
        portfolio.dataset.state = 'live';
        portfolio.title = `Account read ${snapshot.readAtUtc}`;
        portfolio.querySelector('.micro-label').textContent = `Portfolio · ${snapshot.trades.length} open`;
        portfolio.querySelector('.metric-value').textContent = money(marketValue);
        const detail = portfolio.querySelector('.metric-detail');
        const value = document.createElement('span');
        value.className = signedClass(pl);
        value.textContent = `${signedMoney(pl)} (${signedPercent(percentage)})`;
        detail.replaceChildren(document.createTextNode(`cost ${money(cost)} · `), value);
    }

    // Reconciles the symbol, source, pricing, strategy, protection, reference, and action cells in place.
    function updateRowCells(row, trade) {
        const activeAction = row.querySelector('[data-review-exit], [data-position-review]');
        const focused = activeAction === document.activeElement;
        while (row.children.length < 12) cell(row, '');
        const cells = [...row.children];

        if (!cells[0].querySelector('[data-position-chart]')) {
            const chart = window.TradingFlow.stockChartLink(trade.ticker);
            if (chart) chart.dataset.positionChart = '';
            const statusSub = document.createElement('span');
            statusSub.className = 'cell-sub';
            statusSub.textContent = trade.status || 'Open';
            cells[0].replaceChildren(chart ?? trade.ticker, statusSub);
        }

        let sourceTag = cells[1].querySelector('[data-trade-source]');
        if (!sourceTag) {
            sourceTag = document.createElement('span');
            sourceTag.className = 'tag tag-neutral';
            sourceTag.dataset.tradeSource = '';
            cells[1].replaceChildren(sourceTag);
        }
        sourceTag.textContent = sourceLabel(trade.source);

        cells[2].textContent = quantity(trade.quantity);
        cells[2].className = 'num';
        cells[3].textContent = money(trade.entryPrice);
        cells[3].className = 'num';
        cells[4].textContent = money(trade.currentPrice);
        cells[4].className = 'num';
        cells[5].textContent = money(trade.holding?.marketValue);
        cells[5].className = 'num';
        cells[6].textContent = signedMoney(trade.unrealizedPl);
        cells[6].className = `num ${signedClass(trade.unrealizedPl)}`;
        cells[7].textContent = signedPercent(trade.unrealizedPlPct);
        cells[7].className = `num ${signedClass(trade.unrealizedPl)}`;
        const cohortSleeve = lookupCohortSleeve(trade.ticker);
        const sourceTag = cells[1].querySelector('[data-trade-source]');
        if (sourceTag && cohortSleeve) {
            sourceTag.textContent = 'ML Cohort';
        }
        if (trade.strategyName) {
            cells[8].textContent = trade.strategyName;
        } else if (cohortSleeve) {
            const pill = document.createElement('span');
            pill.className = 'tf-pill tf-pill--accent';
            pill.title = 'Managed by automated ML CohortPaper sleeve';
            pill.textContent = `ML Cohort · ${cohortSleeve}`;
            cells[8].replaceChildren(pill);
        } else {
            const sleeve = lookupExternalSleeve(trade.ticker);
            if (sleeve) {
                const pill = document.createElement('span');
                pill.className = 'tf-pill tf-pill--accent';
                pill.title = 'Attributed from TradingFlow.PaperExperiment state on disk';
                pill.textContent = `PaperExperiment · ${sleeve}`;
                cells[8].replaceChildren(pill);
            } else {
                const muted = document.createElement('span');
                muted.className = 'muted';
                muted.textContent = 'Manual / external';
                cells[8].replaceChildren(muted);
            }
        }
        cells[9].textContent = trade.protectionSummary || 'Broker protection unknown';
        cells[9].className = trade.protectionKnown ? (trade.hasBrokerStop ? 'protection-known' : 'accent-note') : 'unknown';
        cells[9].title = cells[9].textContent;
        cells[10].textContent = trade.reference || 'Not linked to a local run';
        cells[10].className = 'cell-sub';

        const actions = cells[11];
        actions.className = '';
        if (canReview && dialog && trade.canReviewExit) {
            let button = actions.querySelector('[data-review-exit]');
            if (!button) {
                button = document.createElement('button');
                button.type = 'button';
                button.className = 'btn btn-danger btn-sm';
                button.dataset.reviewExit = '';
                button.textContent = 'Review exit';
                actions.replaceChildren(button);
            }
            button.disabled = false;
            button.dataset.ticker = trade.ticker;
            button.dataset.closeKind = trade.closeKind || '';
            button.dataset.jobId = trade.jobId || '';
            button.dataset.sessionId = trade.sessionId || '';
            button.dataset.quantity = trade.quantity;
            if (trade.currentPrice == null) delete button.dataset.currentPrice;
            else button.dataset.currentPrice = trade.currentPrice;
            button.dataset.protection = trade.protectionSummary || 'Not reported';
            if (focused) button.focus({ preventScroll: true });
        } else if (canReview && Number(trade.quantity) > 0) {
            let review = actions.querySelector('[data-position-review]');
            if (!review) {
                review = document.createElement('a');
                review.className = 'btn btn-secondary btn-sm';
                review.dataset.positionReview = '';
                review.setAttribute('aria-haspopup', 'dialog');
                review.textContent = 'Review';
                actions.replaceChildren(review);
            }
            review.href = reviewUrl(trade.ticker);
            review.removeAttribute('aria-disabled');
            review.title = `Review a sell ticket for ${trade.ticker}; no order is sent until server review and confirmation.`;
            if (focused) review.focus({ preventScroll: true });
        } else {
            actions.textContent = Number(trade.quantity) < 0 ? 'Short position · close review unavailable' : 'Review unavailable';
            actions.className = 'note';
        }
    }

    // Reconcile rows by symbol without replacing focused controls.
    function update(trades) {
        const rows = new Map([...body.children].map(row => [row.dataset.positionSymbol, row]));
        const symbols = new Set(trades.map(trade => trade.ticker));
        for (const [symbol, row] of rows) if (!symbols.has(symbol)) row.remove();
        for (const trade of trades) {
            let row = rows.get(trade.ticker);
            if (!row) {
                row = document.createElement('tr');
                row.dataset.positionSymbol = trade.ticker;
            }
            updateRowCells(row, trade);
            if (!row.isConnected) body.append(row);
        }
        region.hidden = trades.length === 0;
        empty.hidden = trades.length > 0;
        if (emptyAction) emptyAction.hidden = trades.length > 0 || source === 'all';
        empty.textContent = source === 'all'
            ? 'No open positions in the account.'
            : 'No account holdings match this source. Switch the source filter to All.';
    }

    // Read only the existing coherent broker holdings/protection endpoint for the selected source filter.
    async function readSnapshot(signal) {
        const response = await window.tradingFlowFetch(`/api/v1/running-trades?source=${encodeURIComponent(source)}`, { headers: { Accept: 'application/json' }, cache: 'no-store', signal });
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        return response.json();
    }

    // Bound network waits and accept a response as current only when its broker read time is known and recent.
    async function poll() {
        if (loading || stopped) return;
        loading = true;
        const controller = new AbortController();
        activeRequest = controller;
        let timeout;
        try {
            const deadline = new Promise((_, reject) => {
                timeout = window.setTimeout(() => { reject(new Error('Broker read timed out after 8 s')); controller.abort(); }, requestTimeoutMs);
            });
            const snapshot = await Promise.race([readSnapshot(controller.signal), deadline]);
            updateRiskSummary(snapshot);
            if (snapshot.available !== true) {
                stale(snapshot.detail || 'The broker account could not be read.');
                return;
            }
            if (!Array.isArray(snapshot.trades)) throw new Error('Account response has no holdings list');
            const time = new Date(snapshot.readAtUtc || '');
            const ageMs = Date.now() - time.valueOf();
            if (Number.isNaN(time.valueOf()) || ageMs < -5000 || ageMs > maximumAgeMs) {
                stale(`Broker snapshot read time is ${snapshot.readAtUtc || 'unknown'}; a read within 30 s is required.`);
                return;
            }
            update(snapshot.trades);
            updatePortfolio(snapshot);
            readAt = snapshot.readAtUtc;
            root.dataset.state = 'live';
            status.dataset.state = 'live';
            const age = `${Math.max(0, Math.floor(ageMs / 1000))} s old`;
            status.textContent = `Account read ${readAt} · ${age} · refreshes every 10 s`;
            count.textContent = snapshot.slotsUsed == null ? 'Unknown' : snapshot.slotsUsed;
            protection.textContent = `${snapshot.unprotectedCount ?? 'Unknown'} without a broker stop · ${snapshot.unknownProtectionCount ?? 'Unknown'} protection unknown`;
        } catch (error) {
            if (!stopped) stale(`Account updates disconnected: ${error.message}.`);
        } finally {
            window.clearTimeout(timeout);
            loading = false;
            if (activeRequest === controller) activeRequest = null;
        }
    }

    // Expire displayed holdings even if repeated network reads stop yielding responses.
    function checkAge() {
        if (root.dataset.state !== 'live') return;
        const ageMs = Date.now() - new Date(readAt || '').valueOf();
        if (!Number.isFinite(ageMs) || ageMs > maximumAgeMs) stale('The last broker snapshot is more than 30 s old.');
    }

    // Navigation owns the polling lifetime; no background account requests survive this page.
    function dispose() {
        stopped = true;
        activeRequest?.abort();
        window.clearInterval(pollTimer);
        window.clearInterval(ageTimer);
    }

    // A restored document must obtain a new account snapshot instead of reviving its stopped polling state.
    function restore(event) {
        if (event.persisted) window.location.reload();
    }
    root.addEventListener('tradingflow:refresh', poll);
    window.addEventListener('pagehide', dispose, { once: true });
    window.addEventListener('pageshow', restore);
    void poll();
    const pollTimer = window.setInterval(poll, 10000);
    const ageTimer = window.setInterval(checkAge, 1000);
})();
