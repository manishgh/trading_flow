import { expect, test } from '@playwright/test';
import { signIn } from './sign-in.js';

/* Market Predictor's display-only predictions on Earnings, Desk and Stock groups. The answers are invented. */
const line = (title, headline) => ({ title, headline, detail: 'Data from 22 Dec.', trust: 'Not proven.' });
const stock = (ticker, reportDate) => ({
  ticker,
  badges: [{ label: 'Mid-cap 12/480', tone: 'good', detail: 'Display only, not an order signal.' }],
  lines: [line('Mid-cap model', 'Rank 12 of 480'), line('S&P 500 momentum', 'Not covered'), line('Next earnings move', '±6.9%'), line('General outlook', '−15.2% to +15.9%')],
  earnings: { status: 'predicted', reportDate, reportDateLabel: reportDate ? '5 Jan' : null, summary: 'Expected move ±6.9% · up or down: coin toss', detail: 'Display only.' }
});

/** Answers the page's prediction reads; returns the list of asked tickers per request. */
async function predictions(page, answer) {
  const asked = [];
  await page.route('**/api/stock-predictions?*', route => {
    const tickers = new URL(route.request().url()).searchParams.get('tickers').split(',');
    asked.push(tickers);
    return route.fulfill({ json: answer(tickers) });
  });
  return asked;
}
const available = stocks => ({ status: 'available', reason: null, stocks });
const stopped = () => ({ status: 'unavailable', reason: 'Market Predictor could not be reached (connection failed).', stocks: [] });

function event(ticker, extra = {}) {
  return { id: ticker, ticker, companyName: ticker, dayGroup: 'today', scheduledAtUtc: '2027-01-05T21:30:00Z', releaseWindowLabel: 'After close',
    provider: 'finviz', epsOutcome: 'pending', isReported: false, firstResultSignAtUtc: null, ...extra };
}
async function earnings(page, items) {
  await page.route('**/api/earnings/today-next-business-day?*', route => route.fulfill({ json: {
    generatedAtUtc: '2027-01-05T12:00:00Z', monitoringActive: true, monitoringIntervalSeconds: 60, newsWindowLabel: 'Window',
    nextBusinessDateLabel: '6 Jan', filters: { sessions: [], marketCaps: [], sectors: [] }, news: [], items, totalMatching: items.length,
    status: { state: 'ready', detail: '', nextAction: '', windowCovered: true } } }));
}
const card = (page, ticker) => page.locator('.earnings-event').filter({ has: page.getByRole('heading', { name: ticker, exact: true }) });

test('earnings cards show the expected move only for the report it was made for', async ({ page }) => {
  const asked = await predictions(page, () => available([stock('SAME', '2027-01-05'), stock('OTHER', '2027-02-09'), stock('UNKNOWN', null), stock('DONE', '2027-04-06')]));
  await earnings(page, [event('SAME'), event('OTHER'), event('UNKNOWN'), event('DONE', { firstResultSignAtUtc: '2027-01-05T21:31:00Z' })]);
  await page.goto('/Earnings');
  await expect(card(page, 'SAME').locator('.earnings-expected')).toHaveText('Expected move ±6.9% · up or down: coin toss');
  await expect(card(page, 'OTHER').locator('.earnings-expected')).toContainText('made for a report on 5 Jan, not this card\'s date');
  await expect(card(page, 'UNKNOWN').locator('.earnings-expected')).toContainText('no report date yet');
  await expect(card(page, 'DONE')).toBeVisible();
  await expect(card(page, 'DONE').locator('.earnings-expected')).toHaveCount(0);
  // The page polls every ten seconds, but a stock is asked for once in five minutes.
  await page.waitForTimeout(11_000);
  expect(asked).toHaveLength(1);
});

