import { expect, test } from '@playwright/test';
import { signIn } from './sign-in.js';
import http from 'node:http';

/* The desk's short group list, its sorting and the marks of joined lists. The stocks are invented; each opened stream is recorded. */
const source = (key, name, group, extra = {}) => ({ key, name, group, description: name, isOnShortList: true, ...extra });
const sources = [
  source('group:market-predictor', 'Market Predictor', 'Market Predictor', { noStrategyCheck: 'Research lists: no strategy checks here.' }),
  source('wishlist:22222222-2222-2222-2222-222222222222', 'long', 'My groups'),
  source('group:minervini', 'Swing 2 · Minervini', 'Strategy lists'),
  source('all', 'All followed stocks', 'Overview', { isOnShortList: false }),
  source('saved:one', 'S&P leaders', 'Saved screens', { isOnShortList: false })
];
const strategy = { strategyId: 'fixture.selected', semanticVersion: '1.0.0', contentSha256: 'a'.repeat(64) };

function row(symbol, tags = [], volumeAgainstNormal = 0.42) {
  const now = new Date().toISOString(), day = new Intl.DateTimeFormat('en-CA', { timeZone: 'America/New_York' }).format(new Date());
  return {
    membership: { symbol, name: symbol, wishlists: [], tags }, quote: { midPrice: 200, bidPrice: 199.95, askPrice: 200.05, timestamp: now }, quoteFreshness: 'current',
    previousClose: { close: 198, sessionDate: '2026-09-24' }, technical: { atr: 4.2, relativeVolume: 1.3, timeframe: '1d', timestamp: '2026-09-25T20:00:00Z', dataFeed: 'sip' },
    observation: { state: 'ready', detail: '260 days' }, holding: null, holdingsKnown: true, volumeAgainstNormal,
    sessionVolume: { ticker: symbol, volume: 1250000, barTimestamp: now, sessionDate: day, asOfUtc: now, feed: 'sip' }, newsSentiment: null, news: []
  };
}

