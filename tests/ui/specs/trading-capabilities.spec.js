import { expect, test } from "@playwright/test";
import { signIn } from "./sign-in.js";

const ownedLists=new WeakMap();
test.beforeEach(async({page},testInfo)=>{
  await signIn(page);
  const id=await page.evaluate(async name=>{
    const created=await window.tradingFlowFetch('/api/v1/wishlists',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({name,isDefault:true})});
    if(!created.ok)throw Error('Owned fixture creation failed');const list=await created.json();
    const added=await window.tradingFlowFetch('/api/v1/wishlists/bulk',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({commandId:crypto.randomUUID(),operation:'add',targetId:list.id,tickers:Array.from({length:25},(_,i)=>'T'+i.toString().padStart(2,'0'))})});
    if(!added.ok)throw Error('Owned fixture membership failed');return list.id;
  },'Capability fixture '+testInfo.testId);
  ownedLists.set(page,id);
});
test.afterEach(async({page})=>{
  const id=ownedLists.get(page);if(!id)return;
  await page.goto('/Wishlists?env=paper');
  await page.evaluate(async id=>{const r=await window.tradingFlowFetch('/api/v1/wishlists/'+id,{method:'DELETE'});if(!r.ok)throw Error('Owned fixture cleanup failed');},id);
});

/**
 * Covers the capability work: environment separation, desk filtering and sorting,
 * bulk group membership, the news hub, earnings filters, and the audit funnel.
 *
  await page.goto("/Desk");
  // The first option is "All wishlists" (empty value); the first real list follows it.
  return page.locator('#WishlistSelect option:not([value=""])').first().getAttribute("value");
}

/** The wishlist id the management screen is currently showing. */
async function managedWishlistId(page) {
  await page.goto("/Wishlists");
  return page.locator('input[name="TargetWishlistId"]').first().getAttribute("value");
}

test.describe("trading environment separation", () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page);
  });

  test("paper is the default and live is locked with its promotion gates named", async ({ page }) => {
    await page.goto("/Desk");
    await expect(page.locator("html")).toHaveAttribute("data-environment", "paper");
    // Exactly one environment is shown; the system menu names live as locked.
    await expect(page.locator(".env-badge")).toHaveCount(1);
    await expect(page.locator(".env-badge")).toHaveText("PAPER");
    await expect(page.locator(".system-menu-panel")).toContainText("LIVE locked");

    await page.goto("/Desk?env=live");
    await expect(page.locator("html")).toHaveAttribute("data-environment", "live");
    await expect(page.locator(".environment-lock")).toBeVisible();
    await expect(page.locator(".environment-lock")).toContainText("Outstanding gates");
  });

  test("a locked environment renders no order control anywhere in the document", async ({ page }) => {
    for (const route of ["/Desk?env=live", "/OrderTicket?env=live&ticker=AAPL", "/Orders?env=live&ticker=AAPL"]) {
      await page.goto(route);
      // Fail closed: the controls are absent, not merely disabled. Scoped to the
      // page body - the shared chrome's sign-out form is not an order control,
      // and it is present on every authenticated screen.
      await expect(page.locator('[data-order-confirm], [data-replacement-order], #ReplacementCancel')).toHaveCount(0);
      await expect(page.locator("main form[method='post']")).toHaveCount(0);
    }
  });

  test("no screen hardcodes an environment label", async ({ page }) => {
    await page.goto("/Desk?env=live");
    await expect(page.locator(".env-badge.env-live")).toHaveText("LIVE");
  });
});

test.describe("group membership", () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page);
  });

  test("symbols can be added in bulk and selected in bulk", async ({ page }) => {
    const id = await managedWishlistId(page);
    test.skip(!id, "No wishlist exists in this environment.");

    await page.goto(`/Wishlists?id=${id}`);
    await expect(page.locator("#BulkTickers")).toBeVisible();
    await expect(page.locator("[data-bulk-toggle-all]")).toBeVisible();

    // The action bar stays hidden until something is selected.
    await expect(page.locator("[data-bulk-bar]")).toBeHidden();
    const rows = page.locator("[data-bulk-item]");
    if (await rows.count() > 0) {
      await rows.first().check();
      await expect(page.locator("[data-bulk-bar]")).toBeVisible();
      await expect(page.locator("[data-bulk-count]")).toHaveText("1");
    }
  });

  test("the management table no longer renders one form per row", async ({ page }) => {
    const id = await managedWishlistId(page);
    test.skip(!id, "No wishlist exists in this environment.");

    await page.goto(`/Wishlists?id=${id}`);
    const rowCount = await page.locator("[data-bulk-item]").count();
    const visibleForms = await page.locator("form:not([hidden])").count();
    if (rowCount > 3) {
      expect(visibleForms).toBeLessThan(rowCount);
    }
  });
});

