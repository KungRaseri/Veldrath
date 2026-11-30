import { beforeEach, describe, expect, it, vi } from 'vitest';
import type {
	CharacterRespawnedPayload,
	CharacterSelectedPayload,
	ChatMessage,
	CombatStartedPayload,
	CombatTurnPayload,
	InventoryItem,
	MapEdge,
	MapGraph,
	MapNode,
	PartyInviteView,
	PartyMemberView,
	PartySnapshot,
	SpawnedEnemy,
	ZoneEnteredPayload
} from './types';

/**
 * In-memory stand-in for the SignalR `HubConnection`: records every `invoke` and lets
 * tests raise server events through the handlers the session registered with `on`.
 */
class FakeHub {
	readonly handlers = new Map<string, (...args: unknown[]) => void>();
	readonly invocations: { method: string; args: unknown[] }[] = [];
	/** Results returned by `invoke`, for the hub methods whose return value the session stores. */
	readonly results = new Map<string, unknown>();
	startError: unknown = null;
	stopError: unknown = null;
	stopped = false;
	private reconnecting: (() => void) | null = null;
	private reconnected: (() => void) | null = null;
	private closed: (() => void) | null = null;

	on(event: string, handler: (...args: unknown[]) => void): void {
		this.handlers.set(event, handler);
	}

	onreconnecting(callback: () => void): void {
		this.reconnecting = callback;
	}

	onreconnected(callback: () => void): void {
		this.reconnected = callback;
	}

	onclose(callback: () => void): void {
		this.closed = callback;
	}

	async start(): Promise<void> {
		if (this.startError) throw this.startError;
	}

	async stop(): Promise<void> {
		this.stopped = true;
		if (this.stopError) throw this.stopError;
	}

	async invoke(method: string, ...args: unknown[]): Promise<unknown> {
		this.invocations.push({ method, args });
		return this.results.get(method);
	}

	emit(event: string, ...args: unknown[]): void {
		const handler = this.handlers.get(event);
		if (!handler) throw new Error(`No handler registered for ${event}.`);
		handler(...args);
	}

	raiseReconnecting(): void {
		this.reconnecting?.();
	}

	raiseReconnected(): void {
		this.reconnected?.();
	}

	raiseClose(): void {
		this.closed?.();
	}

	methods(): string[] {
		return this.invocations.map((call) => call.method);
	}

	lastCall(method: string): unknown[] | undefined {
		return this.invocations.findLast((call) => call.method === method)?.args;
	}
}

const hubState = vi.hoisted(() => ({ current: null as unknown }));

vi.mock('#lib/hub', () => ({
	createGameHub: () => hubState.current
}));

const { GameSession } = await import('./session.svelte');

/** Lets fire-and-forget handlers (`void this.handleX(...)`) finish their awaits. */
const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

function node(id: string, overrides: Partial<MapNode> = {}): MapNode {
	return {
		id,
		mapId: 'map-1',
		nodeType: 'Location',
		displayName: id,
		description: '',
		isEntryPoint: false,
		isExitPoint: false,
		isHidden: false,
		sortOrder: 0,
		...overrides
	};
}

function edge(fromNodeId: string, toNodeId: string, overrides: Partial<MapEdge> = {}): MapEdge {
	return {
		id: `${fromNodeId}->${toNodeId}`,
		mapId: 'map-1',
		fromNodeId,
		toNodeId,
		direction: 'North',
		edgeType: 'Path',
		isTraversable: true,
		isHidden: false,
		...overrides
	};
}

function map(overrides: Partial<MapGraph> = {}): MapGraph {
	return {
		id: 'map-1',
		mapType: 'Zone',
		ownerId: 'zone-1',
		name: 'Aldenmere Vale',
		description: '',
		entryNodeId: 'gate',
		nodes: [node('gate'), node('market'), node('woods')],
		edges: [],
		...overrides
	};
}

function zone(overrides: Partial<ZoneEnteredPayload> = {}): ZoneEnteredPayload {
	return {
		id: 'zone-1',
		name: 'Aldenmere',
		description: '',
		zoneType: 'Town',
		occupants: [],
		hasInn: true,
		hasMerchant: true,
		...overrides
	};
}

function selected(overrides: Partial<CharacterSelectedPayload> = {}): CharacterSelectedPayload {
	return {
		id: 'char-1',
		name: 'Thornwarden',
		className: 'Warrior',
		level: 3,
		experience: 250,
		currentZoneId: 'zone-1',
		regionId: 'region-1',
		currentNodeId: 'market',
		currentHealth: 80,
		maxHealth: 100,
		currentMana: 25,
		maxMana: 40,
		gold: 42,
		unspentAttributePoints: 2,
		strength: 10,
		dexterity: 10,
		constitution: 10,
		intelligence: 10,
		wisdom: 10,
		charisma: 10,
		learnedAbilities: [],
		...overrides
	} as CharacterSelectedPayload;
}

function enemy(id: string, overrides: Partial<SpawnedEnemy> = {}): SpawnedEnemy {
	return { id, name: `Enemy ${id}`, level: 1, currentHealth: 20, maxHealth: 20, ...overrides };
}

/** A complete bag entry, so tests only spell out the fields they actually care about. */
function item(itemRef: string, overrides: Partial<InventoryItem> = {}): InventoryItem {
	return {
		itemRef,
		name: itemRef,
		rarity: 'Common',
		type: 'Misc',
		quantity: 1,
		stackSize: 1,
		isStackable: false,
		isEquipped: false,
		price: 1,
		weight: 1,
		effectPower: 0,
		isTwoHanded: false,
		requirementsLevel: 1,
		requirements: {},
		bonuses: {},
		...overrides
	};
}

function combatStarted(overrides: Partial<CombatStartedPayload> = {}): CombatStartedPayload {
	return {
		characterId: 'char-1',
		enemyId: 'wolf',
		enemyName: 'Grey Wolf',
		enemyLevel: 2,
		enemyCurrentHealth: 30,
		enemyMaxHealth: 30,
		enemyAbilityNames: ['bite'],
		...overrides
	};
}

function chat(channel: string, message: string): ChatMessage {
	return { channel, sender: 'Tester', message, timestamp: '2026-01-01T00:00:00Z' };
}

function partyMember(
	characterId: string,
	overrides: Partial<PartyMemberView> = {}
): PartyMemberView {
	return {
		characterId,
		name: characterId,
		level: 1,
		currentHealth: 50,
		maxHealth: 50,
		isLeader: false,
		...overrides
	};
}

function party(overrides: Partial<PartySnapshot> = {}): PartySnapshot {
	return {
		partyId: 'party-1',
		leaderCharacterId: 'char-1',
		lootRule: 'FreeForAll',
		members: [partyMember('char-1', { name: 'Thornwarden', isLeader: true })],
		...overrides
	};
}

function invite(overrides: Partial<PartyInviteView> = {}): PartyInviteView {
	return {
		partyId: 'party-2',
		partyLeaderName: 'Aria',
		invitedByName: 'Aria',
		expiresAt: '2026-01-01T00:05:00Z',
		...overrides
	};
}

let hub: FakeHub;

/** Creates a session already connected to the fake hub, with the connect-time calls cleared. */
async function connected() {
	const session = new GameSession();
	await session.connect('char-1');
	hub.invocations.length = 0;
	session.chat = [];
	return session;
}

/** A connected session that already knows which character it plays, like the game does. */
async function playing() {
	const session = await connected();
	session.character = selected();
	return session;
}

beforeEach(() => {
	hub = new FakeHub();
	hubState.current = hub;
});

describe('GameSession connection lifecycle', () => {
	it('connects, then selects the character', async () => {
		const session = new GameSession();
		const pending = session.connect('char-1');
		expect(session.phase).toBe('connecting');

		await pending;

		expect(session.phase).toBe('connected');
		expect(session.error).toBeNull();
		// Selection first, then the permission-filtered slash-command list.
		expect(hub.invocations).toEqual([
			{ method: 'SelectCharacter', args: ['char-1'] },
			{ method: 'GetChatCommands', args: [] }
		]);
	});

	it('reports a failed start with the error message', async () => {
		hub.startError = new Error('Negotiation failed');
		const session = new GameSession();

		await session.connect('char-1');

		expect(session.phase).toBe('failed');
		expect(session.error).toBe('Negotiation failed');
		expect(hub.invocations).toEqual([]);
	});

	it('falls back to a generic message when the failure is not an Error', async () => {
		hub.startError = 'boom';
		const session = new GameSession();

		await session.connect('char-1');

		expect(session.error).toBe('Failed to connect to the game server.');
	});

	it('tracks reconnects and re-selects the character afterwards', async () => {
		const session = await connected();

		hub.raiseReconnecting();
		expect(session.phase).toBe('reconnecting');

		hub.raiseReconnected();
		await flush();

		expect(session.phase).toBe('connected');
		expect(hub.methods()).toEqual(['SelectCharacter']);
		expect(session.chat.at(-1)?.message).toBe('Reconnected. Restoring session…');
	});

	it('marks an unexpected close as failed', async () => {
		const session = await connected();
		hub.raiseClose();
		expect(session.phase).toBe('failed');
	});

	it('keeps the disconnected phase when the close was requested', async () => {
		const session = await connected();

		await session.disconnect();
		hub.raiseClose();

		expect(session.phase).toBe('disconnected');
		expect(hub.stopped).toBe(true);
	});

	it('swallows errors from stopping the connection', async () => {
		const session = await connected();
		hub.stopError = new Error('already stopped');

		await expect(session.disconnect()).resolves.toBeUndefined();
		expect(session.phase).toBe('disconnected');
	});

	it('ignores commands once disconnected', async () => {
		const session = await connected();
		await session.disconnect();

		await session.attack();
		await session.openInventory();
		await session.sendChat('hello');

		expect(hub.invocations).toEqual([]);
	});

	it('treats a moderator kick as a disconnect', async () => {
		const session = await connected();

		hub.emit('OnKicked', { reason: 'Spamming' });
		hub.raiseClose();

		expect(session.phase).toBe('disconnected');
		expect(session.error).toBe('Spamming');
	});

	it('uses a default kick reason', async () => {
		const session = await connected();
		hub.emit('OnKicked', {});
		expect(session.error).toBe('You were disconnected by a moderator.');
	});
});

