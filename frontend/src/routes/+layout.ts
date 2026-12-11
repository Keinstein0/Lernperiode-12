// The app is a single-page app: all data comes from the router in the browser, so there is
// nothing to render on a server. adapter-static serves 200.html for every route.
export const ssr = false;
export const prerender = false;
