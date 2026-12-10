/**
 * Small notification queue for the bottom-right toasts (see Toaster.svelte).
 * Plain module + listeners, so any page or library function can raise one.
 */

export type ToastKind = 'success' | 'info' | 'attention' | 'error';

export interface Toast {
	id: number;
	kind: ToastKind;
	title: string;
	body?: string;
	href?: string;
	linkLabel?: string;
	/** Milliseconds until it disappears; 0 = stays until closed. */
	timeout: number;
}

let nextId = 1;
let toasts: Toast[] = [];
const listeners = new Set<(toasts: Toast[]) => void>();
const timers = new Map<number, ReturnType<typeof setTimeout>>();
const emit = () => listeners.forEach((listener) => listener(toasts));

export function onToasts(listener: (toasts: Toast[]) => void): () => void {
	listeners.add(listener);
	listener(toasts);
	return () => listeners.delete(listener);
}

export function toast(input: Omit<Toast, 'id' | 'timeout'> & { timeout?: number }): number {
	const item: Toast = {
		timeout: input.kind === 'error' || input.kind === 'attention' ? 9000 : 5000,
		...input,
		id: nextId++
	};
	toasts = [...toasts, item].slice(-4); // at most 4 on screen
	if (item.timeout > 0)
		timers.set(
			item.id,
			setTimeout(() => dismissToast(item.id), item.timeout)
		);
	emit();
	return item.id;
}

export function dismissToast(id: number): void {
	clearTimeout(timers.get(id));
	timers.delete(id);
	toasts = toasts.filter((t) => t.id !== id);
	emit();
}

/** Pauses auto-dismiss while the pointer is over a toast. */
export function holdToast(id: number): void {
	clearTimeout(timers.get(id));
	timers.delete(id);
}

export function releaseToast(id: number, ms = 3000): void {
	if (toasts.some((t) => t.id === id) && !timers.has(id))
		timers.set(
			id,
			setTimeout(() => dismissToast(id), ms)
		);
}

// ---- preferences (Settings page) -------------------------------------------------

const read = (key: string, fallback: boolean) =>
	typeof localStorage === 'undefined'
		? fallback
		: (localStorage.getItem(key) ?? String(fallback)) === 'true';

/** Toasts when a task finishes, fails or asks a question. Default on. */
export const taskToastsEnabled = () => read('unisk-task-toasts', true);
/** System notifications while the tab is in the background. Default off (needs permission). */
export const desktopNotificationsEnabled = () => read('unisk-desktop-notifications', false);

export function showDesktopNotification(title: string, body: string, href?: string): void {
	if (typeof Notification === 'undefined' || Notification.permission !== 'granted') return;
	if (!desktopNotificationsEnabled() || document.visibilityState !== 'hidden') return;
	const n = new Notification(title, { body, icon: '/brand/unisk-mark.svg', tag: href });
	n.onclick = () => {
		window.focus();
		if (href) window.location.href = href;
		n.close();
	};
}