describe('GameSession commands', () => {
	it('does nothing before a connection exists', async () => {
		const session = new GameSession();

		await session.selectCharacter();
		await session.requestMapGraph();
		await session.attack();

		expect(hub.invocations).toEqual([]);
	});

	it('travels on the current map', async () => {
		const session = await connected();
		session.map = map();
		session.error = 'stale';

		await session.travel('woods');

		expect(session.error).toBeNull();
		expect(hub.lastCall('TravelToNode')).toEqual([{ mapId: 'map-1', nodeId: 'woods' }]);
	});

	it('cannot travel without a map', async () => {
		const session = await connected();
		await session.travel('woods');
		expect(hub.invocations).toEqual([]);
	});

	it('flags the map as loading while it is requested', async () => {
		const session = await connected();

		await session.requestMapGraph('map-2');

		expect(session.loadingMap).toBe(true);
		expect(hub.lastCall('GetMapGraph')).toEqual(['map-2']);
	});

	it('rests at the current location with the default cost', async () => {
		const session = await connected();
		session.location = { locationSlug: 'inn', locationDisplayName: 'Inn', typeKey: 'Inn' };

		await session.rest();

		expect(hub.lastCall('RestAtLocation')).toEqual([{ locationId: 'inn', costInGold: 10 }]);
	});

	it('cannot rest or engage without a location', async () => {
		const session = await connected();

		await session.rest();
		await session.engageEnemy('wolf');

		expect(hub.invocations).toEqual([]);
	});

	it('engages an enemy at the current location', async () => {
		const session = await connected();
		session.location = { locationSlug: 'woods', locationDisplayName: 'Woods', typeKey: 'Wild' };

		await session.engageEnemy('wolf');

		expect(hub.lastCall('EngageEnemy')).toEqual([{ locationSlug: 'woods', enemyId: 'wolf' }]);
	});

	it('visits the shop only inside a zone', async () => {
		const session = await connected();

		await session.visitShop();
		expect(hub.invocations).toEqual([]);

		session.zone = zone();
		await session.visitShop();
		expect(hub.lastCall('VisitShop')).toEqual([{ zoneId: 'zone-1' }]);
	});

	it('opens the quest log and requests it', async () => {
		const session = await connected();

		await session.loadQuests();

		expect(session.showQuests).toBe(true);
		expect(hub.methods()).toEqual(['GetQuestLog']);
	});

	it('maps item and combat commands to hub methods', async () => {
		const session = await connected();

		await session.buy('potion');
		await session.sell('dagger');
		await session.discard('rock');
		await session.equipItem('sword');
		await session.unequip('MainHand');
		await session.defend();
		await session.flee();
		await session.useCombatAbility('cleave');
		await session.respawn();
		await session.searchArea();
		await session.leaveZone();
		await session.enterZone('zone-2');

		expect(hub.invocations).toEqual([
			{ method: 'BuyItem', args: ['potion'] },
			{ method: 'SellItem', args: ['dagger'] },
			{ method: 'DropItem', args: ['rock'] },
			{ method: 'EquipItem', args: [{ itemRef: 'sword' }] },
			{ method: 'EquipItem', args: [{ slot: 'MainHand', itemRef: null }] },
			{ method: 'DefendAction', args: [] },
			{ method: 'FleeFromCombat', args: [] },
			{ method: 'UseAbilityInCombat', args: [{ abilityId: 'cleave' }] },
			{ method: 'Respawn', args: [] },
			{ method: 'SearchArea', args: [] },
			{ method: 'LeaveZone', args: [] },
			{ method: 'EnterZone', args: ['zone-2'] }
		]);
	});

	it('asks for the chests here and opens one', async () => {
		const session = await playing();

		await session.requestLocationChests();
		await session.openChest('chest-1');

		expect(hub.invocations).toEqual([
			{ method: 'GetLocationChests', args: [] },
			{ method: 'OpenChest', args: [{ chestId: 'chest-1' }] }
		]);
	});

	it('asks who is here and speaks to them', async () => {
		const session = await playing();

		await session.requestLocationNpcs();
		await session.talkToNpc('village-blacksmith');

		expect(hub.invocations).toEqual([
			{ method: 'GetLocationNpcs', args: [] },
			{ method: 'TalkToNpc', args: ['village-blacksmith'] }
		]);
	});

	it('maps ground-item, item-use, ability and quest commands to hub methods', async () => {
		const session = await connected();

		await session.dropToGround('rock');
		await session.pickUpGroundItem('ground-1');
		await session.requestGroundItems();
		await session.useItem('potion');
		await session.allocateAttributePoints({ Strength: 1 });
		await session.useAbility('heal');
		await session.acceptQuest('rats');
		await session.abandonQuest('rats');
		await session.turnInQuest('rats');

		expect(hub.invocations).toEqual([
			{ method: 'DropItemToGround', args: ['rock'] },
			{ method: 'PickUpGroundItem', args: ['ground-1'] },
			{ method: 'GetGroundItems', args: [] },
			{ method: 'UseItem', args: ['potion'] },
			{ method: 'AllocateAttributePoints', args: [{ Strength: 1 }] },
			{ method: 'UseAbility', args: ['heal'] },
			{ method: 'AcceptQuest', args: ['rats'] },
			{ method: 'AbandonQuest', args: ['rats'] },
			{ method: 'TurnInQuest', args: ['rats'] }
		]);
	});
});

describe('GameSession chat', () => {
	it('ignores blank messages', async () => {
		const session = await connected();
		await session.sendChat('   ');
		expect(hub.invocations).toEqual([]);
	});

	it('sends trimmed zone messages by default', async () => {
		const session = await connected();
		await session.sendChat('  hello  ');
		expect(hub.invocations).toEqual([{ method: 'SendZoneMessage', args: [{ message: 'hello' }] }]);
	});

	it('sends global messages on the global channel', async () => {
		const session = await connected();
		session.chatChannel = 'Global';

		await session.sendChat('hi all');

		expect(hub.lastCall('SendGlobalMessage')).toEqual([{ message: 'hi all' }]);
	});

	it('requires a whisper target', async () => {
		const session = await connected();
		session.chatChannel = 'Whisper';
		session.whisperTarget = '  ';

		await session.sendChat('psst');

		expect(session.error).toBe('Enter a whisper target.');
		expect(hub.invocations).toEqual([]);
	});

	it('whispers to the trimmed target', async () => {
		const session = await connected();
		session.chatChannel = 'Whisper';
		session.whisperTarget = ' Mira ';

		await session.sendChat('psst');

		expect(hub.lastCall('SendWhisper')).toEqual([{ targetCharacterName: 'Mira', message: 'psst' }]);
	});

	it('sends trimmed party messages on the party channel', async () => {
		const session = await connected();
		session.chatChannel = 'Party';

		await session.sendChat('  hold the line  ');

		expect(hub.methods()).toEqual(['SendPartyMessage']);
		expect(hub.lastCall('SendPartyMessage')).toEqual([{ message: 'hold the line' }]);
	});

	it('filters messages for the active channel, case-insensitively', async () => {
		const session = await connected();
		for (const entry of [
			chat('zone', 'z'),
			chat('GLOBAL', 'g'),
			chat('Whisper', 'w'),
			chat('System', 's')
		]) {
			hub.emit('ReceiveChatMessage', entry);
		}

		const messages = () => session.messagesForChannel.map((entry) => entry.message);

		expect(messages()).toEqual(['z', 's']);
		session.chatChannel = 'Global';
		expect(messages()).toEqual(['g', 's']);
		session.chatChannel = 'Whisper';
		expect(messages()).toEqual(['w']);
	});

	it('records system messages and errors from the server', async () => {
		const session = await connected();

		hub.emit('SystemMessage', 'Server restarting soon.');
		hub.emit('Error', 'Not enough gold.');

		expect(session.chat.at(-1)).toMatchObject({
			channel: 'System',
			sender: 'System',
			message: 'Server restarting soon.'
		});
		expect(session.error).toBe('Not enough gold.');
	});
});

