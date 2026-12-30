/* The strategy checks of a stock, nightly and during the day: its badges, its rules in words, and the lines and marks in the chart.
   The server decides and words everything; this file only shows it. Nothing here reaches an order. */
window.TradingFlowSignals = (() => {
    'use strict';
    const marks = new Map(), retryAfter = 60 * 1000;

    // Creates an element with plain text; server text is never read as HTML.
    const element = (tag, value, className) => {
        const node = document.createElement(tag);
        if (value) node.textContent = value;
        if (className) node.className = className;
        return node;
    };

    // Signals, stocks that wait for one fact and stocks near their entry as badges; other results stay in the details.
    const badges = row => ({ badges: (row.signals ?? []).filter(signal => ['signal', 'waiting', 'near'].includes(signal.state))
        .map(signal => ({ label: signal.label, tone: signal.tone, detail: signal.name + ': ' + signal.detail })) });

    // Every rule of every strategy of the stock, met and missing, with the measured value.
    function renderRules(host, signals) {
        const signature = JSON.stringify(signals ?? []);
        if (host.dataset.signature === signature) return;
        host.dataset.signature = signature;
        host.replaceChildren(...(signals ?? []).map(signal => {
            const block = element('div', '', 'watch-signal');
            block.dataset.state = signal.state;
            block.append(element('strong', signal.name + ' · ' + signal.label), element('p', signal.detail, 'watch-fine'));
            const list = element('ul', '', 'watch-signal-rules');
            list.append(...signal.rules.map(rule => {
                const item = element('li');
                item.dataset.passed = String(rule.passed);
                item.append(element('span', rule.passed ? '✓' : '✕', 'watch-signal-mark'), element('span', rule.rule + (rule.measured ? ' (' + rule.measured + ')' : '')));
                item.setAttribute('aria-label', (rule.passed ? 'Met: ' : 'Not met: ') + item.lastChild.textContent);
                return item;
            }));
            block.append(list);
            return block;
        }));
    }

    // The strategy whose lines and marks the chart shows: a signal first, then a stock near its entry, then any other.
    const main = row => ['signal', 'waiting', 'near', 'open'].map(state => row?.signals?.find(signal => signal.state === state)).find(Boolean) ?? null;

    // The marks of one stock and strategy. They are kept as long as the server says; after a failure the old ones stay and the next request waits a minute.
    async function readMarks(symbol, strategy) {
        const key = symbol + '|' + strategy, known = marks.get(key);
        if (known && Date.now() < known.retryAt) return known.answer;
        marks.set(key, { answer: known?.answer ?? null, retryAt: Date.now() + retryAfter });
        try {
            const response = await window.tradingFlowFetch('/api/desk/signals/' + encodeURIComponent(symbol) + '?strategy=' + encodeURIComponent(strategy), { headers: { Accept: 'application/json' } });
            if (response.ok) {
                const answer = await response.json();
                marks.set(key, { answer, retryAt: Date.now() + (answer.refreshSeconds ?? 3600) * 1000 });
            }
        } catch (error) { console.warn('The chart marks could not be read.', error); }
        return marks.get(key).answer ?? null;
    }

    return { badges, renderRules, main, readMarks };
})();
