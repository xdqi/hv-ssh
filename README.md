# hv-ssh

SSH from Windows or WSL into a Linux VM on the same Hyper-V host, even if the VM has no IP address. `hv-ssh.exe` connects OpenSSH's stdin and stdout to a **Hyper-V socket** on the VM bus. No port forwarding, TCP listener, background service on Windows, or virtual switch required.

```sshconfig
Host my-vm
    ProxyCommand hv-ssh.exe 00112233-4455-6677-8899-aabbccddeeff %p
```

Replace the example GUID with your VM ID. You still use your own `ssh`, `scp` or `sftp` client, SSH keys and `known_hosts`. The proxy handles only the byte stream.

## Build on Windows

One source file, [hv-ssh.cs](hv-ssh.cs). The .NET Framework C# compiler included with Windows is enough. No SDK, package manager or PowerShell script at connection time. Tested on 64-bit Windows with .NET Framework 4.8, Windows OpenSSH and WSL 2.

From the source directory in PowerShell:

```powershell
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /optimize+ /out:hv-ssh.exe hv-ssh.cs
if ($LASTEXITCODE) { throw 'Build failed' }
(Get-VM -Name 'my-vm').Id
```

`Get-VM` needs the Hyper-V PowerShell module and permission to query the VM. It is only used to look up the ID. Use a trusted directory on your `PATH` for the executable. For WSL, keep the `.exe` on the Windows drive and check that `command -v hv-ssh.exe` finds it and Windows interop is enabled. Use the Windows VM ID, **not** a Linux VSOCK CID.

## Prepare the Linux guest

You need OpenSSH server with host keys, an authorized public key for your user, and kernel support for Hyper-V sockets (`hv_sock`, built in or loaded). Keep a console or an existing SSH session available while setting this up.

Check `ss --vsock -ln` first. If sshd already listens on VSOCK port 22, skip the example units. If something else owns the port, resolve that conflict before continuing. TCP port 22 is independent and can stay enabled.

On a systemd guest with `/usr/sbin/sshd`, copy the two [guest](guest/) files to the guest, review them, and run from the directory containing those files:

```sh
sudo sshd -t
sudo install -m 0644 sshd-vsock.socket sshd-vsock@.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now sshd-vsock.socket
ss --vsock -ln
```

The socket starts a separate `sshd -i` for each connection. The example requires public-key authentication and disables password and keyboard-interactive authentication for this listener. Check the rest of your sshd policy: IP-based filters and host firewalls are not a substitute for authentication on VSOCK. No changes to `ssh.service` are required. If you use `systemd-ssh-generator`, check its generated listeners as well; do not disable the generator blindly.

## Connect

In the SSH config used by your client, replace the GUID and user below. If you already trust this guest under another name, set `HostKeyAlias` to that **verified** name. Otherwise, verify the host key fingerprint against the VM console on first use, for example with `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` in the guest.

```sshconfig
Host my-vm
    User alice
    Port 22
    ProxyCommand hv-ssh.exe 00112233-4455-6677-8899-aabbccddeeff %p
    # HostKeyAlias existing-guest-name
```

```sh
ssh my-vm hostname
ssh my-vm 'ss --vsock -n'
```

The command takes a nonzero VM GUID and a decimal port (1–65535). `%p` expands to the SSH port, which must match the guest's VSOCK listener. Connection attempts time out after four seconds. On stdin EOF the proxy shuts down only the send direction and allows three seconds for the final reply. A remote EOF ends the proxy even if stdin is still open. Diagnostics go to stderr.

There is no automatic fallback to TCP. To use an existing TCP server explicitly, run `ssh -o ProxyCommand=none -o HostName=<guest-IP> my-vm` with the actual IP. To retire the example listener, run `sudo systemctl disable --now sshd-vsock.socket` inside the guest, then remove only the units you installed and run `sudo systemctl daemon-reload`.

## Test

In PowerShell, run the offline tests from the source directory. They use only loopback sockets, not Hyper-V or a running VM.

```powershell
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /warnaserror /main:Tests /out:tests.exe hv-ssh.cs tests.cs
if ($LASTEXITCODE) { throw 'Test build failed' }
.\tests.exe
if ($LASTEXITCODE) { throw 'Tests failed' }
```

For an optional end-to-end test, run this with Python 3 on each client after configuring `my-vm` and verifying the host key. It checks all byte values and the remote exit status. Run it on Windows as well as WSL: their OpenSSH clients use different pipes.

```python
import subprocess

data = bytes(range(256)) * 4096
result = subprocess.run(
    ["ssh", "-T", "-o", "BatchMode=yes", "-o", "ControlPath=none",
     "my-vm", "cat; exit 37"],
    input=data, stdout=subprocess.PIPE, timeout=15,
)
if result.returncode != 37 or result.stdout != data:
    raise SystemExit("SSH round trip failed")
print("1 MiB round trip passed")
```