describe('GameSession party', () => {
	it('refreshes the party when the character is selected', async () => {
		const session = await connected();

		hub.emit('CharacterSelected', selected());
		await flush();

		expect(hub.methods()).toContain('GetParty');
		expect(session.party).toBeNull();
	});

	it('stores the snapshot the server broadcasts', async () => {
		const session = await playing();

		hub.emit('PartyUpdated', party());

		expect(session.party?.partyId).toBe('party-1');
		expect(session.party?.members).toHaveLength(1);
		expect(session.isPartyLeader).toBe(true);
		expect(session.chat.at(-1)?.message).toBe("You joined Thornwarden's party.");
	});

	it('is not the leader when someone else leads', async () => {
		const session = await playing();

		hub.emit(
			'PartyUpdated',
			party({
				leaderCharacterId: 'char-2',
				members: [partyMember('char-2', { isLeader: true }), partyMember('char-1')]
			})
		);

		expect(session.party?.members).toHaveLength(2);
		expect(session.isPartyLeader).toBe(false);
	});

	it('treats a null snapshot as being solo', async () => {
		const session = await playing();
		hub.emit('PartyUpdated', party());
		session.partyInvites = [invite()];

		hub.emit('PartyUpdated', null);

		expect(session.party).toBeNull();
		expect(session.partyInvites).toEqual([]);
		expect(session.isPartyLeader).toBe(false);
	});

	it('announces members joining and leaving', async () => {
		const session = await playing();
		hub.emit('PartyUpdated', party());

		hub.emit(
			'PartyUpdated',
			party({ members: [partyMember('char-1', { isLeader: true }), partyMember('char-2')] })
		);
		expect(session.chat.at(-1)?.message).toBe('A new member joined the party.');

		hub.emit('PartyUpdated', party());
		expect(session.chat.at(-1)?.message).toBe('A member left the party.');
	});

	it('clears the party when it disbands', async () => {
		const session = await playing();
		hub.emit('PartyUpdated', party());
		session.showParty = true;

		hub.emit('PartyDisbanded', { partyId: 'party-1' });

		expect(session.party).toBeNull();
		expect(session.showParty).toBe(false);
		expect(session.chat.at(-1)?.message).toBe('Your party disbanded.');
	});

	it('clears party chat and falls back to the zone channel when the party ends', async () => {
		const session = await playing();
		hub.emit('PartyUpdated', party());
		session.chatChannel = 'Party';
		hub.emit('ReceiveChatMessage', chat('Party', 'pull the wolf'));

		hub.emit('PartyDisbanded', { partyId: 'party-1' });

		expect(session.chatChannel).toBe('Zone');
		expect(session.chat.some((entry) => entry.channel === 'Party')).toBe(false);
	});

	it('ignores a disband for another party', async () => {
		const session = await playing();
		hub.emit('PartyUpdated', party());

		hub.emit('PartyDisbanded', { partyId: 'party-9' });

		expect(session.party?.partyId).toBe('party-1');
	});

	it('re-reads the party when the server nudges us about an invite', async () => {
		await playing();

		hub.emit('PartyInvitesChanged', { partyId: null });
		await flush();

		expect(hub.methods()).toEqual(['GetParty']);
	});

	it('drops the invite the server reports as gone', async () => {
		const session = await playing();
		session.partyInvites = [invite(), invite({ partyId: 'party-3' })];

		hub.emit('PartyInvitesChanged', { partyId: 'party-2' });

		expect(session.partyInvites.map((entry) => entry.partyId)).toEqual(['party-3']);
		expect(hub.methods()).toEqual([]);
	});

	it('removes an invite for the party that was joined', async () => {
		const session = await playing();
		session.partyInvites = [invite({ partyId: 'party-1' })];

		hub.emit('PartyUpdated', party());

		expect(session.partyInvites).toEqual([]);
	});

	it('drops an invite locally before declining it', async () => {
		const session = await playing();
		session.partyInvites = [invite()];

		await session.declinePartyInvite('party-2');

		expect(session.partyInvites).toEqual([]);
		expect(hub.lastCall('DeclinePartyInvite')).toEqual(['party-2']);
	});

	it('maps the party commands to hub methods', async () => {
		const session = await playing();

		await session.createParty();
		await session.leaveParty();
		await session.kickPartyMember('char-2');
		await session.acceptPartyInvite('party-2');
		await session.requestParty();

		expect(hub.methods()).toEqual([
			'CreateParty',
			'LeaveParty',
			'KickPartyMember',
			'AcceptPartyInvite',
			'GetParty'
		]);
		expect(hub.lastCall('KickPartyMember')).toEqual(['char-2']);
	});

	it('trims the invite target and clears the previous error', async () => {
		const session = await playing();
		session.error = 'stale';

		await session.inviteToParty('  Aria  ');

		expect(session.error).toBeNull();
		expect(hub.lastCall('InviteToParty')).toEqual(['Aria']);
	});

	it('refuses a blank invite target', async () => {
		const session = await playing();

		await session.inviteToParty('   ');

		expect(session.error).toBe('Enter the name of the character to invite.');
		expect(hub.methods()).toEqual([]);
	});

	it('opens the panel and refreshes the party', async () => {
		const session = await playing();

		await session.openParty();

		expect(session.showParty).toBe(true);
		expect(hub.methods()).toEqual(['GetParty']);
	});

	it('ignores every party command without a connection', async () => {
		const session = new GameSession();

		await session.createParty();
		await session.leaveParty();
		await session.kickPartyMember('char-2');
		await session.inviteToParty('Aria');
		await session.acceptPartyInvite('party-2');
		await session.declinePartyInvite('party-2');
		await session.requestParty();
		await session.openParty();

		expect(hub.invocations).toEqual([]);
		expect(session.showParty).toBe(true);
	});
});

