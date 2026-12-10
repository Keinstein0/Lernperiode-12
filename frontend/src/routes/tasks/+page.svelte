<script lang="ts">
	import { onMount } from 'svelte';
	import { page } from '$app/state';
	import { replaceState } from '$app/navigation';
	import AppShell from '#lib/components/AppShell.svelte';
	import Icon from '#lib/components/Icon.svelte';
	import StatusIcon from '#lib/components/StatusIcon.svelte';
	import TaskPanel from '#lib/components/TaskPanel.svelte';
	import {
		errorMessage,
		followTask,
		forgetTask,
		getNodes,
		isTerminal,
		listTasks,
		sendTask,
		startPolling,
		stateLabel,
		toast,
		type AgentNode,
		type TrackedTask
	} from '#lib/router';

	let tasks = $state<TrackedTask[]>([]);
	let nodes = $state<AgentNode[]>([]);
	let loading = $state(true);
	let error = $state('');

	let query = $state('');
	let stateFilter = $state('all');
	let agentFilter = $state('all');
	let sort = $state('newest');

	let showNew = $state(false);
	let description = $state('');
	let selectedNode = $state('');
	let ranking = $state(false);
	let rankedFor = $state('');
	let sending = $state(false);

	let selectedId = $state<string | null>(null);
	let selected = $derived(tasks.find((t) => t.id === selectedId) ?? null);
	let nameOf = $derived((id: string) => nodes.find((n) => n.id === id)?.name ?? id);
	let visible = $derived(
		tasks
			.filter((t) => {
				const taskState = t.task?.state ?? 'unknown';
				if (stateFilter === 'open' && isTerminal(taskState)) return false;
				if (stateFilter !== 'all' && stateFilter !== 'open' && taskState !== stateFilter)
					return false;
				if (agentFilter !== 'all' && t.nodeId !== agentFilter) return false;
				return `${t.title} ${t.id} ${t.nodeId}`.toLowerCase().includes(query.toLowerCase());
			})
			.sort((a, b) =>
				sort === 'oldest'
					? a.createdAt.localeCompare(b.createdAt)
					: b.createdAt.localeCompare(a.createdAt)
			)
	);
	let openCount = $derived(tasks.filter((t) => !isTerminal(t.task?.state ?? 'unknown')).length);

	async function refresh(silent = false) {
		try {
			const [nextTasks, nextNodes] = await Promise.all([listTasks(), getNodes(rankedFor)]);
			tasks = nextTasks;
			nodes = nextNodes;
			error = '';
		} catch (e) {
			if (!silent) error = errorMessage(e);
		} finally {
			loading = false;
		}
	}

	/** Ranks agents for the description (router embedding search) and picks the best free one. */
	async function rankAgents() {
		const text = description.trim();
		if (!text || text === rankedFor) return;
		ranking = true;
		try {
			nodes = await getNodes(text);
			rankedFor = text;
			const current = nodes.find((n) => n.id === selectedNode);
			if (!current || current.status !== 'free')
				selectedNode = nodes.find((n) => n.status === 'free')?.id ?? selectedNode;
		} catch (e) {
			toast({ kind: 'error', title: 'Could not rank agents', body: errorMessage(e) });
		} finally {
			ranking = false;
		}
	}

	async function createTask() {
		if (!selectedNode || !description.trim() || sending) return;
		sending = true;
		try {
			const entry = await sendTask({ nodeId: selectedNode, text: description.trim() });
			tasks = [entry, ...tasks.filter((t) => t.id !== entry.id)];
			followTask(entry.id, updateEntry);
			selectedId = entry.id;
			description = '';
			rankedFor = '';
			showNew = false;
			toast({ kind: 'info', title: 'Task sent', body: `${nameOf(entry.nodeId)}: ${entry.title}` });
		} catch (e) {
			toast({ kind: 'error', title: 'Could not send the task', body: errorMessage(e) });
		} finally {
			sending = false;
		}
	}

	function updateEntry(entry: TrackedTask) {
		tasks = tasks.map((t) => (t.id === entry.id ? entry : t));
		if (!tasks.some((t) => t.id === entry.id)) tasks = [entry, ...tasks];
	}

	function forget(entry: TrackedTask) {
		forgetTask(entry.id);
		tasks = tasks.filter((t) => t.id !== entry.id);
		selectedId = null;
	}

	function select(id: string | null) {
		selectedId = id;
		const url = new URL(page.url.href);
		if (id) url.searchParams.set('task', id);
		else url.searchParams.delete('task');
		replaceState(url, page.state);
	}

	onMount(() => {
		const params = page.url.searchParams;
		selectedId = params.get('task');
		if (params.get('node')) {
			selectedNode = params.get('node') ?? '';
			showNew = true;
		}
		void refresh();
		return startPolling(() => {
			// Only unfinished tasks are fetched again; finished ones come from the local index.
			if (tasks.some((t) => !isTerminal(t.task?.state ?? 'unknown'))) void refresh(true);
		});
	});
