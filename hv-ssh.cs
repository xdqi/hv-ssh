// OpenSSH ProxyCommand for Hyper-V. Builds with the .NET Framework C# 5 compiler.
using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

sealed class HvEndpoint : EndPoint
{
    readonly Guid vm;
    readonly Guid service;

    HvEndpoint(Guid vm, ushort port)
    {
        this.vm = vm;
        // Linux maps a VSOCK port to the first DWORD of this service GUID.
        service = new Guid(port, unchecked((short)0xfacb), 0x11e6,
            0xbd, 0x58, 0x64, 0x00, 0x6a, 0x79, 0x86, 0xd3);
    }

    public static HvEndpoint Parse(string[] args)
    {
        Guid id;
        ushort port;
        if (args.Length != 2)
            throw new ArgumentException("usage: hv-ssh VM-GUID PORT");
        if (!Guid.TryParseExact(args[0], "D", out id) || id == Guid.Empty)
            throw new ArgumentException("invalid VM GUID");
        if (!ushort.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port == 0)
            throw new ArgumentException("invalid SSH port (expected 1-65535)");
        return new HvEndpoint(id, port);
    }

    public override AddressFamily AddressFamily { get { return (AddressFamily)34; } } // AF_HYPERV

    public override SocketAddress Serialize()
    {
        // SOCKADDR_HV: address family, two reserved bytes, VM ID, service ID.
        var address = new SocketAddress(AddressFamily, 36);
        var vmBytes = vm.ToByteArray();
        var serviceBytes = service.ToByteArray();
        for (int i = 0; i < 16; i++)
        {
            address[4 + i] = vmBytes[i];
            address[20 + i] = serviceBytes[i];
        }
        return address;
    }
}

static class Proxy
{
    // WaitAny, unlike Wait, lets GetResult surface the original socket error.
    internal static void WaitFor(Task task, int timeoutMs, string message)
    {
        if (Task.WaitAny(new[] { task }, timeoutMs) < 0)
            throw new TimeoutException(message);
        task.GetAwaiter().GetResult();
    }

    internal static void Relay(Socket socket, Stream input, Stream output, int drainMs)
    {
        using (var stream = new NetworkStream(socket, false))
        {
            var send = Task.Run(() =>
            {
                input.CopyTo(stream);
                socket.Shutdown(SocketShutdown.Send);
            });
            var receive = Task.Run(() => stream.CopyTo(output));

            // A blocked read on OpenSSH's stdin pipe must not outlive the peer.
            if (Task.WaitAny(receive, send) == 0)
                receive.GetAwaiter().GetResult();
            else
            {
                send.GetAwaiter().GetResult();
                WaitFor(receive, drainMs, "peer did not close after stdin EOF");
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int handle);

    static FileStream OpenInput()
    {
        // On Windows OpenSSH pipes, .NET Framework's Console.OpenStandardInput()
        // can stall on the second read, just after the SSH identification line.
        const int StdInputHandle = -10;
        var handle = new SafeFileHandle(GetStdHandle(StdInputHandle), false);
        return new FileStream(handle, FileAccess.Read, 1);
    }

    static int Main(string[] args)
    {
        try
        {
            var endpoint = HvEndpoint.Parse(args);
            const ProtocolType HvProtocolRaw = (ProtocolType)1; // HV_PROTOCOL_RAW
            using (var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, HvProtocolRaw))
            {
                WaitFor(Task.Run(() => socket.Connect(endpoint)), 4000, "connection timed out");
                using (var input = OpenInput())
                    Relay(socket, input, Console.OpenStandardOutput(), 3000);
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("hv-ssh: " + e.Message);
            return 1;
        }
    }
}
