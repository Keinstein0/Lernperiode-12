<script lang="ts">
	import { onMount } from 'svelte';
	import AppShell from '#lib/components/AppShell.svelte';
	import Icon from '#lib/components/Icon.svelte';
	import {
		errorMessage,
		getConnection,
		listToolNames,
		testConnection,
		toast,
		type Connection
	} from '#lib/router';
	let polling = $state('4000');
	let compact = $state(false);
	let taskToasts = $state(true);
	let desktop = $state(false);
	let permission = $state<NotificationPermission | 'unsupported'>('default');
	let connection = $state<Connection | null>(null);
	/** Set by the Docker build (VERSION build arg); "dev" for npm run dev. */
	const version: string = import.meta.env.VITE_APP_VERSION ?? 'dev';
	let result = $state('Not checked');
	let tools = $state<string[]>([]);
	let testing = $state(false);
	let error = $state('');
	onMount(() => {
		polling = localStorage.getItem('unisk-polling-ms') || '4000';
		compact = localStorage.getItem('unisk-compact') === 'true';
		document.documentElement.classList.toggle('compact-mode', compact);
		connection = getConnection();
		taskToasts = localStorage.getItem('unisk-task-toasts') !== 'false';
		desktop = localStorage.getItem('unisk-desktop-notifications') === 'true';
		permission = typeof Notification === 'undefined' ? 'unsupported' : Notification.permission;
	});
	function saveNotifications() {
		localStorage.setItem('unisk-task-toasts', String(taskToasts));
		localStorage.setItem('unisk-desktop-notifications', String(desktop));
	}
	async function toggleDesktop() {
		if (desktop && permission === 'default') permission = await Notification.requestPermission();
		if (permission !== 'granted') desktop = false;
		saveNotifications();
	}
	function preview() {
		toast({
			kind: 'success',
			title: 'Task completed',
			body: 'Claude Code Worker: Add a dark mode toggle',
			href: '/tasks',
			linkLabel: 'Open tasks'
		});
	}
	function save() {
		localStorage.setItem('unisk-polling-ms', polling);
		localStorage.setItem('unisk-compact', String(compact));
		document.documentElement.classList.toggle('compact-mode', compact);
	}
	async function test() {
		if (!connection) return;
		testing = true;
		error = '';
		try {
			await testConnection(connection);
			tools = [...(await listToolNames(connection))].sort();
			result = `Connected · ${tools.length} tools available`;
		} catch (e) {
			result = 'Disconnected';
			tools = [];
			error = errorMessage(e);
		} finally {
			testing = false;
		}
	}
</script>

<AppShell
	><div class="content-wrap settings-wrap">
		<div class="breadcrumbs">Workspace <span>/</span> Settings</div>
		<header class="page-heading">
			<h1><Icon name="settings" /> Settings</h1>
			<span class="status-outline" title="Frontend version">v{version}</span>
		</header>
		<section class="settings-section">
			<h2>Frontend preferences</h2>
			<p>Stored in this browser.</p>
			<label for="polling">Status refresh interval</label><select
				id="polling"
				bind:value={polling}
				onchange={save}
				><option value="4000">4 seconds</option><option value="10000">10 seconds</option><option
					value="30000">30 seconds</option
				><option value="0">Manual only</option></select
			><label class="setting-check"
				><input type="checkbox" bind:checked={compact} onchange={save} /> Compact spacing</label
			>
		</section>
		<section class="settings-section">
			<h2>Notifications</h2>
			<p>Shown in the bottom-right corner when a task finishes, fails or waits for your answer.</p>
			<label class="setting-check"
				><input type="checkbox" bind:checked={taskToasts} onchange={saveNotifications} />
				<span>Notify me about task updates</span></label
			>
			<label class="setting-check"
				><input
					type="checkbox"
					bind:checked={desktop}
					onchange={() => void toggleDesktop()}
					disabled={!taskToasts || permission === 'unsupported' || permission === 'denied'}
				/>
				<span
					>Also show desktop notifications while this tab is in the background
					{#if permission === 'denied'}<small
							>Blocked in your browser's site settings for this page.</small
						>{:else if permission === 'unsupported'}<small>Not supported in this browser.</small
						>{/if}</span
				></label
			>
			<div class="form-actions settings-actions">
				<button class="secondary-button" type="button" onclick={preview}
					><Icon name="circle-check" />Show example</button
				>
			</div>
		</section>
		<section class="settings-section">
			<h2>Router connection</h2>
			{#if connection}
				<dl class="detail-list">
					<div>
						<dt>Mode</dt>
						<dd>{connection.mode === 'mock' ? 'Local mock' : 'Router'}</dd>
					</div>
					<div>
						<dt>MCP endpoint</dt>
						<dd><code>{connection.url}</code></dd>
					</div>
					<div>
						<dt>Caller</dt>
						<dd>{connection.label}</dd>
					</div>
				</dl>
			{/if}
			<p role="status">{result}</p>
			{#if tools.length}<p class="tool-list">{tools.join(' · ')}</p>{/if}
			{#if error}<p class="error-note" role="alert">{error}</p>{/if}
			<div class="form-actions">
				<button class="secondary-button" onclick={() => void test()} disabled={testing}
					><Icon name="refresh" />{testing ? 'Checking…' : 'Test connection'}</button
				><a class="secondary-button" href="/login"><Icon name="user" />Change connection</a>
			</div>
		</section>
	</div></AppShell
>
