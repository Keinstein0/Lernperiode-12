<script lang="ts">
	import { onMount } from 'svelte';
	import { goto } from '$app/navigation';
	import Icon from '#lib/components/Icon.svelte';
	import {
		MOCK_URL,
		ROUTER_URL,
		clearConnection,
		errorMessage,
		getConnection,
		getLastConnection,
		resetClient,
		saveConnection,
		testConnection,
		type Connection,
		type ConnectionMode
	} from '#lib/router';

	let current = $state<Connection | null>(null);
	let mode = $state<ConnectionMode>('router');
	let url = $state(ROUTER_URL);
	let token = $state('');
	let label = $state('');
	let signingIn = $state(false);
	let error = $state('');

	onMount(() => {
		current = getConnection();
		const last = getLastConnection();
		if (last) {
			mode = last.mode;
			url = last.url;
			label = last.mode === 'router' ? last.label : '';
		}
	});

	function choose(next: ConnectionMode) {
		mode = next;
		url = next === 'mock' ? MOCK_URL : ROUTER_URL;
		error = '';
	}

	async function signIn() {
		signingIn = true;
		error = '';
		const connection: Connection = {
			mode,
			url: url.trim(),
			token: mode === 'router' ? token.trim().replace(/^Bearer\s+/i, '') : null,
			label: mode === 'mock' ? 'Local mock' : label.trim() || 'Caller'
		};
		try {
			resetClient();
			await testConnection(connection);
			saveConnection(connection);
			token = '';
			await goto('/');
		} catch (e) {
			resetClient();
			error = errorMessage(e);
		} finally {
			signingIn = false;
		}
	}

	function signOut() {
		resetClient();
		clearConnection();
		current = null;
	}
</script>

<div class="login-layout">
	<header class="simple-header">
		<a href="/" class="brand-link" aria-label="UniSK home"
			><img src="/brand/unisk-mark.svg" alt="" class="brand-mark" width="30" height="30" /><span
				>UniSK</span
			></a
		>
	</header>
	<main class="login-form">
		<h1>Sign in to UniSK</h1>
		{#if current}
			<div class="login-box">
				<p>Connected as <strong>{current.label}</strong></p>
				<p class="login-hint">{current.url}</p>
				<a class="section-link" href="/">Continue to projects →</a>
				<button class="secondary-button" onclick={signOut}>Sign out</button>
			</div>
		{:else}
			<form
				class="login-box connection-form"
				onsubmit={(e) => {
					e.preventDefault();
					void signIn();
				}}
			>
				<div class="mode-switch" role="radiogroup" aria-label="Router">
					<button
						type="button"
						role="radio"
						aria-checked={mode === 'router'}
						class:active={mode === 'router'}
						onclick={() => choose('router')}>Router</button
					>
					<button
						type="button"
						role="radio"
						aria-checked={mode === 'mock'}
						class:active={mode === 'mock'}
						onclick={() => choose('mock')}>Local mock</button
					>
				</div>
				<label for="mcp-url">MCP endpoint</label>
				<input id="mcp-url" bind:value={url} required autocomplete="url" />
				{#if mode === 'router'}
					<label for="caller-token">Caller token</label>
					<textarea
						id="caller-token"
						bind:value={token}
						required
						rows="3"
						spellcheck="false"
						autocomplete="off"
						placeholder="eyJ…"></textarea>
					<label for="caller-label">Display name <span class="optional">(optional)</span></label>
					<input id="caller-label" bind:value={label} placeholder="e.g. my-client" maxlength="40" />
					<p class="login-hint">
						The router has no login route yet. Create a token with
						<code>python get_token.py</code> (see <code>integration_tests/</code>); it is valid for
						15 minutes and kept only in this tab.
					</p>
				{:else}
					<p class="login-hint">
						Start it with <code>cd mock-mcp-server && npm run dev</code>. No token needed.
					</p>
				{/if}
				<button type="submit" class="primary-button" disabled={signingIn}
					><Icon name="arrow-right" />{signingIn ? 'Connecting…' : 'Connect'}</button
				>
			</form>
		{/if}
		{#if error}<p class="error-note" role="alert">{error}</p>{/if}
	</main>
</div>
