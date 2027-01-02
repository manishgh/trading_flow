import { expect, test } from '@playwright/test';
import { signIn } from './sign-in.js';
import http from 'node:http';

/* The nightly strategy checks on the desk: badges, rules in words, chart lines and marks. Stocks, rules and candles are invented; no order code takes part. */
const strategy = 'technical.bollinger-squeeze-breakout@1.2.0';
const rules = [
  { rule: 'Market: SPY above its rising 50-day average', passed: true, measured: null, needsBreakoutDay: false },
  { rule: 'Volume at least 1.5 times normal', passed: false, measured: '0.8 times <b>', needsBreakoutDay: true }
];
const signal = (state, label, tone, prices) => ({ strategy, name: 'Swing 1 · Bollinger squeeze 1.2.0', state, label, tone, detail: 'Close of 28 Dec 200.00.', direction: 'long', rules, ...prices });
const signals = {
  AAPL: [signal('signal', 'Signal long', 'good', { entry: 200, stop: 196, target: 212, showsCatalyst: true })],
  NVDA: [signal('near', 'Near long', 'warn', { entry: 204, stop: null, target: null })],
  META: [signal('waiting', 'Maybe long', 'warn', { entry: 300, stop: 290, target: 330 })],
  // On the lists of two strategies that both show the catalyst.
  TSLA: [1, 2].map(() => signal('open', 'Rules open', 'neutral', { entry: null, stop: null, target: null, showsCatalyst: true }))
};
const source = { key: 'group:bollinger-squeeze', name: 'Swing 1 · Bollinger squeeze', group: 'Strategy lists', description: 'Fixture', isOnShortList: true };
const days = Array.from({ length: 60 }, (_, index) => new Date(Date.parse('2026-10-01T00:00:00Z') + index * 86400000).toISOString().slice(0, 10)).filter(day => ![0, 6].includes(new Date(day).getUTCDay()));
const marks = { strategy, direction: 'long', note: 'Days since 1 Nov 2025 on which all rules were met.', marks: [{ day: days[10], entry: 190, stop: 186, target: 202 }, { day: '2025-11-05', entry: 100, stop: 98, target: 106 }] };

function row(symbol) {
  const now = new Date().toISOString();
  return {
    membership: { symbol, name: symbol, wishlists: [], tags: [] }, quote: { midPrice: 200, bidPrice: 199.95, askPrice: 200.05, timestamp: now }, quoteFreshness: 'current',
    previousClose: { close: 198, sessionDate: '2026-12-28' }, technical: { atr: 4.2, relativeVolume: 1.3, timeframe: '1d', timestamp: '2026-12-28T21:00:00Z', dataFeed: 'sip' },
    observation: { state: 'ready', detail: '260 days' }, holding: null, holdingsKnown: true, volumeAgainstNormal: 1, sessionVolume: null, newsSentiment: null, news: [], signals: signals[symbol] ?? null
  };
}

