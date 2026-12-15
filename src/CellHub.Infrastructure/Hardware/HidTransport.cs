using System.Collections.Concurrent;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using HidSharp;
using HidSharp.Reports;

namespace CellHub.Infrastructure.Hardware;

/// <summary>
/// 基于 HidSharp 的非独占共享 USB HID 读写通道（不抢占原厂外设驱动）
/// - 内置 USB 字符串描述符内存缓存与 150ms 慢设备熔断，防止休眠无线接收器拖慢全机扫描（单接口 5s 内核超时）
/// </summary>
public sealed class HidTransport : IHidTransport
{
    private const int StringReadTimeoutMs = 150;
    private static readonly TimeSpan SlowDeviceCooldown = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, (string ProductName, string Manufacturer)> _stringCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _slowVidPidCooldownUntil = new(StringComparer.OrdinalIgnoreCase);

    // 同一轮的并行驱动共享原始列表。接口探测仍按厂商筛选，避免打开无关设备。
    private static readonly AsyncLocal<Scan?> CurrentScan = new();

    private sealed class Scan : IDisposable
    {
        private readonly Scan? _previous = CurrentScan.Value;
        internal readonly Lazy<HidDevice[]> Devices = new(() => DeviceList.Local.GetHidDevices().ToArray());
        internal readonly Lazy<ILookup<int, HidDevice>> Index;
        internal Scan() => Index = new(() => Devices.Value.ToLookup(d => d.VendorID));
        internal readonly ConcurrentDictionary<string, Lazy<HidDeviceDescriptor>> Descriptors = new(StringComparer.OrdinalIgnoreCase);
        public void Dispose() => CurrentScan.Value = _previous;
    }

    public static IDisposable BeginScan() => CurrentScan.Value = new Scan();

    internal static IEnumerable<HidDevice> GetDevices(int? vendorId = null, int? productId = null)
    {
        if (CurrentScan.Value is not { } scan)
            return DeviceList.Local.GetHidDevices(vendorId, productId);

        var devices = vendorId.HasValue ? scan.Index.Value[vendorId.Value] : scan.Devices.Value;
        return productId.HasValue ? devices.Where(d => d.ProductID == productId) : devices;
    }

    public static bool IsPresent(int vid, IReadOnlyCollection<int> pids)
    {
        return GetDevices(vid).Any(d => pids.Count == 0 || pids.Contains(d.ProductID));
    }

    public IReadOnlyList<HidDeviceDescriptor> EnumerateDevices(int? vendorId = null, int? productId = null)
    {
        var results = new List<HidDeviceDescriptor>();
        IEnumerable<HidDevice> devices;

        try
        {
            devices = GetDevices(vendorId, productId).ToArray();
        }
        catch
        {
            return results;
        }

        foreach (var dev in devices)
        {
            try
            {
                var scan = CurrentScan.Value;
                results.Add(scan is null ? Describe(dev) : scan.Descriptors.GetOrAdd(dev.DevicePath,
                    _ => new Lazy<HidDeviceDescriptor>(() => Describe(dev))).Value);
            }
            catch
            {
                // 跳过枚举瞬间被拔出的异常设备
            }
        }

        return results;
    }

    private HidDeviceDescriptor Describe(HidDevice dev)
    {
        var (usagePage, usage) = TryGetTopLevelUsage(dev);
        var maxIn = SafeRead(() => dev.GetMaxInputReportLength(), 0);
        var maxOut = SafeRead(() => dev.GetMaxOutputReportLength(), 0);
        var maxFeat = SafeRead(() => dev.GetMaxFeatureReportLength(), 0);

        // 必须先探测可共享打开性，再读取 USB 字符串描述符，避免休眠设备的慢字符串请求阻塞内核 CreateFile 队列
        var (canOpen, openError) = ProbeOpenability(dev, usagePage, usage);
        var (productName, manufacturer) = ReadDeviceStringsFast(dev);

        return new HidDeviceDescriptor
        {
            DevicePath = dev.DevicePath,
            ContainerId = DeviceContainer.FromHid(dev.DevicePath),
            VendorId = dev.VendorID,
            ProductId = dev.ProductID,
            ProductName = productName,
            Manufacturer = manufacturer,
            UsagePage = usagePage,
            Usage = usage,
            MaxInputReportLength = maxIn,
            MaxOutputReportLength = maxOut,
            MaxFeatureReportLength = maxFeat,
            CanOpenShared = canOpen,
            OpenError = openError
        };
    }

