using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using HidSharp;
using HidSharp.Reports;

namespace CellHub.Infrastructure.Hardware;

/// <summary>
/// 基于 HidSharp 的非独占共享 USB HID 读写通道（不抢占原厂外设驱动）
/// </summary>
public sealed class HidTransport : IHidTransport
{
    public IReadOnlyList<HidDeviceDescriptor> EnumerateDevices(int? vendorId = null, int? productId = null)
    {
        var results = new List<HidDeviceDescriptor>();
        IEnumerable<HidDevice> devices;

        try
        {
            devices = DeviceList.Local.GetHidDevices(vendorId, productId);
        }
        catch
        {
            return results;
        }

        foreach (var dev in devices)
        {
            try
            {
                var (usagePage, usage) = TryGetTopLevelUsage(dev);
                var productName = SafeRead(() => dev.GetProductName(), string.Empty);
                var manufacturer = SafeRead(() => dev.GetManufacturer(), string.Empty);
                var maxIn = SafeRead(() => dev.GetMaxInputReportLength(), 0);
                var maxOut = SafeRead(() => dev.GetMaxOutputReportLength(), 0);
                var maxFeat = SafeRead(() => dev.GetMaxFeatureReportLength(), 0);

                var (canOpen, openError) = ProbeOpenability(dev, usagePage, usage);

                results.Add(new HidDeviceDescriptor
                {
                    DevicePath = dev.DevicePath,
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
                });
            }
            catch
            {
                // 跳过枚举瞬间被拔出的异常设备
            }
        }

        return results;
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

                return ReadMatchingPacket(stream, device.GetMaxInputReportLength(), expectedPrefix, maxReadAttempts, cancellationToken);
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
                return ReadMatchingPacket(stream, device.GetMaxInputReportLength(), expectedPrefix, maxReadAttempts, cancellationToken);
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
        CancellationToken cancellationToken)
    {
        if (maxInputLen <= 0)
        {
            return null;
        }

        var buffer = new byte[maxInputLen];
        var attempts = Math.Clamp(maxAttempts, 1, 32);

        for (var i = 0; i < attempts; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
        return DeviceList.Local.GetHidDevices()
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