let server, url;
test.beforeAll(async () => {
  server = http.createServer((_, response) => {
    response.writeHead(200, { 'Content-Type': 'text/event-stream', 'Access-Control-Allow-Origin': '*' });
    response.write('event: snapshot\ndata: ' + JSON.stringify({
      selection: { source, totalCount: 5, matchedCount: 5, page: 0, pageCount: 1, screenedAtUtc: null, error: null, listNotice: null, sortedAtUtc: new Date().toISOString() },
      rows: ['AAPL', 'NVDA', 'META', 'TSLA', 'AMD'].map(row), account: { available: true, detail: '', holdings: [] }, news: [], newsCoverage: '', session: 'Regular', readAtUtc: new Date().toISOString(), feed: 'SIP',
      macroPosture: null, automaticBuyer: null, morning: null, prices: null
    }) + '\n\n');
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  url = 'http://127.0.0.1:' + server.address().port;
});
test.afterAll(async () => { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); });

/** Opens the desk with the invented stocks and daily candles, and notes the marks and price lines the chart library gets. */
async function openDesk(page, answer = marks, catalyst = { json: { lines: [] } }) {
  const asked = [];
  await page.route('**/api/desk/catalyst/**', route => { asked.push(new URL(route.request().url())); return catalyst.answer ? catalyst.answer(route) : route.fulfill(catalyst); });
  await page.route('**/api/desk/sources', route => route.fulfill({ json: [source] }));
  await page.route('**/api/v1/desk/strategy-choices', route => route.fulfill({ json: [] }));
  await page.route('**/api/desk/signals/**', route => { asked.push(new URL(route.request().url())); return route.fulfill({ json: answer }); });
  await page.route('**/api/v1/charts/history?**', route => route.fulfill({ status: 403, json: {} }));
  await page.routeWebSocket(/\/api\/v1\/charts\/hub(?:\?.*)?$/, socket => socket.onMessage(text => {
    for (const record of String(text).split('\x1e').filter(Boolean)) {
      const frame = JSON.parse(record);
      if (frame.protocol === 'json') socket.send('{}\x1e');
      if (frame.type !== 4 || !['Watch', 'WatchWithOptions'].includes(frame.target)) continue;
      const key = { ...frame.arguments[0], context: frame.arguments[0].context !== 'auto' ? frame.arguments[0].context : frame.arguments[0].interval === '1d' ? 'swing' : 'intraday' };
      const bars = days.map((day, index) => ({ startUtc: day + 'T14:30:00.000Z', endUtc: day + (key.interval === '5m' ? 'T14:35:00.000Z' : 'T21:00:00.000Z'), sessionDate: day, segment: 'regular', open: 190 + index / 4, high: 192 + index / 4, low: 189 + index / 4,
        close: 191 + index / 4, volume: 1000000, completionState: 'completed', sourceKind: 'fixture', availableAtUtc: day + 'T21:00:00.000Z' }));
      const snapshot = { contractVersion: 2, seriesKey: key, asOfUtc: bars.at(-1).endUtc, status: 'history_only',
        indicators: (key.indicators ? key.indicators.split(',') : []).map(id => ({ id, sourceInterval: '1d', sessionView: key.sessionView, adjustmentPolicy: 'all', formulaVersion: 'fixture-v1', parameters: 'Fixture',
          status: 'unavailable', reason: 'Fixture', columns: ['value'], samples: [], segmentStarts: [], segmentAnchorsUtc: [], availabilityRuns: [] })),
        evidence: { provider: 'alpaca', feed: 'sip', adjustmentPolicy: 'all', coverage: 'complete', lastCompletedUtc: bars.at(-1).endUtc, basisBreaks: [], notes: [] },
        bars, zones: [], levels: [], markers: [], epoch: 'signals-fixture', sequence: 1 };
      const parts = JSON.stringify(snapshot).match(/[\s\S]{1,7000}/g);
      for (const [part, payload] of parts.entries()) socket.send(JSON.stringify({ type: 2, invocationId: frame.invocationId, item: { kind: 'snapshot', key, epoch: snapshot.epoch, sequence: 1, part, parts: parts.length, payload } }) + '\x1e');
    }
  }));
  await page.addInitScript(target => {
    const Native = window.EventSource;
    window.EventSource = class extends Native { constructor(path, options) { super(path.startsWith('/api/desk/stream?') ? target + path : path, options); } };
    window.shownMarks = []; window.shownLines = [];
    let library;
    Object.defineProperty(window, 'LightweightCharts', { configurable: true, get: () => library, set: value => {
      library = { ...value,
        createSeriesMarkers: (...given) => { const made = value.createSeriesMarkers(...given), set = made.setMarkers.bind(made); made.setMarkers = shapes => { window.shownMarks = window.shownMarks.filter(shape => shape.owner !== made).concat(shapes.filter(shape => shape.text === 'Signal').map(shape => ({ ...shape, owner: made }))); set(shapes); }; return made; },
        createChart: (...given) => { const chart = value.createChart(...given), add = chart.addSeries.bind(chart);
          chart.addSeries = (...series) => { const made = add(...series), line = made.createPriceLine.bind(made); made.createPriceLine = options => { window.shownLines.push(options.title + ' ' + options.price); return line(options); }; return made; };
          return chart; } };
    } });
  }, url);
  await signIn(page);
  await page.goto('/Desk');
  await expect(page.locator('#watch-rows tr')).toHaveCount(5);
  return asked;
}
const stock = (page, symbol) => page.locator('#watch-rows tr').filter({ has: page.getByRole('button', { name: symbol, exact: true }) });

test('signals and near stocks have a badge, and the rules are named with what was measured', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 900 });
  await openDesk(page);
  await expect(stock(page, 'AAPL').locator('.watch-signals')).toHaveText('Signal long');
  await expect(stock(page, 'NVDA').locator('.watch-signals')).toHaveText('Near long');
  // All rules met except one fact that is not published yet, such as the VIX close.
  await expect(stock(page, 'META').locator('.watch-signals')).toHaveText('Maybe long');
  await expect(stock(page, 'TSLA').locator('.watch-signals')).toBeEmpty();
  await page.getByRole('button', { name: 'AAPL', exact: true }).click();
  await expect(page.locator('#watch-signals-block')).toBeVisible();
  await expect(page.locator('#watch-signals li')).toHaveCount(2);
  await expect(page.locator('#watch-signals li').nth(1)).toHaveAttribute('aria-label', 'Not met: Volume at least 1.5 times normal (0.8 times <b>)');
  await expect(page.locator('#watch-signals b')).toHaveCount(0);
  await expect(page.locator('#watch-signals li').nth(0)).toHaveAttribute('aria-label', /^Met: /);
  // A stock on no strategy's list has no rules to show.
  await page.getByRole('button', { name: 'AMD', exact: true }).click();
  await expect(page.locator('#watch-signals-block')).toBeHidden();
  // The Signals view lists the signal and the one that waits, and neither adds a buy button of its own.
  await expect(page.locator('[data-view-count="signals"]')).toHaveText('2');
  await page.locator('[data-view="signals"]').click();
  await expect(page.locator('#watch-rows tr')).toHaveCount(2);
  await expect(page.getByRole('button', { name: /buy signal/i })).toHaveCount(0);
});