describe('GameSession character and world events', () => {
	it('announces the server on ServerInfo', async () => {
		const session = await connected();

		hub.emit('ServerInfo', { serverVersion: '1.2.3', connectionId: 'abc' });

		expect(session.serverInfo).toEqual({ serverVersion: '1.2.3', connectionId: 'abc' });
		expect(session.chat.at(-1)?.message).toBe('Connected to 1.2.3 as abc.');
	});

	it('loads the selected character, enters its zone and requests the map', async () => {
		const session = await connected();

		hub.emit('CharacterSelected', selected());
		await flush();

		expect(session.character?.name).toBe('Thornwarden');
		expect(session.stats).toEqual({
			currentHealth: 80,
			maxHealth: 100,
			currentMana: 25,
			maxMana: 40,
			gold: 42,
			level: 3,
			experience: 250,
			unspentAttributePoints: 2
		});
		expect(session.currentNodeId).toBe('market');
		expect(hub.invocations).toEqual([
			{ method: 'GetParty', args: [] },
			{ method: 'GetInventory', args: [] },
			{ method: 'EnterZone', args: ['zone-1'] },
			// The graph is read before the roster: the room the roster names is resolved to the node it stands on,
			// which is where the resumed location's name and type come from.
			{ method: 'GetMapGraph', args: [null] },
			// The roster only ever arrives with a travel result, so a resume asks for the room it woke in.
			{ method: 'GetLocationRoster', args: [] },
			// A resumed character stands somewhere already, and the lists are only pushed on a move.
			{ method: 'GetGroundItems', args: [] },
			{ method: 'GetLocationNodes', args: [] },
			{ method: 'GetLocationChests', args: [] },
			{ method: 'GetLocationNpcs', args: [] }
		]);
	});

	it('skips entering a zone when the character is on the region map', async () => {
		const session = await connected();

		hub.emit('CharacterSelected', selected({ currentZoneId: null, currentNodeId: undefined }));
		await flush();

		expect(session.currentNodeId).toBeNull();
		expect(hub.methods()).toEqual([
			'GetParty',
			'GetInventory',
			'GetMapGraph',
			'GetGroundItems',
			'GetLocationNodes',
			'GetLocationChests',
			'GetLocationNpcs'
		]);
	});

	it('reports a character that is active elsewhere', async () => {
		const session = await connected();
		hub.emit('CharacterAlreadyActive');
		expect(session.error).toBe('This character is already active in another session.');
	});

	it('enters a zone with its occupants', async () => {
		const session = await connected();
		const occupants = [{ characterId: 'c2', characterName: 'Mira', enteredAt: 'now' }];

		hub.emit('ZoneEntered', zone({ occupants }));

		expect(session.zone?.name).toBe('Aldenmere');
		expect(session.occupants).toEqual(occupants);
		expect(session.chat.at(-1)?.message).toBe('Entered Aldenmere.');
	});

	it('announces a zone entry once, then repaints a scope change inside the zone silently', async () => {
		const session = await connected();
		const arrivals = (): string[] =>
			session.chat
				.filter((entry: ChatMessage) => entry.message.startsWith('Entered '))
				.map((entry: ChatMessage) => entry.message);

		hub.emit('ZoneEntered', zone({ id: 'the-droveway', name: 'The Droveway' }));
		expect(arrivals()).toEqual(['Entered The Droveway.']);

		// A scope change inside one zone sends another snapshot — it carries the roster of the run the
		// player just stepped into, but they never left the zone, so the walk's own "Travelled to …"
		// line stays the only arrival.
		const occupants = [{ characterId: 'c9', characterName: 'Rook', enteredAt: 'now' }];
		hub.emit('ZoneEntered', zone({ id: 'the-droveway', name: 'The Droveway', occupants }));

		expect(session.occupants).toEqual(occupants);
		expect(session.zone?.name).toBe('The Droveway');
		expect(arrivals()).toEqual(['Entered The Droveway.']);

		// Crossing into another zone is still an arrival, even after a same-zone snapshot.
		hub.emit('ZoneEntered', zone({ id: 'rootbound-cellars', name: 'Rootbound Cellars' }));
		expect(arrivals()).toEqual(['Entered The Droveway.', 'Entered Rootbound Cellars.']);
	});

	it('adds arriving players once and removes leaving players', async () => {
		const session = await connected();

		hub.emit('PlayerEntered', { characterId: 'c2', characterName: 'Mira' });
		hub.emit('PlayerEntered', { characterId: 'c2', characterName: 'Mira' });
		hub.emit('PlayerEntered', { characterId: 'c3', characterName: 'Oren' });
		expect(session.occupants.map((entry) => entry.characterName)).toEqual(['Mira', 'Oren']);
		expect(session.occupants[0].enteredAt).toMatch(/^\d{4}-\d{2}-\d{2}T/);

		hub.emit('PlayerLeft', { characterId: 'c2' });
		expect(session.occupants.map((entry) => entry.characterName)).toEqual(['Oren']);
	});

	it('replaces the visible enemies when a location is entered', async () => {
		const session = await connected();
		const payload = {
			locationSlug: 'woods',
			locationDisplayName: 'Woods',
			typeKey: 'Wild',
			spawnedEnemies: [enemy('wolf')]
		};

		hub.emit('LocationEntered', payload);
		expect(session.location).toEqual(payload);
		expect(session.enemies).toEqual([enemy('wolf')]);

		hub.emit('LocationEntered', { ...payload, spawnedEnemies: null });
		expect(session.enemies).toEqual([]);
	});

	it('keeps the enemy being fought out of the location list after a reconnect', async () => {
		const session = await connected();
		const foe = enemy('wolf');
		const other = enemy('boar');

		// The server re-sends the combat snapshot for a fight the reconnect grace window kept alive.
		hub.emit('CombatStarted', {
			characterId: 'char-1',
			enemyId: foe.id,
			enemyName: foe.name,
			enemyLevel: foe.level,
			enemyCurrentHealth: 12,
			enemyMaxHealth: 20,
			enemyAbilityNames: []
		} as CombatStartedPayload);
		expect(session.combat.enemy?.id).toBe(foe.id);

		// Entering the zone afterwards repopulates the roster, which still contains the engaged enemy.
		hub.emit('LocationEntered', {
			locationSlug: 'woods',
			locationDisplayName: 'Woods',
			typeKey: 'Wild',
			spawnedEnemies: [foe, other]
		});

		expect(session.combat.enemy?.id).toBe(foe.id);
		expect(session.enemies.map((visible) => visible.id)).toEqual([other.id]);
	});

	it('stores the chests here and adopts the open one', async () => {
		const session = await connected();
		session.chests = [
			{ id: 'stale', displayName: 'Last Room Chest', locationSlug: 'cellar', kind: 'Authored' }
		];

		hub.emit('LocationEntered', {
			locationSlug: 'old-clearing',
			locationDisplayName: 'The Old Clearing',
			typeKey: 'locations'
		});
		// Entering a location drops the previous room's chests before the server answers.
		expect(session.chests).toEqual([]);

		hub.emit('LocationChests', {
			chests: [
				{
					id: 'chest-1',
					displayName: 'Mossy Strongbox',
					locationSlug: 'old-clearing',
					kind: 'Authored'
				}
			]
		});
		expect(session.chests.map((chest) => chest.id)).toEqual(['chest-1']);

		hub.emit('ChestOpened', {
			success: true,
			chestId: 'chest-1',
			displayName: 'Mossy Strongbox',
			items: [{ itemRef: '@items/general:health-potion', name: 'Health Potion', quantity: 2 }],
			gold: 0,
			message: 'Opened the Mossy Strongbox: Health Potion x2.',
			remainingChests: []
		});

		expect(session.chests).toEqual([]);
		expect(session.chat.at(-1)?.message).toBe('Opened the Mossy Strongbox: Health Potion x2.');
	});

	it('stores the people here, quotes what they say, and forgets them on the next location', async () => {
		const session = await connected();

		hub.emit('LocationNpcs', {
			npcs: [
				{
					npcId: 'npc-1',
					archetypeSlug: 'village-blacksmith',
					displayName: 'Village Blacksmith',
					occupation: 'townspeople',
					isShopkeeper: true,
					isQuestGiver: false,
					hasDialogue: true
				}
			]
		});
		expect(session.npcs.map((npc) => npc.archetypeSlug)).toEqual(['village-blacksmith']);

		hub.emit('NpcTalked', {
			success: true,
			npcSlug: 'village-blacksmith',
			displayName: 'Village Blacksmith',
			line: 'The forge is hot and my hammer is ready.',
			isShopkeeper: true,
			isQuestGiver: false
		});
		expect(session.chat.at(-1)?.message).toBe(
			'Village Blacksmith: \u201cThe forge is hot and my hammer is ready.\u201d'
		);

		hub.emit('LocationEntered', {
			locationSlug: 'low-quarter',
			locationDisplayName: 'The Low Quarter',
			typeKey: 'locations'
		});
		expect(session.npcs).toEqual([]);
	});

	it('derives rest and shop availability from the zone', async () => {
		const session = await connected();
		expect(session.canRest).toBe(false);
		expect(session.canShop).toBe(false);

		session.zone = zone({ hasInn: true, hasMerchant: false });
		expect(session.canRest).toBe(false);

		session.location = { locationSlug: 'inn', locationDisplayName: 'Inn', typeKey: 'Inn' };
		expect(session.canRest).toBe(true);
		expect(session.canShop).toBe(false);
	});

	it('labels the zone, falling back to the map name and then the region', async () => {
		const session = await connected();
		expect(session.zoneLabel).toBe('Region map');

		session.map = map({ mapType: 'Region', name: 'Westreach' });
		expect(session.zoneLabel).toBe('Region map');

		session.map = map({ mapType: 'Zone', name: 'Aldenmere Vale' });
		expect(session.zoneLabel).toBe('Aldenmere Vale');

		session.zone = zone({ name: 'Aldenmere' });
		expect(session.zoneLabel).toBe('Aldenmere');
	});
});

