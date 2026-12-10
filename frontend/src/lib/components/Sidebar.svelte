<script lang="ts">
	import { onMount } from 'svelte';
	import { listProjects, onProjectsChange, type Project } from '#lib/router';
	import Icon from './Icon.svelte';
	let projects = $state<Project[]>([]);
	onMount(() => {
		projects = listProjects();
		return onProjectsChange(() => (projects = listProjects()));
	});
</script>

<aside class="sidebar">
	<div class="sidebar-group-label">Workspace</div>
	<nav class="sidebar-nav" aria-label="Main navigation">
		<a href="/"><Icon name="folders" />Projects</a><a href="/agents"><Icon name="bot" />Agents</a><a
			href="/tasks"><Icon name="tasks" />Tasks</a
		><a href="/admin"><Icon name="shield" />Permissions</a><a href="/settings"
			><Icon name="settings" />Settings</a
		>
	</nav>
	<div class="sidebar-group-label sidebar-separator">Recent projects</div>
	<nav class="sidebar-nav recent-projects" aria-label="Recent projects">
		{#each projects.slice(0, 4) as project (project.slug)}<a href="/projects/{project.slug}"
				><Icon name="folder" />{project.name}</a
			>{/each}
	</nav>
</aside>
