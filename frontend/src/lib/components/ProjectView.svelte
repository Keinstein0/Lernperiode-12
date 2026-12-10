<script lang="ts">
	import { onMount } from 'svelte';
	import { page } from '$app/state';
	import { goto, replaceState } from '$app/navigation';
	import AppShell from './AppShell.svelte';
	import Icon from './Icon.svelte';
	import StatusIcon from './StatusIcon.svelte';
	import TaskPanel from './TaskPanel.svelte';
	import ProjectConversation from './ProjectConversation.svelte';
	import {
		deleteProject,
		errorMessage,
		forgetTask,
		followTask,
		forgetTasks,
		getNodes,
		getProject,
		isTerminal,
		listTasks,
		sendTask,
		startPolling,
		stateLabel,
		toast,
		updateProject,
		type AgentNode,
		type Project,
		type TrackedTask
	} from '#lib/router';

	let { tab = 'overview' }: { tab?: 'overview' | 'conversation' | 'tasks' } = $props();

	let project = $state<Project | null>(null);
	let tasks = $state<TrackedTask[]>([]);
	let nodes = $state<AgentNode[]>([]);
	let loading = $state(true);
	let error = $state('');

	let editing = $state(false);
	let editName = $state('');
	let editDescription = $state('');
	let editDetails = $state('');
	let editRepository = $state('');
	let deleting = $state(false);

	let showNewTask = $state(false);
	let taskDescription = $state('');
	let taskNode = $state('');
	let assigning = $state(false);
	let filter = $state('all');
	let query = $state('');
	let selectedId = $state<string | null>(null);

	let selected = $derived(tasks.find((t) => t.id === selectedId) ?? null);
	let nameOf = $derived((id: string) => nodes.find((n) => n.id === id)?.name ?? id);
	let visibleTasks = $derived(
		tasks.filter((t) => {
			const taskState = t.task?.state ?? 'unknown';
			if (filter === 'open' && isTerminal(taskState)) return false;
			if (filter !== 'all' && filter !== 'open' && taskState !== filter) return false;
			return `${t.title} ${t.id} ${t.nodeId}`.toLowerCase().includes(query.toLowerCase());
		})
	);
	let agentsUsed = $derived(new Set(tasks.map((t) => t.nodeId)).size);
	let openTasks = $derived(tasks.filter((t) => !isTerminal(t.task?.state ?? 'unknown')).length);

	let requestVersion = 0;
	async function load(slug: string, silent = false) {
		const version = ++requestVersion;
		if (!silent) {
			loading = true;
			error = '';
		}
		try {
			const p = getProject(slug);
			const [t, n] = await Promise.all([
				listTasks({ filter: (task) => task.project === slug }),
				getNodes('')
			]);
			if (version !== requestVersion) return;
			project = p;
			tasks = t;
			nodes = n;
		} catch (e) {
			if (version === requestVersion && !silent) {
				project = getProject(slug);
				error = errorMessage(e);
			}
		} finally {
			if (version === requestVersion) loading = false;
		}
	}

	// SvelteKit reuses this component between /projects/[project] URLs: follow the parameter.
	$effect(() => {
		const slug = page.params.project;
		if (slug) {
			editing = false;
			deleting = false;
			showNewTask = false;
			void load(slug);
		}
	});

	onMount(() => {
		selectedId = page.url.searchParams.get('task');
		return startPolling(() => {
			if (project && tasks.some((t) => !isTerminal(t.task?.state ?? 'unknown')))
				void load(project.slug, true);
		});
	});

	/** Shows a just-sent task's first answer quickly, before the next regular poll. */
	function follow(entry: TrackedTask) {
		upsert(entry);
		if (!entry.task?.directReply) followTask(entry.id, upsert);
	}

	function upsert(entry: TrackedTask) {
		tasks = tasks.some((t) => t.id === entry.id)
			? tasks.map((t) => (t.id === entry.id ? entry : t))
			: [entry, ...tasks];
	}

	function startEdit() {
		if (!project) return;
		editName = project.name;
		editDescription = project.description;
		editDetails = project.details;
		editRepository = project.repository ?? '';
		editing = true;
	}

	function saveProject() {
		if (!project) return;
		project = updateProject(project.slug, {
			name: editName.trim(),
			description: editDescription.trim(),
			details: editDetails,
			repository: editRepository.trim() || null
		});
		editing = false;
		toast({ kind: 'success', title: 'Project updated' });
	}

	async function removeProject() {
		if (!project) return;
		const slug = project.slug;
		forgetTasks((t) => t.project === slug);
		deleteProject(slug);
		await goto('/');
	}

	async function createTask() {
		if (!project || !taskDescription.trim() || !taskNode || assigning) return;
		assigning = true;
		try {
			const entry = await sendTask({
				nodeId: taskNode,
				text: taskDescription.trim(),
				project: project.slug,
				metadata: {
					project: project.name,
					...(project.repository ? { repository: project.repository } : {})
				}
			});
			follow(entry);
			selectedId = entry.id;
			taskDescription = '';
			showNewTask = false;
			toast({ kind: 'info', title: 'Task sent', body: `${nameOf(entry.nodeId)}: ${entry.title}` });
		} catch (e) {
			toast({ kind: 'error', title: 'Could not send the task', body: errorMessage(e) });
		} finally {
			assigning = false;
		}
	}

	function select(id: string | null) {
		selectedId = id;
		const url = new URL(page.url.href);
		if (id) url.searchParams.set('task', id);
		else url.searchParams.delete('task');
		replaceState(url, page.state);
	}

	function forget(entry: TrackedTask) {
		forgetTask(entry.id);
		tasks = tasks.filter((t) => t.id !== entry.id);
		select(null);
	}
