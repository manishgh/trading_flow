/* Bad news of the stocks on the desk. The server writes every label and sentence; this file only fetches and shows them.
   Nothing here reaches an order. */
window.TradingFlowBadNews = (() => {
    'use strict';
    const batchSize = 100, interval = 30 * 1000;
    let known = new Map(), rows = [], timer = 0, version = 0, signature = '';
    const key = ticker => (ticker || '').trim().toUpperCase().replaceAll('-', '.');
    // While the holdings cannot be read any stock may be bought, so a warning is better than silence.
    const isHeld = row => row.holding ? row.holding.quantity > 0 : !row.holdingsKnown;

    // Watches the stocks shown now. Pages may call this with every update; a new list or a purchase is asked for at once, the same one every 30 seconds.
    function watch(current) {
        rows = current.map(row => ({ ticker: key(row.membership.symbol), held: isHeld(row) }));
        const next = JSON.stringify(rows);
        if (next === signature) return;
        signature = next;
        void refresh();
    }

    // Reads all shown stocks. An answer for an older list is dropped.
    async function refresh() {
        const mine = ++version, asked = rows;
        clearTimeout(timer);
        const before = JSON.stringify([...known]), read = new Map();
        for (let at = 0; at < asked.length && !document.hidden; at += batchSize)
            for (const stock of await ask(asked.slice(at, at + batchSize))) read.set(stock.ticker, stock);
        if (mine !== version) return;
        timer = setTimeout(refresh, interval);
        if (document.hidden) return;
        known = read;
        if (before !== JSON.stringify([...known])) window.dispatchEvent(new CustomEvent('tradingflow:bad-news-changed'));
    }

    // Reads one batch. After a failure every bought stock says that it is not checked; older flags would look current.
    async function ask(batch) {
        const held = batch.filter(row => row.held).map(row => row.ticker);
        let problem = 'The site could not be reached.';
        try {
            const response = await window.tradingFlowFetch('/api/bad-news?tickers=' + encodeURIComponent(batch.map(row => row.ticker).join(',')) +
                '&held=' + encodeURIComponent(held.join(',')), { headers: { Accept: 'application/json' }, cache: 'no-store' });
            if (response.ok) return (await response.json()).stocks;
            problem = `The site answered HTTP ${response.status}.`;
        } catch { /* the sentence above says it */ }
        return held.map(ticker => ({
            ticker, badges: [{ label: 'Bad news check incomplete', tone: 'warn', detail: problem }],
            lines: [{ title: 'The check is incomplete', headline: '', detail: problem, trust: '' }]
        }));
    }

    document.addEventListener('visibilitychange', () => { if (!document.hidden && rows.length) void refresh(); });
    return { watch, get: ticker => known.get(key(ticker)) ?? null };
})();
