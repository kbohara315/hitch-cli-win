# Treat session data as ephemeral

Store active session metadata and bounded output under `%LOCALAPPDATA%\Hitch\sessions`, remove it after a normal session end, and prune data only after confirming a session is stale on a later Hitch run. This preserves useful agent context while a shell is live without retaining transcripts after exit; persistent session history is outside the first release.

**Note (2026-12-22):** The transcript is now held only in memory as a 1 MB ring per session host. No `output.log`, `active-output.log` or `state.json` is written, so nothing but the control endpoint and its metadata touches disk, and it is removed when the session ends.
