/** Status refresh interval from Settings (0 = manual only). */
export function pollingInterval(): number {
	if (typeof localStorage === 'undefined') return 4000;
	const value = Number(localStorage.getItem('unisk-polling-ms') ?? '4000');
	return Number.isFinite(value) && value >= 0 ? value : 4000;
}

/** Calls `refresh` on the configured interval; returns a stop function for onMount. */
export function startPolling(refresh: () => unknown): () => void {
	const ms = pollingInterval();
	if (ms === 0) return () => {};
	const timer = setInterval(() => {
		if (typeof document === 'undefined' || document.visibilityState !== 'hidden') void refresh();
	}, ms);
	return () => clearInterval(timer);
}
