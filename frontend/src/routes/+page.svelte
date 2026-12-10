<script lang="ts">
	import { onMount } from 'svelte';
	import { goto } from '$app/navigation';
	import AppShell from '#lib/components/AppShell.svelte';
	import Icon from '#lib/components/Icon.svelte';
	import {
		createProject,
		isTerminal,
		listProjects,
		listTasks,
		type Project,
		type TrackedTask
	} from '#lib/router';

	let projects = $state<Project[]>([]);
	let tasks = $state<TrackedTask[]>([]);
	let error = $state('');
	let creating = $state(false);
	let name = $state('');
	let description = $state('');
	let details = $state('');
	let repository = $state('');
	let countFor = $derived((slug: string) => {
		const own = tasks.filter((t) => t.project === slug);
		return {
			all: own.length,
			open: own.filter((t) => !isTerminal(t.task?.state ?? 'unknown')).length
		};
	});

	onMount(() => {
		projects = listProjects();
		// Finished tasks come from the local index; only open ones are asked for again.
		listTasks()
			.then((t) => (tasks = t))
			.catch((e) => (error = e instanceof Error ? e.message : String(e)));
	});

	async function create() {
		const project = createProject({
			name,
			description,
			details,
			repository: repository.trim() || null
		});
		await goto(`/projects/${project.slug}/conversation`);
	}
</script>

<AppShell
	><div class="content-wrap">
		<div class="breadcrumbs">Workspace <span>/</span> Projects</div>
		<header class="page-heading">
			<div>
				<h1>Projects</h1>
				<p>Group conversations and tasks with your agents. Projects are kept in this browser.</p>
			</div>
			<button class="secondary-button" onclick={() => (creating = !creating)}
				><Icon name="plus" />New project</button
			>
		</header>
		{#if creating}
			<form
				class="ticket-form form-card"
				onsubmit={(e) => {
					e.preventDefault();
					void create();
				}}
			>
				<label for="pname">Name</label><input
					id="pname"
					bind:value={name}
					required
					maxlength="90"
				/>
				<label for="pdesc">Description</label><input id="pdesc" bind:value={description} required />
				<label for="pdetails">Details</label><textarea id="pdetails" bind:value={details} rows="3"
				></textarea>
				<label for="prepo">Git repository URL</label><input
					id="prepo"
					bind:value={repository}
					type="url"
					placeholder="https://github.com/owner/repository"
				/>
				<div class="form-actions">
					<button class="secondary-button" type="button" onclick={() => (creating = false)}
						>Cancel</button
					><button class="primary-button" type="submit">Create project</button>
				</div>
			</form>
		{/if}
		{#if error}<p class="error-note" role="alert">{error}</p>{/if}
		<section class="project-list" aria-label="Projects">
			<div class="list-header">Projects <span class="count">{projects.length}</span></div>
			{#each projects as project (project.slug)}
				{@const count = countFor(project.slug)}
				<article class="project-row">
					<div class="project-row-title">
						<a href="/projects/{project.slug}"><Icon name="folder" />{project.name}</a><span
							class="status-outline">{count.open ? `${count.open} open` : 'Idle'}</span
						>
					</div>
					<p>{project.description}</p>
					<div class="row-meta">
						<span>{count.all} tasks</span>{#if project.repository}<span>Git repository linked</span
							>{/if}<span>Updated {new Date(project.updated).toLocaleDateString()}</span>
					</div>
				</article>
			{:else}
				<p class="empty-state">No projects yet. Create one to start talking to your agents.</p>
			{/each}
		</section>
	</div></AppShell
>
