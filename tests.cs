using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

// Build with /main:Tests alongside hv-ssh.cs. No VM or test framework required.
static class Tests
{
    const string Vm = "00112233-4455-6677-8899-aabbccddeeff";

    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    static void Arguments()
    {
        Throws<ArgumentException>(() => HvEndpoint.Parse(new string[0]));
        Throws<ArgumentException>(() => HvEndpoint.Parse(new[] { Vm, "22", "extra" }));
        foreach (var id in new[] { "bad", Guid.Empty.ToString(), "{" + Vm + "}" })
            Throws<ArgumentException>(() => HvEndpoint.Parse(new[] { id, "22" }));
        foreach (var port in new[] { "", "0", "-1", "+22", " 22", "65536", "0x16" })
            Throws<ArgumentException>(() => HvEndpoint.Parse(new[] { Vm, port }));
        HvEndpoint.Parse(new[] { Vm, "1" });
        HvEndpoint.Parse(new[] { Vm, "65535" });
    }

    static void AddressLayout()
    {
        var ep = HvEndpoint.Parse(new[] { Vm, "4660" });
        var a = ep.Serialize();
        var wire = Enumerable.Range(0, a.Size).Select(i => a[i]).ToArray();
        Check((int)ep.AddressFamily == 34 && BitConverter.ToString(wire) ==
            "22-00-00-00-33-22-11-00-55-44-77-66-88-99-AA-BB-CC-DD-EE-FF-" +
            "34-12-00-00-CB-FA-E6-11-BD-58-64-00-6A-79-86-D3", "SOCKADDR_HV layout");
    }

    static void Deadline()
    {
        var pending = new TaskCompletionSource<bool>();
        Throws<TimeoutException>(() => Proxy.WaitFor(pending.Task, 20, "connect"));
        pending.SetException(new IOException());
        Throws<IOException>(() => Proxy.WaitFor(pending.Task, 1000, "connect"));
    }

    static void WithPair(Action<Socket, Socket> test)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using (var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                client.Connect(listener.LocalEndpoint);
                using (var peer = listener.AcceptSocket())
                {
                    peer.ReceiveTimeout = peer.SendTimeout = 5000;
                    test(client, peer);
                }
            }
        }
        finally { listener.Stop(); }
    }

    static void TailAfterEof(Socket client, Socket peer)
    {
        var bytes = Enumerable.Range(0, 262144).Select(i => (byte)i).ToArray();
        var output = new MemoryStream();
        var relay = Task.Run(() => Proxy.Relay(client, new MemoryStream(bytes), output, 3000));
        using (var stream = new NetworkStream(peer))
        {
            var received = new MemoryStream();
            stream.CopyTo(received);
            Check(received.ToArray().SequenceEqual(bytes), "stdin corrupted");
            stream.Write(bytes, 0, bytes.Length);
            peer.Shutdown(SocketShutdown.Send);
        }
        Check(relay.Wait(5000), "relay did not finish");
        Check(output.ToArray().SequenceEqual(bytes), "lost response after stdin EOF");
    }

    sealed class BlockedInput : MemoryStream
    {
        public readonly ManualResetEvent Started = new ManualResetEvent(false);
        public readonly ManualResetEvent Release = new ManualResetEvent(false);
        public override int Read(byte[] buffer, int offset, int count)
        {
            Started.Set();
            Release.WaitOne();
            return 0;
        }
    }

    static void RemoteEof(Socket client, Socket peer)
    {
        var input = new BlockedInput();
        var relay = Task.Run(() => Proxy.Relay(client, input, Stream.Null, 3000));
        try
        {
            Check(input.Started.WaitOne(5000), "stdin read did not start");
            peer.Shutdown(SocketShutdown.Send);
            Check(relay.Wait(2000), "remote EOF waited on stdin");
        }
        finally { input.Release.Set(); }
    }

    static void DrainTimeout(Socket client, Socket peer)
    {
        Throws<TimeoutException>(() => Proxy.Relay(client, Stream.Null, Stream.Null, 100));
    }

    static int Main()
    {
        try
        {
            foreach (Action test in new Action[] { Arguments, AddressLayout, Deadline })
            {
                test();
                Console.WriteLine("PASS " + test.Method.Name);
            }
            foreach (var test in new Action<Socket, Socket>[] { TailAfterEof, RemoteEof, DrainTimeout })
            {
                WithPair(test);
                Console.WriteLine("PASS " + test.Method.Name);
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }
}
