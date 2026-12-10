<script lang="ts">
	import { onMount } from 'svelte';
	import AppShell from '#lib/components/AppShell.svelte';
	import Icon from '#lib/components/Icon.svelte';
	import StatusIcon from '#lib/components/StatusIcon.svelte';
	import {
		adminDeleteNode,
		adminListNodes,
		adminPromoteNode,
		adminUpdatePermissions,
		errorMessage,
		type NodeIdentity
	} from '#lib/router';

	let identities = $state<NodeIdentity[]>([]);
	let loading = $state(true);
	let error = $state('');
	let notice = $state('');
	let busy = $state('');
	let query = $state('');
	let expanded = $state<string | null>(null);
	let grantTarget = $state('');
	let confirming = $state<{ id: string; action: 'promote' | 'delete' } | null>(null);

	let visible = $derived(
		identities.filter((i) => `${i.id} ${i.name ?? ''}`.toLowerCase().includes(query.toLowerCase()))
	);
	let label = (id: string) => identities.find((i) => i.id === id)?.name ?? id;

	async function refresh() {
		try {
			identities = await adminListNodes();
			error = '';
		} catch (e) {
			error = errorMessage(e);
		} finally {
			loading = false;
		}
	}

	async function run(key: string, action: () => Promise<void>, done: string) {
		busy = key;
		notice = '';
		try {
			await action();
			notice = done;
			grantTarget = '';
			await refresh();
		} catch (e) {
			notice = errorMessage(e);
		} finally {
			busy = '';
			confirming = null;
		}
	}

	function toggle(id: string) {
		expanded = expanded === id ? null : id;
		grantTarget = '';
		confirming = null;
	}

	onMount(() => void refresh());
</script>

<AppShell
	><div class="content-wrap">
		<div class="breadcrumbs">Workspace <span>/</span> Permissions</div>
		<header class="page-heading">
			<div>
				<h1>Permissions</h1>
				<p>
					Node identities on the auth node and which nodes each one may use. Grants are one-way and
					new nodes start with none. Requires an admin caller.
				</p>
			</div>
			<button class="secondary-button" onclick={() => void refresh()}
				><Icon name="refresh" />Refresh</button
			>
		</header>
		{#if error}
			<p class="error-note" role="alert">{error}</p>
			<p class="muted-note">
				Only admin identities can manage permissions. Sign in with the bootstrap admin's token (<code
					>python get_token.py</code
				> without arguments).
			</p>
		{/if}
		{#if !error}
			<section class="tasks-panel">
				<div class="task-toolbar">
					<label class="visually-hidden" for="identity-search">Search identities</label><input
						id="identity-search"
						type="search"
						placeholder="Search identities…"
						bind:value={query}
					/><span>{visible.length} of {identities.length}</span>
				</div>
				<div class="tasks-list">
					{#if loading}<p class="empty-state">Loading identities…</p>{/if}
					{#each visible as identity (identity.id)}
						<div class="identity">
							<button
								class="task-item selectable-row"
								aria-expanded={expanded === identity.id}
								onclick={() => toggle(identity.id)}
							>
								{#if identity.status}<StatusIcon status={identity.status} />{:else}<Icon
										name="user"
									/>{/if}
								<div class="task-info">
									<strong>{identity.name ?? identity.id}</strong><small
										>{identity.id} · may use {identity.allowedNodes.length}
										{identity.allowedNodes.length === 1 ? 'node' : 'nodes'}</small
									>
								</div>
								{#if identity.isAdmin}<span class="task-pill admin-pill">Admin</span>{/if}
							</button>
							{#if expanded === identity.id}
								<div class="identity-detail">
									<h3>May use</h3>
									<div class="tag-list">
										{#each identity.allowedNodes as target (target)}
											<span class="tag grant"
												>{label(target)}<button
													type="button"
													aria-label="Revoke {target}"
													title="Revoke"
													disabled={Boolean(busy)}
													onclick={() =>
														void run(
															`revoke-${target}`,
															() => adminUpdatePermissions(identity.id, { remove: [target] }),
															`${identity.id} may no longer use ${target}`
														)}>×</button
												></span
											>
										{:else}
											<span class="muted-inline">No nodes yet.</span>
										{/each}
									</div>
									<form
										class="grant-form"
										onsubmit={(e) => {
											e.preventDefault();
											const target = grantTarget;
											if (target)
												void run(
													'grant',
													() => adminUpdatePermissions(identity.id, { add: [target] }),
													`${identity.id} may now use ${target}`
												);
										}}
									>
										<label class="visually-hidden" for="grant-{identity.id}">Grant access to</label>
										<select id="grant-{identity.id}" bind:value={grantTarget}>
											<option value="">Grant access to…</option>
											{#each identities.filter((i) => i.id !== identity.id && !identity.allowedNodes.includes(i.id)) as target (target.id)}
												<option value={target.id}>{target.name ?? target.id}</option>
											{/each}
										</select>
										<button
											class="secondary-button"
											type="submit"
											disabled={!grantTarget || Boolean(busy)}><Icon name="plus" />Grant</button
										>
									</form>
									<div class="form-actions identity-actions">
										{#if !identity.isAdmin}
											<button
												class="secondary-button"
												onclick={() => (confirming = { id: identity.id, action: 'promote' })}
												>Make admin</button
											>
										{/if}
										<button
											class="danger-button"
											onclick={() => (confirming = { id: identity.id, action: 'delete' })}
											>Delete identity</button
										>
									</div>
									{#if confirming?.id === identity.id}
										<div class="delete-confirm">
											<p>
												{confirming.action === 'delete'
													? `Delete ${identity.id}? Its identity is revoked and the node is evicted from routing. It can only come back as a new node with no permissions.`
													: `Make ${identity.id} an admin? It can then change every node's permissions.`}
											</p>
											<div class="form-actions">
												<button class="secondary-button" onclick={() => (confirming = null)}
													>Cancel</button
												><button
													class="danger-button"
													disabled={Boolean(busy)}
													onclick={() =>
														confirming?.action === 'delete'
															? void run(
																	'delete',
																	() => adminDeleteNode(identity.id),
																	`${identity.id} deleted`
																)
															: void run(
																	'promote',
																	() => adminPromoteNode(identity.id),
																	`${identity.id} is now an admin`
																)}
													>{confirming.action === 'delete' ? 'Delete' : 'Make admin'}</button
												>
											</div>
										</div>
									{/if}
								</div>
							{/if}
						</div>
					{:else}
						{#if !loading}<p class="empty-state">No identities match.</p>{/if}
					{/each}
				</div>
			</section>
		{/if}
		{#if notice}<p class="action-note" role="status">{notice}</p>{/if}
	</div></AppShell
>
