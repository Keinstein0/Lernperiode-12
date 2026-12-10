import { callTool } from './client';

/** Node liveness as the router sees it (heartbeat status). */
export type NodeStatus = 'free' | 'busy' | 'offline' | 'unknown';

export interface AgentSkill {
	id: string;
	name: string;
	description: string;
	tags: string[];
}

/** One worker node, normalized from the router's or the mock's response shape. */
export interface AgentNode {
	id: string;
	name: string;
	description: string;
	status: NodeStatus;
	skills: AgentSkill[];
	workspaceModes: string[];
	/** Router-side capability tags (router: NodeModel.capabilities). */
	capabilities: string[];
	version?: string;
	url?: string;
	lastSeen?: string;
	/** Cosine similarity to the get_nodes query. */
	score?: number;
	streaming: boolean;
	extendedCard: boolean;
	/** The raw AgentCard, if the response contained one. */
	card?: Record<string, unknown>;
}

type Json = Record<string, unknown>;

const isObject = (value: unknown): value is Json =>
	typeof value === 'object' && value !== null && !Array.isArray(value);
const str = (value: unknown): string | undefined => (typeof value === 'string' ? value : undefined);
const strings = (value: unknown): string[] =>
	Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : [];

/** Router: enum Free/Busy/Offline (number or string); mock: 'free' | 'busy' | 'offline'. */
export function normalizeStatus(value: unknown): NodeStatus {
	if (typeof value === 'number') return (['free', 'busy', 'offline'] as const)[value] ?? 'unknown';
	const status = String(value ?? '').toLowerCase();
	if (status === 'free' || status === 'idle') return 'free';
	if (status === 'busy' || status === 'offline') return status;
	return 'unknown';
}

function normalizeSkill(value: unknown): AgentSkill {
	// The mock's get_nodes summary lists skill ids only.
	if (typeof value === 'string') return { id: value, name: value, description: '', tags: [] };
	const skill = isObject(value) ? value : {};
	const id = str(skill.id) ?? str(skill.name) ?? 'skill';
	return {
		id,
		name: str(skill.name) ?? id,
		description: str(skill.description) ?? '',
		tags: strings(skill.tags)
	};
}

/**
 * Accepts every node shape we get back:
 * - router get_nodes:  { node: NodeModel, similarityScore }
 * - router get_node:   NodeModel { nodeId, hostUrl, capabilities, workspaceModes, agentCard, status, lastSeen }
 * - mock get_nodes:    { nodeId, name, description, status, skills: string[], workspaceModes, score }
 * - mock get_node:     { nodeId, status, lastSeen, agentCard }
 */
export function normalizeNode(value: unknown): AgentNode {
	const outer = isObject(value) ? value : {};
	const node = isObject(outer.node) ? outer.node : outer;
	const card = isObject(node.agentCard) ? node.agentCard : undefined;
	const capabilities = isObject(card?.capabilities) ? card.capabilities : {};
	const id = str(node.nodeId) ?? str(node.id) ?? 'unknown-node';
	const score = outer.similarityScore ?? outer.score ?? node.score;
	return {
		id,
		name: str(card?.name) ?? str(node.name) ?? id,
		description: str(card?.description) ?? str(node.description) ?? '',
		status: normalizeStatus(node.status),
		skills: (Array.isArray(card?.skills)
			? card.skills
			: Array.isArray(node.skills)
				? node.skills
				: []
		).map(normalizeSkill),
		workspaceModes: strings(node.workspaceModes).length
			? strings(node.workspaceModes)
			: strings(card?.workspaceModes),
		capabilities: strings(node.capabilities),
		version: str(card?.version),
		url: str(node.hostUrl) ?? str(card?.url),
		lastSeen: str(node.lastSeen),
		score: typeof score === 'number' ? score : undefined,
		streaming: capabilities.streaming === true,
		extendedCard:
			capabilities.extendedAgentCard === true || card?.supportsAuthenticatedExtendedCard === true,
		card
	};
}

function nodeList(data: unknown): unknown[] {
	if (Array.isArray(data)) return data;
	if (isObject(data) && Array.isArray(data.nodes)) return data.nodes;
	return [];
}

const names = new Map<string, string>();

/** Display name of a node seen before (for notifications); falls back to the id. */
export const nodeName = (nodeId: string) => names.get(nodeId) ?? nodeId;

/** get_nodes: nodes the caller may read, ranked by similarity to `query` (best first). */
export async function getNodes(query = ''): Promise<AgentNode[]> {
	const nodes = nodeList(await callTool('get_nodes', { query })).map(normalizeNode);
	nodes.forEach((n) => names.set(n.id, n.name));
	return nodes;
}

/** get_node: one node with its full AgentCard. */
export async function getNode(nodeId: string): Promise<AgentNode | null> {
	const data = await callTool('get_node', { node_id: nodeId });
	const node = data ? normalizeNode(data) : null;
	if (node) names.set(node.id, node.name);
	return node;
}

/** get_extended_agent_card: extra card details, only for nodes that advertise them. */
export async function getExtendedAgentCard(nodeId: string): Promise<Json> {
	const data = await callTool('get_extended_agent_card', { node_id: nodeId });
	return isObject(data) ? data : { value: data };
}

/** Human-readable "last seen" for heartbeat timestamps. */
export function relativeTime(iso: string | undefined): string {
	if (!iso) return '—';
	const date = new Date(iso);
	if (Number.isNaN(date.getTime())) return iso;
	const seconds = Math.round((Date.now() - date.getTime()) / 1000);
	if (seconds < 10) return 'just now';
	if (seconds < 60) return `${seconds} s ago`;
	if (seconds < 3600) return `${Math.round(seconds / 60)} min ago`;
	if (seconds < 86400) return `${Math.round(seconds / 3600)} h ago`;
	return date.toLocaleString();
}