describe('GameSession map', () => {
	it('stores a received map and starts on the reported node', async () => {
		const session = await connected();
		session.loadingMap = true;

		hub.emit('MapGraphReceived', { success: true, map: map(), currentNodeId: 'market' });

		expect(session.loadingMap).toBe(false);
		expect(session.map?.id).toBe('map-1');
		expect(session.currentNodeId).toBe('market');
		expect(session.selectedNodeId).toBe('market');
		expect(session.currentNode?.id).toBe('market');
	});

	it('falls back to the entry node, then the first node, then nothing', async () => {
		const session = await connected();

		hub.emit('MapGraphReceived', { success: true, map: map() });
		expect(session.currentNodeId).toBe('gate');

		hub.emit('MapGraphReceived', { success: true, map: map({ entryNodeId: null }) });
		expect(session.currentNodeId).toBe('gate');

		hub.emit('MapGraphReceived', {
			success: true,
			map: map({ entryNodeId: null, nodes: [node('woods'), node('gate')] })
		});
		expect(session.currentNodeId).toBe('woods');

		hub.emit('MapGraphReceived', { success: true, map: map({ entryNodeId: null, nodes: [] }) });
		expect(session.currentNodeId).toBeNull();
		expect(session.currentNode).toBeNull();
	});

	it('reports a failed map load and keeps the previous map', async () => {
		const session = await connected();
		session.map = map();
		session.loadingMap = true;

		hub.emit('MapGraphReceived', { success: false, errorMessage: 'No such map.' });
		expect(session.loadingMap).toBe(false);
		expect(session.error).toBe('No such map.');
		expect(session.map?.id).toBe('map-1');

		hub.emit('MapGraphReceived', { success: true, map: null });
		expect(session.error).toBe('Failed to load the map.');
	});

	it('lists unique, visible, traversable neighbours of the current node', async () => {
		const session = await connected();
		expect(session.adjacentNodeIds).toEqual([]);

		session.map = map({
			edges: [
				edge('gate', 'market'),
				edge('gate', 'market', { id: 'duplicate', direction: 'East' }),
				edge('gate', 'woods', { isHidden: true }),
				edge('gate', 'cave', { isTraversable: false }),
				edge('market', 'woods')
			]
		});
		expect(session.adjacentNodeIds).toEqual([]);

		session.currentNodeId = 'gate';
		expect(session.adjacentNodeIds).toEqual(['market']);
	});

	it('stores the reachability the server reports with the map', async () => {
		const session = await connected();
		const refusal = "The path to 'cave' is blocked at 'market': it has not been discovered.";

		hub.emit('MapGraphReceived', {
			success: true,
			map: map(),
			currentNodeId: 'gate',
			reachableNodeIds: ['market', 'woods'],
			unreachableReasons: { cave: refusal }
		});

		expect(session.reachableNodeIds).toEqual(['market', 'woods']);
		expect(session.unreachableReason('cave')).toBe(refusal);
		expect(session.unreachableReason('market')).toBeNull();

		// A board that names nothing reachable clears the previous answer instead of keeping a stale one.
		hub.emit('MapGraphReceived', { success: true, map: map() });
		expect(session.reachableNodeIds).toEqual([]);
		expect(session.unreachableReasons).toEqual({});
	});

	it('selects a node', async () => {
		const session = await connected();
		session.map = map();

		session.selectNode('woods');

		expect(session.selectedNodeId).toBe('woods');
		expect(session.selectedNode?.id).toBe('woods');
	});

	it('moves to the travelled node and builds the location from the result', async () => {
		const session = await connected();

		hub.emit('NodeTraveled', {
			success: true,
			mapChanged: false,
			nodeId: 'woods',
			nodeType: 'Wilderness',
			locationSlug: 'dark-woods',
			message: 'Travelled to Dark Woods.',
			spawnedEnemies: [enemy('wolf')]
		});
		await flush();

		expect(session.currentNodeId).toBe('woods');
		expect(session.selectedNodeId).toBe('woods');
		expect(session.message).toBe('Travelled to Dark Woods.');
		expect(session.chat.at(-1)?.message).toBe('Travelled to Dark Woods.');
		expect(session.location).toEqual({
			locationSlug: 'dark-woods',
			locationDisplayName: 'Dark Woods',
			typeKey: 'Wilderness',
			spawnedEnemies: [enemy('wolf')]
		});
		expect(session.enemies).toEqual([enemy('wolf')]);
		// The nodes, chests and people belong to the location, and travelling to a location node is how most
		// of them are entered.
		expect(hub.invocations).toEqual([
			{ method: 'GetLocationNodes', args: [] },
			{ method: 'GetLocationChests', args: [] },
			{ method: 'GetLocationNpcs', args: [] },
			// Reachability moves with the character, so the board is re-read after every walk — not only when the
			// walk changed boards — or the panel keeps offering the node it just left.
			{ method: 'GetMapGraph', args: [null] }
		]);
	});

	it('announces the route the server walked for a multi-hop journey', async () => {
		const session = await connected();
		session.map = map();

		hub.emit('NodeTraveled', {
			success: true,
			mapChanged: false,
			nodeId: 'woods',
			message: 'Travelled to Dark Woods.',
			path: ['gate', 'market', 'woods']
		});
		await flush();

		// The path is the server's route, rendered from the map's own names, so a two-walk journey is legible.
		expect(session.chat.map((line) => line.message)).toContain('Route: gate → market → woods');
	});

	it('names the arrival of a cross-board route from the board it landed on', async () => {
		const session = await connected();
		session.map = map();

		// The walk crosses into a zone board: the last path entry is a node of the *new* board, which the map the
		// session held before the walk cannot name. Answering the re-read as the server would proves the line is
		// built after it, not before.
		const arrival = 'zone:grey-cup:location:crossroads';
		const invoke = hub.invoke.bind(hub);
		hub.invoke = async (method: string, ...args: unknown[]) => {
			const result = await invoke(method, ...args);
			if (method === 'GetMapGraph') {
				hub.emit('MapGraphReceived', {
					success: true,
					map: map({
						id: 'map-2',
						name: 'Grey Cup Road',
						entryNodeId: arrival,
						nodes: [node(arrival, { displayName: 'Grey Cup' }), node('crossroads')]
					}),
					currentNodeId: arrival
				});
			}
			return result;
		};

		hub.emit('NodeTraveled', {
			success: true,
			mapChanged: true,
			mapId: 'map-2',
			nodeId: arrival,
			message: 'Travelled to Grey Cup Road.',
			path: ['gate', 'market', arrival]
		});
		await flush();

		const route = session.chat.find((line) => line.message.startsWith('Route: '));
		expect(route?.message).toBe('Route: gate → market → Grey Cup');
		expect(route?.message).not.toContain(arrival);
	});

	it('names the location by its slug when the result has no message', async () => {
		const session = await connected();

		hub.emit('NodeTraveled', { success: true, mapChanged: false, locationSlug: 'dark-woods' });
		await flush();

		expect(session.message).toBeNull();
		expect(session.location).toMatchObject({
			locationDisplayName: 'dark-woods',
			typeKey: 'Location',
			spawnedEnemies: []
		});
	});

	it('clears the location when travelling to a node without one', async () => {
		const session = await connected();
		session.location = { locationSlug: 'inn', locationDisplayName: 'Inn', typeKey: 'Inn' };
		session.enemies = [enemy('wolf')];

		hub.emit('NodeTraveled', { success: true, mapChanged: false, nodeId: 'crossroads' });
		await flush();

		expect(session.location).toBeNull();
		expect(session.enemies).toEqual([]);
	});

	it('drops the previous zone when a walk leads onto the region map', async () => {
		const session = await connected();
		session.zone = zone({ id: 'crestfall', name: 'Crestfall' });
		session.occupants = [
			{ characterId: 'char-2', characterName: 'Bran', enteredAt: '2026-01-01T00:00:00Z' }
		];

		hub.emit('NodeTraveled', {
			success: true,
			mapChanged: true,
			mapId: 'region:varenmark',
			nodeId: 'road',
			zoneId: null
		});
		await flush();

		expect(session.zone).toBeNull();
		expect(session.occupants).toEqual([]);
		expect(session.zoneLabel).toBe('Region map');
	});

	it('adopts the zone the server reports after a walk that crosses a border', async () => {
		const session = await connected();
		session.zone = zone({ id: 'crestfall', name: 'Crestfall' });

		hub.emit('NodeTraveled', {
			success: true,
			mapChanged: true,
			mapId: 'zone:ashlen-wood',
			nodeId: 'wood-road',
			zoneId: 'ashlen-wood'
		});
		await flush();
		// The arrival carries only the zone id, so the server follows it with the zone snapshot.
		hub.emit('ZoneEntered', zone({ id: 'ashlen-wood', name: 'The Ashlen Wood' }));

		expect(session.zone?.id).toBe('ashlen-wood');
		expect(session.zoneLabel).toBe('The Ashlen Wood');
	});

	it('requests the new map when travel changes maps', async () => {
		const session = await connected();

		hub.emit('NodeTraveled', { success: true, mapChanged: true, mapId: 'map-2', nodeId: 'dock' });
		await flush();

		expect(session.loadingMap).toBe(true);
		expect(hub.invocations).toEqual([
			{ method: 'GetLocationNodes', args: [] },
			{ method: 'GetLocationChests', args: [] },
			{ method: 'GetLocationNpcs', args: [] },
			{ method: 'GetMapGraph', args: ['map-2'] }
		]);
	});

	it('reports failed travel without moving', async () => {
		const session = await connected();
		session.currentNodeId = 'gate';

		hub.emit('NodeTraveled', { success: false, mapChanged: false, nodeId: 'woods' });
		await flush();

		expect(session.error).toBe('Travel failed.');
		expect(session.currentNodeId).toBe('gate');
	});

	it('reports the server reason when travel fails', async () => {
		const session = await connected();

		hub.emit('NodeTraveled', { success: false, mapChanged: false, errorMessage: 'Path blocked.' });
		await flush();

		expect(session.error).toBe('Path blocked.');
	});

	it('announces search results', async () => {
		const session = await connected();

		hub.emit('AreaSearched', {
			rollValue: 17,
			anyFound: true,
			discovered: [{ slug: 'cave', displayName: 'Cave', typeKey: 'Dungeon' }]
		});
		expect(session.chat.at(-1)?.message).toBe('Search roll 17: discovered 1 location(s).');

		hub.emit('AreaSearched', { rollValue: 3, anyFound: false });
		expect(session.chat.at(-1)?.message).toBe('Search roll 3: nothing found.');
	});
});

