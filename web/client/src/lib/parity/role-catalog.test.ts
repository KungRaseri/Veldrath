import { describe, expect, it } from 'vitest';
import { extractBracedBlock, matchAll, readRepoFile, stripComments } from '#lib/testing/source';
import { Permissions } from '#lib/server/access';
import { load } from '../../routes/(admin)/admin/roles/+page.server';

/**
 * Seeded-role catalogue parity.
 *
 * `/admin/roles` is the surface that explains who may do what, and it explains it from a static
 * catalogue the page builds by hand: `roleCatalog` in `+page.server.ts`. The authoritative mapping
 * is `Roles.DefaultPermissionsFor` in `Veldrath.Server/Features/Auth/Roles.cs`, which is what seeds
 * each Identity role's permission claims at startup.
 *
 * Nothing generates one side from the other, and nothing read the two together, so the catalogue
 * drifted: it told an operator that Moderators can ban (they cannot) and that GameMasters cannot
 * teleport, give items, run events, or suspend (they can). The server exposes no endpoint that
 * returns the seeded defaults per role — `/api/admin/roles/users/{id}` reports one account's
 * effective authority — so the C# source is the only comparison worth making.
 *
 * Both sides are read here: the server file supplies the mapping, and the page module is imported
 * and asked for the catalogue it actually hands the view. A hand-written expected list would drift
 * exactly like the catalogue did.
 */

/** Canonical role → default permissions, as C#. */
const SERVER_ROLES = 'Veldrath.Server/Features/Auth/Roles.cs';

/** Canonical permission declarations, as C#. */
const SERVER_PERMISSIONS = 'Veldrath.Server/Features/Auth/Permissions.cs';

/** The page that renders the catalogue. */
const ROLES_PAGE = 'web/client/src/routes/(admin)/admin/roles/+page.svelte';

/** `name → value` for every `public const string Name = "value";` in Permissions.cs. */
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

/**
 * `role → permission constants` out of `DefaultPermissionsFor`, as the C# names them.
 *
 * `Admin => Permissions.All` is expanded to every declared permission, which is what the server's
 * `Permissions.All` contains and what the page's `Object.values(Permissions)` must mirror.
 */
function serverRolePermissions(permissions: Map<string, string>): Map<string, string[]> {
	const source = stripComments(readRepoFile(SERVER_ROLES));
	const switchAt = source.indexOf('DefaultPermissionsFor');
	expect(switchAt, `${SERVER_ROLES} no longer declares DefaultPermissionsFor`).toBeGreaterThan(-1);

	const body = extractBracedBlock(source, source.indexOf('{', switchAt));
	expect(
		body,
		'DefaultPermissionsFor no longer ends its switch arms in a braced block'
	).toBeTruthy();

	const roles = new Map<string, string[]>();

	for (const [role, list] of matchAll(body!, /(\w+)\s*=>\s*\[([^\]]*)\]/g)) {
		if (role === '_') continue;
		roles.set(
			role,
			[...list.matchAll(/Permissions\.(\w+)/g)].map(([, name]) => name)
		);
	}

	for (const [role] of matchAll(body!, /(\w+)\s*=>\s*Permissions\.All\b/g)) {
		roles.set(role, [...permissions.keys()]);
	}

	return roles;
}

/** The catalogue `+page.server.ts` hands the view. */
async function pageCatalog(): Promise<
	{ name: string; description: string; permissions: string[] }[]
> {
	const data = await load({
		parent: async () => ({ access: { accountId: '', username: '', roles: [], permissions: [] } })
	} as never);

	return (data as { roles: { name: string; description: string; permissions: string[] }[] }).roles;
}

/**
 * What a role's description promises, as the permission each phrase names.
 *
 * The prose is what an operator reads first, so a description must not claim authority the role
 * does not hold — the Moderator entry said "ban" while the server granted no `players.ban`, and the
 * GameMaster entry promised teleport, give items and run events while the catalogue listed none of
 * them. `content` is deliberately absent: it is too vague to pick between `content.manage` and
 * `content.view`, and the permission list itself is compared exhaustively above.
 */
