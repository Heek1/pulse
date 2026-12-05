import { expect, type Page } from "@playwright/test";

/**
 * Signs in through the fake GitHub (deploy/docker-compose.fake-github.yml) as
 * one of its users: octocat, hubot or monalisa.
 */
export async function signIn(page: Page, login: string) {
  await page.goto("/");
  await expect(page).toHaveURL(/\/sign-in/);
  await page.getByRole("link", { name: "Sign in with GitHub" }).click();
  // The fake GitHub lists its users; a real one would ask to authorise the app.
  await page.getByRole("link", { name: `Sign in as ${login}` }).click();
  // A new user gets an organisation with a "Default" project, which the dashboard opens.
  await expect(page).toHaveURL(/\/projects\/[^/]+\/traces/);
}