</script>

<AppShell
	><div class="content-wrap">
		<div class="breadcrumbs">Workspace <span>/</span> Tasks</div>
		<header class="page-heading">
			<div>
				<h1>Tasks</h1>
				<p>
					A2A tasks you started through the router. {openCount} still running or waiting for input.
				</p>
			</div>
		</header>
		{#if error}<p class="error-note" role="alert">{error}</p>{/if}
		<section class="tasks-panel">
			<div class="tasks-header">
				<h2>All tasks <span class="count">{tasks.length}</span></h2>
				<div class="header-actions">
					<button class="secondary-button" onclick={() => void refresh()}
						><Icon name="refresh" />Refresh</button
					><button class="secondary-button" onclick={() => (showNew = !showNew)}
						><Icon name="plus" />New task</button
					>
				</div>
			</div>
			{#if showNew}
				<form
					class="ticket-form"
					onsubmit={(e) => {
						e.preventDefault();
						void createTask();
					}}
				>
					<label for="task-description">What should be done?</label>
					<textarea
						id="task-description"
						bind:value={description}
						onblur={() => void rankAgents()}
						required
						rows="3"
						placeholder="Describe the task. Agents are ranked by how well their skills match."
					></textarea>
					<div class="ticket-fields">
						<div>
							<label for="task-agent">Agent</label>
							<select id="task-agent" bind:value={selectedNode} required>
								<option value="">Choose an agent</option>
								{#each nodes as node (node.id)}
									<option value={node.id} disabled={node.status === 'offline'}
										>{node.name} — {node.status}{rankedFor && node.score !== undefined
											? ` · match ${node.score.toFixed(2)}`
											: ''}</option
									>
								{/each}
							</select>
						</div>
						<div class="rank-hint">
							<button
								type="button"
								class="secondary-button"
								disabled={ranking || !description.trim()}
								onclick={() => void rankAgents()}
								><Icon name="search" />{ranking ? 'Ranking…' : 'Suggest agent'}</button
							>
						</div>
					</div>
					<div class="form-actions">
						<button type="button" class="secondary-button" onclick={() => (showNew = false)}
							>Cancel</button
						><button
							class="primary-button"
							type="submit"
							disabled={sending || !selectedNode || !description.trim()}
							><Icon name="send" />{sending ? 'Sending…' : 'Send task'}</button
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
				/><label class="visually-hidden" for="task-state">Filter by state</label><select
					id="task-state"
					bind:value={stateFilter}
					><option value="all">All states</option><option value="open">Open</option><option
						value="input-required">Needs input</option
					><option value="working">Working</option><option value="completed">Completed</option
					><option value="failed">Failed</option><option value="canceled">Canceled</option></select
				><label class="visually-hidden" for="task-agent-filter">Filter by agent</label><select
					id="task-agent-filter"
					bind:value={agentFilter}
					><option value="all">All agents</option>{#each nodes as node (node.id)}<option
							value={node.id}>{node.name}</option
						>{/each}</select
				><label class="visually-hidden" for="task-sort">Sort tasks</label><select
					id="task-sort"
					bind:value={sort}
					><option value="newest">Newest first</option><option value="oldest">Oldest first</option
					></select
				><span>{visible.length} of {tasks.length}</span>
			</div>
			<div class="tasks-list">
				{#if loading}<p class="empty-state">Loading tasks…</p>{/if}
				{#each visible as entry (entry.id)}
					{@const taskState = entry.task?.state ?? 'unknown'}
					<button
						class="task-item selectable-row"
						class:selected-row={entry.id === selectedId}
						onclick={() => select(entry.id === selectedId ? null : entry.id)}
						><StatusIcon status={taskState} label={stateLabel(taskState)} />
						<div class="task-info">
							<strong>{entry.title}</strong><small
								>{nameOf(entry.nodeId)} · {new Date(entry.createdAt).toLocaleString()}{entry.error
									? ' · refresh failed'
									: ''}</small
							>
						</div>
						<span class="task-pill">{stateLabel(taskState)}</span></button
					>
				{:else}
					{#if !loading}<p class="empty-state">
							{tasks.length
								? 'No tasks match your filters.'
								: 'No tasks yet. Start one with “New task”.'}
						</p>{/if}
				{/each}
			</div>
		</section>
		{#if selected}
			<TaskPanel
				entry={selected}
				agentName={nameOf(selected.nodeId)}
				onchange={(entry) => {
					updateEntry(entry);
					followTask(entry.id, updateEntry);
				}}
				onclose={() => select(null)}
				onforget={forget}
			/>
		{/if}
		<p class="muted-note">
			The router has no task list yet, so this list holds the tasks started from this browser.
		</p>
	</div></AppShell
>