let server, url;
const buyer = { label: 'Automatic buyer: needs attention', tone: 'bad', detail: 'No sell check for ABNB: Market Predictor did not mention it.' };
const opened = [];
// Whether TSLA and AAPL have a bid and an ask far apart; only TSLA has a last trade.
let wide = false;
// The view before the open: one stock with news and a fund, one without news, one that is still being loaded.
const early = { label: 'Before the open of 29 Dec', tone: 'warn', detail: 'New York opens at 09:30, 15:30 in Berlin, in 58 min. 1 stocks are still being loaded.' };
const morning = {
  ABNB: { volume: '2.3×', volumeDetail: '400 shares from 04:00 until 08:30 New York.', fund: { label: 'XLY −0.4%', tone: 'bad', detail: 'XLY is the consumer fund.' },
    news: { headline: 'Airbnb raises its outlook for the year <b>', tone: 'good', when: 'since the last close', detail: 'Good news by its wording.' } },
  TSLA: { volume: '0.9×', volumeDetail: '90 shares', noNews: 'No clear news', news: null, fund: null },
  AAPL: { volume: '—', volumeDetail: 'The volume before the open is not known.', noNews: 'No clear news', news: null, fund: null }
};
test.beforeAll(async () => {
  server = http.createServer((request, response) => {
    const asked = new URL(request.url, 'http://fixture').searchParams, page = Number(asked.get('page') || 0);
    opened.push(Object.fromEntries(asked));
    // The server's order is not alphabetical, and the page must keep it.
    const rows = page === 0 ? [row('ABNB', ['held', 'Mid-cap']), row('TSLA', ['S&P 500'], 1.3), row('AAPL', [], null)] : [row('ZM'), row('CRWD')];
    if (wide) for (const stock of rows.slice(1)) Object.assign(stock.quote, { bidPrice: 180, askPrice: 240, midPrice: 210, isWide: true });
    if (wide) rows[1].lastTrade = { price: 199, tradedAtUtc: new Date().toISOString() };
    const isMorning = asked.get('sort') === 'morning';
    if (isMorning) for (const stock of rows) stock.morning = morning[stock.membership.symbol] ?? null;
    response.writeHead(200, { 'Content-Type': 'text/event-stream', 'Access-Control-Allow-Origin': '*' });
    response.write('event: snapshot\ndata: ' + JSON.stringify({
      selection: { source: sources.find(item => item.key === asked.get('source')), totalCount: 5, matchedCount: 5, page, pageCount: 2, screenedAtUtc: null, error: null, listNotice: null, sortedAtUtc: new Date().toISOString() },
      rows, account: { available: true, detail: '', holdings: [] }, news: [], newsCoverage: '', session: 'Regular', readAtUtc: new Date().toISOString(), feed: 'SIP', macroPosture: null, automaticBuyer: buyer, morning: isMorning ? early : null, prices: null
    }) + '\n\n');
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  url = 'http://127.0.0.1:' + server.address().port;
});
test.afterAll(async () => { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); });

/** Opens the desk with the invented lists; the last opened stream is the end of `opened`. */
async function openDesk(page, address = '/Desk', stocks = 3) {
  opened.length = 0;
  await page.route('**/api/desk/sources', route => route.fulfill({ json: sources }));
  await page.route('**/api/v1/desk/strategy-choices', route => route.fulfill({ json: [{ candidateRunId: null, strategy, name: 'Fixture', mode: 'current', runStartedAtUtc: null }] }));
  await page.addInitScript(target => {
    const Native = window.EventSource;
    window.EventSource = class extends Native { constructor(path, options) { super(path.startsWith('/api/desk/stream?') ? target + path : path, options); } };
  }, url);
  await signIn(page);
  await page.goto(address);
  await expect(page.locator('#watch-rows tr')).toHaveCount(stocks);
}
const last = () => opened.at(-1);
const names = page => page.locator('#watch-source option').allTextContents();

test('the group list is short, and its last entry shows the other lists', async ({ page }) => {
  await openDesk(page);
  expect(await names(page)).toEqual(['Market Predictor', 'long', 'Swing 2 · Minervini', 'Show all lists…']);
  expect(last().source).toBe('group:market-predictor');
  const streams = opened.length;
  await page.locator('#watch-source').selectOption('show-all-lists');
  await expect(page.locator('#watch-source option')).toHaveCount(5);
  // The open list stays as it is until another one is chosen.
  await expect(page.locator('#watch-source')).toHaveValue('group:market-predictor');
  expect(opened.length).toBe(streams);
  await page.locator('#watch-source').selectOption('saved:one');
  await expect.poll(() => last().source).toBe('saved:one');
});

test('a failed reading of the other lists keeps the open list and can be tried again', async ({ page }) => {
  await openDesk(page);
  await page.unroute('**/api/desk/sources');
  await page.route('**/api/desk/sources', route => route.fulfill({ status: 503, json: { message: 'Not now.' } }));
  await page.locator('#watch-source').selectOption('show-all-lists');
  await expect(page.locator('#watch-connection')).toContainText('Not now.');
  await expect(page.locator('#watch-source')).toHaveValue('group:market-predictor');
  await expect(page.locator('#watch-source option')).toHaveCount(4);
});

test('rows keep the server order and show marks and volume against a normal day', async ({ page }) => {
  await openDesk(page);
  await expect(page.locator('#watch-rows .watch-symbol-button')).toHaveText(['ABNB', 'TSLA', 'AAPL']);
  await expect(page.locator('tr[data-symbol=ABNB] .watch-list-tags')).toHaveText('held · Mid-cap');
  await expect(page.locator('tr[data-symbol=AAPL] .watch-list-tags')).toBeHidden();
  await expect(page.locator('tr[data-symbol=ABNB] .watch-rvol strong')).toHaveText('42%');
  await expect(page.locator('tr[data-symbol=TSLA] .watch-rvol strong')).toHaveText('130%');
  // A stock without a trade in the newest session shows no percentage; the tooltip says why.
  await expect(page.locator('tr[data-symbol=AAPL] .watch-rvol strong')).toHaveText('—');
  await expect(page.locator('tr[data-symbol=AAPL] .watch-rvol')).toHaveAttribute('title', /not compared/);
  for (const width of [390, 1000, 1440]) {
    await page.setViewportSize({ width, height: 900 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1)).toBe(true);
  }
});

test('with bid and ask far apart the last trade is shown and marked, and the buttons keep bid and ask', async ({ page }) => {
  wide = true;
  try {
    await openDesk(page);
    const price = page.locator('tr[data-symbol=TSLA] .watch-row-price');
    await expect(price).toHaveText(/^\$199\.00 ▲ \+0\.51%\s*last trade \d\d:\d\d$/);
    await expect(price).toHaveAttribute('title', /Last trade \$199\.00 at .* bid \$180\.00 · ask \$240\.00/);
    await expect(page.locator('tr[data-symbol=TSLA] [data-row-side=buy]')).toHaveText('Buy240.00');
    await expect(page.locator('tr[data-symbol=AAPL] .watch-row-price')).toHaveText(/no last trade$/);
    await expect(page.locator('tr[data-symbol=ABNB] .watch-price-kind')).toBeHidden();
    await page.locator('tr[data-symbol=TSLA] .watch-symbol-button').click();
    await expect(page.locator('#watch-mid')).toHaveText('$199.00');
    await expect(page.locator('#watch-prev-close')).toHaveText(/^▲ \+0\.51% · last trade \d\d:\d\d$/);
    for (const width of [390, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1)).toBe(true);
    }
  } finally { wide = false; }
});

