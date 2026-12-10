/**
 * Projects are a frontend-only grouping: the router knows nodes, tasks and contexts, not
 * projects. A project keeps its description, an optional repository and, per agent, the A2A
 * contextId its conversation continues in. Stored in this browser only.
 */

export interface Project {
	slug: string;
	name: string;
	description: string;
	details: string;
	repository: string | null;
	/** Agent the conversation talks to; null = pick the best match per message. */
	agentId: string | null;
	/** nodeId → contextId of this project's thread on that node. */
	contexts: Record<string, string>;
	created: string;
	updated: string;
}

export interface ProjectInput {
	name: string;
	description: string;
	details: string;
	repository: string | null;
}

const KEY = 'unisk-projects-v2';
const LEGACY_KEY = 'unisk-mock-state-v2';
const listeners = new Set<() => void>();

function slugify(name: string): string {
	return (
		name
			.toLowerCase()
			.normalize('NFKD')
			.replace(/[^a-z0-9]+/g, '-')
			.replace(/^-|-$/g, '')
			.slice(0, 48) || 'project'
	);
}

/** Projects from the v1 mock adapter, so existing local projects survive the switch. */
function migrateLegacy(): Project[] {
	try {
		const legacy = JSON.parse(localStorage.getItem(LEGACY_KEY) || 'null') as {
			projects?: Partial<Project>[];
		} | null;
		const now = new Date().toISOString();
		return (legacy?.projects ?? [])
			.filter((p) => typeof p.slug === 'string' && typeof p.name === 'string')
			.map((p) => ({
				slug: p.slug!,
				name: p.name!,
				description: p.description ?? '',
				details: p.details ?? '',
				repository: p.repository ?? null,
				agentId: null,
				contexts: {},
				created: now,
				updated: now
			}));
	} catch {
		return [];
	}
}

function read(): Project[] {
	if (typeof localStorage === 'undefined') return [];
	const raw = localStorage.getItem(KEY);
	if (raw === null) {
		const migrated = migrateLegacy();
		write(migrated, false);
		return migrated;
	}
	try {
		const data = JSON.parse(raw);
		return Array.isArray(data) ? (data as Project[]) : [];
	} catch {
		return [];
	}
}

function write(projects: Project[], notify = true): void {
	if (typeof localStorage === 'undefined') return;
	localStorage.setItem(KEY, JSON.stringify(projects));
	if (notify) listeners.forEach((listener) => listener());
}

export function onProjectsChange(listener: () => void): () => void {
	listeners.add(listener);
	return () => listeners.delete(listener);
}

/** Most recently updated first. */
export function listProjects(): Project[] {
	return read().sort((a, b) => b.updated.localeCompare(a.updated));
}

export function getProject(slug: string): Project | null {
	return read().find((p) => p.slug === slug) ?? null;
}

export function createProject(input: ProjectInput): Project {
	const projects = read();
	const base = slugify(input.name);
	let slug = base;
	for (let i = 2; projects.some((p) => p.slug === slug); i++) slug = `${base}-${i}`;
	const now = new Date().toISOString();
	const project: Project = {
		...input,
		name: input.name.trim(),
		slug,
		agentId: null,
		contexts: {},
		created: now,
		updated: now
	};
	write([...projects, project]);
	return project;
}

export function updateProject(
	slug: string,
	changes: Partial<Omit<Project, 'slug' | 'created'>>
): Project {
	const projects = read();
	const index = projects.findIndex((p) => p.slug === slug);
	if (index < 0) throw new Error(`Project "${slug}" not found.`);
	projects[index] = { ...projects[index], ...changes, updated: new Date().toISOString() };
	write(projects);
	return projects[index];
}

export function deleteProject(slug: string): void {
	write(read().filter((p) => p.slug !== slug));
}
