# Security policy

Archive on Delete replaces media files and can hold provider API keys (Radarr/Sonarr/Seerr)
in its configuration. Reports about accidental data loss, authorization bypass or exposed
secrets are welcome.

**Reporting:** use GitHub private vulnerability reporting —
[Security tab → Report a vulnerability](https://github.com/thatsage/jellyfin-archive-on-delete/security/advisories/new).
Do not open a public issue for a vulnerability, and never paste API keys or tokens into a
report — redact them.

**Please include:** plugin + Jellyfin version, what you did, what happened, and the relevant
log lines (Dashboard → Logs; the plugin logs under "Archive on Delete").

**Scope:** this plugin and its distributed binaries. Jellyfin core, Radarr/Sonarr/Seerr and
client apps are out of scope — report those to their own projects.

The maintainer reviews reports, confirms impact, and fixes genuine issues through the normal
release process. There is no bug bounty.
