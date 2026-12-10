<script lang="ts">
	import Icon from './Icon.svelte';
	import StatusIcon from './StatusIcon.svelte';
	import ChatContent from './ChatContent.svelte';
	import {
		cancelTask,
		downloadText,
		errorMessage,
		getTask,
		isTerminal,
		needsInput,
		partsToMarkdown,
		relativeTime,
		sendTask,
		stateLabel,
		taskReport,
		type TrackedTask
	} from '#lib/router';

	let {
		entry,
		agentName = entry.nodeId,
		onchange,
		onclose,
		onforget
	}: {
		entry: TrackedTask;
		agentName?: string;
		onchange?: (entry: TrackedTask) => void;
		onclose?: () => void;
		onforget?: (entry: TrackedTask) => void;
	} = $props();

	let answer = $state('');
	let working = $state('');
	let error = $state('');
	let task = $derived(entry.task);
	let taskState = $derived(task?.state ?? 'unknown');
	let statusExtra = $derived(
		task?.statusMessage && !task.history.some((m) => m.id === task?.statusMessage?.id)
			? task.statusMessage
			: undefined
	);

	async function run(label: string, action: () => Promise<TrackedTask>) {
		working = label;
		error = '';
		try {
			onchange?.(await action());
		} catch (e) {
			error = errorMessage(e);
		} finally {
			working = '';
		}
	}

	/** A failed task can't be restarted: send its first message again as a new task. */
	function sendAgain() {
		const first = task?.history.find((m) => m.role === 'user');
		const text = first ? partsToMarkdown(first.parts) : entry.title;
		void run('again', () =>
			sendTask({ nodeId: entry.nodeId, text, project: entry.project, contextId: entry.contextId })
		);
	}

	function sendAnswer() {
		const text = answer.trim();
		if (!text) return;
		void run('answer', async () => {
			const next = await sendTask({ nodeId: entry.nodeId, text, taskId: entry.id });
			answer = '';
			return next;
		});
	}
</script>

<section class="task-detail" aria-label="Task details">
	<div class="task-detail-heading">
		<h2>{entry.title}</h2>
		<div class="header-actions">
			<button
				class="secondary-button"
				disabled={Boolean(working) || task?.directReply}
				onclick={() => void run('refresh', () => getTask(entry.id))}
				><Icon name="refresh" />{working === 'refresh' ? 'Refreshing…' : 'Refresh'}</button
			>
			{#if onclose}<button class="secondary-button" onclick={onclose}>Close</button>{/if}
		</div>
	</div>
	<div class="task-detail-status">
		<StatusIcon status={taskState} label={stateLabel(taskState)} />{stateLabel(taskState)}
		{#if task?.updatedAt}<span class="muted-inline">· updated {relativeTime(task.updatedAt)}</span
			>{/if}
	</div>
	{#if entry.error}<p class="error-note" role="alert">Last refresh failed: {entry.error}</p>{/if}
	<dl>
		<dt>Agent</dt>
		<dd><a href="/agents/{encodeURIComponent(entry.nodeId)}">{agentName}</a></dd>
		<dt>Task ID</dt>
		<dd><code>{entry.id}</code></dd>
		{#if entry.contextId}<dt>Context</dt>
			<dd><code>{entry.contextId}</code></dd>{/if}
		<dt>Started</dt>
		<dd>{new Date(entry.createdAt).toLocaleString()}</dd>
	</dl>

	{#if task?.history.length || statusExtra}
		<h3 class="task-section-title">Conversation</h3>
		<div class="task-history">
			{#each task?.history ?? [] as message (message.id)}
				<div class="task-message" class:from-user={message.role === 'user'}>
					<strong>{message.role === 'user' ? 'You' : agentName}</strong>
					<ChatContent source={partsToMarkdown(message.parts)} />
				</div>
			{/each}
			{#if statusExtra}
				<div class="task-message">
					<strong>{agentName}</strong>
					<ChatContent source={partsToMarkdown(statusExtra.parts)} />
				</div>
			{/if}
		</div>
	{/if}

	{#each task?.artifacts ?? [] as artifact (artifact.id)}
		<h3 class="task-section-title"><Icon name="download" />{artifact.name}</h3>
		<div class="task-artifact"><ChatContent source={partsToMarkdown(artifact.parts)} /></div>
	{/each}

	{#if needsInput(taskState)}
		<form
			class="ticket-form task-answer"
			onsubmit={(e) => {
				e.preventDefault();
				sendAnswer();
			}}
		>
			<label for="task-answer-{entry.id}">The agent is waiting for your answer</label>
			<textarea id="task-answer-{entry.id}" rows="3" bind:value={answer} required></textarea>
			<div class="form-actions">
				<button class="primary-button" type="submit" disabled={Boolean(working) || !answer.trim()}
					><Icon name="send" />{working === 'answer' ? 'Sending…' : 'Send answer'}</button
				>
			</div>
		</form>
	{/if}

	{#if error}<p class="error-note" role="alert">{error}</p>{/if}
	<div class="form-actions task-actions">
		{#if onforget}<button class="text-button" onclick={() => onforget?.(entry)}
				><Icon name="trash" />Remove from list</button
			>{/if}
		<button
			class="secondary-button"
			onclick={() => downloadText(`unisk-task-${entry.id}.md`, taskReport(entry, agentName))}
			><Icon name="download" />Download report</button
		>
		{#if ['failed', 'canceled', 'rejected'].includes(taskState)}
			<button class="secondary-button" disabled={Boolean(working)} onclick={sendAgain}
				><Icon name="refresh" />{working === 'again'
					? 'Sending…'
					: 'Send again as new task'}</button
			>
		{/if}
		{#if !isTerminal(taskState) && !task?.directReply}
			<button
				class="danger-button"
				disabled={Boolean(working)}
				onclick={() => void run('cancel', () => cancelTask(entry.id))}
				>{working === 'cancel' ? 'Canceling…' : 'Cancel task'}</button
			>
		{/if}
	</div>
</section>
