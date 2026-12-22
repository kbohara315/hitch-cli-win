---
name: hitch
description: Read and control the user's own live terminals. Use when the user mentions their terminal or a session like "#1", and before starting a dev server, watcher or other long-running process that may already be running there.
---

# Hitch

Run `hitch context` first. It shows every terminal the user has shared: ID, directory, `idle` or `running`, and recent output. For work the user does not need to see, use your own shell.

| To | Run |
|---|---|
| Read one terminal | `hitch context ID --tail 100` |
| Run a command in an idle terminal | `hitch send-keys -t ID 'npm test' Enter` |
| Answer the program that is running | `hitch send-keys -t ID --force 'y' Enter` |
| Interrupt the running program | `hitch send-keys -t ID C-c` |
| End the session, only if asked | `hitch kill ID` |

- `send-keys` returns at once, usually before the command finishes, and prints the last 20 lines, mostly older output (`--tail 1` trims it). Wait, then read with `hitch context ID` until it says `idle`. Never resend a command to see its output.
- Single-quote the text so your own shell does not expand it. Options go before the text.
- Keys are `Enter`, `Tab`, `Escape`, `Space`, `Backspace` and `C-` plus a letter. Anything else, such as `Up`, is typed as text.
- If input is refused, a program is running: read the terminal and, if you still need a prompt, use another idle one or ask. Use `--force` only to answer that program, and `C-c` only on something you started or were asked to stop.
- If no session is running, ask the user to run `hitch` in their terminal. Do not start one yourself.
