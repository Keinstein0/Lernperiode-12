<script lang="ts">
	import { tick } from 'svelte';
	import Icon from './Icon.svelte';
	import ChatContent from './ChatContent.svelte';
	import {
		downloadText,
		errorMessage,
		getNodes,
		isTerminal,
		needsInput,
		partsToMarkdown,
		sendTask,
		updateProject,
		type AgentNode,
		type Project,
		type TrackedTask
	} from '#lib/router';

	let {
		project,
		tasks,
		nodes,
		onsent,
		onproject
	}: {
		project: Project;
		tasks: TrackedTask[];
		nodes: AgentNode[];
		onsent: (entry: TrackedTask) => void;
		onproject: (project: Project) => void;
	} = $props();

	interface ChatEntry {
		key: string;
		role: 'user' | 'agent';
		author: string;
		body: string;
		time: string;
		taskId: string;
	}

	let messageText = $state('');
	let chatSearch = $state('');
	let sending = $state(false);
	let error = $state('');
	let stream = $state<HTMLDivElement>();

	const nameOf = (id: string) => nodes.find((n) => n.id === id)?.name ?? id;
	const timeOf = (iso: string | undefined) =>
		iso ? new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : '';

	/** The conversation is the project's tasks in order: prompt, agent replies, results. */
	let entries = $derived.by(() => {
		const out: ChatEntry[] = [];
		for (const entry of [...tasks].sort((a, b) => a.createdAt.localeCompare(b.createdAt))) {
			const task = entry.task;
			const agent = nameOf(entry.nodeId);
			const push = (role: 'user' | 'agent', body: string, key: string, time?: string) =>
				body.trim() &&
				out.push({
					key: `${entry.id}:${key}`,
					role,
					author: role === 'user' ? 'You' : agent,
					body,
					time: timeOf(time ?? entry.createdAt),
					taskId: entry.id
				});
			if (task?.history.length) {
				task.history.forEach((m, i) => push(m.role, partsToMarkdown(m.parts), `h${i}`));
			} else push('user', entry.title, 'title');
			if (task?.statusMessage && !task.history.some((m) => m.id === task.statusMessage?.id))
				push('agent', partsToMarkdown(task.statusMessage.parts), 'status', task.updatedAt);
			for (const artifact of task?.artifacts ?? [])
				push(
					'agent',
					`**${artifact.name}**\n\n${partsToMarkdown(artifact.parts)}`,
					artifact.id,
					task?.updatedAt
				);
			if (task && ['failed', 'canceled', 'rejected'].includes(task.state) && !task.statusMessage)
				push('agent', `_The task ended as ${task.state}._`, 'end', task.updatedAt);
			if (entry.error) push('agent', `> Could not refresh this task: ${entry.error}`, 'error');
		}
		return out;
	});
	let visible = $derived(
		entries.filter(
			(m) => !chatSearch || `${m.body} ${m.author}`.toLowerCase().includes(chatSearch.toLowerCase())
		)
	);
	let latest = $derived(
		[...tasks].sort((a, b) => b.createdAt.localeCompare(a.createdAt))[0] as TrackedTask | undefined
	);
	let waitingFor = $derived(latest?.task && needsInput(latest.task.state) ? latest : undefined);
	let working = $derived(
		latest?.task && !isTerminal(latest.task.state) && !needsInput(latest.task.state)
			? latest
			: undefined
	);
	let agentLabel = $derived(
		(waitingFor ?? working)
			? nameOf((waitingFor ?? working)!.nodeId)
			: project.agentId
				? nameOf(project.agentId)
				: 'Best matching agent'
	);

	$effect(() => {
		void entries.length;
		void tick().then(() => stream?.scrollTo({ top: stream.scrollHeight, behavior: 'smooth' }));
	});

	function chooseAgent(value: string) {
		onproject(updateProject(project.slug, { agentId: value || null }));
	}

	/** Explicit agent, else the best free match for this message (router embedding search). */
	async function pickAgent(text: string): Promise<string> {
		if (project.agentId) return project.agentId;
		const ranked = await getNodes(text);
		const best = ranked.find((n) => n.status === 'free');
		if (!best)
			throw new Error('No free agent is available right now. Try again later or pick one.');
		return best.id;
	}

	async function send() {
		const text = messageText.trim();
		if (!text || sending) return;
		sending = true;
		error = '';
		try {
			let entry: TrackedTask;
			if (waitingFor) {
				// The agent asked a question: the message continues that task.
				entry = await sendTask({ nodeId: waitingFor.nodeId, taskId: waitingFor.id, text });
			} else {
				const nodeId = await pickAgent(text);
				entry = await sendTask({
					nodeId,
					text,
					project: project.slug,
					contextId: project.contexts[nodeId],
					metadata: {
						project: project.name,
						...(project.repository ? { repository: project.repository } : {})
					}
				});
				if (entry.contextId && project.contexts[nodeId] !== entry.contextId)
					onproject(
						updateProject(project.slug, {
							contexts: { ...project.contexts, [nodeId]: entry.contextId }
						})
					);
			}
			messageText = '';
			onsent(entry);
		} catch (e) {
			error = errorMessage(e);
		} finally {
			sending = false;
		}
	}

	function handleKey(e: KeyboardEvent) {
		if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
			e.preventDefault();
			void send();
		}
	}

	function exportConversation() {
		downloadText(
			`unisk-${project.slug}-conversation.md`,
			entries.map((m) => `### ${m.author} · ${m.time}\n\n${m.body}`).join('\n\n---\n\n') + '\n'
		);
	}
