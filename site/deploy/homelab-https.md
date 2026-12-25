# Homelab, LAN & Tailscale HTTPS

Meshstead works out of the box on `http://localhost:8080`, including passkeys, voice input, clipboard copy, and automatic live workspace previews on `http://*.preview.localhost:8080`. Once you open Meshstead from another device on your LAN over plain HTTP (like `http://10.0.0.11:8780`), browsers treat the page as an insecure context and block WebAuthn passkeys, microphone/voice input, and `navigator.clipboard`.

The fastest fix across laptops, phones, and tablets is **Tailscale HTTPS** (`tailscale serve`).

## Access modes at a glance

| Setup | Passkeys, Voice & Clipboard | Live Workspace Previews | Meshstead Apps (`/apps`) |
| :--- | :--- | :--- | :--- |
| `http://localhost:8080` | Works (browser Secure Context) | Auto-enabled (`*.preview.localhost`) | Works (`srcdoc`) |
| Raw LAN IP (`http://10.0.0.11:8780`) | Blocked by browser on plain HTTP | Off (no separate preview host) | Works (`srcdoc`) |
| Tailscale HTTPS (`https://<machine>.<tailnet>.ts.net`) | Works on desktop and mobile | Optional (needs separate host) | Works (`srcdoc`) |
| Custom domain + Caddy (`deploy/setup.sh --domain`) | Works everywhere | Works (`--preview-domain`) | Works (`srcdoc`) |

## 2-minute Tailscale HTTPS setup

Use `tailscale serve` to get a trusted Let's Encrypt certificate for your Meshstead box without opening router ports or managing DNS records:

1. In your Tailscale admin DNS settings, enable **MagicDNS** and **HTTPS Certificates**.
2. On the machine running Meshstead, expose the Meshstead port over HTTPS on your tailnet (use `8780` for standard `deploy/compose.yaml`, or `8080` for `deploy/compose.quickstart.yaml`):

   ```bash
   tailscale serve --bg 8780
   ```

3. Set `Meshstead__PublicUrl` to your `https://<machine>.<tailnet>.ts.net` URL and add your proxy IP to `Meshstead__Proxy__KnownProxies__0` (`127.0.0.1` for host networking, or the Docker Compose bridge gateway IP when running inside Docker Compose), then restart `core`:

   ```bash
   docker compose --project-directory deploy up -d core
   ```

4. Verify health and open the HTTPS URL from your laptop or phone to register passkeys and use voice:

   ```bash
   curl -s https://<machine>.<tailnet>.ts.net/health   # -> ok
   ```

## Custom domain on LAN or VPS (Caddy / Traefik / Pi-hole)

If you prefer a regular domain name (public or split-horizon DNS via Pi-hole / AdGuard Home / router DNS) and want isolated live workspace previews across devices, use [Hardened Production Deployment](/deploy/hardened) with `deploy/setup.sh --domain <host> --preview-domain <preview-host>`.

## Zero-config Meshstead Apps (`srcdoc` baseline)

Meshstead Apps (`/apps`) run inside a sandboxed `srcdoc` iframe (`connect-src 'none'`) and talk to the host through `window.meshstead.*` (`db`, `files`, `lists`, `storage`). Because they do not depend on per-app subdomains or extra TLS certificates, apps work identically on `localhost`, raw LAN IPs, Tailscale HTTPS, and custom domains.

## Why Meshstead does not edit `/etc/hosts` or Windows `hosts`

Editing `hosts` during installation only affects one computer:

- Phones and tablets on the same Wi-Fi cannot use another machine's `hosts` file.
- Plain HTTP custom names in `hosts` still fail browser Secure Context checks for passkeys and microphone access.
- Modifying system `hosts` files requires admin elevation and routinely triggers endpoint antivirus warnings.

On a single machine, modern browsers already resolve `localhost` and `*.localhost` natively to loopback without touching `hosts`.
