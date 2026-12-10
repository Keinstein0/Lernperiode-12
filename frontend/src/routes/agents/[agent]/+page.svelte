<script lang="ts">
	import { onMount } from 'svelte';
	import { page } from '$app/state';
	import AppShell from '#lib/components/AppShell.svelte';
	import Icon from '#lib/components/Icon.svelte';
	import StatusIcon from '#lib/components/StatusIcon.svelte';
	import {
		errorMessage,
		getExtendedAgentCard,
		getNode,
		relativeTime,
		startPolling,
		type AgentNode
	} from '#lib/router';

	let agent = $state<AgentNode | null>(null);
	let loading = $state(true);
	let error = $state('');
	let extended = $state<Record<string, unknown> | null>(null);
	let extendedError = $state('');
	let loadingExtended = $state(false);

	async function refresh(silent = false) {
		const id = page.params.agent ?? '';
		try {
			const next = await getNode(id);
			if (page.params.agent !== id) return;
			agent = next;
			error = '';
		} catch (e) {
			if (!silent) error = errorMessage(e);
		} finally {
			loading = false;
		}
	}

	async function loadExtended() {
		if (!agent) return;
		loadingExtended = true;
		extendedError = '';
		try {
			extended = await getExtendedAgentCard(agent.id);
		} catch (e) {
			extendedError = errorMessage(e);
		} finally {
			loadingExtended = false;
		}
	}

	$effect(() => {
		if (page.params.agent) {
			loading = true;
			extended = null;
			void refresh();
		}
	});
	onMount(() => startPolling(() => refresh(true)));
</script>

<AppShell
	><div class="content-wrap">
		<div class="breadcrumbs"><a href="/agents">Agents</a><span>/</span>{page.params.agent}</div>
		{#if loading}<p class="muted-note">Loading agent…</p>
		{:else if error}<p class="error-note" role="alert">{error}</p>
		{:else if agent}
			<header class="page-heading">
				<div>
					<h1><Icon name="bot" size={21} />{agent.name}</h1>
					{#if agent.description}<p>{agent.description}</p>{/if}
				</div>
				<span class="agent-status"><StatusIcon status={agent.status} />{agent.status}</span>
			</header>
			<div class="project-overview">
				<section class="overview-main">
					<h2>Skills</h2>
					<div class="skill-list">
						{#each agent.skills as skill (skill.id)}
							<div class="skill-item">
								<strong>{skill.name}</strong>
								{#if skill.description}<p>{skill.description}</p>{/if}
								{#if skill.tags.length}<div class="tag-list">
										{#each skill.tags as tag (tag)}<span class="tag">{tag}</span>{/each}
									</div>{/if}
							</div>
						{:else}
							<p class="empty-state">This agent card lists no skills.</p>
						{/each}
					</div>
					<h2 class="section-heading">Agent card</h2>
					{#if agent.extendedCard}
						<button
							class="secondary-button"
							onclick={() => void loadExtended()}
							disabled={loadingExtended}
							><Icon name="external" />{loadingExtended ? 'Loading…' : 'Load extended card'}</button
						>
						{#if extendedError}<p class="error-note" role="alert">{extendedError}</p>{/if}
						{#if extended}<pre class="json-block">{JSON.stringify(extended, null, 2)}</pre>{/if}
					{/if}
					{#if agent.card}
						<details>
							<summary class="section-link">Show raw AgentCard</summary>
							<pre class="json-block">{JSON.stringify(agent.card, null, 2)}</pre>
						</details>
					{/if}
				</section>
				<aside class="overview-side">
					<h2>Node</h2>
					<dl class="detail-list">
						<div>
							<dt><Icon name="activity" />Status</dt>
							<dd>{agent.status}</dd>
						</div>
						<div>
							<dt><Icon name="clock" />Last heartbeat</dt>
							<dd>{relativeTime(agent.lastSeen)}</dd>
						</div>
						<div>
							<dt><Icon name="user" />Node ID</dt>
							<dd>{agent.id}</dd>
						</div>
						{#if agent.version}<div>
								<dt><Icon name="git" />Version</dt>
								<dd>{agent.version}</dd>
							</div>{/if}
						<div>
							<dt><Icon name="send" />Streaming</dt>
							<dd>{agent.streaming ? 'Yes' : 'No'}</dd>
						</div>
					</dl>
					{#if agent.workspaceModes.length || agent.capabilities.length}
						<h2 class="section-heading">Workspace</h2>
						<div class="tag-list">
							{#each agent.workspaceModes as mode (mode)}<span class="tag mode">{mode}</span>{/each}
							{#each agent.capabilities as capability (capability)}<span class="tag"
									>{capability}</span
								>{/each}
						</div>
					{/if}
					{#if agent.url}<p class="muted-note agent-url">{agent.url}</p>{/if}
				</aside>
			</div>
		{:else}<h1>Agent not found</h1>{/if}
	</div></AppShell
>
