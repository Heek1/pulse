import { randomBytes } from "node:crypto";
import { expect, test } from "@playwright/test";
import { signIn } from "./sign-in";

/**
 * The audit log (docs/decisions/0024): changes made in the dashboard are in
 * the organisation's hash chain, and checking the chain says it is intact.
 */

test("key changes are in the audit log, and its chain checks out", async ({ page }) => {
  await signIn(page, "octocat");
  const project = page.getByRole("navigation", { name: "Project" });
  const keyName = `audit ${randomBytes(3).toString("hex")}`;

  await test.step("create a key and revoke it", async () => {
    await project.getByRole("link", { name: "Settings" }).click();
    await page.getByRole("button", { name: "Create key" }).click();
    const created = page.getByRole("dialog", { name: "New API key" });
    await created.getByLabel("Name").fill(keyName);
    await created.getByRole("button", { name: "Create key" }).click();
    await created.getByRole("button", { name: "Done" }).click();

    await page.getByRole("button", { name: `Revoke ${keyName}` }).click();
    await page.getByRole("dialog", { name: "Revoke this key?" }).getByRole("button", { name: "Revoke key" }).click();
    await expect(page.getByText(`Key ${keyName} revoked.`)).toBeVisible();
  });

  const log = page.getByRole("list", { name: "Audit log, newest first" });

  await test.step("the audit log shows both, newest first", async () => {
    await page.getByRole("link", { name: /^audit log of / }).click();
    await expect(page.getByRole("heading", { level: 2, name: "Audit log" })).toBeVisible();
    const entries = log.getByRole("listitem");
    await expect(entries.first()).toContainText(`Revoked the key “${keyName}”`);
    await expect(entries.nth(1)).toContainText(`Created the key “${keyName}”`);
    await expect(entries.first()).toContainText("@octocat");
    // A new user's organisation and first project were recorded when they signed up.
    await expect(log.getByText(/^Created the organisation “/)).toBeVisible();
    await expect(log.getByText(/^Created the project “Default”/)).toBeVisible();
  });

  await test.step("verifying the chain finds it intact", async () => {
    await page.getByRole("button", { name: "Verify the chain" }).click();
    const result = page.getByRole("status").filter({ hasText: "Audit chain intact" });
    await expect(result).toContainText(/\d+ entries checked, from the first to the newest/);
    await expect(log.getByRole("listitem").first()).toContainText("Intact.");

    // A second check compares the chain with the newest hash this browser saw.
    await page.getByRole("button", { name: "Verify the chain" }).click();
    await expect(result).toContainText(/This browser last checked the chain on .+, and that entry is unchanged\./);
  });
});
