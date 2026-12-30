# Bluetooth Audio Toggle + OpenFlow microphone fix

A Windows 11 utility for switching paired Ray-Ban Meta glasses or AirPods Pro between a PC and another device, with a companion microphone fix for OpenFlow dictation.

- Win+F2 toggles Ray-Ban; Win+F3 toggles AirPods.
- The tray and overlay show confirmed Windows connection/release status (not the actual connection state of the iPhone).
- OpenFlow's Left Ctrl + Left Win dictation uses a healthy headset when available, with a bounded alternate capture route and built-in microphone fallback.
- AirPods shared WASAPI capture uses silent matching output to maintain the hands-free audio link. Only one input path contributes audio. Idle standby discards input and expires.

## Build and run the switcher

Use Windows PowerShell on Windows 11 with .NET Framework 4.x installed:
```powershell
.\build.ps1
.\build\RayBanToggle.exe inspect
.\build\RayBanHotkey.exe
```
Pair your headsets in Windows first. The defaults match endpoint name substrings "RB Meta" and "AirPods Pro". To use a more specific name, set the environment variables RAYBAN_AUDIO_MATCH and AIRPODS_AUDIO_MATCH before launching the listener. The code rejects ambiguous device containers. Avoid running two listeners or assigning the hotkeys to another app. Use the tray Exit command to stop the listener. The CLI accepts `status`, `connect`, `disconnect`, or `toggle` followed by `rayban` or `airpods`. No pairing reset or driver changes are required.

## Apply the OpenFlow fix

This is a companion source patch, not a full OpenFlow distribution. Install [OpenFlow](https://github.com/OnlyTerp/OpenFlow) separately. Use only a compatible OpenFlow 0.2.0 installation with the Python dictation client. Inspect the upstream version before replacing its client.

1. Close only the OpenFlow dictation client when idle. Keep the existing local server and settings.
2. Back up its existing `openflow/dictate.py`.
3. Copy `openflow-patch/dictate.py` over that file. Restart the client using your existing OpenFlow launcher. If it fails, restore the backup and restart the client again.
4. Hold Left Ctrl + Left Win in a blank editor and dictate a harmless phrase. Verify the headset is the actual input and the text appears. Repeat with a cold start, warm start, headset reconnect, and built-in fallback.

For offline mocked tests use the installed Python 3.11 environment with OpenFlow's existing dependencies (including sounddevice and pywin32):
```powershell
cd openflow-patch
python -B -m unittest discover -p "test*.py"
```

The installed prototype was tested on a Windows Surface with AirPods Pro: six attended AirPods takes used the headset, had approximately 99.5–100.3% frame coverage and five matched the test phrase. Cold and reconnect first-signal times were about 0.9 seconds. The user subsequently confirmed it worked. The Ray-Ban path and mid-take fallback have mock coverage; other PCs and hardware combinations require independent checks. Avoid claiming perfect recognition. This published switcher has generic configurable endpoint names; it has not been re-tested on physical hardware.

## Privacy and licensing

The repository includes source only, synthetic tests and documentation, not personal logs, endpoint IDs, recordings, transcripts, settings, credentials, executables or proprietary Wispr code. The OpenFlow client retains the upstream MIT license in openflow-patch/LICENSE. Use the upstream/OpenFlow provider terms for transcription. The microphone patch does not add a provider or send audio anywhere other than the existing loopback endpoint. Product names identify compatible hardware; this is independent and not endorsed by the manufacturers.
