/**
 * Router connection settings ("session").
 *
 * The router has no login route yet, so the caller pastes a Bearer token created with
 * `integration_tests/get_token.py`. The token is kept in sessionStorage (cleared when the
 * tab closes); the router URL and display name stay in localStorage.
 */

export type ConnectionMode = 'mock' | 'router';

export interface Connection {
	/** MCP endpoint, absolute (http://localhost:3333/mcp) or same-origin (/mcp). */
	url: string;
	/** Caller Bearer token from the auth node. Not needed for the local mock. */
	token: string | null;
	/** Name shown in the top bar, e.g. the identity the token belongs to. */
	label: string;
	mode: ConnectionMode;
}

const CONNECTION_KEY = 'unisk-connection';
const TOKEN_KEY = 'unisk-caller-token';

/** Mock MCP server from mock-mcp-server/ (npm run dev). */
export const MOCK_URL: string = import.meta.env.VITE_MOCK_MCP_URL ?? 'http://localhost:3333/mcp';
/** Router through the Vite dev proxy (see vite.config.ts, ROUTER_URL). */
export const ROUTER_URL: string = import.meta.env.VITE_ROUTER_MCP_URL ?? '/mcp';

const listeners = new Set<(connection: Connection | null) => void>();

function browser(): boolean {
	return typeof localStorage !== 'undefined' && typeof sessionStorage !== 'undefined';
}

export function getConnection(): Connection | null {
	if (!browser()) return null;
	try {
		const raw = localStorage.getItem(CONNECTION_KEY);
		if (!raw) return null;
		const stored = JSON.parse(raw) as Omit<Connection, 'token'>;
		if (typeof stored.url !== 'string' || !stored.url) return null;
		const token = sessionStorage.getItem(TOKEN_KEY);
		// A router connection without a token (new tab, token cleared) is not usable.
		if (stored.mode === 'router' && !token) return null;
		return { url: stored.url, label: stored.label || 'Caller', mode: stored.mode, token };
	} catch {
		return null;
	}
}

/** Last used URL/mode, also when the token is gone, to prefill the login form. */
export function getLastConnection(): Omit<Connection, 'token'> | null {
	if (!browser()) return null;
	try {
		const raw = localStorage.getItem(CONNECTION_KEY);
		return raw ? (JSON.parse(raw) as Omit<Connection, 'token'>) : null;
	} catch {
		return null;
	}
}

export function saveConnection(connection: Connection): void {
	if (!browser()) return;
	const { token, ...rest } = connection;
	localStorage.setItem(CONNECTION_KEY, JSON.stringify(rest));
	if (token) sessionStorage.setItem(TOKEN_KEY, token);
	else sessionStorage.removeItem(TOKEN_KEY);
	listeners.forEach((listener) => listener(connection));
}

/** Signs out: forgets the token but keeps the URL for the next sign-in. */
export function clearConnection(): void {
	if (!browser()) return;
	sessionStorage.removeItem(TOKEN_KEY);
	const last = getLastConnection();
	if (last?.mode === 'mock') localStorage.removeItem(CONNECTION_KEY);
	listeners.forEach((listener) => listener(null));
}

export function onConnectionChange(listener: (connection: Connection | null) => void): () => void {
	listeners.add(listener);
	return () => listeners.delete(listener);
}

/** Key prefix for browser-local data that belongs to one router (tasks, projects). */
export function storageScope(connection: Connection | null = getConnection()): string {
	return connection ? `${connection.mode}:${connection.url}` : 'none';
}
