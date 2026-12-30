import { expect, test } from '@playwright/test';
import { signIn } from './sign-in.js';

// Streamlined 5-workspace navigation works cleanly across mobile, tablet (64px rail), and desktop.
for (const width of [390, 1024, 1440]) {
  test('5-workspace navigation stays available without overflow at ' + width, async ({ page }, testInfo) => {
    await page.setViewportSize({ width, height: 900 });
    await signIn(page);
    await page.goto('/Desk');
    await expect(page).toHaveURL(/\/Desk/);

    const navigation = () => page.getByRole('navigation', { name: 'Primary navigation' });
    const destinations = [
      ['Desk', '/Desk'],
      ['Trading', '/Orders'],
      ['Research', '/Strategies'],
      ['Catalysts', '/Earnings'],
      ['System', '/Operations']
    ];

    for (const [name, path] of destinations) {
      const link = navigation().getByRole('link', { name, exact: true });
      await expect(link).toHaveAttribute('href', path);
      await link.click();
      await expect(navigation().getByRole('link', { name, exact: true })).toHaveAttribute('aria-current', 'page');
      await expect(navigation().locator('[aria-current="page"]')).toHaveCount(1);
      await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1)).toBeTruthy();
    }

    // Research sub-tabs link Strategies, Backtest Lab, and Decision Audit cleanly.
    await navigation().getByRole('link', { name: 'Research', exact: true }).click();
    const researchViews = page.getByRole('navigation', { name: 'Research views' });
    await expect(researchViews.getByRole('link')).toHaveText(['Strategies', 'Backtest Lab', 'Signal record', 'After bad news', 'Decision Audit']);
    await researchViews.getByRole('link', { name: 'Backtest Lab', exact: true }).click();
    await expect(page).toHaveURL(/\/Backtests$/);
    await expect(navigation().getByRole('link', { name: 'Research', exact: true })).toHaveAttribute('aria-current', 'page');

    await page.goto('/Desk');
    await page.screenshot({ path: testInfo.outputPath('workspace-' + width + '.png'), fullPage: true });
  });
}

// Both shared layout variants send the brand to the desk from public market pages.
for (const signedIn of [false, true]) {
  test('News and Earnings brand opens Desk when ' + (signedIn ? 'signed in' : 'public'), async ({ page }) => {
    if (signedIn) await signIn(page);
    for (const source of ['/News', '/Earnings']) {
      await page.goto(source);
      const brand = page.getByRole('link', { name: 'TradingFlow', exact: true });
      await expect(brand).toHaveAttribute('href', '/Desk');
      await brand.click();
      if (signedIn) {
        await expect(page).toHaveURL(url => url.pathname === '/Desk');
      } else {
        await expect(page).toHaveURL(/\/Login\?/);
        expect(new URL(page.url()).searchParams.get('ReturnUrl')).toBe('/Desk');
      }
    }
  });
}
