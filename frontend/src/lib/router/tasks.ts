import { callTool, hasTool } from './client';
import { storageScope } from './session';

/**
 * A2A tasks through the router's MCP tools (send_task, get_task, cancel_task).
 *
 * The router has no task list yet (get_tasks is "planned" and only the mock has it), so the
 * frontend keeps a browser-local index of the tasks it started: id, node, context and title.
 * Task state always comes from the router; the index only remembers what to ask for.
 */

export type TaskState =
	| 'submitted'
	| 'working'
	| 'input-required'
	| 'auth-required'
	| 'completed'
	| 'failed'
	| 'canceled'
	| 'rejected'
	| 'unknown';

export type TaskPart =
	| { kind: 'text'; text: string }
	| { kind: 'data'; data: unknown }
	| { kind: 'file'; name?: string; url?: string; mediaType?: string };

export interface TaskMessage {
	id: string;
	role: 'user' | 'agent';
	parts: TaskPart[];
}

export interface TaskArtifact {
	id: string;
	name: string;
	description?: string;
	parts: TaskPart[];
}

export interface RouterTask {
	id: string;
	contextId?: string;
	nodeId?: string;
	state: TaskState;
	updatedAt?: string;
	statusMessage?: TaskMessage;
	history: TaskMessage[];
	artifacts: TaskArtifact[];
	/** The node answered with a plain Message instead of a Task: nothing to poll. */
	directReply?: boolean;
}

/** One entry of the local task index, with the latest state we know. */
export interface TrackedTask {
	id: string;
	nodeId: string;
	contextId?: string;
	title: string;
	createdAt: string;
	project?: string;
	task?: RouterTask;
	/** Set when the last refresh failed (node offline, token expired, …). */
	error?: string;
}

type Json = Record<string, unknown>;
const isObject = (value: unknown): value is Json =>
	typeof value === 'object' && value !== null && !Array.isArray(value);
const str = (value: unknown): string | undefined => (typeof value === 'string' ? value : undefined);

const TERMINAL: TaskState[] = ['completed', 'failed', 'canceled', 'rejected'];
const KNOWN: TaskState[] = [
	'submitted',
	'working',
	'input-required',
	'auth-required',
	'completed',
	'failed',
	'canceled',
	'rejected'
];

export const isTerminal = (state: TaskState) => TERMINAL.includes(state);
export const needsInput = (state: TaskState) =>
	state === 'input-required' || state === 'auth-required';

/** 'TASK_STATE_INPUT_REQUIRED' (A2A v1, mock) and 'input-required' (A2A v0.3, router) → 'input-required'. */
export function normalizeState(value: unknown): TaskState {
	const state = String(value ?? '')
		.toLowerCase()
		.replace(/^task_state_/, '')
		.replace(/_/g, '-')
		.replace('cancelled', 'canceled');
	return KNOWN.includes(state as TaskState) ? (state as TaskState) : 'unknown';
}

export const stateLabel = (state: TaskState) =>
	({
		submitted: 'Submitted',
		working: 'Working',
		'input-required': 'Needs input',
		'auth-required': 'Needs auth',
		completed: 'Completed',
		failed: 'Failed',
		canceled: 'Canceled',
		rejected: 'Rejected',
		unknown: 'Unknown'
	})[state];

export function normalizePart(value: unknown): TaskPart {
	const part = isObject(value) ? value : {};
	if (typeof part.text === 'string') return { kind: 'text', text: part.text };
	if ('data' in part) return { kind: 'data', data: part.data };
	const file = isObject(part.file) ? part.file : part;
	return {
		kind: 'file',
		name: str(file.name) ?? str(file.filename),
		url: str(file.uri) ?? str(file.url),
		mediaType: str(file.mimeType) ?? str(file.mediaType)
	};
}

function normalizeMessage(value: unknown): TaskMessage {
	const message = isObject(value) ? value : {};
	const role = String(message.role ?? '').toLowerCase();
	return {
		id: str(message.messageId) ?? crypto.randomUUID(),
		role: role === 'user' || role === 'role-user' || role === 'role_user' ? 'user' : 'agent',
		parts: Array.isArray(message.parts) ? message.parts.map(normalizePart) : []
	};
}