const CLAIMS: ReadonlyArray<{ phrase: RegExp; permission: string }> = [
	{ phrase: /\bban\b/, permission: Permissions.BanPlayers },
	{ phrase: /\bkick\b/, permission: Permissions.KickPlayers },
	{ phrase: /\bwarn/, permission: Permissions.WarnPlayers },
	{ phrase: /\bmute/, permission: Permissions.MutePlayers },
	{ phrase: /\bsuspend/, permission: Permissions.SuspendPlayers },
	{ phrase: /\bteleport/, permission: Permissions.TeleportPlayers },
	{ phrase: /\bgive items\b/, permission: Permissions.GiveItems },
	{ phrase: /\brun events\b/, permission: Permissions.RunEvents },
	{ phrase: /\bview players\b/, permission: Permissions.ViewPlayers },
	{ phrase: /\bannounce/, permission: Permissions.SendAnnouncements },
	{ phrase: /\bdebug/, permission: Permissions.DebugAccess },
	{ phrase: /\breview/, permission: Permissions.ReviewSubmissions },
	{ phrase: /\bmanage\b[^.;]*\bcontent\b/, permission: Permissions.ManageContent }
];

describe('seeded role catalogue parity', () => {
	it('reads a permission set for every declared role', async () => {
		const server = serverRolePermissions(serverPermissions());
		const page = await pageCatalog();

		expect([...server.keys()].sort()).toEqual(
			['Admin', 'ContentEditor', 'Curator', 'Developer', 'GameMaster', 'Moderator'].sort()
		);
		expect(server.get('Moderator')).toContain('KickPlayers');
		expect(page.map((role) => role.name).sort()).toEqual([...server.keys()].sort());
	});

	it('grants each role exactly the permissions Roles.DefaultPermissionsFor seeds', async () => {
		const permissions = serverPermissions();
		const server = serverRolePermissions(permissions);
		const page = new Map((await pageCatalog()).map((role) => [role.name, role.permissions]));

		const mismatches: string[] = [];

		for (const [role, constants] of server) {
			const expected = constants.map(
				(constant) =>
					permissions.get(constant) ??
					`?? ${constant} (declared in Roles.cs but not in Permissions.cs)`
			);
			const actual = page.get(role) ?? [];

			const missing = expected.filter((permission) => !actual.includes(permission));
			const extra = actual.filter((permission) => !expected.includes(permission));

			if (missing.length || extra.length) {
				mismatches.push(
					`${role}: ` +
						[
							missing.length ? `page misses ${missing.join(', ')}` : '',
							extra.length ? `page adds ${extra.join(', ')}` : ''
						]
							.filter(Boolean)
							.join('; ')
				);
			}
		}

		expect(
			mismatches,
			'the roles page documents authority the server does not grant (or hides authority it ' +
				'does). The catalogue in web/client/src/routes/(admin)/admin/roles/+page.server.ts must ' +
				'equal Roles.DefaultPermissionsFor in Veldrath.Server/Features/Auth/Roles.cs:'
		).toEqual([]);
	});

	it('renders the catalogue it was handed, without filtering it', () => {
		const source = stripComments(readRepoFile(ROLES_PAGE));

		expect(
			source,
			'the page must render each role’s permission list as handed to it; a filter here would ' +
				'hide part of the catalogue the parity test just verified:'
		).toMatch(/\{#each\s+role\.permissions\s+as\s+permission/);
	});

	it('does not have a description promise a permission its role lacks', async () => {
		const page = await pageCatalog();
		const lies: string[] = [];

		for (const role of page) {
			for (const claim of CLAIMS) {
				if (claim.phrase.test(role.description) && !role.permissions.includes(claim.permission)) {
					lies.push(`${role.name}: "${role.description}" names ${claim.permission}`);
				}
			}
		}

		expect(
			lies,
			'a description that names authority the role does not hold is the defect this suite was ' +
				'added for — fix the prose in the roles catalogue alongside the permission list:'
		).toEqual([]);
	});
});