</script>

<section class="chat-workspace" aria-label="Project conversation">
	<div class="chat-heading">
		<div class="chat-heading-icon"><Icon name="bot" size={18} /></div>
		<div>
			<h2>Project conversation</h2>
			<p>
				{agentLabel}
				{#if working}<span class="presence-dot busy"></span> working{:else if waitingFor}<span
						class="presence-dot attention"
					></span> waiting for you{:else}<span class="presence-dot"></span> ready{/if}
			</p>
		</div>
		<div class="chat-tools">
			<label class="visually-hidden" for="chat-agent">Agent</label>
			<select
				id="chat-agent"
				value={project.agentId ?? ''}
				onchange={(e) => chooseAgent(e.currentTarget.value)}
				disabled={Boolean(waitingFor)}
			>
				<option value="">Auto: best match</option>
				{#each nodes as node (node.id)}<option value={node.id} disabled={node.status === 'offline'}
						>{node.name} ({node.status})</option
					>{/each}
			</select>
			<label class="visually-hidden" for="chat-search">Search conversation</label>
			<input id="chat-search" type="search" placeholder="Search messages" bind:value={chatSearch} />
			<button
				class="secondary-button"
				onclick={exportConversation}
				disabled={entries.length === 0}
				title="Export conversation"><Icon name="download" />Export</button
			>
		</div>
	</div>
	<div class="chat-scroll" bind:this={stream} aria-label="Conversation messages" aria-live="polite">
		<div class="chat-timeline">
			{#if entries.length > 0 && visible.length === 0}
				<div class="chat-empty">
					<h3>No matching messages</h3>
					<p>Try another search term.</p>
				</div>
			{/if}
			{#if entries.length === 0}
				<div class="chat-empty">
					<Icon name="message" size={24} />
					<h3>Start a conversation</h3>
					<p>
						Each message becomes an A2A task. Follow-ups stay in the same context on that agent.
					</p>
				</div>
			{/if}
			{#each visible as msg (msg.key)}
				<article class="chat-entry" class:from-user={msg.role === 'user'}>
					<div class="chat-avatar">
						<Icon name={msg.role === 'user' ? 'user' : 'bot'} size={17} />
					</div>
					<div class="chat-bubble-wrap">
						<div class="chat-byline"><strong>{msg.author}</strong><time>{msg.time}</time></div>
						<div class="chat-bubble">
							<ChatContent source={msg.body} />
							<div class="message-actions">
								<button
									type="button"
									title="Copy message"
									onclick={() => void navigator.clipboard?.writeText(msg.body)}
									><Icon name="copy" />Copy</button
								><a href="/projects/{project.slug}/tasks?task={encodeURIComponent(msg.taskId)}"
									><Icon name="tasks" />Task</a
								>
							</div>
						</div>
					</div>
				</article>
			{/each}
			{#if working}
				<div class="chat-entry" aria-label="Agent working">
					<div class="chat-avatar"><Icon name="bot" size={17} /></div>
					<div class="chat-bubble-wrap">
						<div class="chat-byline"><strong>{nameOf(working.nodeId)}</strong></div>
						<div class="chat-bubble typing-state">
							<span></span><span></span><span></span><span class="visually-hidden">Working</span>
						</div>
					</div>
				</div>
			{/if}
		</div>
	</div>
	<form
		class="chat-composer"
		onsubmit={(e) => {
			e.preventDefault();
			void send();
		}}
	>
		<label class="visually-hidden" for="chat-input">Message</label>
		<textarea
			id="chat-input"
			rows="2"
			bind:value={messageText}
			onkeydown={handleKey}
			placeholder={waitingFor ? `Answer ${nameOf(waitingFor.nodeId)}…` : `Message ${agentLabel}…`}
			disabled={sending}></textarea>
		<div class="chat-compose-footer">
			<span class:composer-error={Boolean(error)}
				>{error ||
					(waitingFor
						? 'Your answer continues the open task.'
						: 'Enter to send · Shift+Enter for a new line')}</span
			>
			<button
				class="chat-send"
				type="submit"
				disabled={!messageText.trim() || sending}
				aria-label="Send message"
				><Icon name="send" size={16} /><span>{sending ? 'Sending…' : 'Send'}</span></button
			>
		</div>
	</form>
</section>