describe('GameSession combat', () => {
	it('starts combat and removes the engaged enemy from the location', async () => {
		const session = await connected();
		session.enemies = [enemy('wolf'), enemy('boar')];

		hub.emit('CombatStarted', combatStarted());

		expect(session.combat).toEqual({
			active: true,
			enemy: {
				id: 'wolf',
				name: 'Grey Wolf',
				level: 2,
				currentHealth: 30,
				maxHealth: 30,
				abilities: ['bite'],
				archetypeSlug: null,
				typeKey: null,
				tier: 'regular'
			},
			log: ['Combat started: Grey Wolf (level 2).'],
			participants: [],
			outcome: null
		});
		expect(session.enemies.map((entry) => entry.id)).toEqual(['boar']);
	});

	it('keeps the archetype slug, type key and the tier frame the server sent', async () => {
		const session = await connected();

		hub.emit(
			'CombatStarted',
			combatStarted({
				enemyName: 'Barrow Wolf',
				enemyArchetypeSlug: 'barrow-wolf',
				enemyArchetypeTypeKey: 'beasts',
				enemyTier: 'boss'
			})
		);

		expect(session.combat.enemy?.archetypeSlug).toBe('barrow-wolf');
		expect(session.combat.enemy?.typeKey).toBe('beasts');
		expect(session.combat.enemy?.tier).toBe('boss');
	});

	it('upgrades a townspeople enemy to the plate tier from its content type', async () => {
		const session = await connected();

		hub.emit(
			'CombatStarted',
			combatStarted({
				enemyName: 'Village Blacksmith',
				enemyArchetypeSlug: 'village-blacksmith',
				enemyArchetypeTypeKey: 'townspeople',
				enemyTier: 'regular'
			})
		);

		expect(session.combat.enemy?.typeKey).toBe('townspeople');
		expect(session.combat.enemy?.tier).toBe('townsfolk');
	});

	it('adopts the slug, type key and tier again from the shared snapshot', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CombatParticipants', {
			enemyId: 'wolf',
			enemyName: 'Grey Wolf',
			enemyArchetypeSlug: 'barrow-wolf',
			enemyArchetypeTypeKey: 'undead',
			enemyTier: 'elite',
			enemyLevel: 2,
			enemyCurrentHealth: 12,
			enemyMaxHealth: 30,
			enemyAbilityNames: ['bite'],
			participants: []
		});

		expect(session.combat.enemy?.archetypeSlug).toBe('barrow-wolf');
		expect(session.combat.enemy?.typeKey).toBe('undead');
		expect(session.combat.enemy?.tier).toBe('elite');
	});

	it('adopts the shared snapshot: enemy health, attendees and their shares', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CombatParticipants', {
			enemyId: 'wolf',
			enemyName: 'Grey Wolf',
			enemyLevel: 2,
			enemyCurrentHealth: 12,
			enemyMaxHealth: 30,
			enemyAbilityNames: ['bite'],
			participants: [
				{
					characterId: 'char-1',
					name: 'Thornwarden',
					currentHealth: 18,
					maxHealth: 30,
					damageDealt: 12,
					contributionPercent: 60
				},
				{
					characterId: 'char-2',
					name: null,
					currentHealth: 9,
					maxHealth: 20,
					damageDealt: 8,
					contributionPercent: 40
				}
			]
		});

		expect(session.combat.enemy?.currentHealth).toBe(12);
		expect(session.combat.participants).toHaveLength(2);
		expect(session.combat.participants?.[0].contributionPercent).toBe(60);
		expect(session.combat.participants?.[1].name).toBeNull();
	});

	it('records the outcome of a won fight from the caller turn', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CombatTurn', {
			action: 'attack',
			playerDamage: 9,
			enemyRemainingHealth: 0,
			enemyDefeated: true,
			xpEarned: 25,
			goldEarned: 7
		});

		expect(session.combat.outcome).toEqual({
			kind: 'victory',
			xpEarned: 25,
			goldEarned: 7,
			xpLost: 0,
			goldLost: 0,
			hardcore: false
		});
		expect(session.combat.active).toBe(false);
	});

	it('applies combat turns to the enemy and the log', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CombatTurn', { action: 'attack', playerDamage: 12, enemyRemainingHealth: 18 });

		expect(session.combat.active).toBe(true);
		expect(session.combat.enemy?.currentHealth).toBe(18);
		expect(session.combat.log).toHaveLength(2);
	});

	it('keeps the enemy health when a turn does not report it', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CombatTurn', { action: 'defend' });

		expect(session.combat.enemy?.currentHealth).toBe(30);
	});

	it('keeps the whole fight in the log, bounded so it cannot grow without limit', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		for (let turn = 0; turn < 30; turn++) hub.emit('CombatTurn', { action: 'defend' });

		// E3: the panel shows every exchange, so the cap is a memory bound rather than a display rule.
		expect(session.combat.log).toHaveLength(31);
		expect(session.combat.log[0]).toContain('Combat started');
	});

	it('ends combat when the enemy is defeated', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CombatTurn', { action: 'attack', enemyRemainingHealth: 0, enemyDefeated: true });

		expect(session.combat.active).toBe(false);
		expect(session.combat.enemy?.currentHealth).toBe(0);
	});

	it('marks the player dead when a turn defeats them', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CombatTurn', { action: 'attack', playerRemainingHealth: 0, playerDefeated: true });

		expect(session.dead).toBe(true);
	});

	it('closes the fight when the server says the death ended it', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CombatTurn', {
			action: 'attack',
			playerRemainingHealth: 0,
			playerDefeated: true,
			goldLost: 3
		});
		hub.emit('CombatEnded', { characterId: 'char-1', reason: 'defeated' });

		// The death is what ends the fight, so the panel must go away — otherwise the map never renders again.
		expect(session.combat.active).toBe(false);
		expect(session.combat.outcome?.kind).toBe('defeat');
		// The turn's own loss figures survive the confirmation: `CombatEnded` must not rewrite them as a flee.
		expect(session.combat.outcome?.goldLost).toBe(3);
	});

	it('mirrors the death penalty the server reports', async () => {
		const session = await playing();
		session.stats = { ...session.stats, gold: 50, experience: 200 };

		hub.emit('CombatTurn', {
			action: 'attack',
			playerDamage: 3,
			playerDefeated: true,
			goldLost: 5,
			xpLost: 0
		} as CombatTurnPayload);

		expect(session.dead).toBe(true);
		expect(session.stats.gold).toBe(45);
		expect(session.stats.experience).toBe(200);
		expect(session.chat.at(-1)?.message).toBe('You lost 5 gold.');
	});

	it('moves the character to the respawn location the server reports', async () => {
		const session = await playing();
		session.dead = true;
		session.stats = {
			...session.stats,
			currentHealth: 0,
			maxHealth: 120,
			currentMana: 0,
			maxMana: 40
		};
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CharacterRespawned', {
			characterId: 'char-1',
			currentHealth: 25,
			currentMana: 40,
			locationSlug: 'inn',
			locationDisplayName: 'The Grey Cup',
			sicknessExpiresAt: '2026-01-01T00:05:00Z'
		} as CharacterRespawnedPayload);

		expect(session.dead).toBe(false);
		expect(session.location?.locationSlug).toBe('inn');
		// The respawn restored the bar server-side, so the sheet has to show that rather than the death's 0 HP.
		expect(session.stats.currentHealth).toBe(25);
		expect(session.stats.currentMana).toBe(40);
		// The server has already removed the combat session; a panel for the lost fight would cover the map.
		expect(session.combat.active).toBe(false);
		expect(session.chat.at(-1)?.message).toContain('respawned at The Grey Cup');
		expect(session.chat.at(-1)?.message).toContain('weakened');
	});

	it('closes combat with the reason, keeping the enemy for the summary', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		hub.emit('CombatEnded', { characterId: 'char-1', reason: 'Fled' });

		expect(session.combat.active).toBe(false);
		// The enemy stays so the summary can name what was fled from; only `active` closes the fight.
		expect(session.combat.enemy?.name).toBe('Grey Wolf');
		expect(session.combat.outcome?.kind).toBe('fled');
		expect(session.combat.log.at(-1)).toBe('Combat ended: Fled.');
		expect(session.chat.at(-1)?.message).toBe('Combat ended: Fled.');
	});

	it('closes a fight another character finished without calling it a death', async () => {
		const session = await connected();
		hub.emit('CombatStarted', combatStarted());

		// The player spent the fight defending, so their own turn carries no summary and the character is alive.
		hub.emit('CombatTurn', { action: 'defend', enemyDamage: 9, playerRemainingHealth: 21 });
		hub.emit('CombatEnded', { characterId: 'char-1', reason: 'shared kill' });

		// The server released this character's session because someone else landed the killing blow on the shared
		// enemy. The panel has to close — and the character was neither victorious nor defeated, so the summary
		// must stay empty rather than claim a death with no losses behind it.
		expect(session.combat.active).toBe(false);
		expect(session.dead).toBe(false);
		expect(session.combat.outcome).toBeNull();
		expect(session.combat.enemy?.name).toBe('Grey Wolf');
		expect(session.combat.log.at(-1)).toBe('Combat ended: shared kill.');
		expect(session.chat.at(-1)?.message).toBe('Combat ended: shared kill.');
	});

	it('marks death from damage and clears it on respawn', async () => {
		const session = await connected();

		hub.emit('DamageTaken', { damage: 50, currentHP: 0, maxHP: 100, isDead: true });
		expect(session.dead).toBe(true);
		expect(session.stats.currentHealth).toBe(0);

		hub.emit('CharacterRespawned');
		expect(session.dead).toBe(false);
		expect(session.chat.at(-1)?.message).toBe('You have respawned.');
	});

	it('announces defeated enemies', async () => {
		const session = await connected();
		hub.emit('EnemyDefeated');
		expect(session.chat.at(-1)?.message).toBe('Enemy defeated.');
	});
});

