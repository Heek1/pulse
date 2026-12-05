import { expect, test } from "@playwright/test";
import { signIn } from "./sign-in";

/** The dashboard is keyboard-first: ⌘K (Ctrl K) jumps anywhere without the mouse. */

test("the command palette jumps to a page from the keyboard", async ({ page }) => {
  await signIn(page, "monalisa");
  const palette = page.getByRole("dialog", { name: "Jump to" });
  const search = palette.getByRole("combobox", { name: "Search pages and projects, or ask about traces" });
  const options = palette.getByRole("option");

  await test.step("Ctrl K opens it, ready to type", async () => {
    await page.keyboard.press("ControlOrMeta+K");
    await expect(palette).toBeVisible();
    await expect(search).toBeFocused();
    // Without a query the commands are grouped, this project's pages first.
    await expect(palette.getByRole("group", { name: "Pages" })).toBeVisible();
    await expect(options.first()).toContainText("Traces");
    await expect(options.first()).toHaveAttribute("aria-selected", "true");
  });

  await test.step("the arrow keys move the selection", async () => {
    await search.press("ArrowDown");
    await expect(options.nth(1)).toHaveAttribute("aria-selected", "true");
    await search.press("ArrowUp");
    await expect(options.first()).toHaveAttribute("aria-selected", "true");
  });

  await test.step("typing narrows the list and Enter opens the best match", async () => {
    await search.fill("mod");
    await expect(options.first()).toContainText("Models");
    await search.press("Enter");
    await expect(palette).toBeHidden();
    await expect(page).toHaveURL(/\/projects\/[^/]+\/models/);
    await expect(page.getByRole("heading", { level: 1, name: "Models" })).toBeVisible();
  });

  await test.step("a question shows what it was read as, and Enter asks it", async () => {
    await page.keyboard.press("ControlOrMeta+K");
    await search.fill("failed calls in the last hour");
    await expect(options.first()).toContainText("Ask Pulse: failed calls in the last hour");
    await expect(options.first()).toContainText("Failed");
    await expect(options.first()).toContainText("Last hour");
    await search.press("Enter");
    await expect(palette).toBeHidden();
    await expect(page).toHaveURL(/\/projects\/[^/]+\/ask\?q=failed/);
    await expect(page.getByRole("list", { name: "Filters" }).getByText("Failed")).toBeVisible();
  });

  await test.step("a query that matches nothing says so, and Escape closes it", async () => {
    await page.getByRole("button", { name: "Jump to a page or project" }).click();
    await expect(search).toBeFocused();
    await search.fill("zzzz");
    await expect(options).toHaveCount(0);
    await expect(palette.getByText("Nothing matches “zzzz”.")).toBeVisible();
    await search.press("Escape");
    await expect(palette).toBeHidden();
    await expect(page).toHaveURL(/\/ask/);
  });
});
