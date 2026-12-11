// One bounded status read supplies every panel on the page; outdated observations cannot enable controls.
(() => {
    const strip = document.querySelector('[data-workspace-status]');
    if (!strip) return;
    const field = key => strip.querySelector('[data-workspace-' + key + ']');
    const paused = strip.dataset.tradingPaused === 'true';
    const restricted = paused
        ? 'Trading is paused. This host rejects order and position changes, including exits and protection changes.'
        : 'Trading status is unavailable. Retry before submitting an order or changing a position.';
    const unknown = {
        tradingRuntime: paused ? 'Trading paused' : 'Trading state unknown', marketSession: 'Market session unknown', marketFeeds: 'Market feed state unknown',
        openingRestriction: restricted, exitRestriction: restricted,
        preparationWorker: { state: 'unknown', detail: 'Preparation worker status is unknown. Review saved evidence and retry.' }
    };
    window.tradingFlowWorkspaceStatus = unknown;
    let inFlight = false;
    let lastRead;
    const advisoryNote = 'Discovery and preparation are advisory. Pre- and post-market monitoring does not enable extended-hours orders.';
    const time = value => value ? new Date(value).toLocaleString() : 'not observed';

    // Maps the authoritative server market session string into a prominent topbar badge state, label, and status tone.
    function resolveMarketSessionBadge(sessionText) {
        const lower = String(sessionText || '').toLowerCase();
        if (lower.includes('regular')) return { state: 'open', label: 'MARKET OPEN', tone: 'good', detail: 'Regular US market session (09:30–16:00 NY)' };
        if (lower.includes('premarket') || lower.includes('pre-market')) return { state: 'premarket', label: 'PRE-MARKET', tone: 'warn', detail: 'US Pre-market extended hours (04:00–09:30 NY)' };
        if (lower.includes('after') || lower.includes('post')) return { state: 'postmarket', label: 'POST-MARKET', tone: 'warn', detail: 'US Post-market extended hours (16:00–20:00 NY)' };
        if (lower.includes('overnight')) return { state: 'overnight', label: 'OVERNIGHT', tone: 'muted', detail: 'US Overnight session (20:00–04:00 NY)' };
        if (lower.includes('closed')) return { state: 'closed', label: 'MARKET CLOSED', tone: 'muted', detail: 'US equity exchanges are closed' };
        return { state: 'unknown', label: 'SESSION UNKNOWN', tone: 'muted', detail: 'Market session could not be verified' };
    }

    // Publish one observation for Desk and Preparation and expose the source's own timestamps and advisory tooltip.
    function show(status, message) {
        window.tradingFlowWorkspaceStatus = status;
        const runtimeEl = field('runtime');
        const runtimeChip = strip.querySelector('[data-workspace-runtime-chip]');
        const marketEl = field('market');
        const topbarBadge = document.querySelector('[data-topbar-market-badge]');
        const topbarLabel = document.querySelector('[data-topbar-market-label]');
        const sessionMeta = resolveMarketSessionBadge(status.marketSession);
        if (runtimeEl) runtimeEl.textContent = status.tradingRuntime;
        if (runtimeChip) {
            const lower = String(status.tradingRuntime || '').toLowerCase();
            runtimeChip.dataset.tone = lower.includes('paused') || lower.includes('unknown') || lower.includes('unavailable') ? 'warn' : 'good';
            runtimeChip.title = [status.openingRestriction, advisoryNote].filter(Boolean).join(' · ');
        }
        if (marketEl) {
            marketEl.textContent = status.marketSession;
            marketEl.dataset.tone = sessionMeta.tone;
            marketEl.title = [sessionMeta.detail, status.marketFeeds, advisoryNote].filter(Boolean).join(' · ');
        }
        if (topbarBadge && topbarLabel) {
            topbarBadge.dataset.sessionState = sessionMeta.state;
            topbarLabel.textContent = sessionMeta.label;
            topbarBadge.title = [sessionMeta.detail, status.marketFeeds, advisoryNote].filter(Boolean).join(' · ');
        }
        field('feeds').textContent = status.marketFeeds;
        field('checked').textContent = message;
        field('orders').textContent = status.openingRestriction || 'Order actions still require the server’s individual authorization and market checks.';
        const sources = [
            ['Exchange calendar', time(status.marketObservedAtUtc)],
            ['Finviz earnings calendar', time(status.earnings?.lastCalendarRefreshUtc)],
            ['Earnings analysis', time(status.earnings?.lastAnalysisUtc)],
            ...((status.news?.sources || []).map(source => [source.source, source.state + ' · ' + time(source.attemptedAtUtc) + ' · ' + source.detail])),
            ['Stock quotes', 'Read per stock on Desk. Feed configuration does not establish quote freshness.']
        ];
        field('sources').replaceChildren(...sources.map(([name, detail]) => {
            const row = document.createElement('li');
            row.textContent = name + ' · ' + detail;
            return row;
        }));
        document.dispatchEvent(new CustomEvent('workspace-status-changed', { detail: status }));
    }

    // Do not overlap reads, and stop treating an old successful response as current after a failed read.
    async function refresh() {
        if (inFlight || document.hidden) return;
        inFlight = true;
        try {
            const summary = document.querySelector('[data-preparation-summary]') ? '?includePreparation=true' : '';
            const response = await window.tradingFlowFetch('/api/v1/operations/workspace' + summary, { signal: AbortSignal.timeout(5000) });
            if (!response.ok) throw new Error('status unavailable');
            const status = await response.json();
            lastRead = status.observedAtUtc;
            show(status, 'Checked ' + time(lastRead));
        } catch {
            show(unknown, 'Status read failed · last successful check ' + time(lastRead) + ' · retrying automatically');
        } finally {
            inFlight = false;
        }
    }
    refresh();
    setInterval(refresh, 30000);
    document.addEventListener('visibilitychange', () => {
        if (!document.hidden) {
            if (!lastRead || Date.now() - Date.parse(lastRead) > 40000) show(unknown, 'Status expired · refreshing…');
            refresh();
        }
    });
})();