test('the catalyst stands beside the rules of the strategies that ask for it', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 900 });
  const asked = await openDesk(page, marks, { json: { lines: [
    { title: 'EPS beat · 20 d', text: 'earnings per share 2.50, expected 2.00 (+25%)', detail: 'Reported on 15 Dec · finviz', link: null },
    { title: 'Outlook raised · 12 d', text: 'It raises <b>its</b> outlook', detail: 'Newswire', link: 'https://example.com/a' }] } });
  await page.getByRole('button', { name: 'AAPL', exact: true }).click();
  const catalyst = page.locator('#watch-signals .watch-signal-catalyst');
  await expect(catalyst.locator('p')).toHaveCount(2);
  await expect(catalyst.locator('p').nth(0)).toContainText('EPS beat · 20 d: earnings per share 2.50');
  await expect(catalyst.getByRole('link')).toHaveText('It raises <b>its</b> outlook');
  await expect(catalyst.getByRole('link')).toHaveAttribute('href', 'https://example.com/a');
  // A strategy without the setting neither shows it nor asks for it.
  await page.getByRole('button', { name: 'NVDA', exact: true }).click();
  await expect(page.locator('#watch-signals li')).toHaveCount(2);
  await expect(catalyst).toHaveCount(0);
  expect(new Set(asked.filter(address => address.pathname.includes('/catalyst/')).map(address => address.pathname))).toEqual(new Set(['/api/desk/catalyst/AAPL']));
});

test('a catalyst that cannot be read is said to be unread', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 900 });
  await openDesk(page, marks, { status: 503, json: {} });
  await page.getByRole('button', { name: 'AAPL', exact: true }).click();
  await expect(page.locator('.watch-signal-catalyst')).toContainText('Catalyst not read');
});

