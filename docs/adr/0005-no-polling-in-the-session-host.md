# Do not poll in the session host

The session host computes session activity (idle or running a foreground process) on demand, when a command asks, and otherwise blocks on its terminal and control channel. An idle Unix host therefore wakes no timers and uses no CPU, which matters because one host stays resident per shared session and the priority is small memory and low overhead.

The one exception is Windows, where the console size is polled because the host has no resize signal there comparable to `SIGWINCH`. That timer only compares the console size and should be replaced if a wait-able notification is found.
