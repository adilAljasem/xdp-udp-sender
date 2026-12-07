using System.Runtime.InteropServices;

namespace XdpUdpSender;

/// <summary>
/// Direct P/Invoke interface to Linux AF_XDP sockets via libc syscalls.
/// Requires no external libxdp/libbpf shared libraries on the target system.
/// </summary>
public static unsafe class LinuxXdp
{
    public const int AF_XDP = 44;
    public const int SOCK_RAW = 3;
    public const int SOL_XDP = 283;

    // Socket options (<linux/if_xdp.h>)
    public const int XDP_MMAP_OFFSETS = 1;
    public const int XDP_RX_RING = 2;
    public const int XDP_TX_RING = 3;
    public const int XDP_UMEM_REG = 4;
    public const int XDP_UMEM_FILL_RING = 5;
    public const int XDP_UMEM_COMPLETION_RING = 6;

    // mmap page offsets
    public const long XDP_PGOFF_TX_RING = 0x80000000L;
    public const long XDP_UMEM_PGOFF_COMPLETION_RING = 0x180000000L;

    // Bind flags
    public const ushort XDP_COPY = 1 << 1;
    public const ushort XDP_ZEROCOPY = 1 << 2;
    public const ushort XDP_USE_NEED_WAKEUP = 1 << 3;

    // Ring flags
    public const uint XDP_RING_NEED_WAKEUP = 1 << 0;

    // mmap / sendto constants
    private const int PROT_READ = 0x1;
    private const int PROT_WRITE = 0x2;
    private const int MAP_SHARED = 0x01;
    private const int MAP_PRIVATE = 0x02;
    private const int MAP_ANONYMOUS = 0x20;
    private const int MAP_POPULATE = 0x8000;
    private const int MSG_DONTWAIT = 0x40;

    // Common Linux errno values
    public const int EPERM = 1;
    public const int ENOENT = 2;
    public const int EAGAIN = 11;
    public const int ENOMEM = 12;
    public const int EACCES = 13;
    public const int EBUSY = 16;
    public const int EINVAL = 22;
    public const int EOPNOTSUPP = 95;

