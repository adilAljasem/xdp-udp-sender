using System.Runtime.InteropServices;
using System.Text;

namespace XdpUdpSender;

/// <summary>
/// Direct P/Invoke interface to Microsoft XDP for Windows (xdp.sys).
/// Communicates via NT IOCTLs so it works with both v1.3+ (header-only/NuGet)
/// and older v1.0-v1.2 installations without needing xdpapi.dll.
/// </summary>
public static unsafe class NativeXdp
{
    public const uint XDP_API_VERSION_1 = 1;
    public const uint XDP_API_VERSION_3 = 3;

    // Socket options (from afxdp.h)
    public const uint XSK_SOCKOPT_UMEM_REG = 1;
    public const uint XSK_SOCKOPT_RX_RING_SIZE = 2;
    public const uint XSK_SOCKOPT_RX_FILL_RING_SIZE = 3;
    public const uint XSK_SOCKOPT_TX_RING_SIZE = 4;
    public const uint XSK_SOCKOPT_TX_COMPLETION_RING_SIZE = 5;
    public const uint XSK_SOCKOPT_RING_INFO = 6;
    public const uint XSK_SOCKOPT_STATISTICS = 7;

    // Ring flags
    public const uint XSK_RING_FLAG_ERROR = 0x1;
    public const uint XSK_RING_FLAG_NEED_POKE = 0x2;

    // Bind flags
    [Flags]
    public enum XskBindFlags : uint
    {
        None = 0x0,
        Rx = 0x1,
        Tx = 0x2,
        Generic = 0x4,
        Native = 0x8,
    }

    // Notify flags
    [Flags]
    public enum XskNotifyFlags : uint
    {
        None = 0x0,
        PokeRx = 0x1,
        PokeTx = 0x2,
        WaitRx = 0x4,
        WaitTx = 0x8,
    }

    [Flags]
    public enum XskNotifyResultFlags : uint
    {
        None = 0x0,
        RxAvailable = 0x1,
        TxCompAvailable = 0x2,
    }

    // CTL_CODE(FILE_DEVICE_NETWORK=0x12, Function, Method, FILE_WRITE_ACCESS=2)
    private const uint IOCTL_XSK_BIND = (0x12u << 16) | (2u << 14) | (0u << 2) | 0u;
    private const uint IOCTL_XSK_ACTIVATE = (0x12u << 16) | (2u << 14) | (1u << 2) | 0u;
    private const uint IOCTL_XSK_GET_SOCKOPT = (0x12u << 16) | (2u << 14) | (2u << 2) | 0u;
    private const uint IOCTL_XSK_SET_SOCKOPT = (0x12u << 16) | (2u << 14) | (3u << 2) | 0u;
    private const uint IOCTL_XSK_NOTIFY = (0x12u << 16) | (2u << 14) | (4u << 2) | 3u; // METHOD_NEITHER

    private const uint XDP_OBJECT_TYPE_XSK = 1;
    private const uint OBJ_CASE_INSENSITIVE = 0x00000040;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint SYNCHRONIZE = 0x00100000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_CREATE = 0x00000002;
    private const byte FILE_SKIP_SET_EVENT_ON_HANDLE = 0x2;

    private const int STATUS_SUCCESS = 0x00000000;
    private const int STATUS_PENDING = 0x00000103;
    private const int STATUS_OBJECT_NAME_NOT_FOUND = unchecked((int)0xC0000034);
    private const int STATUS_OBJECT_PATH_NOT_FOUND = unchecked((int)0xC000003A);
    private const uint WAIT_OBJECT_0 = 0;
    private const uint INFINITE = 0xFFFFFFFF;

    private const uint MEM_COMMIT = 0x00001000;
    private const uint MEM_RESERVE = 0x00002000;
    private const uint MEM_RELEASE = 0x00008000;
    private const uint PAGE_READWRITE = 0x04;