/** Accepts a raw A2A Task (router), { nodeId, task } (mock) or a direct A2A Message reply. */
export function normalizeTask(value: unknown, fallbackNodeId?: string): RouterTask {
	const outer = isObject(value) ? value : {};
	const task = isObject(outer.task) ? outer.task : outer;
	const metadata = isObject(task.metadata) ? task.metadata : {};
	const nodeId = str(outer.nodeId) ?? fallbackNodeId ?? str(metadata.node);

	if (!isObject(task.status) && typeof task.messageId === 'string') {
		const message = normalizeMessage(task);
		return {
			id: str(task.taskId) ?? `message-${message.id}`,
			contextId: str(task.contextId),
			nodeId,
			state: 'completed',
			statusMessage: message,
			history: [message],
			artifacts: [],
			directReply: true
		};
	}

	const status = isObject(task.status) ? task.status : {};
	return {
		id: str(task.id) ?? 'unknown-task',
		contextId: str(task.contextId),
		nodeId,
		state: normalizeState(status.state),
		updatedAt: str(status.timestamp),
		statusMessage: isObject(status.message) ? normalizeMessage(status.message) : undefined,
		history: Array.isArray(task.history) ? task.history.map(normalizeMessage) : [],
		artifacts: Array.isArray(task.artifacts)
			? task.artifacts.map((a, i) => {
					const artifact = isObject(a) ? a : {};
					return {
						id: str(artifact.artifactId) ?? `artifact-${i}`,
						name: str(artifact.name) ?? `Result ${i + 1}`,
						description: str(artifact.description),
						parts: Array.isArray(artifact.parts) ? artifact.parts.map(normalizePart) : []
					};
				})
			: []
	};
}

/** Markdown for showing parts with ChatContent or exporting them. */
export function partsToMarkdown(parts: TaskPart[]): string {
	return parts
		.map((part) => {
			if (part.kind === 'text') return part.text;
			if (part.kind === 'data') return '```json\n' + JSON.stringify(part.data, null, 2) + '\n```';
			const name = part.name ?? part.url ?? 'file';
			return part.url && /^https?:\/\//.test(part.url) ? `[${name}](${part.url})` : `File: ${name}`;
		})
		.join('\n\n');
}

/** The newest thing the agent said: status message, else last agent message in history. */
export function latestAgentText(task: RouterTask): string {
	const message =
		task.statusMessage?.role === 'agent'
			? task.statusMessage
			: [...task.history].reverse().find((m) => m.role === 'agent');
	return message ? partsToMarkdown(message.parts) : '';
}

// ---- local task index -------------------------------------------------------

const indexKey = () => `unisk-tasks:${storageScope()}`;

function readIndex(): Record<string, TrackedTask> {
	if (typeof localStorage === 'undefined') return {};
	try {
		const data = JSON.parse(localStorage.getItem(indexKey()) || '{}');
		return isObject(data) ? (data as Record<string, TrackedTask>) : {};
	} catch {
		return {};
	}
}

function writeIndex(index: Record<string, TrackedTask>): void {
	if (typeof localStorage === 'undefined') return;
	localStorage.setItem(indexKey(), JSON.stringify(index));
}

/** A tracked task moved to a new state (seen by any refresh, on any page). */
export interface TaskChange {
	entry: TrackedTask;
	from: TaskState;
	to: TaskState;
}
const changeListeners = new Set<(change: TaskChange) => void>();

export function onTaskChange(listener: (change: TaskChange) => void): () => void {
	changeListeners.add(listener);
	return () => changeListeners.delete(listener);
}

function remember(entry: TrackedTask): TrackedTask {
	const index = readIndex();
	const from = index[entry.id]?.task?.state;
	index[entry.id] = { ...index[entry.id], ...entry };
	writeIndex(index);
	const saved = index[entry.id];
	const to = saved.task?.state;
	// Only real transitions of tasks we already knew, so imports and reloads stay quiet.
	if (from && to && from !== to)
		changeListeners.forEach((listener) => listener({ entry: saved, from, to }));
	return saved;
}

