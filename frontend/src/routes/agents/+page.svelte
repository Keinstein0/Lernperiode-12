<script lang="ts">
	import { onMount } from 'svelte';
	import AppShell from '#lib/components/AppShell.svelte';
	import Icon from '#lib/components/Icon.svelte';
	import StatusIcon from '#lib/components/StatusIcon.svelte';
	import { errorMessage, getNodes, startPolling, type AgentNode } from '#lib/router';

	let nodes = $state<AgentNode[]>([]);
	let query = $state('');
	let ranked = $state('');
	let statusFilter = $state('all');
	let loading = $state(true);
	let busy = $state(false);
	let error = $state('');
	let visible = $derived(nodes.filter((n) => statusFilter === 'all' || n.status === statusFilter));
	let counts = $derived({
		free: nodes.filter((n) => n.status === 'free').length,
		busy: nodes.filter((n) => n.status === 'busy').length
	});

	async function refresh(silent = false) {
		if (!silent) busy = true;
		try {
			nodes = await getNodes(ranked);
			error = '';
		} catch (e) {
			if (!silent) error = errorMessage(e);
		} finally {
			busy = false;
			loading = false;
		}
	}

	function search() {
		ranked = query.trim();
		void refresh();
	}

	onMount(() => {
		void refresh();
		return startPolling(() => refresh(true));
	});
</script>

<AppShell
	><div class="content-wrap">
		<div class="breadcrumbs">Workspace <span>/</span> Agents</div>
		<header class="page-heading">
			<div>
				<h1>Agents</h1>
				<p>
					Worker nodes registered with the router that you are allowed to use. {counts.free} free · {counts.busy}
					busy.
				</p>
			</div>
			<button class="secondary-button" onclick={() => void refresh()} disabled={busy}
				><Icon name="refresh" />{busy ? 'Refreshing…' : 'Refresh status'}</button
			>
		</header>
		<form
			class="agent-search"
			role="search"
			onsubmit={(e) => {
				e.preventDefault();
				search();
			}}
		>
			<label class="visually-hidden" for="agent-query">Describe a task to rank agents</label>
			<input
				id="agent-query"
				type="search"
				bind:value={query}
				placeholder="Describe a task to find the best agent, e.g. “fix a typescript bug”"
			/>
			<label class="visually-hidden" for="agent-status">Filter by status</label>
			<select id="agent-status" bind:value={statusFilter}
				><option value="all">All statuses</option><option value="free">Free</option><option
					value="busy">Busy</option
				><option value="offline">Offline</option></select
			>
			<button class="secondary-button" type="submit"><Icon name="search" />Rank</button>
		</form>
		{#if error}<p class="error-note" role="alert">{error}</p>{/if}
		<section class="agent-group">
			<header>
				<h2>{ranked ? `Best match for “${ranked}”` : 'All agents'}</h2>
				<span class="count">{visible.length}</span>
			</header>
			<div class="agent-directory">
				{#if loading}<p class="empty-state">Loading agents…</p>{/if}
				{#each visible as node (node.id)}
					<a class="directory-row agent-link" href="/agents/{encodeURIComponent(node.id)}">
						<div class="agent-row-main">
							<strong class="agent-name"><Icon name="bot" />{node.name}</strong>
							<small>{node.id}{node.version ? ` · v${node.version}` : ''}</small>
							{#if node.description}<p>{node.description}</p>{/if}
							<div class="tag-list">
								{#each node.workspaceModes as mode (mode)}<span class="tag mode">{mode}</span
									>{/each}
								{#each node.skills as skill (skill.id)}<span class="tag">{skill.name}</span>{/each}
							</div>
						</div>
						<div class="agent-side">
							<span class="agent-status"><StatusIcon status={node.status} />{node.status}</span>
							{#if ranked && node.score !== undefined}
								<small title="Similarity to your description"
									><span class="score-bar"
										><i style="width:{Math.max(0, Math.min(1, node.score)) * 100}%"></i></span
									>{node.score.toFixed(2)}</small
								>
							{/if}
						</div>
					</a>
				{:else}
					{#if !loading}<p class="empty-state">
							No agents. Either no node is registered, or your caller has no read permission on any
							node (an admin can grant it).
						</p>{/if}
				{/each}
			</div>
		</section>
	</div></AppShell
>
