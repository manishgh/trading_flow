/* Market Predictor's display-only predictions, shared by Desk, Earnings and Stock groups.
   The server writes every label and sentence; this file only fetches and shows them. Nothing here reaches an order. */
window.TradingFlowPredictions = (() => {
    'use strict';
    const batchSize = 100, freshFor = 5 * 60 * 1000, retryAfter = 30 * 1000;
    const known = new Map();
    let failure = null, retryAt = 0, queue = Promise.resolve();
    // Market Predictor writes share classes with a dash: BRK-B.
    const key = ticker => (ticker || '').trim().toUpperCase().replaceAll('.', '-');

    // The stock's texts, or null when it was not asked for yet or has no answer.
    const get = ticker => known.get(key(ticker))?.stock ?? null;
    // Why there are no predictions, or null. A site without Market Predictor simply shows nothing.
    const problem = () => failure && failure.status !== 'not_configured' ? failure.reason : null;

    // Asks only for stocks not read in the last five minutes, one batch after another. Pages may call this often.
    function load(tickers) {
        queue = queue.then(async () => {
            const now = Date.now();
            if (now < retryAt) return;
            const wanted = [...new Set(tickers.map(key))].filter(ticker => ticker && !(now - known.get(ticker)?.askedAt < freshFor));
            let changed = false;
            for (let at = 0; at < wanted.length; at += batchSize) {
                const batch = wanted.slice(at, at + batchSize), before = JSON.stringify([failure, wanted.map(get)]);
                const answer = await ask(batch);
                const stocks = new Map(answer.stocks.map(stock => [stock.ticker, stock]));
                failure = answer.status === 'available' ? null : { status: answer.status, reason: answer.reason };
                if (failure) retryAt = Date.now() + retryAfter;
                // After a failure only the stocks that were answered stay, also in the batches not asked any more:
                // older numbers would look current.
                for (const ticker of failure ? wanted.slice(at) : batch) {
                    if (stocks.has(ticker) || !failure) known.set(ticker, { stock: stocks.get(ticker) ?? null, askedAt: Date.now() });
                    else known.delete(ticker);
                }
                changed = changed || before !== JSON.stringify([failure, wanted.map(get)]);
                if (failure) break;
            }
            if (changed) window.dispatchEvent(new CustomEvent('tradingflow:predictions-changed'));
        }).catch(error => console.warn('Predictions could not be shown.', error));
        return queue;
    }

    // Reads one batch from the site; every failure becomes an answer with a reason.
    async function ask(batch) {
        try {
            const response = await window.tradingFlowFetch('/api/stock-predictions?tickers=' + encodeURIComponent(batch.join(',')),
                { headers: { Accept: 'application/json' }, cache: 'no-store' });
            if (response.ok) return await response.json();
            return { status: 'unavailable', reason: `The site answered HTTP ${response.status}.`, stocks: [] };
        } catch {
            return { status: 'unavailable', reason: 'The site could not be reached.', stocks: [] };
        }
    }

    // Creates an element with plain text; server text is never read as HTML.
    const element = (tag, value, className) => {
        const node = document.createElement(tag);
        if (value) node.textContent = value;
        if (className) node.className = className;
        return node;
    };

    // Leaves unchanged content alone, so an open tooltip does not flicker while quotes update.
    function replaceWhenChanged(host, content, build) {
        const signature = JSON.stringify(content);
        if (!host || host.dataset.predictionSignature === signature) return;
        host.dataset.predictionSignature = signature;
        host.replaceChildren(...build());
    }

    // Shows a stock's badges inside a row's label or a table cell; no stock clears them.
    function renderBadges(host, stock) {
        const badges = stock?.badges ?? [];
        host?.classList.toggle('prediction-badges', host.tagName !== 'TD');
        replaceWhenChanged(host, badges, () => {
            const chips = badges.map(badge => {
                const chip = element('span', badge.label, 'prediction-badge');
                chip.dataset.tone = badge.tone;
                chip.title = badge.detail;
                return chip;
            });
            if (host.tagName !== 'TD') return chips;
            const strip = element('div', '', 'prediction-badges');
            strip.append(...chips);
            return [strip];
        });
    }

    // All four predictions of one stock with their trust notes, or the reason there are none.
    function renderLines(host, ticker) {
        const lines = get(ticker)?.lines ?? (problem() ? [{ title: 'Predictions unavailable', headline: '', detail: problem(), trust: '' }] : []);
        showLines(host, lines);
    }

    // Shows titled lines with their notes; also used for the bad-news flags.
    function showLines(host, lines) {
        replaceWhenChanged(host, lines, () => lines.map(line => {
            const block = element('p', '', 'prediction-line');
            block.append(element('strong', line.headline ? `${line.title}: ${line.headline}` : line.title));
            for (const note of [line.detail, line.trust]) if (note) block.append(element('small', note));
            return block;
        }));
    }

    return { load, get, problem, renderBadges, renderLines, showLines };
})();
