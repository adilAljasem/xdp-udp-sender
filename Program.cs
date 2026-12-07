using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace XdpUdpSender;

internal static unsafe class Program
{
    private const uint ChunkSize = 2048;

    private static volatile bool _running = true;

    // Cache-line padded per-worker stats to avoid false sharing
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct WorkerStats
    {
        [FieldOffset(0)] public long Completed;
        [FieldOffset(8)] public long Submitted;
        [FieldOffset(16)] public long Pokes;
        [FieldOffset(24)] public int BoundQueue;
        [FieldOffset(28)] public int Ready;
    }

    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("This tool supports Windows (XDP for Windows) and Linux (AF_XDP).");
            return 1;
        }

        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return 0;
        }

        var adapters = NetworkHelper.GetIpv4Adapters();

        if (args.Contains("--list"))
        {
            PrintAdapters(adapters);
            return 0;
        }

        string? ifSelector = null;
        string? dstIpStr = null;
        string? dstMacStr = null;
        ushort dstPort = 55555;
        ushort srcPort = 12345;
        int payloadLen = 1;
        ulong targetCount = 0; // 0 = infinite (-c 0)
        double targetPps = 0;  // 0 = unlimited
        uint baseQueue = 0;
        uint queueCount = 1;
        int threadCount = 1;
        uint ringSize = 4096;
        uint batchSize = 512;
        string mode = "auto";
        bool padEth = true;
        bool perQueue = false;

        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--if": ifSelector = args[++i]; break;
                    case "--dst-ip": dstIpStr = args[++i]; break;
                    case "--dst-mac": dstMacStr = args[++i]; break;
                    case "--dst-port": dstPort = ushort.Parse(args[++i]); break;
                    case "--src-port": srcPort = ushort.Parse(args[++i]); break;
                    case "--payload-size": payloadLen = int.Parse(args[++i]); break;
                    case "--count": targetCount = ulong.Parse(args[++i]); break;
                    case "--pps": targetPps = ParseRate(args[++i]); break;
                    case "--queue": baseQueue = uint.Parse(args[++i]); break;
                    case "--queues": queueCount = uint.Parse(args[++i]); break;
                    case "--threads": threadCount = int.Parse(args[++i]); break;
                    case "--ring-size": ringSize = uint.Parse(args[++i]); break;
                    case "--batch": batchSize = uint.Parse(args[++i]); break;
                    case "--mode": mode = args[++i].ToLowerInvariant(); break;
                    case "--no-pad": padEth = false; break;
                    case "--per-queue": perQueue = true; break;
                    default:
                        Console.Error.WriteLine($"Unknown argument: {args[i]}");
                        PrintUsage();
                        return 1;
                }
            }

            if (string.IsNullOrWhiteSpace(dstIpStr))
            {
                Console.Error.WriteLine("Missing required argument: --dst-ip <ipv4>");
                PrintUsage();
                return 1;
            }

            if (payloadLen < 1 || payloadLen > 1472)
                throw new ArgumentException("--payload-size must be between 1 and 1472 bytes.");
            if (targetPps < 0)
                throw new ArgumentException("--pps must be >= 0 (use 0 for unlimited, or e.g. 200k, 1.5m).");
            if (threadCount < 1 || threadCount > 64)
                throw new ArgumentException("--threads must be between 1 and 64.");
            if (queueCount < 1)
                throw new ArgumentException("--queues must be >= 1.");
            if (ringSize < 128 || ringSize > 65536 || (ringSize & (ringSize - 1)) != 0)
                throw new ArgumentException("--ring-size must be a power of 2 between 128 and 65536.");
            if (batchSize < 1 || batchSize > ringSize)
                throw new ArgumentException("--batch must be between 1 and --ring-size.");

            IPAddress dstIp = IPAddress.Parse(dstIpStr);
            AdapterInfo? adapter = ResolveAdapter(adapters, ifSelector, dstIp);
            if (adapter is null)
            {
                Console.Error.WriteLine("No active IPv4 network adapter found. Run with --list to inspect adapters.");
                return 1;
            }

            byte[] dstMac;
            IPAddress? routedVia = null;
            if (dstMacStr is not null)
            {
                dstMac = NetworkHelper.ParseMac(dstMacStr);
            }
            else
            {
                var (mac, nextHop) = NetworkHelper.ResolveNextHopMac(adapter, dstIp);
                dstMac = mac;
                if (!nextHop.Equals(dstIp))
                    routedVia = nextHop;
            }

            var bindFlags = NativeXdp.XskBindFlags.Tx;
            if (mode == "native") bindFlags |= NativeXdp.XskBindFlags.Native;
            else if (mode == "generic") bindFlags |= NativeXdp.XskBindFlags.Generic;
            else if (mode != "auto") throw new ArgumentException("--mode must be auto, native, or generic.");

            int frameLen = padEth ? Math.Max(42 + payloadLen, 60) : (42 + payloadLen);

            Console.WriteLine($"Platform  : {(OperatingSystem.IsLinux() ? "Linux AF_XDP" : "Windows XDP (xdp.sys)")}");
            Console.WriteLine($"Adapter   : [{adapter.IfIndex}] {adapter.Name} ({adapter.Description})");
            Console.WriteLine($"Source    : {adapter.IpAddress}:{srcPort}{(threadCount > 1 ? $"..{srcPort + threadCount - 1}" : "")} ({NetworkHelper.FormatMac(adapter.MacAddress)})");
            Console.WriteLine($"Target    : {dstIp}:{dstPort} ({NetworkHelper.FormatMac(dstMac)}){(routedVia is not null ? $" [via gw {routedVia}]" : "")}");
            Console.WriteLine($"Frame     : {frameLen} bytes (UDP payload: {payloadLen} bytes), mode {mode}");
            Console.WriteLine($"Tuning    : threads={threadCount}, queues={queueCount} (base {baseQueue}), ring={ringSize}, batch={batchSize}");
            Console.WriteLine($"Rate Cap  : {(targetPps > 0 ? $"{targetPps:N0} pps ({targetPps / 1e6:F3} Mpps)" : "unlimited")}");
            Console.WriteLine($"Count     : {(targetCount == 0 ? "infinite (Ctrl+C to stop)" : targetCount.ToString("N0"))}");

            return RunMultiThreadTx(
                adapter, dstMac, dstIp, srcPort, dstPort, payloadLen, padEth,
                baseQueue, queueCount, threadCount, ringSize, batchSize, mode, bindFlags, targetCount, targetPps, perQueue);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static int RunMultiThreadTx(
        AdapterInfo adapter,
        byte[] dstMac,
        IPAddress dstIp,
        ushort baseSrcPort,
        ushort dstPort,
        int payloadLen,
        bool padEth,
        uint baseQueue,
        uint queueCount,
        int threadCount,
        uint ringSize,
        uint batchSize,
        string mode,
        NativeXdp.XskBindFlags bindFlags,
        ulong targetCount,
        double targetPps,
        bool perQueue)
    {
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; _running = false; };

        var stats = new WorkerStats[threadCount];
        var errors = new Exception?[threadCount];
        var threads = new Thread[threadCount];
        using var startGate = new ManualResetEventSlim(false);

        int frameLen = padEth ? Math.Max(42 + payloadLen, 60) : (42 + payloadLen);
        int wireBytesPerPkt = frameLen + 24; // 8B preamble/SFD + 4B FCS + 12B IFG

        for (int t = 0; t < threadCount; t++)
        {
            int workerId = t;
            uint preferredQueue = baseQueue + (uint)(t % queueCount);
            ushort workerSrcPort = (ushort)(baseSrcPort + t);

            ulong workerQuota = 0;
            if (targetCount > 0)
            {
                workerQuota = targetCount / (ulong)threadCount + ((ulong)t < targetCount % (ulong)threadCount ? 1UL : 0UL);
            }

            double workerPps = targetPps > 0 ? targetPps / threadCount : 0;

            byte[] frame = NetworkHelper.BuildUdpFrame(
                adapter.MacAddress, dstMac, adapter.IpAddress, dstIp,
                workerSrcPort, dstPort, payloadLen, padEth);

            threads[t] = new Thread(() =>
            {
                try
                {
                    if (OperatingSystem.IsLinux())
                    {
                        RunLinuxWorker(
                            adapter.IfIndex, preferredQueue, baseQueue, mode,
                            ringSize, batchSize, frame, workerQuota, workerPps,
                            ref stats[workerId], startGate);
                    }
                    else
                    {
                        RunWindowsWorker(
                            adapter.IfIndex, preferredQueue, baseQueue, bindFlags,
                            ringSize, batchSize, frame, workerQuota, workerPps,
                            ref stats[workerId], startGate);
                    }
                }
                catch (Exception ex)
                {
                    errors[workerId] = ex;
                    Volatile.Write(ref stats[workerId].Ready, -1);
                }
            })
            {
                IsBackground = false,
                Name = $"XdpTx-{t}",
                Priority = ThreadPriority.AboveNormal
            };
            threads[t].Start();
        }

        // Wait until all workers have initialized their AF_XDP sockets (or failed)
        while (true)
        {
            int readyCount = 0;
            int failCount = 0;
            for (int t = 0; t < threadCount; t++)
            {
                int r = Volatile.Read(ref stats[t].Ready);
                if (r == 1) readyCount++;
                else if (r == -1) failCount++;
            }

            if (failCount > 0)
            {
                _running = false;
                startGate.Set();
                foreach (var th in threads) th.Join();

                foreach (var err in errors)
                {
                    if (err is not null)
                    {
                        Console.Error.WriteLine($"Error: {err.Message}");
                        return 1;
                    }
                }
                return 1;
            }

            if (readyCount == threadCount)
                break;

            Thread.Sleep(5);
        }

        string queueList = string.Join(", ", Enumerable.Range(0, threadCount).Select(i => $"T{i}->Q{stats[i].BoundQueue}"));
        Console.WriteLine($"Sockets   : {queueList}");
        Console.WriteLine("Transmitting...");

        var sw = Stopwatch.StartNew();
        startGate.Set();

        long lastCompleted = 0;
        long[] prevPerWorker = new long[threadCount];
        long[] prevPokes = new long[threadCount];
        long lastReportMs = 0;

        bool liveTable = perQueue && !Console.IsOutputRedirected;
        int tableTop = liveTable ? Console.CursorTop : 0;
        int tableLines = 0;

        while (_running)
        {
            bool anyAlive = false;
            for (int t = 0; t < threadCount; t++)
            {
                if (threads[t].IsAlive) { anyAlive = true; break; }
            }
            if (!anyAlive)
                break;

            Thread.Sleep(100);

            long nowMs = sw.ElapsedMilliseconds;
            if (nowMs - lastReportMs >= 1000)
            {
                double dt = (nowMs - lastReportMs) / 1000.0;
                if (perQueue)
                {
                    tableLines = RenderPerQueueTable(
                        stats, prevPerWorker, prevPokes, dt, frameLen, wireBytesPerPkt,
                        liveTable, ref tableTop);
                }
                else
                {
                    long total = SumCompleted(stats);
                    long delta = total - lastCompleted;
                    double pps = delta / dt;
                    double l2Mbps = (delta * (double)frameLen * 8.0 / dt) / 1e6;
                    double wireMbps = (delta * (double)wireBytesPerPkt * 8.0 / dt) / 1e6;
                    Console.WriteLine($"  {pps,10:N0} pps ({pps / 1e6:F3} Mpps) | {l2Mbps:F1} Mbps (L1 wire: {wireMbps:F1} Mbps) | total: {total:N0}");
                    lastCompleted = total;
                }
                lastReportMs = nowMs;
            }
        }

        foreach (var th in threads) th.Join();
        sw.Stop();

        if (liveTable && tableLines > 0)
            Console.SetCursorPosition(0, Math.Min(tableTop + tableLines, Console.BufferHeight - 1));

        for (int t = 0; t < threadCount; t++)
        {
            if (errors[t] is not null)
                Console.Error.WriteLine($"Worker {t} error: {errors[t]!.Message}");
        }

        long finalTotal = SumCompleted(stats);
        double totalSecs = sw.Elapsed.TotalSeconds;
        double avgPps = totalSecs > 0 ? finalTotal / totalSecs : 0;
        double avgWireMbps = totalSecs > 0 ? (finalTotal * (double)wireBytesPerPkt * 8.0 / totalSecs) / 1e6 : 0;
        Console.WriteLine($"\nDone: {finalTotal:N0} packets in {totalSecs:F2}s ({avgPps:N0} pps / {avgPps / 1e6:F3} Mpps avg, {avgWireMbps:F1} Mbps wire)");
        if (threadCount > 1 && totalSecs > 0)
        {
            Console.WriteLine("Per-socket averages:");
            for (int t = 0; t < threadCount; t++)
            {
                long c = Volatile.Read(ref stats[t].Completed);
                double share = finalTotal > 0 ? (100.0 * c / finalTotal) : 0;
                Console.WriteLine($"  T{t} (Q{stats[t].BoundQueue}): {c / totalSecs,10:N0} pps | {c,12:N0} pkts ({share:F1}%)");
            }
        }
        return 0;
    }

    private static int RenderPerQueueTable(
        WorkerStats[] stats,
        long[] prevCompleted,
        long[] prevPokes,
        double dt,
        int frameLen,
        int wireBytesPerPkt,
        bool overwriteInPlace,
        ref int tableTop)
    {
        int n = stats.Length;
        long[] curCompleted = new long[n];
        long[] deltaPkts = new long[n];
        long[] deltaPokes = new long[n];
        long[] inFlight = new long[n];

        long totalDelta = 0;
        long totalCompleted = 0;
        long totalInFlight = 0;
        long totalPokesDelta = 0;
        long maxDelta = 1;

        for (int i = 0; i < n; i++)
        {
            long c = Volatile.Read(ref stats[i].Completed);
            long s = Volatile.Read(ref stats[i].Submitted);
            long p = Volatile.Read(ref stats[i].Pokes);

            curCompleted[i] = c;
            deltaPkts[i] = c - prevCompleted[i];
            deltaPokes[i] = p - prevPokes[i];
            inFlight[i] = Math.Max(0, s - c);

            prevCompleted[i] = c;
            prevPokes[i] = p;

            totalDelta += deltaPkts[i];
            totalCompleted += c;
            totalInFlight += inFlight[i];
            totalPokesDelta += deltaPokes[i];
            if (deltaPkts[i] > maxDelta) maxDelta = deltaPkts[i];
        }

        int lineCount = n + 5;
        if (overwriteInPlace)
        {
            // Ensure room in buffer so SetCursorPosition never throws near bottom of console
            if (tableTop + lineCount >= Console.BufferHeight)
                tableTop = Math.Max(0, Console.BufferHeight - lineCount - 1);
            Console.SetCursorPosition(0, tableTop);
        }

        Console.WriteLine("  Socket  |        PPS | Wire Mbps | In-Flight |  Pokes/s  | Share | Load                  ");
        Console.WriteLine("  --------+------------+-----------+-----------+-----------+-------+-----------------------");

        for (int i = 0; i < n; i++)
        {
            double pps = deltaPkts[i] / dt;
            double wireMbps = (deltaPkts[i] * (double)wireBytesPerPkt * 8.0 / dt) / 1e6;
            double pokesPerSec = deltaPokes[i] / dt;
            double share = totalDelta > 0 ? (100.0 * deltaPkts[i] / totalDelta) : 0;

            int barLen = (int)Math.Round(16.0 * deltaPkts[i] / maxDelta);
            string bar = new string('#', barLen) + new string('.', 16 - barLen);

            Console.WriteLine(
                $"  T{i,-2}->Q{stats[i].BoundQueue,-2} | {pps,10:N0} | {wireMbps,9:F1} | {inFlight[i],9:N0} | {pokesPerSec,9:N0} | {share,4:F0}% | [{bar}]   ");
        }

        double totPps = totalDelta / dt;
        double totL2Mbps = (totalDelta * (double)frameLen * 8.0 / dt) / 1e6;
        double totWireMbps = (totalDelta * (double)wireBytesPerPkt * 8.0 / dt) / 1e6;
        double totPokes = totalPokesDelta / dt;

        Console.WriteLine("  --------+------------+-----------+-----------+-----------+-------+-----------------------");
        Console.WriteLine(
            $"  TOTAL   | {totPps,10:N0} | {totWireMbps,9:F1} | {totalInFlight,9:N0} | {totPokes,9:N0} |  100% | L2: {totL2Mbps:F1} Mbps      ");
        Console.WriteLine($"  Total packets sent: {totalCompleted:N0} (Ctrl+C to stop)                                  ");

        return lineCount;
    }

    private static long SumCompleted(WorkerStats[] stats)
    {
        long total = 0;
        for (int i = 0; i < stats.Length; i++)
            total += Volatile.Read(ref stats[i].Completed);
        return total;
    }

    private static void RunLinuxWorker(
        uint ifIndex,
        uint preferredQueue,
        uint fallbackQueue,
        string mode,
        uint ringSize,
        uint batchSize,
        byte[] frame,
        ulong quota,
        double workerPps,
        ref WorkerStats stats,
        ManualResetEventSlim startGate)
    {
        int numFrames = (int)(ringSize * 2);
        using var xsk = LinuxXdp.XskSocket.CreateTx(
            ifIndex, preferredQueue, fallbackQueue, ringSize, numFrames, ChunkSize, mode);

        ulong[] freeStack = new ulong[numFrames];
        int freeTop = numFrames;
        for (int i = 0; i < numFrames; i++)
        {
            ulong offset = (ulong)i * ChunkSize;
            freeStack[i] = offset;
            frame.CopyTo(new Span<byte>((void*)(xsk.UmemPtr + (nint)offset), frame.Length));
        }

        stats.BoundQueue = (int)xsk.BoundQueue;
        Volatile.Write(ref stats.Ready, 1);
        startGate.Wait();

        uint mask = xsk.Mask;
        uint txProd = Volatile.Read(ref *xsk.TxProdPtr);
        uint txCons = Volatile.Read(ref *xsk.TxConsPtr);
        uint crCons = Volatile.Read(ref *xsk.CrConsPtr);

        uint frameLen = (uint)frame.Length;
        ulong submitted = 0;
        ulong completedTotal = 0;
        ulong pokes = 0;

        bool rateLimited = workerPps > 0;
        double tokensPerTick = rateLimited ? workerPps / Stopwatch.Frequency : 0;
        double maxBurst = rateLimited ? Math.Clamp(workerPps * 0.005, 1.0, batchSize) : batchSize;
        double tokens = maxBurst;
        long lastTs = rateLimited ? Stopwatch.GetTimestamp() : 0;

        while (_running)
        {
            // 1. Reclaim completed TX frames from Completion Ring
            uint crProd = Volatile.Read(ref *xsk.CrProdPtr);
            uint completed = crProd - crCons;
            if (completed > 0)
            {
                for (uint i = 0; i < completed; i++)
                    freeStack[freeTop++] = xsk.CrDescs[(crCons + i) & mask];

                crCons += completed;
                Volatile.Write(ref *xsk.CrConsPtr, crCons);
                completedTotal += completed;
                Volatile.Write(ref stats.Completed, (long)completedTotal);
            }

            if (quota > 0 && completedTotal >= quota)
                break;

            // 2. Fill TX Ring in batches (paced if --pps is set)
            uint want = Math.Min((uint)freeTop, batchSize);
            if (rateLimited)
            {
                long now = Stopwatch.GetTimestamp();
                tokens += (now - lastTs) * tokensPerTick;
                lastTs = now;
                if (tokens > maxBurst) tokens = maxBurst;

                uint allowed = tokens >= 1.0 ? (uint)tokens : 0u;
                if (allowed < want)
                    want = allowed;
            }

            if (quota > 0)
            {
                ulong remaining = quota - submitted;
                if (remaining < want)
                    want = (uint)remaining;
            }

            uint sentNow = 0;
            if (want > 0)
            {
                uint freeTx = ringSize - (txProd - txCons);
                if (freeTx < want)
                {
                    txCons = Volatile.Read(ref *xsk.TxConsPtr);
                    freeTx = ringSize - (txProd - txCons);
                }

                sentNow = Math.Min(want, freeTx);
                for (uint i = 0; i < sentNow; i++)
                {
                    ref LinuxXdp.XdpDesc d = ref xsk.TxDescs[(txProd + i) & mask];
                    d.Addr = freeStack[--freeTop];
                    d.Len = frameLen;
                    d.Options = 0;
                }

                if (sentNow > 0)
                {
                    txProd += sentNow;
                    Volatile.Write(ref *xsk.TxProdPtr, txProd);
                    submitted += sentNow;
                    Volatile.Write(ref stats.Submitted, (long)submitted);
                    if (rateLimited)
                        tokens -= sentNow;
                }
            }

            // 3. Kick kernel TX only when unconsumed descriptors are waiting in the TX ring
            if ((sentNow > 0 || txProd != Volatile.Read(ref *xsk.TxConsPtr)) && xsk.NeedsWakeup())
            {
                bool sent = xsk.KickTx();
                pokes++;
                Volatile.Write(ref stats.Pokes, (long)pokes);

                if (!sent)
                    Thread.SpinWait(256);
            }
            else if (rateLimited && sentNow == 0 && completed == 0)
            {
                if (workerPps < 2000) Thread.Sleep(1);
                else Thread.SpinWait(64);
            }
        }
    }

    private static void RunWindowsWorker(
        uint ifIndex,
        uint preferredQueue,
        uint fallbackQueue,
        NativeXdp.XskBindFlags bindFlags,
        uint ringSize,
        uint batchSize,
        byte[] frame,
        ulong quota,
        double workerPps,
        ref WorkerStats stats,
        ManualResetEventSlim startGate)
    {
        nint sock = 0;
        nint umemPtr = 0;

        try
        {
            int numFrames = (int)(ringSize * 2);

            sock = NativeXdp.XskCreate();

            ulong umemBytes = (ulong)numFrames * ChunkSize;
            umemPtr = NativeXdp.AllocUmem((nuint)umemBytes);

            var umemReg = new NativeXdp.XskUmemReg
            {
                TotalSize = umemBytes,
                ChunkSize = ChunkSize,
                Headroom = 0,
                Address = umemPtr
            };
            NativeXdp.XskSetSockopt(sock, NativeXdp.XSK_SOCKOPT_UMEM_REG, &umemReg, (uint)sizeof(NativeXdp.XskUmemReg));

            uint rs = ringSize;
            NativeXdp.XskSetSockopt(sock, NativeXdp.XSK_SOCKOPT_RX_FILL_RING_SIZE, &rs, sizeof(uint));
            NativeXdp.XskSetSockopt(sock, NativeXdp.XSK_SOCKOPT_TX_COMPLETION_RING_SIZE, &rs, sizeof(uint));
            NativeXdp.XskSetSockopt(sock, NativeXdp.XSK_SOCKOPT_TX_RING_SIZE, &rs, sizeof(uint));

            uint boundQueue = preferredQueue;
            try
            {
                NativeXdp.XskBind(sock, ifIndex, preferredQueue, bindFlags);
            }
            catch when (preferredQueue != fallbackQueue)
            {
                boundQueue = fallbackQueue;
                NativeXdp.XskBind(sock, ifIndex, fallbackQueue, bindFlags);
            }

            NativeXdp.XskActivate(sock);

            NativeXdp.XskRingInfoSet infoSet = default;
            NativeXdp.XskGetSockopt(sock, NativeXdp.XSK_SOCKOPT_RING_INFO, &infoSet, (uint)sizeof(NativeXdp.XskRingInfoSet));

            XskRing txRing = default;
            XskRing compRing = default;
            txRing.Initialize(in infoSet.Tx);
            compRing.Initialize(in infoSet.Completion);

            ulong[] freeStack = new ulong[numFrames];
            int freeTop = numFrames;
            for (int i = 0; i < numFrames; i++)
            {
                ulong offset = (ulong)i * ChunkSize;
                freeStack[i] = offset;
                frame.CopyTo(new Span<byte>((void*)(umemPtr + (nint)offset), frame.Length));
            }

            stats.BoundQueue = (int)boundQueue;
            Volatile.Write(ref stats.Ready, 1);

            startGate.Wait();

            uint frameLen = (uint)frame.Length;
            ulong submitted = 0;
            ulong completedTotal = 0;
            ulong pokes = 0;

            bool rateLimited = workerPps > 0;
            double tokensPerTick = rateLimited ? workerPps / Stopwatch.Frequency : 0;
            double maxBurst = rateLimited ? Math.Clamp(workerPps * 0.005, 1.0, batchSize) : batchSize;
            double tokens = maxBurst;
            long lastTs = rateLimited ? Stopwatch.GetTimestamp() : 0;

            // Zero-allocation TX hot loop
            while (_running)
            {
                // 1. Drain all completed TX descriptors
                uint compAvail = compRing.ConsumerReserve(ringSize, out uint compIdx);
                if (compAvail > 0)
                {
                    for (uint i = 0; i < compAvail; i++)
                    {
                        ulong* addrPtr = (ulong*)compRing.GetElement(compIdx + i);
                        freeStack[freeTop++] = *addrPtr;
                    }
                    compRing.ConsumerRelease(compAvail);
                    completedTotal += compAvail;
                    Volatile.Write(ref stats.Completed, (long)completedTotal);
                }

                if (quota > 0 && completedTotal >= quota)
                    break;

                // 2. Fill TX ring in batches (paced if --pps is set)
                uint want = Math.Min((uint)freeTop, batchSize);
                if (rateLimited)
                {
                    long now = Stopwatch.GetTimestamp();
                    tokens += (now - lastTs) * tokensPerTick;
                    lastTs = now;
                    if (tokens > maxBurst) tokens = maxBurst;

                    uint allowed = tokens >= 1.0 ? (uint)tokens : 0u;
                    if (allowed < want)
                        want = allowed;
                }

                if (quota > 0)
                {
                    ulong remaining = quota - submitted;
                    if (remaining < want)
                        want = (uint)remaining;
                }

                uint txAvail = 0;
                if (want > 0)
                {
                    txAvail = txRing.ProducerReserve(want, out uint txIdx);
                    for (uint i = 0; i < txAvail; i++)
                    {
                        var desc = (NativeXdp.XskBufferDescriptor*)txRing.GetElement(txIdx + i);
                        desc->AddressAndOffset = freeStack[--freeTop];
                        desc->Length = frameLen;
                        desc->Reserved = 0;
                    }

                    if (txAvail > 0)
                    {
                        txRing.ProducerSubmit(txAvail);
                        submitted += txAvail;
                        Volatile.Write(ref stats.Submitted, (long)submitted);
                        if (rateLimited)
                            tokens -= txAvail;
                    }
                }

                // 3. Poke kernel TX only when requested and new/unconsumed frames exist
                if ((txAvail > 0 || submitted > completedTotal) && txRing.NeedPoke())
                {
                    NativeXdp.XskNotifySocket(sock, NativeXdp.XskNotifyFlags.PokeTx);
                    pokes++;
                    Volatile.Write(ref stats.Pokes, (long)pokes);
                }
                else if (rateLimited && txAvail == 0 && compAvail == 0)
                {
                    if (workerPps < 2000) Thread.Sleep(1);
                    else Thread.SpinWait(64);
                }
            }
        }
        finally
        {
            if (sock != 0) NativeXdp.CloseHandle(sock);
            if (umemPtr != 0) NativeXdp.FreeUmem(umemPtr);
        }
    }

    private static double ParseRate(string raw)
    {
        string s = raw.Trim().Replace("_", "").Replace(",", "");
        if (string.IsNullOrEmpty(s))
            throw new ArgumentException("Invalid --pps value.");

        double mult = 1.0;
        char last = char.ToLowerInvariant(s[^1]);
        if (last == 'k') { mult = 1e3; s = s[..^1]; }
        else if (last == 'm') { mult = 1e6; s = s[..^1]; }
        else if (last == 'g') { mult = 1e9; s = s[..^1]; }

        if (!double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double val) || val < 0)
            throw new ArgumentException($"Invalid --pps value '{raw}'. Examples: 500, 200k, 1.2m");

        return val * mult;
    }

    private static AdapterInfo? ResolveAdapter(List<AdapterInfo> adapters, string? selector, IPAddress dstIp)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return NetworkHelper.FindAdapterForTarget(adapters, dstIp);

        if (uint.TryParse(selector, out uint ifIdx))
            return adapters.FirstOrDefault(a => a.IfIndex == ifIdx);

        return adapters.FirstOrDefault(a =>
            a.Name.Equals(selector, StringComparison.OrdinalIgnoreCase) ||
            a.Description.Contains(selector, StringComparison.OrdinalIgnoreCase));
    }

    private static void PrintAdapters(List<AdapterInfo> adapters)
    {
        Console.WriteLine("Active IPv4 Network Adapters:");
        Console.WriteLine("  IfIndex | Name                 | IPv4            | MAC               | Description");
        Console.WriteLine("  --------+----------------------+-----------------+-------------------+-------------------------");
        foreach (var a in adapters)
        {
            Console.WriteLine($"  {a.IfIndex,7} | {a.Name,-20} | {a.IpAddress,-15} | {NetworkHelper.FormatMac(a.MacAddress)} | {a.Description}");
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            xdp-udp-sender - Cross-platform AF_XDP UDP Packet Generator (Windows xdp.sys & Linux AF_XDP)

            Usage:
              xdp-udp-sender --list
              xdp-udp-sender --dst-ip <ipv4> [options]

            Options:
              --if <IfIndex|Name>       Adapter IfIndex or Name (auto-selected by subnet if omitted)
              --dst-ip <ipv4>           Destination IPv4 address (e.g. 192.168.2.45)
              --dst-port <port>         Destination UDP port (default: 55555)
              --src-port <port>         Base source UDP port (default: 12345)
              --dst-mac <mac>           Destination MAC (auto-resolved via ARP if omitted)
              --payload-size <bytes>    UDP payload size in bytes, 1..1472 (default: 1)
              --pps <rate>              Max total packets/sec, 0 = unlimited (e.g. 500, 200k, 1.2m)
              --count <n>               Total packets to send, 0 = infinite (default: 0)
              --threads <n>             Parallel AF_XDP TX threads/sockets, 1..64 (default: 1)
              --queues <n>              Number of NIC queues to spread threads across (default: 1)
              --queue <id>              Starting NIC TX queue ID (default: 0)
              --ring-size <n>           Ring descriptor count, power of 2 (default: 4096)
              --batch <n>               TX descriptors per batch (default: 512)
              --mode <auto|native|generic>  XDP bind mode (default: auto)
              --per-queue               Show live per-queue dashboard (PPS, wire Mbps, in-flight, pokes/s)
              --no-pad                  Send raw 43-byte frame instead of 60-byte Ethernet minimum

            Examples:
              xdp-udp-sender --dst-ip 192.168.2.45 --dst-port 55555 --payload-size 1 --threads 4 --queues 4 --per-queue
              xdp-udp-sender --dst-ip 192.168.2.45 --dst-port 55555 --pps 200k --threads 4 --queues 4 --per-queue
            """);
    }
}