test('the indicators under the chart show only name and value; why one is missing is in its tooltip', async ({ page }) => {
  await openDesk(page);
  const shown = await page.evaluate(() => {
    // A stand-in chart hands three indicators to the desk, as the real one does after each reading.
    let chart;
    const mount = window.TradingFlowStockChart.mount;
    window.TradingFlowStockChart.mount = (root, options) => { chart = options; return { setSymbol() {} }; };
    const panel = window.createDeskChartPanel({ el: id => document.getElementById('watch-' + id), getSelectedRow: () => null, shownPrice: () => null, usesLastTrade: () => false });
    panel.syncChart('ABNB');
    window.TradingFlowStockChart.mount = mount;
    const study = (label, interval, extra) => ({ token: label + interval, label, interval, slot: 0, onPrice: true, ...extra });
    chart.onStudies([study('EMA 21', '1d', { text: '$11.63', value: 11.63 }), study('SMA 50', '1h', { text: '$9.90', value: 9.9 }),
      study('SMA 200', '1d', { reason: 'A long sentence about missing candles.' })], 'ABNB', '5m');
    return [...document.querySelectorAll('#watch-study-pills .watch-ind-pill')].map(pill => [pill.textContent, pill.title]);
  });
  expect(shown.map(pill => pill[0])).toEqual(['EMA 21 $11.63', 'SMA 50 1h $9.90', 'SMA 200 —']);
  expect(shown[2][1]).toContain('A long sentence about missing candles.');
});

test('the desk says when the automatic buyer needs attention, also on a phone', async ({ page }) => {
  await openDesk(page);
  const line = page.locator('#watch-automatic-buyer');
  for (const width of [390, 1440]) {
    await page.setViewportSize({ width, height: 900 });
    await expect(line).toBeVisible();
    await expect(line).toHaveText(buyer.label + ' · ' + buyer.detail);
    await expect(line).toHaveAttribute('data-tone', 'bad');
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1)).toBe(true);
  }
});

test('pages keep one order until the list is sorted again', async ({ page }) => {
  await openDesk(page);
  const first = last();
  expect(first.sort).toBe('busy');
  await page.locator('#watch-next').click();
  await expect(page.locator('#watch-rows .watch-symbol-button')).toHaveText(['ZM', 'CRWD']);
  expect(last().view).toBe(first.view);
  await page.locator('#watch-sort-again').click();
  await expect.poll(() => last().page).toBe('0');
  expect(last().view).not.toBe(first.view);
  const again = last().view;
  await page.locator('#watch-sort').selectOption('change');
  await expect.poll(() => last().sort).toBe('change');
  expect(last().view).not.toBe(again);
});

