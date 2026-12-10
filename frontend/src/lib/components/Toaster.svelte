<script lang="ts">
	import { onMount } from 'svelte';
	import Icon from './Icon.svelte';
	import { dismissToast, holdToast, onToasts, releaseToast, type Toast } from '#lib/router';

	let toasts = $state<Toast[]>([]);
	onMount(() => onToasts((next) => (toasts = next)));

	const icons = {
		success: 'circle-check',
		info: 'circle-dot',
		attention: 'circle-help',
		error: 'circle-x'
	} as const;
</script>

<section class="toaster" aria-live="polite" aria-label="Notifications">
	{#each toasts as item (item.id)}
		<div
			class="toast toast-{item.kind}"
			role={item.kind === 'error' ? 'alert' : 'status'}
			onmouseenter={() => holdToast(item.id)}
			onmouseleave={() => releaseToast(item.id)}
		>
			<span class="toast-icon"><Icon name={icons[item.kind]} size={18} /></span>
			<div class="toast-text">
				<strong>{item.title}</strong>
				{#if item.body}<p>{item.body}</p>{/if}
				{#if item.href}<a href={item.href} onclick={() => dismissToast(item.id)}
						>{item.linkLabel ?? 'Open'} →</a
					>{/if}
			</div>
			<button
				class="toast-close"
				type="button"
				aria-label="Dismiss notification"
				onclick={() => dismissToast(item.id)}>×</button
			>
		</div>
	{/each}
</section>