/** True if any task in the local index may still change. */
export function hasOpenTasks(): boolean {
	return Object.values(readIndex()).some(
		(t) => !t.task || (!isTerminal(t.task.state) && !t.task.directReply)
	);
}

export function getTracked(taskId: string): TrackedTask | undefined {
	return readIndex()[taskId];
}

/** Removes a task from this browser's list. The task itself stays on the node. */
export function forgetTask(taskId: string): void {
	const index = readIndex();
	delete index[taskId];
	writeIndex(index);
}

export function forgetTasks(predicate: (task: TrackedTask) => boolean): void {
	writeIndex(Object.fromEntries(Object.entries(readIndex()).filter(([, t]) => !predicate(t))));
}

export const titleFrom = (text: string) => {
	const line = text.trim().split('\n')[0] ?? '';
	return line.length > 110 ? `${line.slice(0, 107)}…` : line || 'Untitled task';
};

// ---- tool calls -----------------------------------------------------------------

export interface SendTaskInput {
	nodeId: string;
	text: string;
	/** Continue this task (answer an input-required task). */
	taskId?: string;
	/** Start the task in an existing conversation thread. */
	contextId?: string;
	/** Browser-local project the task belongs to. */
	project?: string;
	/** Forwarded as A2A message metadata, e.g. { repository }. */
	metadata?: Record<string, unknown>;
}

/** send_task: starts a task (or answers one) and returns right after the node accepted it. */
export async function sendTask(input: SendTaskInput): Promise<TrackedTask> {
	const message: Json = {
		role: 'user',
		messageId: crypto.randomUUID(),
		parts: [{ kind: 'text', text: input.text }]
	};
	if (input.taskId) message.taskId = input.taskId;
	if (input.contextId) message.contextId = input.contextId;
	if (input.metadata && Object.keys(input.metadata).length) message.metadata = input.metadata;

	const raw = await callTool('send_task', {
		node_id: input.nodeId,
		message,
		// A2A v1 (mock) and v0.3 (router nodes) spell "don't wait for the result" differently.
		configuration: { returnImmediately: true, blocking: false }
	});
	const task = normalizeTask(raw, input.nodeId);
	const existing = input.taskId ? getTracked(input.taskId) : undefined;
	return remember({
		id: task.id,
		nodeId: input.nodeId,
		contextId: task.contextId ?? input.contextId,
		title: existing?.title ?? titleFrom(input.text),
		createdAt: existing?.createdAt ?? new Date().toISOString(),
		project: existing?.project ?? input.project,
		task,
		error: undefined
	});
}

/** get_task: latest state of one task; updates the local index. */
export async function getTask(taskId: string): Promise<TrackedTask> {
	const known = getTracked(taskId);
	const task = normalizeTask(await callTool('get_task', { task_id: taskId }), known?.nodeId);
	const firstUser = task.history.find((m) => m.role === 'user');
	return remember({
		id: task.id,
		nodeId: task.nodeId ?? known?.nodeId ?? 'unknown',
		contextId: task.contextId ?? known?.contextId,
		title: known?.title ?? titleFrom(firstUser ? partsToMarkdown(firstUser.parts) : task.id),
		createdAt: known?.createdAt ?? task.updatedAt ?? new Date().toISOString(),
		project: known?.project,
		task,
		error: undefined
	});
}

/** cancel_task: asks the node to stop. Fails for tasks that already ended. */
export async function cancelTask(taskId: string): Promise<TrackedTask> {
	const known = getTracked(taskId);
	const task = normalizeTask(await callTool('cancel_task', { task_id: taskId }), known?.nodeId);
	return remember({
		...(known ?? {
			id: taskId,
			nodeId: task.nodeId ?? 'unknown',
			title: taskId,
			createdAt: new Date().toISOString()
		}),
		task,
		error: undefined
	});
}

