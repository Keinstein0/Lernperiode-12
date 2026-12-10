<script lang="ts">
	import { onMount } from 'svelte';
	import { goto } from '$app/navigation';
	import {
		getConnection,
		hasOpenTasks,
		listTasks,
		nodeName,
		onConnectionChange,
		onTaskChange,
		pollingInterval,
		showDesktopNotification,
		stateLabel,
		taskToastsEnabled,
		toast,
		type TaskChange,
		type ToastKind
	} from '#lib/router';
	import Sidebar from './Sidebar.svelte';
	import Topbar from './Topbar.svelte';
	import Toaster from './Toaster.svelte';
	let { children } = $props();
	let authenticated = $state(false);

	const NOTIFY: Partial<Record<TaskChange['to'], { kind: ToastKind; title: string }>> = {
		completed: { kind: 'success', title: 'Task completed' },
		'input-required': { kind: 'attention', title: 'An agent needs your answer' },
		'auth-required': { kind: 'attention', title: 'An agent needs authorization' },
		failed: { kind: 'error', title: 'Task failed' },
		rejected: { kind: 'error', title: 'Task rejected' },
		canceled: { kind: 'info', title: 'Task canceled' }
	};

	/** Toast (and, in a background tab, a desktop notification) when a task changes state. */
	function notify({ entry, to }: TaskChange) {
		const message = NOTIFY[to];
		if (!message || !taskToastsEnabled()) return;
		// The reply is already on screen in that project's conversation.
		const watching =
			entry.project &&
			document.visibilityState === 'visible' &&
			location.pathname === `/projects/${entry.project}/conversation`;
		if (watching) return;
		const href = entry.project
			? `/projects/${entry.project}/tasks?task=${encodeURIComponent(entry.id)}`
			: `/tasks?task=${encodeURIComponent(entry.id)}`;
		const body = `${nodeName(entry.nodeId)}: ${entry.title}`;
		toast({ kind: message.kind, title: message.title, body, href, linkLabel: 'Open task' });
		showDesktopNotification(`${message.title} · ${stateLabel(to)}`, body, href);
	}

	onMount(() => {
		// Client-side gating only: the router itself checks the caller token on every tool call.
		if (getConnection()) authenticated = true;
		else void goto('/login');
		const stopConnection = onConnectionChange((connection) => {
			authenticated = Boolean(connection);
			if (!connection) void goto('/login');
		});
		const stopNotify = onTaskChange(notify);
		// Background watcher: keeps open tasks fresh on every page, also in a hidden tab,
		// so finished tasks are announced wherever you are.
		const ms = pollingInterval();
		const timer = ms
			? setInterval(
					() => {
						if (getConnection() && hasOpenTasks()) void listTasks().catch(() => {});
					},
					Math.max(ms, 4000)
				)
			: undefined;
		return () => {
			stopConnection();
			stopNotify();
			clearInterval(timer);
		};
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
	<Toaster />
{:else}
	<div class="app-frame session-loading"><span role="status">Loading workspace…</span></div>
{/if}
