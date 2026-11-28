import type { Browser } from '@playwright/test';
import { gameToken, grantRoles, makeAccount, register } from './stack';

/**
 * The identity a journey spec uses for its `/api/dev/**` preparation, kept separate from the player it walks with.
 *
 * The dev group requires `admin.debug` in every environment, so a spec can no longer prepare through the gameplay
 * account's own token: that account is an ordinary player, and granting it `Developer` to make a test setup work
 * would hand every journey character character-moving tooling — the exact bypass the gate removes. This helper
 * registers a throwaway account in its own browser context, gives it the seeded `Developer` role (which carries
 * `admin.debug`), and hands the caller only that account's token.
 *
 * Stack specs only: it registers a real account through the real form and writes the Identity role join table, so
 * it needs the isolated stack (`E2E_STACK=1`) and cannot run in a stack-free spec.
 */

/** The role whose seeded permissions include `admin.debug` (`Veldrath.Server/Features/Auth/Roles.cs`). */
const DEV_ROLE = 'Developer';

/**
 * Runs `use` with a game token that holds `admin.debug`, minted for a dedicated setup account.
 *
 * The account lives in a fresh browser context so the gameplay page's sessions, and the dev account's, never
 * collide; the context is always closed, including when `use` throws or asserts.
 *
 * @param browser Playwright's browser, used to register and sign in the setup account.
 * @param use Receives the setup account's bearer token. Call the dev endpoints here and nowhere else.
 * @returns Whatever `use` returns.
 */
export async function withDevSetupToken<T>(
	browser: Browser,
	use: (token: string) => Promise<T>
): Promise<T> {
	const context = await browser.newContext();

	try {
		const page = await context.newPage();
		const account = makeAccount('e2edev');
		await register(page, account);

		// The first token is what makes the server provision the Identity row the role grant joins to; the
		// second one is resolved after the grant, so the enrichment picks the role's permissions up.
		await gameToken(page);
		await grantRoles(account.username, [DEV_ROLE]);

		return await use(await gameToken(page));
	} finally {
		await context.close();
	}
}
