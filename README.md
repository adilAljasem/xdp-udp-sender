# xdp-udp-sender

Cross-platform, high-speed **AF_XDP UDP packet generator** written in C# (.NET 8) using direct kernel AF_XDP interfaces:
- **Linux:** Direct `libc` `AF_XDP` syscalls (standalone binary — no .NET runtime, `libxdp`, or `libicu` required).
- **Windows:** Direct NT IOCTLs to Microsoft **XDP for Windows** (`xdp.sys`, no `xdpapi.dll` required).

---

## Install on Linux (Ubuntu / Debian via `apt`)

```bash
curl -fsSL https://adilAljasem.github.io/xdp-udp-sender/KEY.gpg \
  | sudo gpg --dearmor -o /usr/share/keyrings/xdp-udp-sender.gpg

echo "deb [arch=amd64 signed-by=/usr/share/keyrings/xdp-udp-sender.gpg] https://adilAljasem.github.io/xdp-udp-sender stable main" \
  | sudo tee /etc/apt/sources.list.d/xdp-udp-sender.list

sudo apt update
sudo apt install -y xdp-udp-sender
```

### Upgrade / Uninstall
```bash
sudo apt update && sudo apt upgrade    # upgrade to latest release
sudo apt remove xdp-udp-sender         # uninstall
```

---

## Usage

### List active network adapters
```bash
sudo xdp-udp-sender --list
```

### Send UDP traffic (with live per-queue dashboard)
```bash
sudo xdp-udp-sender \
  --dst-ip 192.168.2.45 \
  --dst-port 55555 \
  --payload-size 1 \
  --threads 4 \
  --queues 4 \
  --per-queue
```

### CLI Options
| Flag | Default | Description |
| :--- | :--- | :--- |
| `--list` | — | List active IPv4 adapters (`IfIndex`, IP, MAC) |
| `--if <IfIndex\|Name>` | auto | Network interface (auto-selected by subnet if omitted) |
| `--dst-ip <ipv4>` | required | Target IPv4 address |
| `--dst-port <port>` | `55555` | Target UDP port |
| `--src-port <port>` | `12345` | Base source UDP port (increments per thread) |
| `--dst-mac <mac>` | auto | Target MAC (auto-resolved via ARP, or default gateway MAC if off-subnet) |
| `--payload-size <bytes>` | `1` | UDP payload size (`1..1472`) |
| `--count <n>` | `0` | Total packets to send (`0` = infinite until `Ctrl+C`) |
| `--threads <n>` | `1` | Parallel AF_XDP TX threads/sockets (`1..64`) |
| `--queues <n>` | `1` | Number of NIC queues to spread threads across |
| `--queue <id>` | `0` | Starting NIC TX queue ID |
| `--ring-size <n>` | `4096` | Ring descriptor size (power of 2: `128..65536`) |
| `--batch <n>` | `512` | TX descriptors per batch |
| `--mode <auto\|native\|generic>` | `auto` | AF_XDP bind mode (`native` = zero-copy, `generic` = copy mode) |
| `--per-queue` | off | Show live per-queue table (Mpps, Wire Mbps, In-Flight, Pokes/s) |
| `--no-pad` | off | Send raw 43-byte frame instead of 60-byte Ethernet minimum |

---

## Windows Usage

1. Install **Microsoft XDP for Windows** (`xdp.sys` v1.4.0) from an **Administrator PowerShell**:
   ```powershell
   mkdir C:\xdp-runtime -Force | Out-Null
   Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/microsoft.xdp-for-windows.runtime.x64/1.4.0/microsoft.xdp-for-windows.runtime.x64.1.4.0.nupkg" -OutFile C:\xdp-runtime\xdp.zip
   Expand-Archive C:\xdp-runtime\xdp.zip -DestinationPath C:\xdp-runtime -Force
   $setup = (Get-ChildItem C:\xdp-runtime -Recurse -Filter xdp-setup.ps1 | Select-Object -First 1).FullName
   & $setup -Install xdp
   Get-Service xdp
   ```
2. Run from an **Administrator PowerShell**:
   ```powershell
   .\bin\Release\net8.0\XdpUdpSender.exe --list
   .\bin\Release\net8.0\XdpUdpSender.exe --dst-ip 192.168.2.45 --dst-port 55555 --payload-size 1 --threads 4 --queues 4 --per-queue
   ```

---

## Building from Source

Requires **.NET 8 SDK**.

### Build for Windows
```powershell
dotnet build -c Release
```

### Build standalone Linux binary (`linux-x64`)
```bash
dotnet publish XdpUdpSender.csproj \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:DebugType=None \
  -o ./publish/linux-x64
```

### Build `.deb` package locally
- **On Windows (via WSL):**
  ```powershell
  .\packaging\build-linux-deb.ps1 -Version 1.0.0
  ```
- **On Linux:**
  ```bash
  chmod +x packaging/build-deb.sh
  ./packaging/build-deb.sh 1.0.0 ./publish/linux-x64/XdpUdpSender ./dist
  sudo apt install ./dist/xdp-udp-sender_1.0.0_amd64.deb
  ```

### Publish a new APT release (GitHub Pages)
Push a new version tag to trigger `.github/workflows/apt-repo.yml` automatically:
```bash
git tag v1.1.0
git push origin v1.1.0
```
For initial APT repository & GPG setup instructions, see [APT_GITHUB_PAGES_GUIDE.md](APT_GITHUB_PAGES_GUIDE.md).
