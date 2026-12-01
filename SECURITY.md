# Security policy

## Reporting a vulnerability

Please report privately, not in a public issue. Use GitHub's private vulnerability reporting: the **Security** tab of
[gr-ant/Topwater](https://github.com/gr-ant/Topwater) > **Report a vulnerability**. Include the package and version, the
commands or code that trigger it, and what you expected to be stopped. A `.topwater` recording that reproduces it helps
most (see [snapshots and recordings](docs/snapshots-and-recordings.md)).

You will get an answer within a few days. Fixes ship in the next preview; a report is made public after the fix is out,
and you are credited if you want to be.

## What is in scope

Topwater runs commands an agent chooses, so the shell has to hold against hostile input:

- **Sandbox escapes**: anything that lets the shell's `bash` tool, a loaded file, a recording or a snapshot reach the
  host's files, processes, network or container engine without the host application opting in.
- **Limit bypasses**: output, time, memory, depth, file-size or call limits that a command, a file or a recording can
  exceed, and denial of service through input that is small but costs a lot.
- **Policy bypasses**: web access, mounts or connectors reaching an address, path or credential their policy forbids.

Not in scope: behaviour a host application switched on on purpose (a mount, a connector, a real network policy), and
differences from real bash that do not weaken one of the above (open those as ordinary bugs).

## Supported versions

Only the latest preview release of the packages is supported. The Python and TypeScript ports are frozen: they get
security fixes, not features.
