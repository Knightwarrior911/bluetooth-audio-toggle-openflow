# AGENTS.md

## Purpose
Maintain the Windows Bluetooth switcher and the companion OpenFlow microphone patch. This repository is standalone source, not a copy of any user's installation.

## Code map
- switcher/RayBanAudioCore.cs: Core Audio endpoint enumeration, exact container targeting, Bluetooth link connect/release, verification and per-device mutex.
- switcher/RayBanHotkey.cs: Win+F2 and Win+F3, tray state and visible transition overlay; audio COM work on MTA threads.
- switcher/RayBanToggle.cs: command-line entry point.
- openflow-patch/dictate.py: OpenFlow dictation hotkeys, endpoint selection, capture, health checks, silent shared WASAPI output, bounded MME rescue and fallback.
- openflow-patch/test_airpods.py and test_dictate_mic.py: synthetic PCM and mocked audio device regression cases.
- build.ps1: local .NET Framework compilation.

## Critical invariants
- Never disable all Bluetooth, reset pairing, alter drivers, or disconnect unrelated devices. Scope actions to a uniquely matched device container. Abort ambiguous selection.
- Preserve existing shortcuts and OpenFlow's provider settings. Do not change a working live installation without explicit user approval and a rollback copy.
- A successful stream open is not proof of capture. Require nonzero samples and adequate frame coverage before claiming Listening. Preserve already recorded PCM during bounded failover.
- AirPods can open successfully yet deliver no callbacks or lose frames. Shared WASAPI input plus zero-only output on the matching headset sustained capture in attended tests. Alternate MME route must not cause duplicate audio. Release idle standby promptly when needed; don't pre-open hardware on connect.
- Windows release does not prove iPhone connection.
- Never log audio, transcripts, device-specific IDs, usernames or credentials in this public repo. Do not bundle proprietary applications, vendor binaries or live settings.

## Verification
Run build.ps1 and the offline unittest command in README before proposing changes. No tests should record real microphone audio or contact speech services automatically. For hardware verification ask the wearer to speak a harmless phrase in a blank editor; verify actual headset route, first nonzero buffer, frame coverage and paste result. Test cold, warm, disconnect/reconnect, fallback and Ray-Ban separately. Report measured results and untested cases distinctly. Do not use synthetic tests as proof of hardware success.
