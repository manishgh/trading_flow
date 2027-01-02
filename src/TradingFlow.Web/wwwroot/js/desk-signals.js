/* The strategy checks of a stock, nightly and during the day: its badges, its rules in words, and the lines and marks in the chart.
   The server decides and words everything; this file only shows it. Nothing here reaches an order. */
window.TradingFlowSignals = (() => {
    'use strict';
    const answers = new Map(), retryAfter = 60 * 1000, longestWait = 60 * 1000;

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

    // Every rule of every strategy of the stock, met and missing, with the measured value; a strategy that shows the catalyst gets it once, above its rules.
    function renderRules(host, signals, symbol) {
        drawRules(host, signals, symbol);
        if (host.querySelector('.watch-signal-catalyst')) void showCatalyst(host, symbol);
    }

    // Draws the rules again only when they or the stock changed.
    function drawRules(host, signals, symbol) {
        const signature = JSON.stringify([symbol, signals ?? []]);
        if (host.dataset.signature === signature) return;
        host.dataset.signature = signature;
        host.replaceChildren(...(signals ?? []).map(signal => {
            const block = element('div', '', 'watch-signal');
            block.dataset.state = signal.state;
            block.append(element('strong', signal.name + ' · ' + signal.label), element('p', signal.detail, 'watch-fine'));
            if (signal === signals.find(other => other.showsCatalyst)) block.append(element('div', 'Reading the catalyst…', 'watch-signal-catalyst watch-fine'));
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

    // The last earnings and the newest good news of the stock. An answer that comes after another stock was selected is dropped.
    async function showCatalyst(host, symbol) {
        const drawn = host.dataset.signature, answer = await readKept('/api/desk/catalyst/' + encodeURIComponent(symbol), 600);
        if (host.dataset.signature !== drawn) return;
        const lines = answer?.lines ?? [{ title: 'Catalyst not read', text: '', detail: 'The site did not answer. It is asked again in a minute.', link: null }];
        const part = host.querySelector('.watch-signal-catalyst'), signature = JSON.stringify(lines);
        if (part.dataset.signature === signature) return;
        part.dataset.signature = signature;
        part.replaceChildren(element('strong', 'Catalyst · information only'), ...lines.map(line => {
            const item = element('p'), text = element(line.link ? 'a' : 'span', line.text);
            if (line.link) { text.href = line.link; text.target = '_blank'; text.rel = 'noopener noreferrer'; }
            item.append(element('strong', line.title), ...(line.text ? [': ', text] : []), element('small', line.detail));
            return item;
        }));
    }

    // The strategy whose lines and marks the chart shows: a signal first, then a stock near its entry, then any other.
    const main = row => ['signal', 'waiting', 'near', 'open'].map(state => row?.signals?.find(signal => signal.state === state)).find(Boolean) ?? null;

    // The marks of one stock and strategy.
    const readMarks = (symbol, strategy) => readKept('/api/desk/signals/' + encodeURIComponent(symbol) + '?strategy=' + encodeURIComponent(strategy), 3600);

    // Reads an address. The answer is kept as long as the server says, otherwise for the given seconds; after a failure the old one stays and the next request waits a minute.
    // Everybody who asks while an answer is on its way waits for that one.
    function readKept(address, seconds) {
        const known = answers.get(address) ?? { answer: null, retryAt: 0, reading: null };
        answers.set(address, known);
        if (!known.reading && Date.now() >= known.retryAt) known.reading = refresh(known, address, seconds);
        return known.reading ?? Promise.resolve(known.answer);
    }

    // Asks the site once and notes when it may be asked again.
    async function refresh(known, address, seconds) {
        known.retryAt = Date.now() + retryAfter;
        try {
            const response = await window.tradingFlowFetch(address, { headers: { Accept: 'application/json' }, signal: AbortSignal.timeout(longestWait) });
            if (response.ok) {
                known.answer = await response.json();
                known.retryAt = Date.now() + (known.answer.refreshSeconds ?? seconds) * 1000;
            }
        } catch (error) { console.warn('The site did not answer about a stock.', error); }
        known.reading = null;
        return known.answer;
    }

    return { badges, renderRules, main, readMarks };
})();
