# Hosting a Free APT Repository on GitHub Pages

This guide turns your GitHub repo into a signed APT repository so any Ubuntu/Debian machine can install and upgrade `xdp-udp-sender` with standard `apt`:

```bash
sudo apt update
sudo apt install xdp-udp-sender
```

The GitHub Actions workflow is already included at `.github/workflows/apt-repo.yml`.

---

## Step 1: Generate a GPG Signing Key (once, in WSL Ubuntu)

APT requires signed repository metadata (`InRelease` / `Release.gpg`). Generate a dedicated signing key in WSL:

```bash
# 1. Generate a 4096-bit RSA key (choose no passphrase or remember the passphrase you set)
gpg --full-generate-key
# Select: (1) RSA and RSA -> 4096 -> 0 (does not expire) -> enter Name & Email

# 2. Find your Key ID
gpg --list-secret-keys --keyid-format=long
# Copy the hex ID after "rsa4096/" (e.g. 1A2B3C4D5E6F7890)

# 3. Export the private key (you'll paste this into a GitHub Secret)
gpg --armor --export-secret-keys YOUR_KEY_ID
```

---

## Step 2: Create a GitHub Repo & Add Secrets

1. Create a new **public** GitHub repository (e.g. `xdp-udp-sender`). *(Free GitHub Pages requires a public repo.)*
2. In your repo on GitHub, go to **Settings → Secrets and variables → Actions → New repository secret**:
   - **`GPG_PRIVATE_KEY`**: Paste the entire output from `gpg --armor --export-secret-keys ...` (including `-----BEGIN PGP PRIVATE KEY BLOCK-----` and `-----END PGP PRIVATE KEY BLOCK-----`).
   - **`GPG_PASSPHRASE`** *(only if you set a passphrase on the key)*: Your GPG passphrase.

---

## Step 3: Enable GitHub Pages (Actions Source)

1. Go to **Settings → Pages**.
2. Under **Build and deployment → Source**, select **GitHub Actions**.

---

## Step 4: Push & Publish Your First Release

From PowerShell inside `C:\Users\fooxi\Desktop\Programming\xdp proj`:

```powershell
git init
git add .
git commit -m "Initial xdp-udp-sender cross-platform release"
git branch -M main
git remote add origin https://github.com/<YOUR_USERNAME>/<YOUR_REPO>.git
git push -u origin main

# Tagging v1.0.0 triggers .github/workflows/apt-repo.yml automatically
git tag v1.0.0
git push origin v1.0.0
```

Wait ~1–2 minutes for the **Actions** tab to finish building `xdp-udp-sender_1.0.0_amd64.deb` and deploying to GitHub Pages (`https://<YOUR_USERNAME>.github.io/<YOUR_REPO>`).

*(You can also trigger builds anytime from **Actions → Build & Publish APT Repository → Run workflow**.)*

---

## Step 5: Install via `apt` on Any Ubuntu/Debian Machine

Replace `<YOUR_USERNAME>` and `<YOUR_REPO>` with yours:

```bash
# 1. Add your APT repo GPG public key
curl -fsSL https://<YOUR_USERNAME>.github.io/<YOUR_REPO>/KEY.gpg \
  | sudo gpg --dearmor -o /usr/share/keyrings/xdp-udp-sender.gpg

# 2. Add the APT source list
echo "deb [arch=amd64 signed-by=/usr/share/keyrings/xdp-udp-sender.gpg] https://<YOUR_USERNAME>.github.io/<YOUR_REPO> stable main" \
  | sudo tee /etc/apt/sources.list.d/xdp-udp-sender.list

# 3. Install via apt!
sudo apt update
sudo apt install -y xdp-udp-sender

# 4. Run from anywhere
sudo xdp-udp-sender --list
sudo xdp-udp-sender --dst-ip 192.168.2.31 --dst-port 55555 --payload-size 1 --threads 4 --queues 4 --per-queue
```

### Upgrading Later
Whenever you push a new tag (e.g. `git tag v1.1.0 && git push origin v1.1.0`), every Linux server simply runs:

```bash
sudo apt update && sudo apt upgrade
```

### Uninstalling
```bash
sudo apt remove xdp-udp-sender
```