describe('GameSession progression and economy', () => {
	it('updates level and experience, announcing level ups', async () => {
		const session = await connected();

		hub.emit('ExperienceGained', {
			newLevel: 3,
			newExperience: 280,
			leveledUp: false,
			leveledUpTo: 0
		});
		expect(session.stats).toMatchObject({ level: 3, experience: 280 });
		expect(session.chat).toEqual([]);

		hub.emit('ExperienceGained', {
			newLevel: 4,
			newExperience: 10,
			leveledUp: true,
			leveledUpTo: 4
		});
		expect(session.stats.level).toBe(4);
		expect(session.chat.at(-1)?.message).toBe('Level up! You are now level 4.');
	});

	it('takes the re-derived pools from a level-up so the bar moves with the level', async () => {
		const session = await connected();

		hub.emit('ExperienceGained', {
			newLevel: 4,
			newExperience: 10,
			leveledUp: true,
			leveledUpTo: 4,
			maxHealth: 150,
			currentHealth: 120,
			maxMana: 60,
			currentMana: 40
		});

		expect(session.stats).toMatchObject({
			level: 4,
			maxHealth: 150,
			currentHealth: 120,
			maxMana: 60,
			currentMana: 40
		});
	});

	it('tracks gold from every gold-changing event', async () => {
		const session = await connected();

		hub.emit('GoldChanged', { goldAdded: 5, newGoldTotal: 47 });
		expect(session.stats.gold).toBe(47);

		hub.emit('ItemPurchased', { itemRef: 'potion', goldSpent: 7, remainingGold: 40 });
		expect(session.stats.gold).toBe(40);
		expect(session.chat.at(-1)?.message).toBe('Purchased potion.');

		hub.emit('ItemSold', { itemRef: 'dagger', goldReceived: 12, newGoldTotal: 52 });
		expect(session.stats.gold).toBe(52);
		expect(session.chat.at(-1)?.message).toBe('Sold dagger for 12 gold.');
	});

	it('advances the gold stat when a chest or a dialogue choice pays out server-side', async () => {
		const session = await connected();

		// Chest gold and dialogue gold are paid by the server, which announces GoldChanged with its own
		// total; the reward event itself carries the loot, not the purse. That is what used to leave
		// stats.gold stale until a reload.
		hub.emit('ChestOpened', {
			success: true,
			chestId: 'chest-1',
			displayName: 'Mossy Strongbox',
			items: [],
			gold: 12,
			message: 'Opened the Mossy Strongbox: and 12 gold.',
			remainingChests: []
		});
		expect(session.stats.gold).toBe(0);

		hub.emit('GoldChanged', {
			characterId: 'char-1',
			goldAdded: 12,
			newGoldTotal: 59,
			source: 'Chest'
		});
		expect(session.stats.gold).toBe(59);

		hub.emit('NpcOptionChosen', {
			success: true,
			speakerSlug: 'village-blacksmith',
			displayName: 'Mira',
			response: 'Take it, and mind the edge.',
			applied: ['25 gold'],
			next: null,
			ended: true
		});
		hub.emit('GoldChanged', {
			characterId: 'char-1',
			goldAdded: 25,
			newGoldTotal: 84,
			source: 'Dialogue:village-blacksmith'
		});

		expect(session.stats.gold).toBe(84);
	});

	it('updates unspent attribute points and mirrors the allocated attributes', async () => {
		const session = await connected();

		hub.emit('AttributePointsAllocated', {
			remainingPoints: 0,
			attrs: { Strength: 12, Dexterity: 11 }
		});

		expect(session.stats.unspentAttributePoints).toBe(0);
		expect(session.attributes).toMatchObject({ strength: 12, dexterity: 11 });
		expect(session.attributes.constitution).toBe(0);
	});

	it('restores stats after resting', async () => {
		const session = await connected();

		hub.emit('CharacterRested', {
			locationId: 'inn',
			currentHealth: 100,
			maxHealth: 100,
			currentMana: 40,
			maxMana: 40,
			goldRemaining: 32
		});

		expect(session.stats).toMatchObject({ currentHealth: 100, currentMana: 40, gold: 32 });
		expect(session.chat.at(-1)?.message).toBe('You feel rested.');
	});

	it('stores the inventory snapshot without touching overlays', async () => {
		const session = await connected();
		const sword = item('sword', { name: 'Sword', isEquipped: true });

		hub.emit('InventoryLoaded', { items: [sword], equipped: { MainHand: sword } });
		expect(session.inventory).toEqual([sword]);
		expect(session.equippedEntries).toEqual([['MainHand', sword]]);
		expect(session.equippedItems).toEqual([sword]);

		hub.emit('InventoryLoaded', { items: null, equipped: null });
		expect(session.inventory).toEqual([]);
		expect(session.equipped).toEqual({});
	});

	it('sorts the bag and counts only the carried items', async () => {
		const session = await connected();
		const sword = item('sword', { name: 'Sword', isEquipped: true });
		const arrow = item('arrow', { name: 'Arrow', quantity: 20, isStackable: true });
		const potion = item('potion', { name: 'Potion' });

		session.inventory = [sword, potion, arrow];

		expect(session.bagItems.map((entry) => entry.name)).toEqual(['Arrow', 'Potion', 'Sword']);
		expect(session.carriedItemCount).toBe(2);
	});

	it('opens and closes the item inspector', async () => {
		const session = await connected();
		const sword = item('sword');

		expect(session.inspectedItem).toBeNull();
		session.inspectItem(sword);
		expect(session.inspectedItem).toEqual(sword);
		session.closeInspect();
		expect(session.inspectedItem).toBeNull();
	});

	it('updates equipment and announces equips, unequips and cleared slots', async () => {
		const session = await connected();
		const sword = item('sword');

		hub.emit('ItemEquipped', { slot: 'MainHand', itemRef: 'sword', equipped: { MainHand: sword } });
		expect(session.equipped).toEqual({ MainHand: sword });
		expect(session.chat.at(-1)?.message).toBe('Equipped sword.');

		hub.emit('ItemEquipped', { slot: 'MainHand', itemRef: null });
		expect(session.equipped).toEqual({ MainHand: sword });
		expect(session.chat.at(-1)?.message).toBe('Unequipped MainHand.');

		hub.emit('ItemEquipped', { slot: 'MainHand', itemRef: 'axe', clearedSlots: ['OffHand'] });
		expect(session.chat.at(-1)?.message).toBe('OffHand freed (two-handed weapon).');
	});

	it('applies a used item to the vitals', async () => {
		const session = await connected();

		hub.emit('ItemUsed', {
			itemRef: 'potion',
			remainingQuantity: 2,
			currentHealth: 90,
			maxHealth: 100,
			currentMana: 30,
			maxMana: 40,
			message: ''
		});

		expect(session.stats).toMatchObject({ currentHealth: 90, currentMana: 30, maxMana: 40 });
		expect(session.chat.at(-1)?.message).toBe('Used potion.');
	});

	it('tracks the items lying on the ground', async () => {
		const session = await connected();
		const rock = { id: 'ground-1', itemRef: 'rock', name: 'Rock', rarity: 'Common', quantity: 1 };

		hub.emit('GroundItemsChanged', { items: [rock] });
		expect(session.groundItems).toEqual([rock]);

		hub.emit('GroundItemsChanged', { items: [], itemRef: 'rock' });
		expect(session.groundItems).toEqual([]);
		expect(session.chat.at(-1)?.message).toBe('The rock is now on the ground.');
	});

	it('announces dropped items with the remaining quantity', async () => {
		const session = await connected();

		hub.emit('ItemDropped', { itemRef: 'arrow', remainingQuantity: 9 });
		expect(session.chat.at(-1)?.message).toBe('Discarded arrow (9 left).');

		hub.emit('ItemDropped', { itemRef: 'rock', remainingQuantity: 0 });
		expect(session.chat.at(-1)?.message).toBe('Discarded rock.');
	});

	it('opens the shop and requests its catalog', async () => {
		const session = await connected();

		hub.emit('ShopVisited', { zoneId: 'zone-1', zoneName: 'Aldenmere' });

		expect(session.shopZone).toBe('Aldenmere');
		expect(session.showShop).toBe(true);
		expect(hub.methods()).toEqual(['GetShopCatalog']);
	});

	it('stores the shop catalog', async () => {
		const session = await connected();
		const catalog = [{ slug: 'potion', name: 'Potion', price: 7 }];

		hub.emit('ShopCatalog', { zoneId: 'zone-1', catalog });
		expect(session.shopCatalog).toEqual(catalog);

		hub.emit('ShopCatalog', { zoneId: 'zone-1', catalog: null });
		expect(session.shopCatalog).toEqual([]);
	});

	it('accepts the quest log as an array or a wrapped object', async () => {
		const session = await connected();
		const quest = { slug: 'rats', title: 'Rat Problem' };
		const available = { slug: 'bats', title: 'Bat Problem' };

		hub.emit('QuestLogReceived', [quest]);
		expect(session.quests).toEqual([quest]);

		hub.emit('QuestLogReceived', { quests: [], available: [available] });
		expect(session.quests).toEqual([]);
		expect(session.availableQuests).toEqual([available]);

		hub.emit('QuestLogReceived', {});
		expect(session.quests).toEqual([]);
		expect(session.availableQuests).toEqual([available]);
	});

	it('announces an objective completion once, from the snapshot diff', async () => {
		const session = await connected();
		const quest = (complete: boolean) => ({
			slug: 'rats',
			title: 'Clear the cellar',
			description: '',
			status: 'Active',
			goldReward: 10,
			xpReward: 20,
			canTurnIn: complete,
			objectives: [{ key: 'kill:giant-rat', current: complete ? 3 : 2, required: 3, complete }]
		});

		hub.emit('QuestLogReceived', [quest(false)]);
		expect(session.chat.some((entry) => entry.message.startsWith('Objective complete'))).toBe(
			false
		);

		hub.emit('QuestLogReceived', [quest(true)]);
		expect(
			session.chat.filter((entry) => entry.message.startsWith('Objective complete'))
		).toHaveLength(1);

		// The same snapshot again must not repeat the announcement.
		hub.emit('QuestLogReceived', [quest(true)]);
		expect(
			session.chat.filter((entry) => entry.message.startsWith('Objective complete'))
		).toHaveLength(1);
	});

	it('tracks active quests with their nearest incomplete objective', async () => {
		const session = await connected();
		hub.emit('QuestLogReceived', {
			quests: [
				{
					slug: 'rats',
					title: 'Clear the cellar',
					description: '',
					status: 'Active',
					goldReward: 10,
					xpReward: 20,
					canTurnIn: false,
					objectives: [
						{ key: 'kill:giant-rat', current: 3, required: 3, complete: true },
						{ key: 'collect:tail', current: 1, required: 2, complete: false }
					]
				},
				{
					slug: 'done',
					title: 'Finished',
					description: '',
					status: 'Completed',
					goldReward: 0,
					xpReward: 0,
					canTurnIn: false,
					objectives: []
				}
			]
		});

		expect(session.trackedQuests).toHaveLength(1);
		expect(session.trackedQuests[0].objective?.key).toBe('collect:tail');
	});

	it('shows a turn-in toast the player can dismiss', async () => {
		const session = await connected();

		hub.emit('QuestTurnedIn', { slug: 'rats', goldReward: 10, xpReward: 20, quests: [] });

		expect(session.questTurnInToast).toEqual({ slug: 'rats', gold: 10, xp: 20 });
		session.dismissQuestToast();
		expect(session.questTurnInToast).toBeNull();
	});

	it('moves the gold stat on the turn-in announcement, not on the reward toast', async () => {
		const session = await connected();

		// The reward event names what was earned for the toast; the purse moves on GoldChanged, which the
		// server sends from its own post-payment total. Without the second event stats.gold stayed at
		// whatever CharacterSelected seeded until the next character load.
		hub.emit('QuestTurnedIn', { slug: 'rats', goldReward: 25, xpReward: 150, quests: [] });
		expect(session.stats.gold).toBe(0);
		expect(session.questTurnInToast).toEqual({ slug: 'rats', gold: 25, xp: 150 });

		hub.emit('GoldChanged', {
			characterId: 'char-1',
			goldAdded: 25,
			newGoldTotal: 84,
			source: 'Quest:rats'
		});

		expect(session.stats.gold).toBe(84);
	});

	it('records a turned-in quest and announces the rewards', async () => {
		const session = await connected();

		hub.emit('QuestTurnedIn', {
			slug: 'rats',
			goldReward: 25,
			xpReward: 150,
			quests: []
		});

		expect(session.quests).toEqual([]);
		expect(session.chat.at(-1)?.message).toBe('Quest complete: rats (+25 gold, +150 XP).');
	});
});