    /// <summary>
    /// 带缓存与 150ms 硬超时熔断的 USB 字符串读取：
    /// 正常设备约 1~5ms 读出后即缓存；休眠接收器（如关机手柄的 2.4G 接收器）按 VID:PID 整组熔断，绝不触发多接口 5s 级联卡顿
    /// </summary>
    private (string ProductName, string Manufacturer) ReadDeviceStringsFast(HidDevice dev)
    {
        var path = dev.DevicePath;
        if (_stringCache.TryGetValue(path, out var cached))
        {
            return cached;
        }

        var vidPidKey = $"{dev.VendorID:X4}:{dev.ProductID:X4}";
        var now = DateTimeOffset.UtcNow;
        if (_slowVidPidCooldownUntil.TryGetValue(vidPidKey, out var until) && now < until)
        {
            return (string.Empty, string.Empty);
        }

        var prodTask = Task.Run(() => SafeRead(() => dev.GetProductName(), string.Empty));
        if (!prodTask.Wait(StringReadTimeoutMs))
        {
            // 该设备字符串描述符响应超时（典型为无线外设已关机/休眠），整组 VID:PID 冷却 5 分钟且不再发 GetManufacturer 请求
            _slowVidPidCooldownUntil[vidPidKey] = now + SlowDeviceCooldown;
            return (string.Empty, string.Empty);
        }

        var prod = prodTask.Result;
        var mfg = string.Empty;
        if (!string.IsNullOrWhiteSpace(prod))
        {
            var mfgTask = Task.Run(() => SafeRead(() => dev.GetManufacturer(), string.Empty));
            if (mfgTask.Wait(StringReadTimeoutMs))
            {
                mfg = mfgTask.Result;
            }
        }

        var res = (prod, mfg);
        if (!string.IsNullOrWhiteSpace(prod) || !string.IsNullOrWhiteSpace(mfg))
        {
            _stringCache[path] = res;
        }

        return res;
    }

    public Task<byte[]?> SendOutputAndReadAsync(
        string devicePath,
        byte[] payload,
        int timeoutMs = 500,
        byte[]? expectedPrefix = null,
        int maxReadAttempts = 8,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<byte[]?>(() =>
        {
            var device = FindByPath(devicePath);
            if (device is null)
            {
                return null;
            }

            if (!TryOpenShared(device, out var stream) || stream is null)
            {
                return null;
            }

            using (stream)
            {
                stream.ReadTimeout = Math.Clamp(timeoutMs, 100, 10000);
                stream.WriteTimeout = Math.Clamp(timeoutMs, 100, 5000);

                var outLen = Math.Max(device.GetMaxOutputReportLength(), payload.Length);
                var writeBuf = new byte[outLen];
                Array.Copy(payload, writeBuf, Math.Min(payload.Length, outLen));

                stream.Write(writeBuf, 0, writeBuf.Length);

                return ReadMatchingPacket(stream, device.GetMaxInputReportLength(), expectedPrefix, maxReadAttempts, stream.ReadTimeout, cancellationToken);
            }
        }, cancellationToken);
    }

    public Task<byte[]?> ReadInputAsync(
        string devicePath,
        int timeoutMs = 500,
        byte[]? expectedPrefix = null,
        int maxReadAttempts = 8,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<byte[]?>(() =>
        {
            var device = FindByPath(devicePath);
            if (device is null)
            {
                return null;
            }

            if (!TryOpenShared(device, out var stream) || stream is null)
            {
                return null;
            }

            using (stream)
            {
                stream.ReadTimeout = Math.Clamp(timeoutMs, 100, 10000);
                return ReadMatchingPacket(stream, device.GetMaxInputReportLength(), expectedPrefix, maxReadAttempts, stream.ReadTimeout, cancellationToken);
            }
        }, cancellationToken);
    }

    public Task<byte[]?> GetFeatureReportAsync(
        string devicePath,
        byte reportId,
        int reportLength,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<byte[]?>(() =>
        {
            var device = FindByPath(devicePath);
            if (device is null)
            {
                return null;
            }

            if (!TryOpenShared(device, out var stream) || stream is null)
            {
                return null;
            }

            using (stream)
            {
                var len = reportLength > 0 ? reportLength : device.GetMaxFeatureReportLength();
                if (len <= 0)
                {
                    return null;
                }

                var buffer = new byte[len];
                buffer[0] = reportId;
                stream.GetFeature(buffer);
                return buffer;
            }
        }, cancellationToken);
    }

