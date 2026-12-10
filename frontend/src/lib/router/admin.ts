import { callTool } from './client';
import { normalizeStatus, type NodeStatus } from './nodes';

/** An identity on the auth node and the nodes it may use (one-way grants). */
export interface NodeIdentity {
	id: string;
	name?: string;
	status?: NodeStatus;
	isAdmin: boolean;
	allowedNodes: string[];
}

type Json = Record<string, unknown>;
const isObject = (value: unknown): value is Json =>
	typeof value === 'object' && value !== null && !Array.isArray(value);
const strings = (value: unknown): string[] =>
	Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : [];

/** Router: NodePermissionModel { nodeId, isAdmin, allowedTargetNodes }; mock: { …, allowedNodes, name, status }. */
export function normalizeIdentity(value: unknown): NodeIdentity {
	const identity = isObject(value) ? value : {};
	return {
		id: typeof identity.nodeId === 'string' ? identity.nodeId : 'unknown',
		name: typeof identity.name === 'string' ? identity.name : undefined,
		status: identity.status == null ? undefined : normalizeStatus(identity.status),
		isAdmin: identity.isAdmin === true,
		allowedNodes: strings(identity.allowedTargetNodes ?? identity.allowedNodes)
	};
}

export async function adminListNodes(): Promise<NodeIdentity[]> {
	const data = await callTool('admin_list_nodes');
	const list = Array.isArray(data)
		? data
		: isObject(data) && Array.isArray(data.nodes)
			? data.nodes
			: [];
	return list.map(normalizeIdentity).sort((a, b) => a.id.localeCompare(b.id));
}

/** Lets `nodeId` use (add) or stop using (remove) the given target nodes. */
export async function adminUpdatePermissions(
	nodeId: string,
	changes: { add?: string[]; remove?: string[] }
): Promise<void> {
	await callTool('admin_update_node_permissions', {
		target_node_id: nodeId,
		add_allowed_nodes: changes.add ?? [],
		remove_allowed_nodes: changes.remove ?? []
	});
}

export async function adminPromoteNode(nodeId: string): Promise<void> {
	await callTool('admin_promote_node', { target_node_id: nodeId, confirm: true });
}

/** Revokes the identity and evicts the node from routing. Cannot be undone. */
export async function adminDeleteNode(nodeId: string): Promise<void> {
	await callTool('admin_delete_node', { target_node_id: nodeId, confirm: true });
}