/**
 * Slash commands and the moderation/staff broadcasts.
 *
 * These paths existed on the server but had no client surface before the parity pass: chat went
 * straight to the channel-specific methods, and nine `SendAsync` events had no subscriber.
 */
describe('GameSession chat commands', () => {
	it('routes slash commands through SendChatMessage regardless of the active channel', async () => {
		const session = await connected();
		session.chatChannel = 'Global';

		await session.sendChat('  /who  ');

		expect(hub.invocations).toEqual([{ method: 'SendChatMessage', args: [{ message: '/who' }] }]);
	});

	it('keeps plain messages on their channel-specific path', async () => {
		const session = await connected();
		session.chatChannel = 'Global';

		await session.sendChat('hello world');

		expect(hub.invocations).toEqual([
			{ method: 'SendGlobalMessage', args: [{ message: 'hello world' }] }
		]);
	});

	it('stores the permission-filtered command list returned by the hub', async () => {
		hub.results.set('GetChatCommands', [
			{ command: 'who', usage: '/who', description: 'List players', requiredPermission: null }
		]);

		const session = await connected();

		expect(session.chatCommands).toEqual([
			{ command: 'who', usage: '/who', description: 'List players', requiredPermission: null }
		]);
	});

	it('leaves the command list empty when the hub cannot provide it', async () => {
		const session = await connected();

		expect(session.chatCommands).toEqual([]);
	});
});

describe('GameSession moderation and staff broadcasts', () => {
	it('surfaces a warning as an error and a system line', async () => {
		const session = await connected();

		hub.emit('OnWarned', { reason: 'spamming', newWarnCount: 2 });

		expect(session.error).toBe('A moderator warned you: spamming (2 total).');
		expect(session.chat.at(-1)?.message).toBe('Warning received: spamming (2 total).');
	});

	it('announces a mute that never expires', async () => {
		const session = await connected();

		hub.emit('OnMuted', { reason: null, until: null });

		expect(session.chat.at(-1)?.message).toBe('You have been muted permanently.');
	});

	it('renders an emote into the zone chat log', async () => {
		const session = await connected();

		hub.emit('OnEmote', { characterId: 'c2', characterName: 'Aria', action: 'waves hello' });

		expect(session.chat.at(-1)).toMatchObject({
			channel: 'Zone',
			sender: 'Aria',
			message: '* waves hello *'
		});
	});

	it('renders an announcement as a system line', async () => {
		const session = await connected();

		hub.emit('OnAnnouncement', { message: 'Server restart in 5 minutes', severity: 'warning' });

		expect(session.chat.at(-1)?.message).toBe('[warning] Server restart in 5 minutes');
	});

	it('re-enters the zone it was teleported to', async () => {
		const session = await connected();

		hub.emit('OnTeleported', { zoneId: 'zone-2', zoneName: 'Emberfall' });

		expect(hub.lastCall('EnterZone')).toEqual(['zone-2']);
		expect(session.chat.at(-1)?.message).toBe('You were moved to Emberfall.');
	});

	it('re-enters the zone it was summoned to', async () => {
		const session = await connected();

		hub.emit('OnSummoned', { byCharacterName: 'Aria', zoneId: 'zone-3' });

		expect(hub.lastCall('EnterZone')).toEqual(['zone-3']);
		expect(session.chat.at(-1)?.message).toBe('You were summoned by Aria.');
	});

	it('refreshes the inventory when staff grant an item', async () => {
		const session = await connected();

		hub.emit('OnItemReceived', { itemSlug: 'iron-sword', quantity: 2, givenByUsername: 'gm' });

		expect(hub.lastCall('GetInventory')).toEqual([]);
		expect(session.chat.at(-1)?.message).toBe('Received 2x iron-sword from gm.');
	});

	it('toggles ignore and hides the ignored character chat', async () => {
		const session = await connected();

		hub.emit('CharacterIgnored', { characterId: 'c9', characterName: 'Troll' });
		expect(session.ignoredCharacterIds).toEqual(['c9']);

		hub.emit('ReceiveChatMessage', {
			characterId: 'c9',
			channel: 'Zone',
			sender: 'Troll',
			message: 'you stink',
			timestamp: '2026-01-01T00:00:00Z'
		});
		expect(session.chat.some((entry) => entry.message === 'you stink')).toBe(false);

		hub.emit('CharacterIgnored', { characterId: 'c9', characterName: 'Troll' });
		expect(session.ignoredCharacterIds).toEqual([]);
	});

	it('clears zone state when the character leaves the zone', async () => {
		const session = await connected();
		session.zone = zone();
		session.occupants = [{ characterId: 'c2', characterName: 'Aria', enteredAt: '2026-01-01' }];

		hub.emit('ZoneLeft');

		expect(session.zone).toBeNull();
		expect(session.occupants).toEqual([]);
		expect(session.chat.at(-1)?.message).toBe('You left the zone.');
	});
});

describe('conversations', () => {
	const dialogue = {
		speakerSlug: 'wayfarer-elder',
		displayName: 'Wayfarer Elder',
		occupation: 'townspeople',
		entrySlug: 'elder-greeting',
		prompt: 'The wood remembers.',
		hasConversation: true,
		options: [
			{
				key: 'ask-about-woods',
				label: 'What happened in the wood?',
				enabled: true,
				blockedReason: null,
				consequences: ['25 gold']
			}
		]
	};

	it('greets and then reads the conversation behind it', async () => {
		const session = await connected();

		await session.startConversation('wayfarer-elder');

		expect(hub.invocations.slice(-2)).toEqual([
			{ method: 'TalkToNpc', args: ['wayfarer-elder'] },
			{ method: 'GetNpcDialogue', args: [{ npcSlug: 'wayfarer-elder', entrySlug: null }] }
		]);
	});

	it('opens the panel when the conversation arrives and closes it on request', async () => {
		const session = await connected();

		hub.emit('NpcDialogue', dialogue);
		expect(session.dialogue?.speakerSlug).toBe('wayfarer-elder');

		session.closeDialogue();
		expect(session.dialogue).toBeNull();
	});

	it('takes a choice in the open conversation', async () => {
		const session = await connected();
		hub.emit('NpcDialogue', dialogue);

		await session.chooseNpcOption('ask-about-woods');

		expect(hub.invocations.at(-1)).toEqual({
			method: 'ChooseNpcOption',
			args: [
				{ npcSlug: 'wayfarer-elder', optionKey: 'ask-about-woods', entrySlug: 'elder-greeting' }
			]
		});
		expect(session.dialogueBusy).toBeNull();
	});

	it('does nothing when no conversation is open', async () => {
		const session = await connected();

		await session.chooseNpcOption('ask-about-woods');

		expect(hub.invocations.some((call) => call.method === 'ChooseNpcOption')).toBe(false);
	});

	it('logs the reply and what it changed, then closes when the option ends the conversation', async () => {
		const session = await connected();
		hub.emit('NpcDialogue', dialogue);

		hub.emit('NpcOptionChosen', {
			success: true,
			speakerSlug: 'wayfarer-elder',
			displayName: 'Wayfarer Elder',
			response: 'Mind the mist.',
			applied: ['25 gold'],
			next: null,
			ended: true
		});

		expect(session.dialogue).toBeNull();
		expect(session.chat.at(-2)?.message).toBe('Wayfarer Elder: “Mind the mist.”');
		expect(session.chat.at(-1)?.message).toBe('25 gold');
	});

	it('continues into the next entry instead of closing', async () => {
		const session = await connected();
		hub.emit('NpcDialogue', dialogue);

		hub.emit('NpcOptionChosen', {
			success: true,
			speakerSlug: 'wayfarer-elder',
			displayName: 'Wayfarer Elder',
			response: 'Ask away.',
			applied: [],
			next: { ...dialogue, entrySlug: 'elder-follow-up', prompt: 'Ask away.' },
			ended: false
		});

		expect(session.dialogue?.entrySlug).toBe('elder-follow-up');
	});
});
