/* Alerts on every page about news or a price turn against a held stock. Each stays until it is marked as seen on this device.
   The server decides what counts and writes the texts. Nothing here reaches an order. */
(() => {
    'use strict';
    const box = document.getElementById('HeldStockAlerts');
    if (!box || !window.tradingFlowFetch) return;
    const interval = 60 * 1000, seenKey = 'tradingflow.held-alerts-seen', announcedKey = 'tradingflow.held-alerts-announced', most = 500;
    let alerts = [], problem = null;

    // The ids this device remembers under a name.
    function read(name) {
        try { return new Set(JSON.parse(localStorage.getItem(name) || '[]')); } catch { return new Set(); }
    }

    function remember(name, ids) {
        try { localStorage.setItem(name, JSON.stringify([...new Set([...read(name), ...ids])].slice(-most))); } catch { /* It is then shown again after a reload. */ }
    }

    function text(tag, className, content) {
        const node = document.createElement(tag);
        if (className) node.className = className;
        node.textContent = content;
        return node;
    }

    function line(alert) {
        const row = text('li', 'held-alerts-line', '');
        row.dataset.tone = alert.isSerious ? 'bad' : 'warn';
        const seen = text('button', 'btn btn-secondary btn-sm', 'Seen');
        seen.type = 'button';
        seen.setAttribute('aria-label', `Seen: ${alert.ticker} ${alert.title}`);
        seen.addEventListener('click', () => { remember(seenKey, [alert.id]); draw(); });
        const words = text('span', 'held-alerts-words', '');
        words.append(window.TradingFlow?.stockChartLink?.(alert.ticker) ?? alert.ticker, text('strong', '', ` ${alert.title} `), text('span', '', alert.headline));
        words.title = alert.detail;
        row.append(words, seen);
        return row;
    }

    // Shows what is not seen yet. An unchanged box is left alone, so that a screen reader does not read it again every minute.
    function draw() {
        const seen = read(seenKey), open = alerts.filter(alert => !seen.has(alert.id)), isOn = window.TradingFlow?.alertsEnabled?.() ?? true;
        const state = isOn ? JSON.stringify([open, problem]) : '';
        if (box.dataset.state === state) return;
        box.dataset.state = state;
        box.hidden = !isOn || (open.length === 0 && !problem);
        box.replaceChildren();
        if (box.hidden) return;
        if (open.length) {
            const list = document.createElement('ul');
            list.append(...open.map(line));
            box.append(text('strong', 'held-alerts-title', 'Alerts about stocks you hold'), list);
        }
        if (problem) box.append(text('p', 'held-alerts-problem', problem));
    }

    // Tells about new stories once, also while another window is in front.
    function announce() {
        const known = read(announcedKey), seen = read(seenKey);
        const fresh = alerts.filter(alert => !known.has(alert.id) && !seen.has(alert.id));
        if (!fresh.length) return;
        remember(announcedKey, fresh.map(alert => alert.id));
        window.TradingFlow?.notify?.(`Stocks you hold: ${[...new Set(fresh.map(alert => alert.ticker))].join(', ')}`, fresh.map(alert => `${alert.ticker} · ${alert.title}: ${alert.headline}`).join('\n'));
    }

    async function refresh() {
        try {
            const response = await window.tradingFlowFetch('/api/held-stock-alerts', { headers: { Accept: 'application/json' }, cache: 'no-store' });
            if (!response.ok) throw new Error(`the site answered HTTP ${response.status}`);
            ({ alerts, problem } = await response.json());
        } catch (error) {
            // The alerts already shown stay; the line says that nothing newer is known.
            problem = `Your stocks are not watched at the moment: ${error.message}.`;
        }
        draw();
        announce();
    }

    document.getElementById('AlertToggle')?.addEventListener('click', () => setTimeout(draw));
    window.addEventListener('storage', draw);
    void refresh();
    setInterval(refresh, interval);
})();
