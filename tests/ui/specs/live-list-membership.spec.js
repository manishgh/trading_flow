import { expect, test } from "@playwright/test";
import path from "node:path";

const webRoot = path.resolve(process.cwd(), "../../src/TradingFlow.Web/wwwroot/js");

const order = (id, symbol) => ({
  runId: "10000000-0000-0000-0000-000000000001",
  clientOrderId: id,
  brokerOrderId: `broker-${id}`,
  strategyId: "swing-vcp-v4",
  symbol,
  side: "buy",
  orderType: "limit",
  timeInForce: "day",
  requestedQuantity: 10,
  limitPrice: 25.5,
  stopPrice: null,
  state: "Acked",
  createdAtUtc: "2026-09-06T10:00:00Z",
  updatedAtUtc: "2026-09-06T10:01:00Z",
  filledQuantity: 0,
  fillPrice: null,
  eventSource: "test"
});

const ordersDocument = `<!doctype html><html><body>
  <section data-orders-page data-filter="all">
    <div><strong class="metric-value">0</strong></div>
    <div><strong class="metric-value">0</strong></div>
    <div><strong class="metric-value">0</strong></div>
    <div><strong class="metric-value">0</strong></div>
    <div><strong class="metric-value">0</strong></div>
  </section>
  <div class="orders-body">
    <p id="OrdersConnection" data-state="live"></p>
    <p class="orders-footnote">Order journal</p>
  </div>
</body></html>`;

async function preserveFocusAndScroll(page, refresh) {
  const region = page.locator(".table-scroll");
  await region.focus();
  await page.evaluate(() => {
    document.body.style.minHeight = "3000px";
    window.scrollTo(0, 400);
    window.__membershipDocument = "same-document";
  });
  const before = await page.evaluate(() => window.scrollY);

  await refresh();

  await expect(region).toBeFocused();
  expect(await page.evaluate(() => window.scrollY)).toBe(before);
  expect(await page.evaluate(() => window.__membershipDocument)).toBe("same-document");
}

test.describe("incremental live-list membership", () => {
  test("orders add and remove rows without a document reload", async ({ page }) => {
    let payload = [order("order-a", "AAPL")];
    await page.route("http://tradingflow.test/**", route => {
      const url = new URL(route.request().url());
      if (url.pathname === "/api/v1/orders") return route.fulfill({ json: payload });
      return route.fulfill({ contentType: "text/html", body: ordersDocument });
    });
    await page.goto("http://tradingflow.test/Orders");
    await page.addScriptTag({ path: path.join(webRoot, "api-client.js") });
    await page.addScriptTag({ path: path.join(webRoot, "orders.js") });

    await expect(page.locator('[data-client-order-id="order-a"]')).toContainText("AAPL");
    // A row added in place links into the rail ticket and carries the live Last cell.
    await expect(page.locator('[data-client-order-id="order-a"] a.order-symbol')).toHaveAttribute("href", /\/Orders\?ticker=AAPL/);
    await expect(page.locator('[data-quote-row="AAPL"] [data-quote-field="mid"]')).toHaveCount(1);
    payload = [order("order-b", "MSFT")];

    await preserveFocusAndScroll(page, async () => {
      await page.locator("[data-orders-page]").evaluate(element =>
        element.dispatchEvent(new Event("tradingflow:refresh")));
      await expect(page.locator('[data-client-order-id="order-b"]')).toContainText("MSFT");
    });

    await expect(page.locator('[data-client-order-id="order-a"]')).toHaveCount(0);
  });
});
