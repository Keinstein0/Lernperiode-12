<script lang="ts">
	import { onMount } from 'svelte';
	import { goto } from '$app/navigation';
	import { getConnection, onConnectionChange } from '#lib/router';
	import Sidebar from './Sidebar.svelte';
	import Topbar from './Topbar.svelte';
	let { children } = $props();
	let authenticated = $state(false);
	onMount(() => {
		// Client-side gating only: the router itself checks the caller token on every tool call.
		if (getConnection()) authenticated = true;
		else void goto('/login');
		return onConnectionChange((connection) => {
			authenticated = Boolean(connection);
			if (!connection) void goto('/login');
		});
	});
</script>

{#if authenticated}
	<div class="app-frame">
		<Topbar />
		<div class="app-body">
			<Sidebar />
			<main class="main-area">{@render children()}</main>
		</div>
	</div>
{:else}
	<div class="app-frame session-loading"><span role="status">Loading workspace…</span></div>
{/if}