test.describe("news hub", () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page);
  });

  test("exposes every filter dimension the news record carries", async ({ page }) => {
    await page.goto("/News");
    await page.locator('.news-more-filters > summary').click();
    for (const id of ["#Hours", "#GroupId", "#Ticker", "#Provider", "#Sentiment", "#Search"]) {
      await expect(page.locator(id)).toBeVisible();
    }
    await expect(page.locator('input[name="linkedOnly"]')).toHaveCount(1);
  });

  test("filters round-trip through the URL", async ({ page }) => {
    await page.goto("/News?hours=24&sentiment=positive&search=earnings");
    await expect(page.locator("#Hours")).toHaveValue("24");
    await expect(page.locator("#Sentiment")).toHaveValue("positive");
    await expect(page.locator("#Search")).toHaveValue("earnings");
  });
});

test.describe("earnings calendar", () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page);
  });

  // Secondary filters start collapsed while result assessment remains directly available.
  test("exposes date presets, result, and essential refinement controls", async ({ page }) => {
    await page.goto("/Earnings");
    await expect(page.locator("#earnings-assessment-filters")).toBeVisible();
    await expect(page.locator("#earnings-date-scope button")).toHaveText(["Yesterday · Post-market", "Today", "Next reporting day", "This week · NY"]);
    await expect(page.locator("#earnings-from, #earnings-to, #earnings-advanced")).toHaveCount(0);
    await page.locator(".market-more-filters > summary").click();
    await expect(page.locator("#earnings-from, #earnings-to, #earnings-advanced")).toHaveCount(0);
    await expect(page.locator("#earnings-session-filters")).toBeVisible();
    await expect(page.locator("#earnings-cap-filters")).toBeVisible();
    await expect(page.locator("#earnings-sector")).toBeVisible();
    await expect(page.locator("#earnings-assessment-filters button")).not.toHaveCount(0);
    await expect(page.locator("#earnings-has-news")).toBeVisible();
    await expect(page.locator("#earnings-min-surprise")).toBeVisible();
    await expect(page.locator("#earnings-sort")).toBeVisible();
  });

  test("the three counted attention lanes are the top of the screen", async ({ page }) => {
    await page.goto("/Earnings");
    const lanes = page.locator("#earnings-lanes [data-lane]");
    await expect(lanes).toHaveCount(3);

    // Each lane states its own rule, so a count can be argued with rather than
    // taken on trust.
    await expect(lanes.nth(0)).toContainText("pre-release reference high");
    await expect(lanes.nth(1)).toContainText("next half hour");
    await expect(lanes.nth(2)).toContainText("Open positions");

    // A lane is a filter, and it toggles.
    await expect(lanes.first()).toHaveAttribute("aria-pressed", "false");
    await lanes.first().click();
    await expect(lanes.first()).toHaveAttribute("aria-pressed", "true");
    await lanes.first().click();
    await expect(lanes.first()).toHaveAttribute("aria-pressed", "false");
  });

  test("the monitor states that it is advisory and cannot route", async ({ page }) => {
    await page.goto("/Earnings");
    // Not decoration: the monitor cannot place an order, so it says so rather
    // than leaving the absence of a button to imply it.
    await expect(page.locator(".earnings-monitor")).toContainText("Advisory only");
    await expect(page.locator("main form[method='post']")).toHaveCount(0);
    await expect(page.locator("main [data-order-confirm]")).toHaveCount(0);
  });
});

test.describe("backtest audit", () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page);
  });

  test("offers a decision funnel and a CSV export", async ({ page }) => {
    await page.goto("/Audit/ui-release-audit");
    await expect(page.getByRole("link", { name: "CSV", exact: true })).toBeVisible();
    // The funnel only renders when the run produced decisions.
    const funnel = page.locator(".audit-funnel");
    if (await funnel.isVisible()) {
      await expect(funnel.locator("li").first()).toContainText("Evaluated");
    }
  });

  test("the audit page carries no inline styling of its own", async ({ page }) => {
    await page.goto("/Audit/ui-release-audit");
    await expect(page.locator("style")).toHaveCount(0);
    await expect(page.locator("[style]")).toHaveCount(0);
  });
});

