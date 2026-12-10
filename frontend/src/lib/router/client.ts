import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StreamableHTTPClientTransport } from '@modelcontextprotocol/sdk/client/streamableHttp.js';
import { ResultSchema } from '@modelcontextprotocol/sdk/types.js';
import { getConnection, type Connection } from './session';

/**
 * Thin MCP client for the router's /mcp endpoint (newrouter/ or mock-mcp-server/).
 *
 * Both servers are supported:
 * - the mock returns `structuredContent` and errors as `{ error: { code, message } }`
 * - the router (C# MCP SDK) returns JSON as text content and errors as plain text
 */

export class RouterError extends Error {
	constructor(
		public readonly code: string,
		message: string
	) {
		super(message);
		this.name = 'RouterError';
	}
}

interface CachedClient {
	key: string;
	client: Promise<Client>;
	tools?: Promise<Set<string>>;
}

let cached: CachedClient | null = null;

function absoluteUrl(url: string): URL {
	const base = typeof location === 'undefined' ? 'http://localhost' : location.origin;
	return new URL(url, base);
}

async function connect(connection: Connection): Promise<Client> {
	const client = new Client({ name: 'unisk-frontend', version: '0.2.0' });
	const headers: Record<string, string> = {};
	if (connection.token) headers.Authorization = `Bearer ${connection.token}`;
	const transport = new StreamableHTTPClientTransport(absoluteUrl(connection.url), {
		requestInit: { headers }
	});
	try {
		await client.connect(transport);
	} catch (err) {
		throw toRouterError(err, connection);
	}
	return client;
}

function requireConnection(): Connection {
	const connection = getConnection();
	if (!connection) throw new RouterError('NOT_CONNECTED', 'Not signed in to a router.');
	return connection;
}

function clientFor(connection: Connection): CachedClient {
	const key = `${connection.url}\n${connection.token ?? ''}`;
	if (cached?.key === key) return cached;

	const previous = cached;
	const entry: CachedClient = { key, client: connect(connection) };
	cached = entry;
	entry.client.catch(() => {
		if (cached === entry) cached = null; // retry on the next call
	});
	previous?.client.then((c) => c.close()).catch(() => {});
	return entry;
}

/** Drops the shared client, e.g. after signing out. */
export function resetClient(): void {
	cached?.client.then((c) => c.close()).catch(() => {});
	cached = null;
}

/** Names of the tools the server offers (the mock has extras like get_tasks). */
export async function listToolNames(
	connection: Connection = requireConnection()
): Promise<Set<string>> {
	const entry = clientFor(connection);
	// Not client.listTools(): the SDK validates every inputSchema strictly and rejects the
	// router's `"message": true` (C# JsonElement parameters of send_task / send_task_stream),
	// although `true` is valid JSON Schema. Only the tool names are needed here.
	entry.tools ??= entry.client
		.then((client) => client.request({ method: 'tools/list', params: {} }, ResultSchema))
		.then((res) => {
			const tools = Array.isArray(res.tools) ? (res.tools as { name?: unknown }[]) : [];
			return new Set(
				tools.map((tool) => tool.name).filter((n): n is string => typeof n === 'string')
			);
		});
	entry.tools.catch(() => {
		entry.tools = undefined;
	});
	return entry.tools;
}

export async function hasTool(name: string): Promise<boolean> {
	try {
		return (await listToolNames()).has(name);
	} catch {
		return false;
	}
}

function textOf(content: unknown): string {
	if (!Array.isArray(content)) return '';
	return content
		.filter(
			(c): c is { type: 'text'; text: string } => c?.type === 'text' && typeof c.text === 'string'
		)
		.map((c) => c.text)
		.join('');
}

/** Parses a successful tool result into plain data. */
export function parseToolResult(result: {
	content?: unknown;
	structuredContent?: unknown;
}): unknown {
	let data: unknown = result.structuredContent;
	if (data === undefined || data === null) {
		const text = textOf(result.content);
		if (!text) return null;
		try {
			data = JSON.parse(text);
		} catch {
			return text;
		}
	}
	// The C# SDK wraps non-object results (lists, booleans) as { result: ... }.
	if (data && typeof data === 'object' && !Array.isArray(data)) {
		const keys = Object.keys(data);
		if (keys.length === 1 && keys[0] === 'result') return (data as { result: unknown }).result;
	}
	return data;
}

/** Turns an isError tool result into a RouterError. */
export function parseToolError(content: unknown): RouterError {
	const text = textOf(content);
	try {
		const { error } = JSON.parse(text) as { error?: { code?: string; message?: string } };
		if (error) return new RouterError(error.code ?? 'TOOL_ERROR', error.message ?? text);
	} catch {
		/* plain text from the router */
	}
	const generic = /^An error occurred invoking '([^']+)'/.exec(text);
	if (generic) {
		return new RouterError(
			'TOOL_ERROR',
			`The router could not run ${generic[1]}. Common causes: no permission for that node, ` +
				'the node is offline, or the caller token expired (tokens are valid for 15 minutes).'
		);
	}
	return new RouterError('TOOL_ERROR', text || 'The tool call failed.');
}

function toRouterError(err: unknown, connection: Connection): RouterError {
	if (err instanceof RouterError) return err;
	const message = err instanceof Error ? err.message : String(err);
	const status =
		typeof (err as { code?: unknown })?.code === 'number' ? (err as { code: number }).code : 0;
	if (/Origin not allowed/i.test(message)) {
		const origin = typeof location === 'undefined' ? 'this origin' : location.origin;
		return new RouterError(
			'ORIGIN_NOT_ALLOWED',
			`The router refused requests from ${origin}. Add it to Mcp__AllowedOrigins.`
		);
	}
	if (status === 401 || /Unauthorized/i.test(message)) {
		return new RouterError('UNAUTHORIZED', 'The router rejected the caller token. Sign in again.');
	}
	if (status >= 500 || /Failed to fetch|NetworkError|ECONNREFUSED|fetch failed/i.test(message)) {
		return new RouterError(
			'UNREACHABLE',
			`Cannot reach ${connection.url}. Check that the ${connection.mode === 'mock' ? 'mock MCP server' : 'router'} is running.`
		);
	}
	return new RouterError('CONNECTION_FAILED', message.replace(/^Streamable HTTP error: /, ''));
}

/** Calls a router tool and returns its parsed result. Throws RouterError on any failure. */
export async function callTool<T = unknown>(
	name: string,
	args: Record<string, unknown> = {},
	connection: Connection = requireConnection()
): Promise<T> {
	const entry = clientFor(connection);
	const client = await entry.client;
	let result: Awaited<ReturnType<Client['callTool']>>;
	try {
		result = await client.callTool({ name, arguments: args });
	} catch (err) {
		// The server may have dropped our MCP session (restart): reconnect on the next call.
		if (cached === entry) cached = null;
		throw toRouterError(err, connection);
	}
	if (result.isError) throw parseToolError(result.content);
	return parseToolResult(result as { content?: unknown; structuredContent?: unknown }) as T;
}

/** Connects with the given settings and runs one cheap read to prove they work. */
export async function testConnection(connection: Connection): Promise<{ tools: number }> {
	const tools = await listToolNames(connection);
	await callTool('get_nodes', { query: '' }, connection);
	return { tools: tools.size };
}

export function errorMessage(err: unknown): string {
	return err instanceof Error ? err.message : String(err);
}
