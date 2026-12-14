# SyncClipboard Device Bridge (Windows)

A lightweight, headless Windows companion bridge for self-hosted [SyncClipboard](https://github.com/Jeric-X/SyncClipboard) servers that adds **device-targeted file transfers**, a **Per-Monitor V2 HiDPI device picker**, and a **DualMode IPv4/IPv6 HTTP device registry** â€” with zero external NuGet dependencies (compiles directly with .NET Framework `csc.exe`).

## Key Features

- **Headless Clipboard Sync**: Monitors Windows clipboard changes via `AddClipboardFormatListener` (`WM_CLIPBOARDUPDATE`) and syncs text, PNG images, and files with SHA-256 deduplication and loop suppression.
- **Device-Targeted File Transfers (`--send <path>`)**: Launches a crisp, dark-themed Per-Monitor V2 HiDPI device picker so you can send a file from Windows Explorer right-click menu to a specific registered phone, tablet, or PC using `__TO__<DeviceName>__<Filename>` routing.
- **Built-in DualMode Device Registry (`port 5034`)**: Lightweight `TcpListener.Create(port)` HTTP JSON service (`GET`/`POST`) supporting both IPv4 and IPv6/Tailscale clients so mobile devices automatically register and rename themselves.
- **Streaming Large-File Uploads**: Unbuffered `64 KB` streaming `PUT` uploads with real-time MB and percentage progress bar.

## Quick Start

1. Copy `config.example.json` to `config.json` and fill in your local SyncClipboard server URL and credentials:
   ```json
   {
     "serverUrl": "http://127.0.0.1:5033",
     "registryPort": 5034,
     "username": "YOUR_USERNAME",
     "password": "YOUR_PASSWORD"
   }
   ```
   *(Credentials can also be supplied via `SYNCCLIPBOARD_USER` and `SYNCCLIPBOARD_PASS` environment variables.)*
2. Build with PowerShell:
   ```powershell
   .\build.ps1
   ```
3. Run `ClipBridge.exe` in the same directory as `SyncClipboard.Server.dll` (and `config.json`).
4. Send a file to a specific device from the command line or a Windows context menu entry:
   ```powershell
   ClipBridge.exe --send "C:\path\to\file.pdf"
   ```

## Security Notes

- Never commit `config.json`, `devices.json`, or personal credentials.
- Intended for trusted LAN or encrypted mesh VPN (e.g., Tailscale) environments.