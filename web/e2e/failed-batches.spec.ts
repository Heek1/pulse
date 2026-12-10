import { expect, test } from "@playwright/test";
import { signIn } from "./sign-in";

/**
 * Failed batches (docs/decisions/0041): a project's settings list the batches
 * the workers could not store, read from the API. A project whose batches were
 * all stored has none, and nothing to retry or delete. Making a batch fail takes
 * the workers three tries over minutes, so the API's own tests cover the rest.
 */

test("a project's settings show its failed batches, and none when everything was stored", async ({ page }) => {
  await signIn(page, "octocat");
  await page.getByRole("navigation", { name: "Project" }).getByRole("link", { name: "Settings" }).click();

  const section = page.locator("section").filter({ has: page.getByRole("heading", { level: 2, name: "Failed batches" }) });
  await expect(section).toContainText("never what was in it");
  await expect(section.getByText(/^No failed batches\./)).toBeVisible();
  await expect(section.getByRole("button", { name: "Retry all" })).toHaveCount(0);
  await expect(section.getByRole("button", { name: "Delete all" })).toHaveCount(0);
  await expect(page.getByText(/retrying and deleting failed batches/)).toBeVisible();
});
