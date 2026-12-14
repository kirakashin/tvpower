# tvpower

Turns an Android TV / Google TV on and off together with the Windows display layout. Switch to a layout that
includes the TV and the TV wakes up; switch back to your desk monitors and it goes to sleep. Whatever changes the
layout (Win+P, Display settings, a layout switcher with hotkeys) needs no changes and does not know about tvpower.

[Русская версия](README.ru.md)

- **`tvwatch.exe`** runs in the background with no window. It waits for Windows' display-change event (no polling),
  rereads the layout, and when the TV's monitor (matched by its EDID) joins the active layout it switches the TV
  on; when it leaves, it switches the TV off, but only while an HDMI input is in front, so a TV someone is
  watching an app on stays on. Starting it does nothing to the TV: only changes act.
- **`tvpower.exe`** is the one-shot command line tool `tvwatch` runs for a couple of seconds per switch. It speaks
  the Android TV Remote protocol v2, the one the Google TV phone app uses: TLS with a paired client certificate,
  port 6466; pairing on port 6467. Nothing stays connected to the TV between switches.

No dependencies: .NET Framework 4.8, which Windows 10 and 11 already have. The protocol was ported from the Python
library [androidtvremote2](https://github.com/tronikos/androidtvremote2).

## Will it work for me?

- **TV:** Android TV or Google TV with the remote service the Google TV app uses (Sony, Philips, TCL, Hisense,
  Xiaomi, Haier and others). Not Samsung (Tizen), LG (webOS) or Fire TV.
- **PC:** Windows 10 or 11, connected to the TV by HDMI and on the same network as the TV.
- **Tested on one TV only:** Haier S4 (Android TV 14, MediaTek). The protocol is the same everywhere, but timings,
  standby behaviour and the name of the HDMI input app may differ; see [What may differ](#what-may-differ).

## Setup

1. Build (see [Building](#building)) and copy `tvpower.exe`, `tvwatch.exe` and their `.exe.config` files into a
   folder that stays, e.g. `%LOCALAPPDATA%\tvpower`. Everything tvpower keeps lives in that folder.
2. Give the TV a fixed IP address (a DHCP reservation in the router).
3. Put the TV in the Windows layout and find its monitor:
   ```
   > tvpower monitors
   Displays in the active Windows layout (the TV must be in it):
     HAIER TV                 HDMI         tv_edid=17698/48  (HRE)
     DELL U2720Q              DisplayPort  tv_edid=44048/16612  (DEL)
   ```
4. Create `tvpower.conf` in the same folder:
   ```
   host=192.168.1.50          # the TV's IP address
   tv_edid=17698/48           # from 'tvpower monitors'
   ```
5. Pair: run `tvpower pair` and type the code the TV shows.
6. Check the HDMI input app: with the PC on screen run `tvpower status`. If `current_app` is not
   `com.mediatek.wwtv.tvcenter`, add `pc_app=<that value>` to `tvpower.conf`. Without the right value the TV is
   never switched off (it looks like an app is in front). If it is `com.google.android.tv.remote.service`, leave
   `pc_app` alone: see [What may differ](#what-may-differ).
7. Put a shortcut to `tvwatch.exe` into the Startup folder (`Win+R`, `shell:startup`) and start it once by hand.
   `tvwatch.log` in the folder should say `started (C#, event-driven)`.

To uninstall: delete the shortcut, end `tvwatch.exe` in Task Manager, delete the folder. The TV keeps the pairing
until you remove it in its remote control settings.

## Commands

```
tvpower monitors               the displays in the Windows layout and their tv_edid values
tvpower status                 power state and the app in front
tvpower on | off               press POWER, only if the TV is not already in that state
tvpower off-pc                 switch off only while an HDMI input (pc_app) is in front
tvpower key <name|number>      one key: POWER, HOME, BACK, TV_INPUT_HDMI_2, VOLUME_UP, 26, ...
tvpower pair [--code-file F]   pair with the TV: type the code it shows (or write it into file F)
```

Key names: `POWER`, `HOME`, `BACK`, `MENU`, `SETTINGS`, `DPAD_UP`, `DPAD_DOWN`, `DPAD_LEFT`, `DPAD_RIGHT`,
`DPAD_CENTER`, `VOLUME_UP`, `VOLUME_DOWN`, `VOLUME_MUTE`, `TV_INPUT`, `TV_INPUT_HDMI_1` … `TV_INPUT_HDMI_4`; any
other Android key code as a number.

Exit codes: 0 done, 1 failed (worth retrying), 2 bad arguments or `tvpower.conf`, 3 pairing needed (the TV does
not know this client, or presents a different certificate).
`set TVPOWER_TRACE=1` prints every message from the TV with a timestamp; `=2` also its contents.

## tvpower.conf

| Key | Default | |
|---|---|---|
| `host` | required | the TV's IP address or host name |
| `tv_edid` | required by `tvwatch` | the TV's monitor as `manufacturer/product`, from `tvpower monitors` |
| `pc_app` | `com.mediatek.wwtv.tvcenter` | the app the TV reports while an HDMI input is in front |
| `client_name` | `tvpower` | the name the TV shows for this remote when pairing; Latin letters, digits, `-` |
| `tv_mac` | learned | the TV's MAC for Wake-on-LAN, e.g. `aa:bb:cc:dd:ee:ff`; normally learned automatically |

`#` starts a comment, also after a value.

## Files beside the exes

- `client.pfx`: the pairing key (RSA-2048, self-signed). Whoever has it can control the TV; do not share it.
- `tv-server.cer`: the TV's certificate, saved by pairing. tvpower refuses to talk to a TV that presents a
  different one. The pairing code proves the certificate is the TV's, because the code is derived from its key.
  If the file is missing, the next connection saves whatever certificate it is shown (trust on first use), so
  after deleting it, pair again rather than just connecting.
- `tv-mac.txt`: the TV's MAC address, taken from the ARP table after each successful connection (any command that
  reaches the TV, `status` included, may update it).
- `tvwatch.log`: the log, up to 200 KB plus one older `.1` copy.

## How the TV is switched

- POWER is the only power key that works reliably over this protocol (some TVs ignore WAKEUP and SLEEP), and it
  toggles, so tvpower reads the power state the TV reports first and presses POWER only when it differs.
- Right after switching off, the TV is in light standby and the protocol works. After some hours it may go into
  deep standby, where only its network chip answers ARP. `tvpower on` therefore always sends a Wake-on-LAN packet
  first (ignored in light standby) and waits up to 20 s for the TV to answer. `off` treats a TV that does not
  answer at all as already off.
- Windows keeps a sleeping TV in the layout, so layouts with the TV still apply while it is off.

## What may differ

Measured on the Haier only:

- The TV creates its virtual remote 35–46 ms after tvpower answers its first message (`remote_configure`); keys
  sent earlier are lost, so tvpower waits 300 ms from that answer.
  A TV that needs longer would drop the key press, and `tvwatch` would log a switch that did not happen.
- Deep standby and Wake-on-LAN: some TVs never go into deep standby, some do not wake from Wake-on-LAN over Wi-Fi.
  If `on` fails after a long standby, check whether the TV has a "wake on network" or "networked standby" setting.
- The HDMI input app (`pc_app`): MediaTek TVs report `com.mediatek.wwtv.tvcenter`; others will differ.
- Android TV Remote Service 7.1 (it updates itself from Google Play) reports itself,
  `com.google.android.tv.remote.service`, instead of the app in front. tvpower then cannot tell whether an HDMI
  input is on screen and switches the TV off anyway when it leaves the layout; the log says
  `app in front unknown`.
- Timing on the Haier: Windows needs ~4 s to set a layout that adds the sleeping TV, tvpower ~0.4 s to press
  POWER, and the TV 6–9 s to wake and pick up the HDMI signal.

Reports from other TVs are welcome.

## Building

```
dotnet build src/Watch -c Release      # builds both exes into bin/Release
```

Any .NET SDK from version 5 on Windows; the .NET Framework 4.8 developer pack is not needed
(`Microsoft.NETFramework.ReferenceAssemblies`).

## Security notes

- `client.pfx` has no password and is protected only by the folder's file permissions.
- If `tvpower.exe` is killed mid-run (tvwatch does that after 60 s), Windows may leave the key's container in
  `%APPDATA%\Microsoft\Crypto`.

## License

[MIT](LICENSE). Not affiliated with Google; Android TV and Google TV are trademarks of Google LLC.

Development notes in Russian (latency measurements, ideas, past review): [docs/notes.ru.md](docs/notes.ru.md).
