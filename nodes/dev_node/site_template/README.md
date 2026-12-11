# UniSK live demo site

This branch (`unisk-live`) is the site GitHub Pages serves for the UniSK demo. The UniSK **DevNode**
changes and deploys it: every prompt sent to the DevNode becomes one commit here, and open browsers
reload by themselves once the new version is live (`unisk-live.js` + `version.json`).

Static files only (GitHub Pages has no backend). Don't remove `unisk-live.js`, `version.json` or `.nojekyll`.
