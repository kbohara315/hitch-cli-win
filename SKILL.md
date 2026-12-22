---
name: hitch
description: Read and control the user's own live terminals. Use when the user mentions their terminal or a session like "#1", and before starting a dev server, watcher or other long-running process that may already be running there.
---

# Hitch

Run `hitch context` first. It shows every terminal the user has shared: ID, directory, `idle` or `running`, and recent output. For work the user does not need to see, use your own shell.

| To | Run |
|---|---|
| Run a command in an idle terminal | `hitch send-keys -t ID --wait 60 'npm test' Enter` |
| Start a server | `hitch send-keys -t ID --wait 5 'npm run dev' Enter` |
| Restart a server | `hitch send-keys -t ID --wait 5 C-c 'npm run dev' Enter` |
| Answer the program that is running | `hitch send-keys -t ID --wait 60 --force 'y' Enter` |
| Interrupt the running program | `hitch send-keys -t ID --wait 5 C-c` |
| Read a terminal again | `hitch context ID --tail 100` |
| End the session, only if asked | `hitch kill ID` |

- `--wait` returns as soon as the command finishes, asks a question or runs out of seconds. It prints only the new output, then a `[hitch]` line with the state, so do not read the terminal again. `finished` does not mean it succeeded: check the output.
- If it is still running, read it later with `hitch context ID`. Never resend a command to see its output.
- Single-quote the text so your own shell does not expand it. Options go before the text.
- Keys are `Enter`, `Tab`, `Escape`, `Space`, `Backspace` and `C-` plus a letter. Anything else, such as `Up`, is typed as text.
- If input is refused, a program is running: read the terminal and, if you still need a prompt, use another idle one or ask. Use `--force` only to answer that program, and `C-c` only on something you started or were asked to stop.
- If no session is running, ask the user to run `hitch` in their terminal. Do not start one yourself.
