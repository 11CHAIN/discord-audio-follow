# Discord Audio Follow

**English** · [繁體中文](README.zh-TW.md)

Makes Discord's audio **output** follow the Windows default playback device, even in the middle of a call. Switch from speakers to headphones the way you always do, and Discord moves with it. No hotkey, no rejoining the channel, no digging through Discord settings each time.

![Illustration: choosing Speakers in Windows moves the Discord call to the speakers](docs/images/demo.gif)

> Unofficial. Not affiliated with or endorsed by Discord Inc.

## What it does

- Listens for Windows default-device changes and re-routes Discord right away. It is event driven; a light check every 3 seconds only detects Discord restarts.
- Uses the same per-app output routing as the Windows volume mixer.
- Checks that Discord's stream really is on the new device before showing green.
- Touches Discord's playback output only: never the microphone, the volume, the Windows default device or other apps.
- Restores Discord's original routing when you exit.
- One small tray program. No administrator rights and no extra runtime (it uses the .NET Framework 4.8 built into Windows).

| Tray icon | Meaning |
|---|---|
| Green | Verified: Discord is playing on the target device |
| Blue | Set, but Discord is silent, so there is nothing to verify yet |
| Orange | Discord is still playing somewhere else, or needs attention |
| Red | The self-check failed; all writes are disabled |

## Requirements

- Windows 11, or Windows build 21390 and later
- Discord's **User Settings > Voice & Video > Output Device** set to **Default**. If you pick a fixed device there, the tool respects it and warns you.

The tray menu and log are in Traditional Chinese for now.

## Install

1. Download `DiscordAudioFollow-v1.1.zip` from [Releases](../../releases) and extract it.
2. Open PowerShell in the extracted folder and run:

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1 -Start
```

The program is installed to `%LOCALAPPDATA%\Programs\DiscordAudioFollow`. To start it with Windows, right-click the tray icon and tick 「開機時自動啟動」 (Start with Windows).

## Build from source

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
powershell -ExecutionPolicy Bypass -File install.ps1 -Start
```

The build uses the C# compiler included with Windows; no SDK is needed.

## Uninstall

Choose 「結束」 (Exit) from the tray menu so routing is restored, then run:

```powershell
powershell -ExecutionPolicy Bypass -File uninstall.ps1
```

Add `-DeleteLogs` to remove the logs too.

## Limitations

- It relies on `IAudioPolicyConfigFactory`, an **undocumented** Windows interface that an update may change. The program tests it on itself at startup and disables all writes if anything looks wrong.
- If it is force-closed, or Discord is not running when it exits, Discord stays on the last device. The original routing is restored on the next run, or you can press Reset in the Windows volume mixer.
- Changing only the Windows *default communications device* does not move Discord.
- Start with Windows has not been tested across a real reboot yet. If it does not start, open it from the Start menu.
- The executable is not code-signed, so Windows may show a warning.

## Tests

```powershell
dist\dev\Tests.exe all
```

The integration tests play a -70 dBFS tone through a stand-in program and need two active playback devices whose names contain 「耳機」 (headphones) and 「喇叭」 (speakers), as on a Traditional Chinese Windows. They do not change the Windows default device or Discord.

More detail (in Traditional Chinese): [latency measurements](docs/PERFORMANCE.md), [manual acceptance steps](docs/ACCEPTANCE.md).

## License

[MIT](LICENSE)
