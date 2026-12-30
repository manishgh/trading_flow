import { expect, test } from '@playwright/test';
import { signIn } from './sign-in.js';

/* The box on every page about news and price turns against held stocks. The answers are invented. */
const alert = (id, ticker, isSerious, title, headline) => ({ id, ticker, isSerious, title, headline, detail: 'This alert sends no order.', knownAtUtc: '2026-12-30T15:00:00Z' });
const news = alert('CASY|GuidanceCut|1', 'CASY', true, 'Guidance cut · 5 min', 'Caseys cuts its outlook');
const turn = alert('SF|short|average|20261229', 'SF', false, 'Price turned up, you are short', 'Daily close 101.00, above the 21-day average, 100.05, for the first time');

test('an alert stays until it is marked as seen, also after a reload, and a new one appears', async ({ page }) => {
  // Only a signed-in page has the box.
  await signIn(page);
  let alerts = [news, turn];
  await page.route('**/api/held-stock-alerts', route => route.fulfill({ json: { alerts, problem: null } }));
  await page.goto('/News');
  const box = page.locator('#HeldStockAlerts');
  await expect(box.locator('.held-alerts-line')).toHaveCount(2);
  await expect(box).toContainText('CASY Guidance cut · 5 min Caseys cuts its outlook');
  await expect(box.locator('[data-tone=bad]')).toHaveCount(1);
  await expect(box.getByRole('link', { name: 'Open chart for CASY' })).toBeVisible();
  // The box may not make the page wider than the screen.
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);

  await box.getByRole('button', { name: 'Seen: CASY Guidance cut · 5 min' }).click();
  await expect(box.locator('.held-alerts-line')).toHaveCount(1);
  alerts = [news, turn, alert('SF|good-news|2', 'SF', true, 'Good news, you are short', 'Stifel raises its outlook')];
  await page.reload();
  await expect(box.locator('.held-alerts-line')).toHaveCount(2);
  await expect(box).not.toContainText('CASY');
  await expect(box).toContainText('Stifel raises its outlook');

  await page.locator('#AlertToggle').click();
  await expect(box).toBeHidden();
  await page.locator('#AlertToggle').click();
  await expect(box).toBeVisible();
});

test('without anything to say the box is not shown, and a failed check says so', async ({ page }) => {
  // Only a signed-in page has the box.
  await signIn(page);
  let answer = { json: { alerts: [], problem: null } };
  let asked = 0;
  await page.route('**/api/held-stock-alerts', route => { asked++; return route.fulfill(answer); });
  await page.goto('/News');
  const box = page.locator('#HeldStockAlerts');
  await expect.poll(() => asked).toBe(1);
  await expect(box).toBeHidden();
  answer = { status: 503, body: '' };
  await page.reload();
  await expect(box).toContainText('Your stocks are not watched at the moment: the site answered HTTP 503.');
});