test('returning to the desk finds the same order, page and stock', async ({ page }) => {
  await openDesk(page);
  await page.locator('#watch-next').click();
  await page.locator('tr[data-symbol=CRWD] .watch-symbol-button').click();
  const before = last();
  await page.goto('/News');
  await page.goto('/Desk');
  await expect(page.locator('#watch-symbol')).toHaveText('CRWD');
  expect(last()).toMatchObject({ view: before.view, page: '1', source: before.source });
});

test('a link without a list looks among all followed stocks', async ({ page }) => {
  await openDesk(page, '/Desk?search=AAPL', 1);
  expect(last()).toMatchObject({ source: 'all', search: 'AAPL' });
  await expect(page.locator('#watch-source')).toHaveValue('all');
});

test('a list without strategy checks says why and starts none', async ({ page }) => {
  const started = [];
  await page.route('**/api/v1/desk/strategy-assessments**', route => { started.push(route.request().url()); return route.fulfill({ status: 500, json: {} }); });
  await openDesk(page);
  await page.locator('#watch-strategy').selectOption('0');
  await expect(page.locator('#watch-strategy-status')).toContainText('no strategy checks here');
  await expect(page.locator('#watch-strategy-refresh')).toBeHidden();
  expect(started).toEqual([]);
});

test('the real server offers the strategy lists and the sorted stream', async ({ page }) => {
  await signIn(page);
  await page.goto('/Desk');
  await expect(page.locator('#watch-source option', { hasText: 'Intraday 1 · Opening range' })).toHaveCount(1);
  await page.locator('#watch-source').selectOption({ label: 'Intraday 1 · Opening range' });
  await expect(page.locator('#watch-rows .watch-symbol-button')).toHaveText(['QQQ', 'TQQQ']);
});

test('the view before the open shows news, sector fund and early volume, and leaves again', async ({ page }) => {
  await openDesk(page);
  const button = page.locator('#watch-morning'), table = page.locator('.watch-table');
  await expect(button).toHaveAttribute('aria-pressed', 'false');
  await expect(page.locator('#watch-morning-status')).toBeHidden();
  await button.click();
  await expect.poll(() => last().sort).toBe('morning');
  await expect(button).toHaveAttribute('aria-pressed', 'true');
  await expect(page.locator('#watch-morning-status')).toContainText('15:30 in Berlin, in 58 min');
  await expect(page.locator('#watch-trend-head')).toHaveText('News · sector fund');
  const first = table.locator('tr[data-symbol="ABNB"]');
  await expect(first.locator('.watch-morning-news')).toHaveText('Airbnb raises its outlook for the year <b>');
  await expect(first.locator('.watch-morning-foot')).toContainText('good · since the last close');
  await expect(first.locator('.watch-morning-fund')).toHaveText('XLY −0.4%');
  await expect(first.locator('.watch-rvol strong')).toHaveText('2.3×');
  await expect(first.locator('.watch-col-trade')).toBeHidden();
  await expect(table.locator('tr[data-symbol="TSLA"] .watch-morning-news')).toHaveText('No clear news');
  await expect(table.locator('tr[data-symbol="AAPL"] .watch-rvol strong')).toHaveText('—');
  // The chart's own order buttons stay, and the row still opens the stock.
  await first.click();
  await expect(page.locator('#watch-buy')).toBeVisible();
  await button.click();
  await expect.poll(() => last().sort).toBe('busy');
  await expect(page.locator('#watch-trend-head')).toHaveText('Indicators (day)');
  await expect(first.locator('.watch-trend-chip')).toHaveCount(3);
  await expect(first.locator('.watch-col-trade')).toBeVisible();
});