    [StructLayout(LayoutKind.Sequential)]
    public struct XdpUmemReg
    {
        public ulong Addr;
        public ulong Len;
        public uint ChunkSize;
        public uint Headroom;
        public uint Flags;
        public uint TxMetadataLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XdpRingOffset
    {
        public ulong Producer;
        public ulong Consumer;
        public ulong Desc;
        public ulong Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XdpMmapOffsets
    {
        public XdpRingOffset Rx;
        public XdpRingOffset Tx;
        public XdpRingOffset Fr;
        public XdpRingOffset Cr;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XdpDesc
    {
        public ulong Addr;
        public uint Len;
        public uint Options;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SockAddrXdp
    {
        public ushort Family;
        public ushort Flags;
        public uint IfIndex;
        public uint QueueId;
        public uint SharedUmemFd;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int socket(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true)]
    private static extern int setsockopt(int fd, int level, int optname, void* optval, uint optlen);

    [DllImport("libc", SetLastError = true)]
    private static extern int getsockopt(int fd, int level, int optname, void* optval, ref uint optlen);

    [DllImport("libc", SetLastError = true)]
    private static extern int bind(int fd, void* addr, uint addrlen);

    [DllImport("libc", SetLastError = true)]
    private static extern nint sendto(int fd, nint buf, nuint len, int flags, nint destAddr, uint addrlen);

    [DllImport("libc", SetLastError = true)]
    private static extern nint mmap(nint addr, nuint len, int prot, int flags, int fd, long offset);

    [DllImport("libc", SetLastError = true)]
    private static extern int munmap(nint addr, nuint len);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    public static extern uint if_nametoindex(string ifname);

    public sealed class XskSocket : IDisposable
    {
        public int Fd { get; private set; } = -1;
        public nint UmemPtr { get; private set; }
        public nuint UmemLen { get; private set; }
        public uint BoundQueue { get; private set; }
        public bool CopyMode { get; private set; }

        private nint _txMap;
        private nuint _txMapLen;
        private nint _crMap;
        private nuint _crMapLen;

        public uint* TxProdPtr;
        public uint* TxConsPtr;
        public uint* TxFlagsPtr;
        public XdpDesc* TxDescs;

        public uint* CrProdPtr;
        public uint* CrConsPtr;
        public ulong* CrDescs;

        public uint RingSize { get; private set; }
        public uint Mask { get; private set; }

        public static XskSocket CreateTx(
            uint ifIndex,
            uint preferredQueue,
            uint fallbackQueue,
            uint ringSize,
            int numFrames,
            uint chunkSize,
            string mode)
        {
            var s = new XskSocket { RingSize = ringSize, Mask = ringSize - 1 };
            try
            {
                s.Fd = socket(AF_XDP, SOCK_RAW, 0);
                if (s.Fd < 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err == EPERM || err == EACCES)
                        throw new InvalidOperationException("socket(AF_XDP) failed with EPERM/EACCES. Run with sudo (or grant CAP_NET_RAW + CAP_NET_ADMIN).");
                    throw new InvalidOperationException($"socket(AF_XDP) failed with errno {err}. Ensure kernel has CONFIG_XDP_SOCKETS=y.");
                }

                s.UmemLen = (nuint)((ulong)numFrames * chunkSize);
                s.UmemPtr = mmap(0, s.UmemLen, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
                if (s.UmemPtr == -1)
                    ThrowErrno("mmap(UMEM)");

                var umemReg = new XdpUmemReg
                {
                    Addr = (ulong)s.UmemPtr,
                    Len = s.UmemLen,
                    ChunkSize = chunkSize,
                    Headroom = 0,
                    Flags = 0,
                    TxMetadataLen = 0
                };
                if (setsockopt(s.Fd, SOL_XDP, XDP_UMEM_REG, &umemReg, (uint)sizeof(XdpUmemReg)) < 0)
                    ThrowErrno("setsockopt(XDP_UMEM_REG)");

                uint rs = ringSize;
                if (setsockopt(s.Fd, SOL_XDP, XDP_UMEM_FILL_RING, &rs, sizeof(uint)) < 0)
                    ThrowErrno("setsockopt(XDP_UMEM_FILL_RING)");
                if (setsockopt(s.Fd, SOL_XDP, XDP_UMEM_COMPLETION_RING, &rs, sizeof(uint)) < 0)
                    ThrowErrno("setsockopt(XDP_UMEM_COMPLETION_RING)");
                if (setsockopt(s.Fd, SOL_XDP, XDP_TX_RING, &rs, sizeof(uint)) < 0)
                    ThrowErrno("setsockopt(XDP_TX_RING)");

                XdpMmapOffsets off = default;
                uint offLen = (uint)sizeof(XdpMmapOffsets);
                if (getsockopt(s.Fd, SOL_XDP, XDP_MMAP_OFFSETS, &off, ref offLen) < 0)
                    ThrowErrno("getsockopt(XDP_MMAP_OFFSETS)");

                s._txMapLen = (nuint)(off.Tx.Desc + ringSize * (ulong)sizeof(XdpDesc));
                s._txMap = mmap(0, s._txMapLen, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_POPULATE, s.Fd, XDP_PGOFF_TX_RING);
                if (s._txMap == -1)
                    ThrowErrno("mmap(TX_RING)");

                s._crMapLen = (nuint)(off.Cr.Desc + ringSize * sizeof(ulong));
                s._crMap = mmap(0, s._crMapLen, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_POPULATE, s.Fd, XDP_UMEM_PGOFF_COMPLETION_RING);
                if (s._crMap == -1)
                    ThrowErrno("mmap(COMPLETION_RING)");

                s.TxProdPtr = (uint*)(s._txMap + (nint)off.Tx.Producer);
                s.TxConsPtr = (uint*)(s._txMap + (nint)off.Tx.Consumer);
                s.TxFlagsPtr = (uint*)(s._txMap + (nint)off.Tx.Flags);
                s.TxDescs = (XdpDesc*)(s._txMap + (nint)off.Tx.Desc);

                s.CrProdPtr = (uint*)(s._crMap + (nint)off.Cr.Producer);
                s.CrConsPtr = (uint*)(s._crMap + (nint)off.Cr.Consumer);
                s.CrDescs = (ulong*)(s._crMap + (nint)off.Cr.Desc);

                BindWithFallback(s, ifIndex, preferredQueue, fallbackQueue, mode);
                return s;
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }

        private static void BindWithFallback(XskSocket s, uint ifIndex, uint preferredQueue, uint fallbackQueue, string mode)
        {
            ushort primaryFlags = mode switch
            {
                "native" => (ushort)(XDP_ZEROCOPY | XDP_USE_NEED_WAKEUP),
                "generic" => (ushort)(XDP_COPY | XDP_USE_NEED_WAKEUP),
                _ => XDP_USE_NEED_WAKEUP
            };

            if (TryBind(s.Fd, ifIndex, preferredQueue, primaryFlags, out int err))
            {
                s.BoundQueue = preferredQueue;
                s.CopyMode = mode == "generic";
                return;
            }

            // In auto mode, retry with explicit XDP_COPY if driver lacks zero-copy
            if (mode == "auto" && TryBind(s.Fd, ifIndex, preferredQueue, (ushort)(XDP_COPY | XDP_USE_NEED_WAKEUP), out err))
            {
                s.BoundQueue = preferredQueue;
                s.CopyMode = true;
                return;
            }

            // If preferredQueue > fallbackQueue failed (fewer NIC queues), fall back to fallbackQueue
            if (preferredQueue != fallbackQueue)
            {
                if (TryBind(s.Fd, ifIndex, fallbackQueue, primaryFlags, out err))
                {
                    s.BoundQueue = fallbackQueue;
                    s.CopyMode = mode == "generic";
                    return;
                }

                if (mode == "auto" && TryBind(s.Fd, ifIndex, fallbackQueue, (ushort)(XDP_COPY | XDP_USE_NEED_WAKEUP), out err))
                {
                    s.BoundQueue = fallbackQueue;
                    s.CopyMode = true;
                    return;
                }
            }

            throw new InvalidOperationException($"bind(AF_XDP ifIndex={ifIndex}, queue={preferredQueue}, mode={mode}) failed with errno {err}.");
        }

        private static bool TryBind(int fd, uint ifIndex, uint queueId, ushort flags, out int err)
        {
            var addr = new SockAddrXdp
            {
                Family = AF_XDP,
                Flags = flags,
                IfIndex = ifIndex,
                QueueId = queueId,
                SharedUmemFd = 0
            };

            if (bind(fd, &addr, (uint)sizeof(SockAddrXdp)) == 0)
            {
                err = 0;
                return true;
            }

            err = Marshal.GetLastPInvokeError();
            return false;
        }

        public bool NeedsWakeup()
            => (Volatile.Read(ref *TxFlagsPtr) & XDP_RING_NEED_WAKEUP) != 0;

        public bool KickTx()
        {
            nint r = sendto(Fd, 0, 0, MSG_DONTWAIT, 0, 0);
            if (r >= 0)
                return true;

            int err = Marshal.GetLastPInvokeError();
            if (err == EAGAIN || err == EBUSY || err == ENOBUFS)
                return false;

            throw new InvalidOperationException($"sendto(AF_XDP) failed with errno {err}.");
        }

        private const int ENOBUFS = 105;

        public void Dispose()
        {
            if (_txMap != 0 && _txMap != -1) { munmap(_txMap, _txMapLen); _txMap = 0; }
            if (_crMap != 0 && _crMap != -1) { munmap(_crMap, _crMapLen); _crMap = 0; }
            if (UmemPtr != 0 && UmemPtr != -1) { munmap(UmemPtr, UmemLen); UmemPtr = 0; }
            if (Fd >= 0) { close(Fd); Fd = -1; }
        }
    }

    private static void ThrowErrno(string call)
    {
        int err = Marshal.GetLastPInvokeError();
        throw new InvalidOperationException($"{call} failed with errno {err}.");
    }
}
