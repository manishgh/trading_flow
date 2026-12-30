import { expect, test } from "@playwright/test";
import { signIn } from "./sign-in.js";

// Use the real paper form with synthetic preview/start responses. A lost response keeps the same start command.
test("paper stocks are reviewed in the selected mode before confirmation", async ({ page }) => {
  await signIn(page);
  await page.goto("/Paper?paperExecutionMode=experiment");
  const path = "fixture.yaml";
  const preview = page.getByRole("button", { name: "Preview stocks", exact: true });
  // No strategy is authorized for paper runs in the test host; the form gets one so that its review and start steps can be exercised.
  await page.evaluate(value => {
    const choice = document.querySelector("#SelectedStrategyDropdown");
    choice.name = "SelectedStrategyPath"; choice.disabled = false; choice.replaceChildren(new Option("Fixture", value));
    document.querySelector('[data-paper-action="preview"]').disabled = false;
  }, path);
  const start = page.getByRole("button", { name: "Start strategy run", exact: true });
  const mode = page.getByLabel("Membership", { exact: true });
  const universeSnapshotId = "11111111-2222-3333-4444-555555555555";
  const contentSha256 = "f".repeat(64);
  const previews = [];
  const starts = [];
  await page.route("**/api/v1/catalog", route => route.fulfill({ json: {
    paperExperimentStrategies: [{ path, horizon: "swing", artifactStrategyId: "fixture", semanticVersion: "1.0.0", contentSha256 }]
  }}));
  await page.route("**/api/v1/universes/preview", route => {
    const body = route.request().postDataJSON();
    previews.push(body);
    return route.fulfill({ json: { universeSnapshotId, contentSha256, members: [{ symbol: "MSFT" }],
      paperMembership: { mode: body.paperMembershipMode, sources: [
        { sourceKind: "finviz", isBoundedObservation: true, normalizedQuery: "f=sh_relvol_o2", memberCount: 1 }
      ], strategyScreen: previews.length === 1 ? { status: "missing", refusalReason: "No verified screen for this session." } : { status: "verified",
        profileId: "fixture", sourceSessionDate: "2026-11-02", targetSessionDate: "2026-11-03", finvizCount: 1, memberCount: 1, completedAtUtc: "2026-11-02T22:00:00Z", eligibleSymbols: ["MSFT"] } } } });
  });
  await page.route("**/api/v1/paper/runs", route => {
    starts.push(route.request().postDataJSON());
    return starts.length === 1 ? route.abort("failed") : route.fulfill({ json: { jobId: universeSnapshotId, runName: "fixture", status: "queued" } });
  });

  await expect(mode).toHaveValue("fixed_at_launch");
  await expect(start).toBeHidden();
  await page.getByRole("radio", { name: "Finviz screen", exact: true }).check();
  await page.locator("#ScreenerFilter").fill("Saved screen fixture");
  await preview.click();
  await expect(page.locator("[data-paper-stock-review]")).toContainText("Fixed at launch");
  // Without a verified strategy screen nothing can be started.
  await expect(page.locator("[data-paper-stock-review]")).toContainText("No verified screen for this session.");
  await mode.selectOption("refresh_selected_sources");
  await expect(start).toBeHidden();
  await preview.click();
  await expect(page.locator("[data-paper-stock-review]")).toContainText("Refresh selected sources");
  await expect(page.locator("[data-paper-stock-review]")).toContainText("bounded observation");
  expect(starts).toHaveLength(0);
  expect(previews).toHaveLength(2);
  await start.click();
  await expect(page.locator("[data-run-workflow-status]")).toContainText("Retry keeps the same command");
  await start.click();
  await expect(page.getByRole("link", { name: "Open run" })).toHaveAttribute("href", "/PaperJob/" + universeSnapshotId);
  expect(starts[1]).toEqual(starts[0]);
  expect(starts[0]).toMatchObject({ universeSnapshotId, universeContentSha256: contentSha256, paperMembershipMode: "refresh_selected_sources" });
});

