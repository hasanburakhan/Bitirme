using System;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace VrCommand.Vehicle
{
    public interface IMavTransport : IDisposable
    {
        string Description { get; }
        bool IsOpen { get; }
        string LastError { get; }
        event Action<byte[], int> Received;
        void Start();
        void Send(byte[] data);
    }

    public static class MavTransportFactory
    {
        public static IMavTransport Create(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) throw new ArgumentException("Bağlantı adresi boş");
            string a = address.Trim();
            int c1 = a.IndexOf(':');
            if (c1 < 0) throw new ArgumentException("Adres 'tür:host:port' biçiminde olmalı: " + address);
            string kind = a.Substring(0, c1).ToLowerInvariant();
            string rest = a.Substring(c1 + 1);
            int c2 = rest.LastIndexOf(':');
            if (c2 < 0 || !int.TryParse(rest.Substring(c2 + 1), out int port))
                throw new ArgumentException("Port okunamadı: " + address);
            string host = rest.Substring(0, c2);
            switch (kind)
            {
                case "tcp": return new TcpClientTransport(host, port);
                case "udp":
                case "udpin": return new UdpTransport(host, port, listen: true);
                case "udpout": return new UdpTransport(host, port, listen: false);
                case "serial":
                case "com": return new SerialTransport(host, port);
                default: throw new ArgumentException("Bilinmeyen bağlantı türü '" + kind + "' (tcp, udp, udpin, udpout, serial)");
            }
        }

        internal static IPAddress Resolve(string host)
        {
            if (string.IsNullOrEmpty(host) || host == "0.0.0.0") return IPAddress.Any;
            if (IPAddress.TryParse(host, out var ip)) return ip;
            foreach (var a in Dns.GetHostAddresses(host))
                if (a.AddressFamily == AddressFamily.InterNetwork) return a;
            throw new ArgumentException("Adres çözülemedi: " + host);
        }
    }

    public class UdpTransport : IMavTransport
    {
        readonly string host; readonly int port; readonly bool listen;
        UdpClient udp;
        IPEndPoint remote;
        Thread thread;
        volatile bool running;
        public event Action<byte[], int> Received;
        public string Description => (listen ? "UDP dinle " : "UDP gönder ") + host + ":" + port;
        public bool IsOpen => udp != null;
        public string LastError { get; private set; }

        public UdpTransport(string host, int port, bool listen) { this.host = host; this.port = port; this.listen = listen; }

        public void Start()
        {
            if (listen)
            {
                udp = new UdpClient(new IPEndPoint(MavTransportFactory.Resolve(host), port));
            }
            else
            {
                udp = new UdpClient(0);
                remote = new IPEndPoint(MavTransportFactory.Resolve(host), port);
            }
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "MAVLink UDP" };
            thread.Start();
        }

        void Loop()
        {
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (running)
            {
                try
                {
                    byte[] d = udp.Receive(ref any);
                    if (listen) remote = new IPEndPoint(any.Address, any.Port);
                    Received?.Invoke(d, d.Length);
                }
                catch (SocketException e)
                {
                    if (!running) return;
                    if (e.SocketErrorCode != SocketError.ConnectionReset) { LastError = e.Message; Thread.Sleep(200); }
                }
                catch (ObjectDisposedException) { return; }
            }
        }

        public void Send(byte[] data)
        {
            var r = remote;
            if (udp == null || r == null) return;
            try { udp.Send(data, data.Length, r); }
            catch (Exception e) { LastError = e.Message; }
        }

        public void Dispose()
        {
            running = false;
            try { udp?.Close(); } catch { }
            udp = null;
        }
    }

    public class TcpClientTransport : IMavTransport
    {
        readonly string host; readonly int port;
        TcpClient client;
        NetworkStream stream;
        Thread thread;
        volatile bool running;
        readonly object sendLock = new object();
        public event Action<byte[], int> Received;
        public string Description => "TCP " + host + ":" + port;
        public bool IsOpen => stream != null;
        public string LastError { get; private set; }
        public int ReconnectDelayMs = 2000;

        public TcpClientTransport(string host, int port) { this.host = host; this.port = port; }

        public void Start()
        {
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "MAVLink TCP" };
            thread.Start();
        }

        void Loop()
        {
            var buf = new byte[4096];
            while (running)
            {
                try
                {
                    var c = new TcpClient { NoDelay = true };
                    c.Connect(MavTransportFactory.Resolve(host), port);
                    client = c;
                    stream = c.GetStream();
                    LastError = null;
                    while (running)
                    {
                        int n = stream.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        Received?.Invoke(buf, n);
                    }
                }
                catch (Exception e) { if (running) LastError = e.Message; }
                Close();
                if (running) Thread.Sleep(ReconnectDelayMs);
            }
        }

        void Close()
        {
            lock (sendLock)
            {
                try { stream?.Close(); } catch { }
                try { client?.Close(); } catch { }
                stream = null; client = null;
            }
        }

        public void Send(byte[] data)
        {
            lock (sendLock)
            {
                if (stream == null) return;
                try { stream.Write(data, 0, data.Length); }
                catch (Exception e) { LastError = e.Message; }
            }
        }

        public void Dispose()
        {
            running = false;
            Close();
        }
    }

    public class SerialTransport : IMavTransport
    {
        readonly string portName; readonly int baud;
        IntPtr handle = INVALID;
        Thread thread;
        volatile bool running;
        readonly object sendLock = new object();
        public event Action<byte[], int> Received;
        public string Description => "Seri " + portName + " @" + baud;
        public bool IsOpen => handle != INVALID;
        public string LastError { get; private set; }
        public int ReconnectDelayMs = 2000;

        public SerialTransport(string portName, int baud)
        {
            if (string.IsNullOrWhiteSpace(portName)) throw new ArgumentException("Seri port adı boş (ör. serial:COM4:115200)");
            this.portName = portName.Trim().ToUpperInvariant(); this.baud = baud;
        }

        public void Start()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                throw new PlatformNotSupportedException("SerialTransport yalnız Windows'ta çalışır");
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "MAVLink seri" };
            thread.Start();
        }

        void Loop()
        {
            var buf = new byte[4096];
            while (running)
            {
                try
                {
                    Open();
                    LastError = null;
                    while (running)
                    {
                        if (!ReadFile(handle, buf, (uint)buf.Length, out uint n, IntPtr.Zero))
                            throw new Exception("okuma hatası " + Marshal.GetLastWin32Error());
                        if (n > 0) Received?.Invoke(buf, (int)n);
                    }
                }
                catch (Exception e) { if (running) LastError = e.Message; }
                Close();
                if (running) Thread.Sleep(ReconnectDelayMs);
            }
        }

        void Open()
        {
            var h = CreateFile(@"\\.\" + portName, GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == INVALID)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Exception(portName + " açılamadı: " + (err == 5 ? "başka bir program kullanıyor (Mission Planner/QGC bağlı mı?)"
                    : err == 2 ? "böyle bir port yok" : "hata " + err));
            }
            var dcb = new DCB { DCBlength = (uint)Marshal.SizeOf(typeof(DCB)) };
            if (!GetCommState(h, ref dcb)) { CloseHandle(h); throw new Exception("GetCommState hatası " + Marshal.GetLastWin32Error()); }
            dcb.BaudRate = (uint)baud;
            dcb.Flags = 0x0001 | (1u << 4) | (1u << 12);
            dcb.ByteSize = 8; dcb.Parity = 0; dcb.StopBits = 0;
            if (!SetCommState(h, ref dcb)) { CloseHandle(h); throw new Exception("SetCommState hatası " + Marshal.GetLastWin32Error()); }
            var to = new COMMTIMEOUTS { ReadIntervalTimeout = uint.MaxValue, ReadTotalTimeoutMultiplier = uint.MaxValue,
                                        ReadTotalTimeoutConstant = 20, WriteTotalTimeoutConstant = 500 };
            SetCommTimeouts(h, ref to);
            PurgeComm(h, 0x0008 | 0x0004);
            lock (sendLock) handle = h;
        }

        void Close()
        {
            lock (sendLock)
            {
                if (handle != INVALID) { try { CloseHandle(handle); } catch { } }
                handle = INVALID;
            }
        }

        public void Send(byte[] data)
        {
            lock (sendLock)
            {
                if (handle == INVALID) return;
                if (!WriteFile(handle, data, (uint)data.Length, out _, IntPtr.Zero))
                    LastError = "yazma hatası " + Marshal.GetLastWin32Error();
            }
        }

        public void Dispose()
        {
            running = false;
            thread?.Join(500);
            Close();
        }

        static readonly IntPtr INVALID = new IntPtr(-1);
        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, OPEN_EXISTING = 3;

        [StructLayout(LayoutKind.Sequential)]
        struct DCB
        {
            public uint DCBlength, BaudRate, Flags;
            public ushort wReserved, XonLim, XoffLim;
            public byte ByteSize, Parity, StopBits;
            public sbyte XonChar, XoffChar, ErrorChar, EofChar, EvtChar;
            public ushort wReserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct COMMTIMEOUTS
        {
            public uint ReadIntervalTimeout, ReadTotalTimeoutMultiplier, ReadTotalTimeoutConstant,
                        WriteTotalTimeoutMultiplier, WriteTotalTimeoutConstant;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetCommState(IntPtr h, ref DCB dcb);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetCommState(IntPtr h, ref DCB dcb);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetCommTimeouts(IntPtr h, ref COMMTIMEOUTS t);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool PurgeComm(IntPtr h, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(IntPtr h, byte[] buf, uint n, out uint read, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(IntPtr h, byte[] buf, uint n, out uint written, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    }
}
