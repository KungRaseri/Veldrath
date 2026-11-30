import { error, redirect } from '@sveltejs/kit';
import type { GameIdentity } from '#lib/server/game-request';
import { gameApiFetch } from '#lib/server/game-request';

/** Canonical role names mirrored from Veldrath.Server's `Roles` class. */
export const Roles = {
	Admin: 'Admin',
	Moderator: 'Moderator',
	Curator: 'Curator',
	GameMaster: 'GameMaster',
	Developer: 'Developer',
	ContentEditor: 'ContentEditor'
} as const;

/**
 * Canonical permission strings mirrored from Veldrath.Server's `Permissions` class.
 *
 * The order follows `Veldrath.Server/Features/Auth/Permissions.cs` so the two can be compared by
 * eye. This object is what `hasPermission()` gates on and what the account page's grant dropdown
 * offers, so a permission missing here is one the console cannot hand out even though the API
 * accepts it. `src/lib/parity/permissions-mirror.test.ts` reads the C# declarations and fails when
 * the two lists disagree.
 */
export const Permissions = {
	BanPlayers: 'players.ban',
	KickPlayers: 'players.kick',
	WarnPlayers: 'players.warn',
	MutePlayers: 'players.mute',
	SuspendPlayers: 'players.suspend',
	ViewPlayers: 'players.view',
	TeleportPlayers: 'world.teleport',
	GiveItems: 'world.give',
	RunEvents: 'world.events',
	ManageContent: 'content.manage',
	ViewContent: 'content.view',
	ReviewSubmissions: 'content.review',
	ManageRoles: 'admin.roles',
	ManageUsers: 'admin.users',
	DebugAccess: 'admin.debug',
	SendAnnouncements: 'admin.announce'
} as const;

/** Role and permission snapshot for the signed-in account. */
export interface AccountAccess {
	accountId: string;
	username: string;
	roles: string[];
	permissions: string[];
}

interface AccountProfileResponse {
	accountId: string;
	username: string;
	roles: string[];
	permissions: string[];
}

/**
 * Redirects anonymous visitors to the login page and returns the signed-in user.
 *
 * @param locals Request locals, which carry the Better Auth session.
 * @param redirectTo Optional local path to return to after signing in, so a deep link into a guarded area
 * lands where the visitor asked for instead of on the default destination.
 */
export function requireUser(locals: App.Locals, redirectTo?: string): AuthUser {
	if (!locals.user) {
		redirect(303, redirectTo ? `/login?redirectTo=${encodeURIComponent(redirectTo)}` : '/login');
	}

	return locals.user;
}

/** Builds the game-token identity for a signed-in Better Auth user. */
export function toGameIdentity(user: AuthUser): GameIdentity {
	return {
		id: user.id,
		username: user.username ?? user.name,
		email: user.email,
		emailVerified: user.emailVerified
	};
}

/** Loads the RBAC snapshot from the .NET account profile endpoint. */
export async function loadAccountAccess(user: AuthUser): Promise<AccountAccess | null> {
	const identity = toGameIdentity(user);

	const result = await gameApiFetch<AccountProfileResponse>(identity, '/api/account/profile');
	if (!result.data) {
		console.warn('[access] could not load the account profile.', result.error);
		return null;
	}

	return {
		accountId: result.data.accountId,
		username: result.data.username,
		roles: result.data.roles ?? [],
		permissions: result.data.permissions ?? []
	};
}

/** Returns `true` when the account holds the permission (Admins hold all permissions). */
export function hasPermission(access: AccountAccess | null, permission: string): boolean {
	if (!access) return false;
	return access.roles.includes(Roles.Admin) || access.permissions.includes(permission);
}

/** Throws a 403 unless the account holds the permission. */
export function requirePermission(
	access: AccountAccess | null,
	permission: string,
	message = 'You do not have permission to view this page.'
): AccountAccess {
	if (!access || !hasPermission(access, permission)) {
		error(403, message);
	}

	return access;
}

/** Returns `true` when the account holds any of the supplied permissions. */
export function hasAnyPermission(
	access: AccountAccess | null,
	permissions: readonly string[]
): boolean {
	return permissions.some((permission) => hasPermission(access, permission));
}

/**
 * Resolves the caller's access snapshot inside a form action and refuses the request when the
 * permission is missing.
 *
 * Form actions run without the layout data a page load receives, so the snapshot the group layout
 * already resolved is not available here and has to be read again. This does not replace the API's own
 * authorization — it stops the action from issuing a mutation the server is certain to answer with 403,
 * which is what an operator without `admin.roles` saw when the role forms were rendered to everyone.
 *
 * @param locals Request locals, which carry the Better Auth session.
 * @param permission The permission the action's API call requires.
 * @param message Shown when the permission is missing.
 */
export async function requireActionPermission(
	locals: App.Locals,
	permission: string,
	message: string
): Promise<AccountAccess> {
	return requirePermission(await loadAccountAccess(requireUser(locals)), permission, message);
}
