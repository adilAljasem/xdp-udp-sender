# xdp-udp-sender (Cross-Platform AF_XDP in C#)

High-speed UDP packet generator using pure C# (.NET 8) with direct kernel AF_XDP backends:
- **Windows:** Direct NT IOCTLs to Microsoft's **XDP for Windows** (`xdp.sys`, no `xdpapi.dll` needed).
- **Linux:** Direct `libc` **AF_XDP** syscalls (no `libxdp` needed, self-contained single binary with `InvariantGlobalization=true`).

---

## Windows Usage

1. Install Microsoft XDP for Windows (`xdp.sys`) and verify `Get-Service xdp` is `Running`.
2. Build & run from an **Administrator PowerShell**:
   ```powershell
   dotnet build -c Release
   .\bin\Release\net8.0\XdpUdpSender.exe --list
   .\bin\Release\net8.0\XdpUdpSender.exe --dst-ip 192.168.2.45 --dst-port 55555 --payload-size 1 --threads 4 --queues 4 --per-queue
   ```

---

## Linux Usage (`.deb` / `apt`)

### Build `.deb` from Windows (using WSL)
```powershell
.\packaging\build-linux-deb.ps1 -Version 1.0.0
```
This outputs `dist\xdp-udp-sender_1.0.0_amd64.deb`.

### Install locally via `apt` (WSL or any Ubuntu/Debian machine)
```bash
sudo apt install ./dist/xdp-udp-sender_1.0.0_amd64.deb
```

### Run on Linux
```bash
sudo xdp-udp-sender --list
sudo xdp-udp-sender --dst-ip 192.168.2.45 --dst-port 55555 --payload-size 1 --threads 4 --queues 4 --per-queue
```

### Uninstall
```bash
sudo apt remove xdp-udp-sender
```

---

## Free APT Repository on GitHub Pages
See [APT_GITHUB_PAGES_GUIDE.md](APT_GITHUB_PAGES_GUIDE.md) and `.github/workflows/apt-repo.yml` to publish a signed APT repo so any Linux server can install with `sudo apt install xdp-udp-sender`.
