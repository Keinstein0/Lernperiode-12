/* UniSK live reload: keeps every open page on the newest deployed version.
   Polls version.json (written by the DevNode with every deploy). When the version changes, it
   refreshes the cached copies of this page's files (GitHub Pages lets browsers cache them for
   10 minutes) and reloads. Keep this file and the <script> tag that loads it. */
(() => {
  const here = document.currentScript ? document.currentScript.src : location.href;
  const versionUrl = new URL("version.json", here);
  let current = null;

  async function refreshCachedFiles() {
    const urls = new Set([location.href]);
    document.querySelectorAll("link[rel~=stylesheet][href], script[src], img[src]").forEach((el) => {
      const url = new URL(el.href || el.src, location.href);
      if (url.origin === location.origin) urls.add(url.href);
    });
    await Promise.all([...urls].map((u) => fetch(u, { cache: "reload" }).catch(() => null)));
  }

  async function check() {
    try {
      const res = await fetch(versionUrl.href + "?t=" + Date.now(), { cache: "no-store" });
      if (!res.ok) return;
      const { version } = await res.json();
      if (current === null) current = version;
      else if (version && version !== current) {
        current = version;
        await refreshCachedFiles();
        location.reload();
      }
    } catch (e) {
      /* offline for a moment: try again next round */
    }
  }

  check();
  setInterval(check, 3000);
  document.addEventListener("visibilitychange", () => document.visibilityState === "visible" && check());
})();
