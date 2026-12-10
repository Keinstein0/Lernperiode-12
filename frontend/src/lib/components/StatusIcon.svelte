<script lang="ts">
	import Icon from './Icon.svelte';
	let { status, size = 17, label }: { status: string; size?: number; label?: string } = $props();
	const SUCCESS = ['done', 'closed', 'complete', 'completed', 'online', 'free'];
	const PROGRESS = ['busy', 'in progress', 'working', 'active', 'submitted'];
	const ATTENTION = ['input-required', 'auth-required'];
	const FAILED = ['error', 'failed', 'rejected'];
	let normalized = $derived(status.toLowerCase());
	let tone = $derived(
		SUCCESS.includes(normalized)
			? 'success'
			: PROGRESS.includes(normalized)
				? 'progress'
				: ATTENTION.includes(normalized)
					? 'attention'
					: FAILED.includes(normalized)
						? 'danger'
						: 'muted'
	);
	let name = $derived(
		tone === 'success'
			? 'circle-check'
			: tone === 'progress'
				? 'circle-dot'
				: tone === 'attention'
					? 'circle-help'
					: tone === 'danger'
						? 'circle-x'
						: ['offline', 'idle', 'canceled'].includes(normalized)
							? 'circle-pause'
							: 'circle-dashed'
	);
</script>

<span
	class="status-symbol"
	class:success={tone === 'success'}
	class:progress={tone === 'progress'}
	class:attention={tone === 'attention'}
	class:danger={tone === 'danger'}
	class:muted={tone === 'muted'}
	role="img"
	aria-label={label ?? status}
	title={label ?? status}><Icon {name} {size} /></span
>
