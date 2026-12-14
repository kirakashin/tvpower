# tvpower — guide for Claude Code

Windows tool that powers an Android TV on and off when the Windows monitor layout adds or removes it. Read
`README.md` first: setup, commands, config, files, how the TV is switched, what was measured on one TV only.
Measurements, parked ideas and the past review: `docs/notes.ru.md` (Russian). A developer's own installation,
TV and preferences go in `CLAUDE.local.md` (git-ignored), not here.

## Layout

| Path | What |
|---|---|
| `src/Watch/Program.cs` | `tvwatch.exe`, WinExe, no visible window. Hidden top-level window waits for `WM_DISPLAYCHANGE` (no polling), rereads the layout on timers (700/1500/3000/6000 ms, plus up to 3 extra reads), needs two equal reads, then runs `tvpower.exe on` / `off-pc` on a worker thread (3 attempts, 60 s kill: `on` may wait 20 s for Wake-on-LAN before connecting). A failed switch is posted back (`WM_APP+1`) and reverts `state`. Single instance: mutex `Local\tvwatch`. Exits at start without `tv_edid`. |
| `src/Cli/Program.cs` | `tvpower.exe`: `monitors`, `status`, `on`, `off`, `off-pc`, `key`, `pair [--code-file F]`. Exit 0 done, 1 failed (retryable), 2 usage or `tvpower.conf` (`ConfigException`), 3 needs pairing. `monitors` works without (or with a broken) `tvpower.conf`. `off-pc` switches off when the app in front is `pc_app` or unknown (Remote Service 7.1 reports `com.google.android.tv.remote.service`), leaves the TV on for any other app. |
| `src/Core/TvRemote.cs` | Android TV Remote protocol v2 session, port 6466. Reader thread answers `remote_configure` (1), `remote_set_active` (2), pings (8→9); `remote_start` (40) = power state; `remote_ime_key_inject` (20) app_info.app_package = app in front. Keys: field 10. |
| `src/Core/Pairing.cs` | Pairing ("polo"), port 6467; secret = SHA-256(client n, e, server n, e, code[2..6]). |
| `src/Core/Tls.cs` | TLS with `client.pfx`; TV certificate pinned in `tv-server.cer` (written by pairing; TOFU if missing). Handshake/read failures: network → `IOException` (exit 1), TLS refusal or pin mismatch → `NeedPairingException` (exit 3). |
| `src/Core/Wol.cs` | Wake-on-LAN before every `on`; MAC learned via `SendARP` into `tv-mac.txt`. |
| `src/Core/Displays.cs` | `QueryDisplayConfig` + `DisplayConfigGetDeviceInfo`: `Active()` lists the layout's displays (name, EDID ids, connection, PNP vendor); `TvInLayout` matches `tv_edid` and returns null (unknown) on any read failure. |
| `src/Core/Proto.cs`, `Store.cs` | Hand-written protobuf + varint framing; config (`tvpower.conf`, inline `#` comments; `host` and `tv_edid` required), size-capped log. |

The reference the protocol was ported from is the Python library `androidtvremote2` (`remote.py`, `pairing.py`,
`remotemessage.proto`, `polo.proto`); fetch it from PyPI/GitHub if needed.

## Build

```
dotnet build src/Watch -c Release      # both exes into bin/Release; any .NET SDK 5+ targeting net48, no extra packages
```

`tvwatch.exe` compiles `Core/Store.cs` and `Core/Displays.cs` too, so a change there changes both exes. When
deploying, copy both: a rebuild with unchanged sources still changes the exe bytes (MVID, embedded PDB), so
comparing files does not show which one changed.

## Testing

- `tvpower monitors` and `tvpower status` only read (except that any command reaching the TV may rewrite
  `tv-mac.txt`). `key` with a harmless key is mostly harmless. `on`, `off`,
  `off-pc` and `pair` switch a real TV's screen or show a dialog on it: ask before running them against a TV that
  someone is using.
- Running a second `tvwatch.exe` (e.g. from `bin/Release`) with a valid `tvpower.conf` makes it a real watcher
  next to an installed one; it switches the TV on layout changes.
- `set TVPOWER_TRACE=1` prints each message from the TV with a timestamp (stderr); `=2` also its fields.