test.describe("order ticket breadth", () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page);
    await page.route("**/api/v1/orders/context", route => route.fulfill({contentType:"application/json",body:JSON.stringify({accountId:"fixture",operatorOverrideAllowed:true})}));
  });

  test("an entry stays a protected limit while an exit offers the wider set", async ({ page }) => {
    await page.goto("/OrderTicket?ticker=AAPL&side=buy");
    // A bracketed entry must not offer market or stop: that would drop the protection.
    await expect(page.locator("[name=orderType] option")).toHaveCount(1);
    await expect(page.locator("[name=stop]")).toBeVisible();

    await page.goto("/OrderTicket?ticker=AAPL&side=sell");
    await expect(page.locator("[data-order-entry-restriction]")).toHaveCount(0);
    await expect(page.locator("[name=orderType] option")).toHaveCount(4);
    await page.locator("[name=orderType]").selectOption("stop");
    await expect(page.locator("[name=trigger]")).toBeVisible();
    // An exit carries no bracket; protection belonged to the entry.
    await expect(page.locator("[name=stop]")).toBeHidden();
  });

  test("an uppercase side query keeps the entry warning on the default Buy ticket", async ({ page }) => {
    await page.goto("/OrderTicket?ticker=AAPL&side=SELL");
    await expect(page.locator("[data-order-entry-restriction]")).toContainText("New entries are paused");
    await expect(page.locator("#OrderWorkflowForm")).toBeVisible();
    await expect(page.locator("[name=side]")).toHaveValue("Buy");
    await expect(page.locator("[name=orderType] option")).toHaveCount(1);

    await page.goto("/OrderTicket?ticker=AAPL&side=sell&side=buy");
    await expect(page.locator("[data-order-entry-restriction]")).toHaveCount(0);
    await expect(page.locator("[name=side]")).toHaveValue("Sell");
  });

  test("time in force is selectable on both sides", async ({ page }) => {
    await page.goto("/OrderTicket?ticker=AAPL&side=sell");
    await expect(page.locator("[name=timeInForce] option")).toHaveCount(4);
  });

  test("a locked environment exposes no ticket form at all", async ({ page }) => {
    await page.goto("/OrderTicket?ticker=AAPL&side=sell&env=live");
    await expect(page.locator("[name=orderType]")).toHaveCount(0);
    await expect(page.locator('main button[type="submit"]')).toHaveCount(0);
  });
});

test.describe("order lifecycle controls", () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page);
  });

  test("orders exposes an actions column and hides it when the environment is locked", async ({ page }) => {
    await page.goto("/Orders");
    // The table only renders once the journal has orders; the empty state is valid.
    const headers = page.locator("table.orders-table thead th");
    if (await headers.count() > 0) {
      await expect(headers.filter({ hasText: "Client order" })).toHaveCount(1);
      await expect(headers.filter({ hasText: "Status" })).toHaveCount(1);
    } else {
      await expect(page.locator("[data-orders-empty]")).toBeVisible();
    }

    // A locked environment never renders a cancel control, with or without rows.
    await page.goto("/Orders?env=live");
    await expect(page.locator(".order-actions form")).toHaveCount(0);
  });
});

test.describe("strategy lab", () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page);
  });

  test("the page says that every listed strategy is research only", async ({ page }) => {
    await page.goto("/Backtests");
    await expect(page.getByRole("heading", { name: "Backtest Studio", level: 1 })).toBeVisible();
    await expect(page.locator(".lab-studio-title")).toContainText("All listed strategies are research only.");
    await expect(page.getByRole("button", { name: "Run Backtest", exact: true })).toBeEnabled();
  });

  test("an unselected or missing job does not acquire an integrated decision", async ({ page }) => {
    await page.goto("/Backtests");
    await expect(page.locator(".lab-studio-title .tag")).toHaveText("Research only");
    await expect(page.locator(".lab-studio-title")).not.toContainText(/RETAIN_RESEARCH|FAILED_GATE/);
    const missing = "190e84bf-1509-43c4-94b1-53d97d2e4cca";
    await page.goto("/Backtests?jobId=" + missing);
    await expect(page.getByRole("heading", { name: "Result unavailable", exact: true })).toBeVisible();
    await expect(page.getByText("No execution record was found for job " + missing, { exact: false })).toBeVisible();
    await expect(page.locator(".lab-studio-title")).not.toContainText(/RETAIN_RESEARCH|FAILED_GATE/);
  });
});

test.describe("audit depth", () => {
  test.beforeEach(async ({ page }) => {
    await signIn(page);
  });

  test("offers run comparison", async ({ page }) => {
    await page.goto("/Audit/ui-release-audit");
    await page.getByText("Compare against another run").click();
    await expect(page.locator("#CompareWith")).toBeVisible();
    await page.goto("/Audit/ui-release-audit?compareWith=does-not-exist");
    await expect(page.locator("#CompareWith")).toHaveValue("does-not-exist");
  });
});
