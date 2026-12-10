<script lang="ts">
	import { onMount } from 'svelte';
	import { getConnection, onConnectionChange, type Connection } from '#lib/router';
	import Icon from './Icon.svelte';
	let connection = $state<Connection | null>(null);
	onMount(() => {
		connection = getConnection();
		return onConnectionChange((next) => (connection = next));
	});
</script>

<header class="topbar">
	<a href="/" class="brand-link" aria-label="UniSK home">
		<img src="/brand/unisk-mark.svg" alt="" class="brand-mark" width="34" height="34" />
		<span class="product-name">UniSK</span>
	</a>
	<div class="topbar-right">
		{#if connection}
			<span class="connection-pill" title={connection.url}>
				<span class="presence-dot"></span>{connection.mode === 'mock' ? 'Mock router' : 'Router'}
			</span>
		{/if}
		<a href="/login" class="account-link"
			><Icon name="user" size={18} /><span>{connection?.label ?? 'Account'}</span></a
		>
	</div>
</header>
