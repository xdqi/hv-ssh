# SSH into a Hyper-V Linux VM without an IP address

Windows already has the proxy you need: **`hvc.exe nc`**. Use it as an OpenSSH `ProxyCommand` from Windows or WSL 2. No custom binary, TCP port forwarding, or virtual switch is required.

```sshconfig
Host my-vm
    User alice
    ProxyCommand hvc.exe nc -t vsock 00112233-4455-6677-8899-aabbccddeeff %p
```

Replace the example GUID and username. If the guest already serves SSH on VSOCK port 22, that is the entire client setup. Otherwise, the two [systemd units](guest/) in this repository let you use the guest's existing OpenSSH server.

## 1. Find the VM ID on Windows

Run in PowerShell on the Hyper-V host, using the name shown in Hyper-V Manager:

```powershell
Get-Command hvc.exe
(Get-VM -Name 'my-vm').Id
```

Use the Windows VM **GUID**, not a Linux VSOCK CID. `Get-VM` requires the Hyper-V PowerShell module and permission to query the VM. It is only needed for the lookup.

`hvc.exe nc` copies bytes between the client's standard streams and the guest over VMBus. `-t vsock` selects only this transport, with no fallback to IP. OpenSSH still handles authentication, host keys and encryption.

## 2. Enable SSH over VSOCK in the Linux guest

Keep a VM console or an existing SSH session open during setup. You need a kernel with `hv_sock` support, systemd, `/usr/sbin/sshd` with host keys, and a public key authorized for the guest account.

```sh
ss --vsock -ln
```

If SSH already listens on VSOCK port 22, skip to step 3. If another service owns that port, resolve the conflict first. TCP port 22 is separate and can stay enabled.

Copy [sshd-vsock.socket](guest/sshd-vsock.socket) and [sshd-vsock@.service](guest/sshd-vsock@.service) to the guest. Review them, then run the following from the directory containing both files:

```sh
sudo /usr/sbin/sshd -t
sudo install -m 0644 sshd-vsock.socket sshd-vsock@.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now sshd-vsock.socket
ss --vsock -ln
```

The socket listens on `vsock::22`. Each connection starts `sshd -i` with public-key authentication required and password and keyboard-interactive authentication disabled. The units do not change the TCP SSH service. VSOCK does not pass through IP firewall rules, so review the guest's SSH access policy.

## 3. Configure and test the client

Add the `Host` block at the top of this guide to the config used by your SSH client:

- **Windows OpenSSH:** `%USERPROFILE%\.ssh\config`
- **WSL:** `~/.ssh/config`. Check that `command -v hvc.exe` finds the Windows executable and that Windows interop is enabled.

`my-vm` is a local SSH alias. It does not need to resolve in DNS. `%p` expands to the SSH port (22 by default); if you change it, match the guest's VSOCK listener.

```sh
ssh my-vm hostname
ssh my-vm 'ss --vsock -n'
```

On first use, verify the host key fingerprint against the VM console, for example with `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` in the guest. If you already trust this guest under another name, you can set `HostKeyAlias` to that verified name in the `Host` block.

The same alias works with `scp` and `sftp`. This setup was tested with both Windows OpenSSH and the Linux OpenSSH client in WSL 2.

## Troubleshooting and rollback

- **Wrong proxy:** `ssh -G my-vm` shows the effective `proxycommand`. Check for earlier matching `Host` blocks and make sure you edited the right client's config.
- **No connection:** Check the VM ID, host permissions, and `systemctl status sshd-vsock.socket` inside the guest. Some distributions use `systemd-ssh-generator`; inspect its generated listeners before changing anything.
- **Use TCP for one command:** If the guest also runs a TCP SSH server, use `ssh -o ProxyCommand=none -o HostName=guest.example.org my-vm`, replacing the example hostname with the guest's address.
- **Remove the example listener:** Run `sudo systemctl disable --now sshd-vsock.socket`, remove only the two unit files you installed, and run `sudo systemctl daemon-reload`. Remove the client block if you no longer need it.