    public Task<byte[]?> SetAndGetFeatureReportAsync(
        string devicePath,
        byte[] setPayload,
        byte getReportId,
        int getReportLength,
        int delayMs = 40,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<byte[]?>(() =>
        {
            var device = FindByPath(devicePath);
            if (device is null)
            {
                return null;
            }

            if (!TryOpenShared(device, out var stream) || stream is null)
            {
                return null;
            }

            using (stream)
            {
                var maxFeat = device.GetMaxFeatureReportLength();
                var setLen = Math.Max(maxFeat, setPayload.Length);
                if (setLen <= 0)
                {
                    return null;
                }

                var setBuf = new byte[setLen];
                Array.Copy(setPayload, setBuf, Math.Min(setPayload.Length, setLen));
                stream.SetFeature(setBuf);

                if (delayMs > 0)
                {
                    cancellationToken.WaitHandle.WaitOne(delayMs);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var getLen = getReportLength > 0 ? getReportLength : maxFeat;
                if (getLen <= 0)
                {
                    return null;
                }

                var getBuf = new byte[getLen];
                getBuf[0] = getReportId;
                stream.GetFeature(getBuf);
                return getBuf;
            }
        }, cancellationToken);
    }

    private static byte[]? ReadMatchingPacket(
        HidStream stream,
        int maxInputLen,
        byte[]? expectedPrefix,
        int maxAttempts,
        int totalTimeoutMs,
        CancellationToken cancellationToken)
    {
        if (maxInputLen <= 0)
        {
            return null;
        }

        var buffer = new byte[maxInputLen];
        var attempts = Math.Clamp(maxAttempts, 1, 32);
        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Clamp(totalTimeoutMs, 100, 10000));

        for (var i = 0; i < attempts; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingMs = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remainingMs <= 0)
            {
                return null;
            }

            stream.ReadTimeout = Math.Clamp(remainingMs, 50, 10000);
            try
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    continue;
                }

                if (MatchesPrefix(buffer, read, expectedPrefix))
                {
                    var copy = new byte[read];
                    Array.Copy(buffer, copy, read);
                    return copy;
                }
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        return null;
    }

    private static bool MatchesPrefix(byte[] buffer, int length, byte[]? expectedPrefix)
    {
        if (expectedPrefix is null || expectedPrefix.Length == 0)
        {
            return true;
        }

        if (length < expectedPrefix.Length)
        {
            return false;
        }

        for (var i = 0; i < expectedPrefix.Length; i++)
        {
            if (buffer[i] != expectedPrefix[i])
            {
                return false;
            }
        }

        return true;
    }

    private static HidDevice? FindByPath(string devicePath)
    {
        return GetDevices()
            .FirstOrDefault(d => string.Equals(d.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryOpenShared(HidDevice device, out HidStream? stream)
    {
        var config = new OpenConfiguration();
        config.SetOption(OpenOption.Exclusive, false);
        config.SetOption(OpenOption.Priority, OpenPriority.Normal);
        return device.TryOpen(config, out stream);
    }

    private static (bool CanOpen, string? Error) ProbeOpenability(HidDevice device, int usagePage, int usage)
    {
        // 避免主动打开系统标准键鼠独占输入端点，降低干扰
        if (usagePage == 0x01 && (usage == 0x02 || usage == 0x06))
        {
            return (false, "系统键鼠标准输入接口（默认跳过以避免独占冲突）");
        }

        try
        {
            if (TryOpenShared(device, out var stream) && stream is not null)
            {
                stream.Dispose();
                return (true, null);
            }

            return (false, "无法共享打开（可能被系统或原厂驱动独占）");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static (int UsagePage, int Usage) TryGetTopLevelUsage(HidDevice device)
    {
        try
        {
            var descriptor = device.GetReportDescriptor();
            var top = descriptor.DeviceItems.FirstOrDefault();
            if (top is not null)
            {
                var rawUsage = top.Usages.GetAllValues().FirstOrDefault();
                if (rawUsage != 0)
                {
                    var usagePage = (int)((rawUsage >> 16) & 0xFFFF);
                    var usage = (int)(rawUsage & 0xFFFF);
                    return (usagePage, usage);
                }
            }
        }
        catch
        {
            // 部分系统独占 HID 设备无法读取 ReportDescriptor
        }

        return (0, 0);
    }

    private static T SafeRead<T>(Func<T> getter, T fallback)
    {
        try
        {
            return getter();
        }
        catch
        {
            return fallback;
        }
    }
}
