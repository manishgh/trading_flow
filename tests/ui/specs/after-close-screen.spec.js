import { expect, test } from "@playwright/test";
import { signIn } from "./sign-in.js";

test("the isolated Paper host refuses a manual after-close screen and shows no verified evidence", async ({ page }) => {
  await signIn(page);
  await page.goto("/Paper");

  const screen = page.getByRole("region", { name: "After-close strategy screen" });
  await expect(screen).toContainText("Scheduled capture is disabled in UI fixtures.");
  await expect(screen).toContainText("No after-close Finviz and Alpaca screen has been saved.");

  await screen.getByRole("button", { name: "Run screen now" }).click();
  await expect(screen).toContainText("Last attempt:");
  await expect(screen).toContainText("refused: Scheduled capture is disabled in UI fixtures.");
  await expect(screen).toContainText("No after-close Finviz and Alpaca screen has been saved.");
  await expect(screen.getByRole("table")).toHaveCount(0);
});