/** Tasks the mock's get_tasks knows (seed data) but this browser didn't start. */
async function importServerTasks(): Promise<void> {
	if (!(await hasTool('get_tasks'))) return;
	const data = await callTool<{ tasks?: unknown[] }>('get_tasks', { pageSize: 100 });
	const index = readIndex();
	let changed = false;
	for (const raw of data?.tasks ?? []) {
		const task = normalizeTask(raw);
		if (index[task.id] || !task.nodeId) continue;
		const firstUser = task.history.find((m) => m.role === 'user');
		index[task.id] = {
			id: task.id,
			nodeId: task.nodeId,
			contextId: task.contextId,
			title: titleFrom(firstUser ? partsToMarkdown(firstUser.parts) : task.id),
			createdAt: task.updatedAt ?? new Date().toISOString()
		};
		changed = true;
	}
	if (changed) writeIndex(index);
}

/**
 * All tasks in the local index, newest first. Unfinished tasks are refreshed with get_task;
 * finished ones keep their stored snapshot unless `refreshAll` is set.
 */
export async function listTasks(
	options: { refreshAll?: boolean; filter?: (task: TrackedTask) => boolean } = {}
): Promise<TrackedTask[]> {
	await importServerTasks().catch(() => {});
	const entries = Object.values(readIndex()).filter(options.filter ?? (() => true));
	const refreshed = await Promise.all(
		entries.map(async (entry) => {
			if (entry.task && isTerminal(entry.task.state) && !options.refreshAll) return entry;
			if (entry.task?.directReply) return entry;
			try {
				return await getTask(entry.id);
			} catch (e) {
				const error = e instanceof Error ? e.message : String(e);
				return remember({ ...entry, error });
			}
		})
	);
	return refreshed.sort((a, b) => b.createdAt.localeCompare(a.createdAt));
}

/** Markdown report of a task: prompt, conversation and results. */
export function taskReport(entry: TrackedTask, agentName = entry.nodeId): string {
	const task = entry.task;
	const lines = [
		`# ${entry.title}`,
		'',
		`- Task: \`${entry.id}\``,
		`- Agent: ${agentName}`,
		`- State: ${task ? stateLabel(task.state) : 'Unknown'}`,
		`- Started: ${new Date(entry.createdAt).toLocaleString()}`
	];
	if (entry.contextId) lines.push(`- Context: \`${entry.contextId}\``);
	if (task?.history.length) {
		lines.push('', '## Conversation');
		for (const m of task.history)
			lines.push('', `### ${m.role === 'user' ? 'You' : agentName}`, '', partsToMarkdown(m.parts));
	}
	for (const artifact of task?.artifacts ?? [])
		lines.push('', `## ${artifact.name}`, '', partsToMarkdown(artifact.parts));
	return lines.join('\n') + '\n';
}

export function downloadText(filename: string, text: string): void {
	const url = URL.createObjectURL(new Blob([text], { type: 'text/markdown;charset=utf-8' }));
	const a = document.createElement('a');
	a.href = url;
	a.download = filename;
	a.click();
	setTimeout(() => URL.revokeObjectURL(url), 1000);
}

/**
 * Re-reads a just-sent task a few times shortly after sending, so quick answers and
 * questions show up before the next regular poll. Stops early once the task settles.
 */
export function followTask(
	taskId: string,
	onupdate: (entry: TrackedTask) => void,
	delays = [800, 2000, 4000, 7000]
): () => void {
	let stopped = false;
	const timers = delays.map((ms) =>
		setTimeout(async () => {
			if (stopped) return;
			try {
				const entry = await getTask(taskId);
				if (stopped) return;
				onupdate(entry);
				const state = entry.task?.state ?? 'unknown';
				if (isTerminal(state) || needsInput(state)) stop();
			} catch {
				/* the regular poll reports errors */
			}
		}, ms)
	);
	function stop() {
		stopped = true;
		timers.forEach(clearTimeout);
	}
	return stop;
}
