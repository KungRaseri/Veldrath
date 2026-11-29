import { describe, expect, it } from 'vitest';
import { readRepoFile, stripComments } from '#lib/testing/source';
import { Permissions } from '#lib/server/access';

/**
 * RBAC permission mirror parity.
 *
 * `web/client/src/lib/server/access.ts` restates the permission strings
 * `Veldrath.Server/Features/Auth/Permissions.cs` declares, because the browser has to name a
 * permission to gate a page or build a form. Nothing generates one side from the other, so the
 * mirror drifted: the account page builds its grant dropdown from `Object.values(Permissions)`,
 * which silently capped what a role manager could hand out, and `hasPermission()` could not gate
 * on the rest at all.
 *
 * Both sides are read here rather than compared against a hand-written list — an expected list
 * would drift exactly like the mirror did. The server file supplies the declarations; the mirror is
 * the module the app actually ships, so a missing constant fails here instead of in a dropdown.
 */

/** The canonical declarations, as C#. */
const SERVER_PERMISSIONS = 'Veldrath.Server/Features/Auth/Permissions.cs';

/** The page whose grant dropdown lists `Object.values(Permissions)`. */
const ACCOUNT_PAGE = 'web/client/src/routes/(admin)/admin/users/[id]/+page.server.ts';

/**
 * Permissions deliberately left out of the web mirror, each with the reason.
 *
 * Empty, and that is a decision rather than an omission: every declared permission belongs in the
 * mirror, because the web can only gate on or grant what it can name. `admin.debug` is the one
 * worth arguing about, since it unlocks the `/api/dev/**` tooling — but the server lets any
 * `admin.roles` holder grant it to *another* account (`Permissions.AuthorityWidening` only refuses
 * a self-directed grant), and the dev endpoints refuse to serve outside the Development and Test
 * environments, so hiding it from the console would refuse a grant the API accepts rather than
 * protect anything.
 *
 * An entry here must still name a declared permission and carry a reason, so an exemption cannot
 * rot into a blanket one.
 */
const EXCLUDED: ReadonlyArray<{ name: string; reason: string }> = [];

/** `name → value` for every `public const string Name = "value";` in the server file. */
function serverPermissions(): Map<string, string> {
	const source = stripComments(readRepoFile(SERVER_PERMISSIONS));
	const permissions = new Map<string, string>();

	for (const [, name, value] of source.matchAll(
		/\bpublic\s+const\s+string\s+(\w+)\s*=\s*"([^"]+)"/g
	)) {
		permissions.set(name, value);
	}

	return permissions;
}

describe('permission mirror parity', () => {
	const server = serverPermissions();
	const mirror = new Map<string, string>(Object.entries(Permissions));

	it('reads the declarations and the mirror', () => {
		expect(server.size).toBeGreaterThanOrEqual(16);
		expect(server.get('BanPlayers')).toBe('players.ban');
		expect(mirror.get('BanPlayers')).toBe('players.ban');
	});

	it('declares every server permission in the web mirror under the same name', () => {
		const missing = [...server]
			.filter(([name]) => !mirror.has(name) && !EXCLUDED.some((rule) => rule.name === name))
			.map(([name, value]) => `${name} = "${value}"`);

		expect(
			missing,
			'a permission the server enforces but the web mirror cannot name: the grant dropdown ' +
				'built from Object.values(Permissions) cannot offer it and hasPermission() cannot gate ' +
				'on it. Add the constant to the mirror in web/client/src/lib/server/access.ts, or list ' +
				'it in EXCLUDED with the reason it must stay out of the console:'
		).toEqual([]);
	});

	it('spells each mirrored permission the way the server does', () => {
		const drifted = [...server]
			.filter(([name, value]) => mirror.has(name) && mirror.get(name) !== value)
			.map(([name, value]) => `${name}: server "${value}" vs web "${mirror.get(name)}"`);

		expect(
			drifted,
			'a permission string the API rejects but the web offers (or the reverse): the two sides ' +
				'must compare equal, character for character:'
		).toEqual([]);
	});

	it('mirrors no permission the server does not declare', () => {
		const declared = new Set(server.values());
		const extra = [...mirror]
			.filter(([, value]) => !declared.has(value))
			.map(([name, value]) => `${name} = "${value}"`);

		expect(
			extra,
			'a constant the web can name but the server never accepts: granting it fails with a 400 ' +
				'and a gate on it can never pass. Remove it, or add it to Permissions.cs first:'
		).toEqual([]);
	});

	it('builds the grant dropdown from the whole mirror', () => {
		const source = stripComments(readRepoFile(ACCOUNT_PAGE));

		expect(
			source,
			'the account page must offer the complete mirror, so a second hand-written subset ' +
				'cannot reintroduce the drift this suite exists to catch:'
		).toMatch(/allPermissions:\s*Object\.values\(Permissions\)/);
	});

	it('keeps every exclusion pointing at a declared permission, with a reason', () => {
		const stale = EXCLUDED.filter((rule) => !server.has(rule.name)).map((rule) => rule.name);
		const unexplained = EXCLUDED.filter((rule) => rule.reason.trim().length < 40).map(
			(rule) => rule.name
		);

		expect(stale, 'an exclusion names a permission the server no longer declares:').toEqual([]);
		expect(unexplained, 'every exclusion carries the reason it is excluded:').toEqual([]);
	});
});