    [StructLayout(LayoutKind.Sequential)]
    public struct XskUmemReg
    {
        public ulong TotalSize;
        public uint ChunkSize;
        public uint Headroom;
        public nint Address;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XskBufferDescriptor
    {
        // Low 48 bits = BaseAddress (UMEM offset), high 16 bits = Offset (headroom)
        public ulong AddressAndOffset;
        public uint Length;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XskRingInfo
    {
        public byte* Ring;
        public uint DescriptorsOffset;
        public uint ProducerIndexOffset;
        public uint ConsumerIndexOffset;
        public uint FlagsOffset;
        public uint Size;
        public uint ElementStride;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XskRingInfoSet
    {
        public XskRingInfo Fill;
        public XskRingInfo Completion;
        public XskRingInfo Rx;
        public XskRingInfo Tx;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XskStatistics
    {
        public ulong RxDropped;
        public ulong RxTruncated;
        public ulong RxInvalidDescriptors;
        public ulong TxInvalidDescriptors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XskBindIn
    {
        public uint IfIndex;
        public uint QueueId;
        public XskBindFlags Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XskActivateIn
    {
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XskSetSockoptIn
    {
        public uint Option;
        public uint InputBufferLength;
        public void* InputBuffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XskNotifyIn
    {
        public XskNotifyFlags Flags;
        public uint WaitTimeoutMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(
        out nint fileHandle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock,
        nint allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        void* eaBuffer,
        uint eaLength);

    [DllImport("ntdll.dll")]
    private static extern int NtDeviceIoControlFile(
        nint fileHandle,
        nint eventHandle,
        nint apcRoutine,
        nint apcContext,
        out IoStatusBlock ioStatusBlock,
        uint ioControlCode,
        void* inputBuffer,
        uint inputBufferLength,
        void* outputBuffer,
        uint outputBufferLength);

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateEventW(nint lpEventAttributes, bool bManualReset, bool bInitialState, nint lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileCompletionNotificationModes(nint fileHandle, byte flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAlloc(nint lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(nint lpAddress, nuint dwSize, uint dwFreeType);

    public static nint AllocUmem(nuint sizeBytes)
    {
        nint ptr = VirtualAlloc(0, sizeBytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (ptr == 0)
            throw new InvalidOperationException($"VirtualAlloc({sizeBytes}) failed with Win32 error {Marshal.GetLastWin32Error()}.");
        return ptr;
    }

    public static void FreeUmem(nint ptr)
    {
        if (ptr != 0)
            VirtualFree(ptr, 0, MEM_RELEASE);
    }

    /// <summary>
    /// Creates an AF_XDP socket handle against xdp.sys.
    /// Tries per-type device (\Device\xdpapi\xsk) with API v3 first, then falls back
    /// to legacy device (\Device\xdp) and API v1 for older XDP driver versions.
    /// </summary>
    public static nint XskCreate()
    {
        int status = TryOpenXsk(@"\Device\xdpapi\xsk", XDP_API_VERSION_3, out nint handle);

        if (status == STATUS_OBJECT_NAME_NOT_FOUND || status == STATUS_OBJECT_PATH_NOT_FOUND)
        {
            status = TryOpenXsk(@"\Device\xdp", XDP_API_VERSION_3, out handle);
        }

        if (status != STATUS_SUCCESS && status != STATUS_OBJECT_NAME_NOT_FOUND && status != STATUS_OBJECT_PATH_NOT_FOUND)
        {
            // Older xdp.sys (< v1.3) may only accept XDP_API_VERSION_1
            int fallback = TryOpenXsk(@"\Device\xdp", XDP_API_VERSION_1, out handle);
            if (fallback == STATUS_SUCCESS)
                status = STATUS_SUCCESS;
        }

        if (status != STATUS_SUCCESS)
        {
            if (status == STATUS_OBJECT_NAME_NOT_FOUND || status == STATUS_OBJECT_PATH_NOT_FOUND)
            {
                throw new InvalidOperationException(
                    "XDP for Windows driver (xdp.sys) is not installed or not running. " +
                    "Install Microsoft XDP for Windows first (see README.md) and run as Administrator.");
            }

            uint win32 = RtlNtStatusToDosError(status);
            throw new InvalidOperationException(
                $"XskCreate failed (NTSTATUS 0x{status:X8}, Win32 error {win32}). Make sure you are running as Administrator.");
        }

        SetFileCompletionNotificationModes(handle, FILE_SKIP_SET_EVENT_ON_HANDLE);
        return handle;
    }

    private static int TryOpenXsk(string deviceName, uint apiVersion, out nint handle)
    {
        // Matches Microsoft ioctldef.h / ioctlfn.h:
        // sizeof(XDP_FILE_FULL_EA_INFORMATION)=12, sizeof("XdpOpenPacket000")=17, sizeof(XDP_OPEN_PACKET)=12 => 41 bytes
        const int eaLen = 41;
        byte* ea = stackalloc byte[eaLen];
        new Span<byte>(ea, eaLen).Clear();

        ReadOnlySpan<byte> nameBytes = "XdpOpenPacket000\0"u8; // 17 bytes including NUL
        ea[5] = (byte)(nameBytes.Length - 1); // EaNameLength = 16
        *(ushort*)(ea + 6) = 12;              // EaValueLength = sizeof(XDP_OPEN_PACKET)
        nameBytes.CopyTo(new Span<byte>(ea + 8, nameBytes.Length));

        // XDP_OPEN_PACKET starts at EaHeader->EaName + sizeof("XdpOpenPacket000") = offset 8 + 17 = 25
        byte* pkt = ea + 25;
        *(ushort*)(pkt + 0) = 1;                  // MajorVersion
        *(ushort*)(pkt + 2) = 0;                  // MinorVersion
        *(uint*)(pkt + 4) = apiVersion;           // ApiVersion
        *(uint*)(pkt + 8) = XDP_OBJECT_TYPE_XSK;  // ObjectType

        fixed (char* namePtr = deviceName)
        {
            var unicode = new UnicodeString
            {
                Length = (ushort)(deviceName.Length * 2),
                MaximumLength = (ushort)((deviceName.Length + 1) * 2),
                Buffer = (nint)namePtr
            };

            var objAttr = new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = 0,
                ObjectName = (nint)(&unicode),
                Attributes = OBJ_CASE_INSENSITIVE,
                SecurityDescriptor = 0,
                SecurityQualityOfService = 0
            };

            return NtCreateFile(
                out handle,
                GENERIC_READ | GENERIC_WRITE | SYNCHRONIZE,
                ref objAttr,
                out _,
                0,
                0,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                FILE_CREATE,
                0,
                ea,
                eaLen);
        }
    }

    public static void XskSetSockopt(nint socket, uint optionName, void* optionValue, uint optionLength)
    {
        var input = new XskSetSockoptIn
        {
            Option = optionName,
            InputBufferLength = optionLength,
            InputBuffer = optionValue
        };

        int status = XdpIoctl(socket, IOCTL_XSK_SET_SOCKOPT, &input, (uint)sizeof(XskSetSockoptIn), null, 0, out _, mayPend: false);
        ThrowIfFailed(status, $"XskSetSockopt(opt={optionName})");
    }

    public static uint XskGetSockopt(nint socket, uint optionName, void* optionValue, uint optionLength)
    {
        int status = XdpIoctl(socket, IOCTL_XSK_GET_SOCKOPT, &optionName, sizeof(uint), optionValue, optionLength, out uint bytesReturned, mayPend: false);
        ThrowIfFailed(status, $"XskGetSockopt(opt={optionName})");
        return bytesReturned;
    }

    public static void XskBind(nint socket, uint ifIndex, uint queueId, XskBindFlags flags)
    {
        var input = new XskBindIn
        {
            IfIndex = ifIndex,
            QueueId = queueId,
            Flags = flags
        };

        int status = XdpIoctl(socket, IOCTL_XSK_BIND, &input, (uint)sizeof(XskBindIn), null, 0, out _, mayPend: true);
        ThrowIfFailed(status, $"XskBind(ifIndex={ifIndex}, queue={queueId}, flags={flags})");
    }

    public static void XskActivate(nint socket, uint flags = 0)
    {
        var input = new XskActivateIn { Flags = flags };
        int status = XdpIoctl(socket, IOCTL_XSK_ACTIVATE, &input, (uint)sizeof(XskActivateIn), null, 0, out _, mayPend: true);
        ThrowIfFailed(status, "XskActivate");
    }

    public static XskNotifyResultFlags XskNotifySocket(nint socket, XskNotifyFlags flags, uint waitTimeoutMs = 0)
    {
        var input = new XskNotifyIn
        {
            Flags = flags,
            WaitTimeoutMilliseconds = waitTimeoutMs
        };

        int status = XdpIoctl(socket, IOCTL_XSK_NOTIFY, &input, (uint)sizeof(XskNotifyIn), null, 0, out uint bytesReturned, mayPend: false);
        ThrowIfFailed(status, "XskNotifySocket");
        return (XskNotifyResultFlags)bytesReturned;
    }

    private static int XdpIoctl(
        nint handle,
        uint ioctlCode,
        void* inBuf,
        uint inLen,
        void* outBuf,
        uint outLen,
        out uint bytesReturned,
        bool mayPend)
    {
        nint evt = 0;
        if (mayPend)
        {
            evt = CreateEventW(0, false, false, 0);
            if (evt == 0)
                throw new InvalidOperationException($"CreateEventW failed ({Marshal.GetLastWin32Error()}).");
        }

        try
        {
            int status = NtDeviceIoControlFile(
                handle,
                evt,
                0,
                0,
                out IoStatusBlock iosb,
                ioctlCode,
                inBuf,
                inLen,
                outBuf,
                outLen);

            if (status == STATUS_PENDING && evt != 0)
            {
                if (WaitForSingleObject(evt, INFINITE) != WAIT_OBJECT_0)
                    throw new InvalidOperationException("WaitForSingleObject failed while waiting for XDP IOCTL.");
                status = (int)iosb.Status;
            }

            bytesReturned = (uint)iosb.Information;
            return status;
        }
        finally
        {
            if (evt != 0)
                CloseHandle(evt);
        }
    }

    private static void ThrowIfFailed(int ntStatus, string operation)
    {
        if (ntStatus != STATUS_SUCCESS)
        {
            uint win32 = RtlNtStatusToDosError(ntStatus);
            throw new InvalidOperationException($"{operation} failed (NTSTATUS 0x{ntStatus:X8}, Win32 error {win32}).");
        }
    }
}

/// <summary>
/// Lock-free SPSC ring helper matching Microsoft's afxdp_helper.h.
/// </summary>
public unsafe struct XskRing
{
    private uint* _sharedProducer;
    private uint* _sharedConsumer;
    private uint* _sharedFlags;
    private byte* _sharedElements;

    private uint _cachedProducer;
    private uint _cachedConsumer;
    public uint Mask;
    public uint Size;
    public uint ElementStride;

    public void Initialize(in NativeXdp.XskRingInfo info)
    {
        _sharedProducer = (uint*)(info.Ring + info.ProducerIndexOffset);
        _sharedConsumer = (uint*)(info.Ring + info.ConsumerIndexOffset);
        _sharedFlags = (uint*)(info.Ring + info.FlagsOffset);
        _sharedElements = info.Ring + info.DescriptorsOffset;

        Size = info.Size;
        Mask = info.Size - 1;
        ElementStride = info.ElementStride;
        _cachedProducer = Volatile.Read(ref *_sharedProducer);
        _cachedConsumer = Volatile.Read(ref *_sharedConsumer);
    }

    public readonly void* GetElement(uint index)
        => _sharedElements + (nuint)(index & Mask) * ElementStride;

    public readonly bool NeedPoke()
        => (Volatile.Read(ref *_sharedFlags) & NativeXdp.XSK_RING_FLAG_NEED_POKE) != 0;

    public readonly bool HasError()
        => (Volatile.Read(ref *_sharedFlags) & NativeXdp.XSK_RING_FLAG_ERROR) != 0;

    public uint ProducerReserve(uint maxCount, out uint index)
    {
        uint producer = *_sharedProducer;
        index = producer;
        uint available = Size - (producer - _cachedConsumer);
        if (available >= maxCount)
            return maxCount;

        _cachedConsumer = Volatile.Read(ref *_sharedConsumer);
        available = Size - (producer - _cachedConsumer);
        return available < maxCount ? available : maxCount;
    }

    public void ProducerSubmit(uint count)
    {
        Volatile.Write(ref *_sharedProducer, *_sharedProducer + count);
    }

    public uint ConsumerReserve(uint maxCount, out uint index)
    {
        uint consumer = *_sharedConsumer;
        index = consumer;
        uint available = _cachedProducer - consumer;
        if (available >= maxCount)
            return maxCount;

        _cachedProducer = Volatile.Read(ref *_sharedProducer);
        available = _cachedProducer - consumer;
        return available < maxCount ? available : maxCount;
    }

    public void ConsumerRelease(uint count)
    {
        Volatile.Write(ref *_sharedConsumer, *_sharedConsumer + count);
    }
}