test('a late catalyst never appears under another stock, and a stock on two lists shows it once', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 900 });
  let release;
  const held = new Promise(resolve => { release = resolve; });
  const asked = await openDesk(page, marks, { answer: async route => {
    const symbol = new URL(route.request().url()).pathname.split('/').at(-1);
    if (symbol === 'AAPL') await held;
    return route.fulfill({ json: { refreshSeconds: 600, lines: [{ title: 'Outlook raised', text: 'about ' + symbol, detail: 'Newswire', link: null }] } });
  } });
  const catalyst = page.locator('.watch-signal-catalyst');
  await page.getByRole('button', { name: 'AAPL', exact: true }).click();
  await expect(catalyst).toHaveText('Reading the catalyst…');
  await page.getByRole('button', { name: 'TSLA', exact: true }).click();
  await expect(catalyst).toHaveCount(1);
  await expect(catalyst).toContainText('about TSLA');
  const arrived = page.waitForResponse('**/api/desk/catalyst/AAPL');
  release();
  await arrived;
  await page.waitForTimeout(200);
  await expect(catalyst).toContainText('about TSLA');
  await expect(catalyst).not.toContainText('about AAPL');
  // Selecting the stock again uses the kept answer.
  await page.getByRole('button', { name: 'AAPL', exact: true }).click();
  await expect(catalyst).toContainText('about AAPL');
  expect(asked.filter(address => address.pathname.endsWith('/catalyst/TSLA')).length).toBe(1);
});

test('the daily chart shows the lines of the signal and marks earlier signal days', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const asked = await openDesk(page);
  await page.getByRole('button', { name: 'AAPL', exact: true }).click();
  await page.locator('[data-quick-interval="1d"]').click();
  await expect.poll(() => page.evaluate(() => window.shownLines)).toEqual(expect.arrayContaining(['Entry 200', 'Stop 196', 'Target 212']));
  await expect.poll(() => page.evaluate(() => window.shownMarks.map(mark => mark.shape + ' ' + mark.position))).toEqual(['arrowUp belowBar']);
  await expect(page.locator('#watch-signal-marks')).toContainText('all rules were met');
  // The page asks for a stock's marks once (signing in opens the desk a first time).
  const marksAsked = asked.filter(address => address.pathname.includes('/signals/'));
  expect(new Set(marksAsked.map(address => address.pathname + ' ' + address.searchParams.get('strategy')))).toEqual(new Set(['/api/desk/signals/AAPL ' + strategy]));
  expect(marksAsked.length).toBeLessThanOrEqual(2);
  // Only daily candles are what the rules judged.
  await page.locator('[data-quick-interval="5m"]').click();
  await expect.poll(() => page.evaluate(() => window.shownMarks.length)).toBe(0);
});

test('a same-day strategy marks its candle on short intervals only', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const day = days.at(-1);
  await openDesk(page, { ...marks, refreshSeconds: 60, note: 'Breakouts of the last 20 trading days.', marks: [{ day, atUtc: day + 'T14:30:00+00:00', direction: 'short', entry: 200, stop: 202, target: 194 }] });
  await page.getByRole('button', { name: 'AAPL', exact: true }).click();
  await page.locator('[data-quick-interval="5m"]').click();
  await expect.poll(() => page.evaluate(() => window.shownMarks.map(mark => mark.shape + ' ' + mark.position))).toEqual(['arrowDown aboveBar']);
  await page.locator('[data-quick-interval="1d"]').click();
  await expect.poll(() => page.evaluate(() => window.shownMarks.length)).toBe(0);
});

test('the signal record says when its first entry comes', async ({ page }) => {
  await signIn(page);
  await page.goto('/SignalRecord');
  await expect(page.getByRole('heading', { name: 'Signal record' })).toBeVisible();
  await expect(page.locator('.empty-state')).toContainText('No signal and no check has been recorded yet');
});