</script>

<AppShell
	><div class="content-wrap project-content">
		{#if loading}<p class="muted-note" role="status">Loading project…</p>
		{:else if project}
			<div class="breadcrumbs"><a href="/">Projects</a><span>/</span>{project.name}</div>
			<div class="project-heading">
				<div>
					<h1>{project.name}</h1>
					<p>{project.description}</p>
				</div>
				<span class="status-outline">{openTasks ? `${openTasks} open` : 'Idle'}</span>
			</div>
			{#if error}<p class="error-note" role="alert">{error}</p>{/if}
			<nav class="project-tabs" aria-label="Project sections">
				<a class:active={tab === 'overview'} href="/projects/{project.slug}"
					><Icon name="layout" />Overview</a
				><a class:active={tab === 'conversation'} href="/projects/{project.slug}/conversation"
					><Icon name="message" />Conversation</a
				><a class:active={tab === 'tasks'} href="/projects/{project.slug}/tasks"
					><Icon name="tasks" />Tasks <span class="count">{tasks.length}</span></a
				>
			</nav>

			{#if tab === 'overview'}
				<div class="project-overview">
					<section class="overview-main">
						<div class="section-title">
							<h2>About</h2>
							<button class="text-button" onclick={startEdit}><Icon name="edit" />Edit</button>
						</div>
						<p class="body-copy">{project.details || project.description}</p>
						{#if editing}
							<form
								class="ticket-form edit-project-form"
								onsubmit={(e) => {
									e.preventDefault();
									saveProject();
								}}
							>
								<label for="edit-name">Name</label><input
									id="edit-name"
									bind:value={editName}
									required
								/>
								<label for="edit-description">Description</label><input
									id="edit-description"
									bind:value={editDescription}
									required
								/>
								<label for="edit-details">About</label><textarea
									id="edit-details"
									bind:value={editDetails}
									rows="4"></textarea>
								<label for="edit-repo">Git repository URL</label><input
									id="edit-repo"
									type="url"
									bind:value={editRepository}
								/>
								<div class="form-actions">
									<button class="secondary-button" type="button" onclick={() => (editing = false)}
										>Cancel</button
									><button class="primary-button" type="submit">Save changes</button>
								</div>
							</form>
						{/if}
						<div class="project-danger">
							<button class="secondary-button" onclick={() => (deleting = !deleting)}
								><Icon name="trash" />Delete project</button
							>
							{#if deleting}
								<div class="delete-confirm">
									<p>
										Delete this project and remove its tasks from this browser? Tasks already sent
										keep running on their agents.
									</p>
									<div class="form-actions">
										<button class="secondary-button" onclick={() => (deleting = false)}
											>Cancel</button
										><button class="danger-button" onclick={() => void removeProject()}
											>Delete project</button
										>
									</div>
								</div>
							{/if}
						</div>
						<h2 class="section-heading">Recent tasks</h2>
						<div class="simple-list">
							{#each tasks.slice(0, 4) as entry (entry.id)}
								{@const taskState = entry.task?.state ?? 'unknown'}
								<a
									class="simple-row"
									href="/projects/{project.slug}/tasks?task={encodeURIComponent(entry.id)}"
									><StatusIcon status={taskState} label={stateLabel(taskState)} />
									<div>
										<strong>{entry.title}</strong><small>{nameOf(entry.nodeId)}</small>
									</div>
									<span class="row-end">{stateLabel(taskState)}</span></a
								>
							{:else}
								<p class="empty-state">No tasks yet. Start one in the conversation.</p>
							{/each}
						</div>
						<a class="section-link" href="/projects/{project.slug}/tasks">View all tasks →</a>
					</section>
					<aside class="overview-side">
						<h2>Project details</h2>
						<dl class="detail-list">
							<div>
								<dt><Icon name="activity" />Open tasks</dt>
								<dd>{openTasks}</dd>
							</div>
							<div>
								<dt><Icon name="calendar" />Created</dt>
								<dd>{new Date(project.created).toLocaleDateString()}</dd>
							</div>
							<div>
								<dt><Icon name="bot" />Agents used</dt>
								<dd>{agentsUsed}</dd>
							</div>
							<div>
								<dt><Icon name="message" />Conversation agent</dt>
								<dd>{project.agentId ? nameOf(project.agentId) : 'Best match'}</dd>
							</div>
						</dl>
						<h2 class="section-heading">Repository</h2>
						<div class="repo-panel">
							<Icon name="git" size={20} />
							<div>
								{#if project.repository}<a
										href={project.repository}
										target="_blank"
										rel="noreferrer"
										><strong>{project.repository.replace('https://github.com/', '')}</strong><Icon
											name="external"
											size={12}
										/></a
									>{:else}<strong>Not linked</strong>{/if}<small
									>Sent to agents as message metadata</small
								>
							</div>
						</div>
					</aside>
				</div>
			{:else if tab === 'conversation'}
				<ProjectConversation
					{project}
					{tasks}
					{nodes}
					onsent={follow}
					onproject={(next) => (project = next)}
				/>
			{:else if tab === 'tasks'}
				<section class="tasks-panel">
					<div class="tasks-header">
						<h2>Tasks</h2>
						<div class="header-actions">
							<button class="secondary-button" onclick={() => void load(project!.slug, true)}
								><Icon name="refresh" />Refresh</button
							><button class="secondary-button" onclick={() => (showNewTask = !showNewTask)}
								><Icon name="plus" />New task</button
							>
						</div>
					</div>
					{#if showNewTask}
						<form
							class="ticket-form"
							onsubmit={(e) => {
								e.preventDefault();
								void createTask();
							}}
						>
							<label for="task-description">Description</label><textarea
								id="task-description"
								bind:value={taskDescription}
								required
								rows="3"
								placeholder="Describe the task"></textarea>
							<label for="task-agent">Agent</label><select
								id="task-agent"
								bind:value={taskNode}
								required
								><option value="">Choose an agent</option>{#each nodes as node (node.id)}<option
										value={node.id}
										disabled={node.status === 'offline'}>{node.name} — {node.status}</option
									>{/each}</select
							>
							<div class="form-actions">
								<button type="button" class="secondary-button" onclick={() => (showNewTask = false)}
									>Cancel</button
								><button
									class="primary-button"
									type="submit"
									disabled={assigning || !taskNode || !taskDescription.trim()}
									><Icon name="send" />{assigning ? 'Sending…' : 'Send task'}</button
								>
							</div>
						</form>
					{/if}
					<div class="task-toolbar">
						<label class="visually-hidden" for="task-search">Search tasks</label><input
							id="task-search"
							type="search"
							placeholder="Search tasks…"
							bind:value={query}
						/><label class="visually-hidden" for="task-status">Filter by state</label><select
							id="task-status"
							bind:value={filter}
							><option value="all">All states</option><option value="open">Open</option><option
								value="input-required">Needs input</option
							><option value="completed">Completed</option><option value="failed">Failed</option
							></select
						><span>{visibleTasks.length} of {tasks.length}</span>
					</div>
					<div class="tasks-list">
						{#each visibleTasks as entry (entry.id)}
							{@const taskState = entry.task?.state ?? 'unknown'}
							<button
								class="task-item selectable-row"
								class:selected-row={entry.id === selectedId}
								onclick={() => select(entry.id === selectedId ? null : entry.id)}
								><StatusIcon status={taskState} label={stateLabel(taskState)} />
								<div class="task-info">
									<strong>{entry.title}</strong><small
										>{nameOf(entry.nodeId)} · {new Date(entry.createdAt).toLocaleString()}</small
									>
								</div>
								<span class="task-pill">{stateLabel(taskState)}</span></button
							>
						{:else}
							<p class="empty-state">No tasks match your filters.</p>
						{/each}
					</div>
				</section>
			{/if}
			{#if selected && tab !== 'conversation'}
				<TaskPanel
					entry={selected}
					agentName={nameOf(selected.nodeId)}
					onchange={follow}
					onclose={() => select(null)}
					onforget={forget}
				/>
			{/if}
		{:else}
			<h1>Project not found</h1>
			<p class="muted-note">
				Projects are stored in this browser. <a href="/">Back to projects</a>
			</p>
		{/if}
	</div></AppShell
>