test('a prediction that arrives later changes one line and leaves the focus on the card', async ({ page }) => {
  let release; const gate = new Promise(resolve => { release = resolve; });
  await page.route('**/api/stock-predictions?*', async route => { await gate; await route.fulfill({ json: available([stock('SAME', '2027-01-05')]) }); });
  await earnings(page, [event('SAME')]);
  await page.goto('/Earnings');
  const link = card(page, 'SAME').getByRole('link', { name: 'Inspect on desk' });
  await link.focus();
  release();
  await expect(card(page, 'SAME').locator('.earnings-expected')).toBeVisible();
  await expect(link).toBeFocused();
});

test('earnings cards stay usable and say why when Market Predictor is down', async ({ page }) => {
  await predictions(page, stopped);
  await earnings(page, [event('SAME')]);
  await page.goto('/Earnings');
  await expect(card(page, 'SAME').locator('.earnings-expected')).toContainText('could not be reached');
  await expect(card(page, 'SAME').getByRole('link', { name: 'Inspect on desk' })).toBeVisible();
});

test('after a failure no card keeps numbers older than five minutes, also beyond the first 100 stocks', async ({ page }) => {
  await page.clock.install();
  let working = true;
  await predictions(page, tickers => working ? available(tickers.map(ticker => stock(ticker, '2027-01-05'))) : stopped());
  await earnings(page, Array.from({ length: 150 }, (_, number) => event(`T${number}`)));
  await page.goto('/Earnings');
  await expect(card(page, 'T149').locator('.earnings-expected')).toContainText('Expected move');
  working = false;
  await page.clock.fastForward('06:00');
  await expect(card(page, 'T0').locator('.earnings-expected')).toContainText('could not be reached');
  await expect(card(page, 'T149').locator('.earnings-expected')).toContainText('could not be reached');
});

test('stock groups list the predictions in their own column', async ({ page }) => {
  await signIn(page);
  await page.goto('/Wishlists');
  await page.locator('#CreateWishlistName').fill(`Predictions ${Date.now()}`);
  await page.getByRole('button', { name: 'Add new', exact: true }).click();
  await predictions(page, () => available([stock('AMD', null)]));
  await page.locator('#BulkTickers').fill('AMD BRK.B');
  await page.getByRole('button', { name: 'Add', exact: true }).click();
  await expect(page.locator('[data-prediction-ticker="AMD"] .prediction-badge')).toHaveText('Mid-cap 12/480');
  await expect(page.locator('td[data-prediction-ticker]').nth(1)).toHaveText('—');
  await expect(page.locator('[data-prediction-status]')).toBeHidden();
});

test('Desk shows badges per stock and all four predictions for the selected one', async ({ page }) => {
  const now = new Date().toISOString();
  const row = symbol => ({ membership: { symbol, name: symbol, wishlists: [] }, quote: { midPrice: 200, bidPrice: 199.95, askPrice: 200.05, timestamp: now }, news: [], holdingsKnown: true });
  const source = { key: 'all', name: 'All followed stocks', group: '', description: '' };
  await page.route('**/api/desk/sources', route => route.fulfill({ json: [source] }));
  await page.route('**/api/desk/stream?*', route => route.fulfill({ contentType: 'text/event-stream', body: 'event: snapshot\ndata: ' + JSON.stringify({
    selection: { source, totalCount: 2 }, rows: [row('BRK.B'), row('NVDA')], account: { available: true, detail: '', readAtUtc: now },
    news: [], newsCoverage: '', session: 'Regular', readAtUtc: now, feed: 'SIP' }) + '\n\n' }));
  await predictions(page, () => available([stock('BRK-B', null)]));
  await signIn(page);
  await page.goto('/Desk');
  await expect(page.locator('tr[data-symbol="BRK.B"] .prediction-badge')).toHaveText('Mid-cap 12/480');
  await expect(page.locator('tr[data-symbol="NVDA"] .prediction-badge')).toHaveCount(0);
  await expect(page.locator('#watch-predictions .prediction-line')).toHaveCount(4);
  await expect(page.locator('#watch-predictions')).toContainText('Not proven.');
  await page.locator('tr[data-symbol="NVDA"] .watch-symbol-button').click();
  await expect(page.locator('#watch-predictions-block')).toBeHidden();
});
