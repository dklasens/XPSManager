using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Security.AccessControl;
using System.Text;

internal sealed record ReferenceReading(uint SensorId, uint Instance, uint ReadingId, uint Type, string Group, string Label, string Unit, double? Value);
internal sealed record ReferenceSnapshot(DateTimeOffset At, long PollTime, uint PeriodMs, double ReadMs, ReferenceReading[] Readings);

internal static class HwInfo
{
    const string MapName = @"Global\HWiNFO_SENS_SM2";
    const string MutexName = @"Global\HWiNFO_SM2_MUTEX";
    const uint Signature = 0x53695748; // The bytes "HWiS", interpreted little-endian.
    const int MaximumBytes = 16 * 1024 * 1024;

    public static ReferenceSnapshot Read()
    {
        var watch = Stopwatch.StartNew();
        using var map = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
        using var mutex = MutexAcl.OpenExisting(MutexName, MutexRights.Synchronize | MutexRights.Modify);
        bool owned = false;
        try
        {
            try { owned = mutex.WaitOne(100); } catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw new IOException("HWiNFO shared-memory mutex is busy.");
            using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (view.Capacity < 48) throw new InvalidDataException("Truncated HWiNFO mapping.");
            var header = new byte[48];
            view.ReadArray(0, header, 0, header.Length);
            // HWiNFO 8.54 reserves about 22 MB, while its populated sections are much
            // smaller. Bound and copy the declared payload, not the reserved capacity.
            var bytes = new byte[PayloadLength(header, view.Capacity)];
            view.ReadArray(0, bytes, 0, bytes.Length);
            return Parse(bytes, DateTimeOffset.UtcNow) with { ReadMs = watch.Elapsed.TotalMilliseconds };
        }
        finally { if (owned) mutex.ReleaseMutex(); }
    }

    internal static int PayloadLength(byte[] header, long capacity)
    {
        if (header.Length < 48 || capacity < 48) throw new InvalidDataException("Truncated HWiNFO header.");
        uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(offset, 4));
        if (U32(0) != Signature || U32(4) is not (1 or 2) || U32(8) > 1)
            throw new InvalidDataException("HWiNFO is inactive or has an unsupported layout.");
        ulong End(uint offset, uint stride, uint count, uint minimum)
        {
            ulong end = (ulong)offset + (ulong)stride * count;
            if (offset < 48 || stride < minimum || stride > 8192 || count > 10000 ||
                end > (ulong)capacity || end > MaximumBytes)
                throw new InvalidDataException("Invalid HWiNFO section bounds.");
            return end;
        }
        ulong sensorEnd = End(U32(20), U32(24), U32(28), U32(4) == 2 ? 392u : 264u);
        ulong readingEnd = End(U32(32), U32(36), U32(40), U32(4) == 2 ? 460u : 316u);
        if (U32(28) > 0 && U32(40) > 0 && U32(20) < readingEnd && U32(32) < sensorEnd)
            throw new InvalidDataException("Overlapping HWiNFO sections.");
        return checked((int)Math.Max(sensorEnd, readingEnd));
    }

    internal static ReferenceSnapshot Parse(byte[] bytes, DateTimeOffset now)
    {
        _ = PayloadLength(bytes, bytes.Length);
        uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
        var poll = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(12, 8));
        var period = U32(8) >= 1 ? U32(44) : 2000;
        if (period is < 1 or > 60000) throw new InvalidDataException("Invalid HWiNFO polling period.");
        var age = now.ToUnixTimeSeconds() - poll;
        if (age < -5 || age > Math.Max(10, period / 1000 * 3)) throw new InvalidDataException("HWiNFO reference is stale.");
        uint sensorOffset = U32(20), sensorSize = U32(24), sensors = U32(28);
        uint readingOffset = U32(32), readingSize = U32(36), readings = U32(40);
        string TextAt(int offset, int length)
        {
            var span = bytes.AsSpan(offset, length);
            int end = span.IndexOf((byte)0);
            return Encoding.Latin1.GetString(end >= 0 ? span[..end] : span);
        }
        var result = new List<ReferenceReading>();
        for (uint i = 0; i < readings; i++)
        {
            int r = checked((int)(readingOffset + readingSize * i));
            uint type = U32(r), sensor = U32(r + 4);
            if (sensor >= sensors) throw new InvalidDataException("Invalid HWiNFO sensor index.");
            if (type is not (1 or 3)) continue; // Only temperatures and fans, not machine inventory.
            int s = checked((int)(sensorOffset + sensorSize * sensor));
            string group = TextAt(s + 8, 128), label = TextAt(r + 12, 128), unit = TextAt(r + 268, 16);
            var value = BitConverter.ToDouble(bytes, r + 284);
            result.Add(new(U32(s), U32(s + 4), U32(r + 8), type, group, label, unit, double.IsFinite(value) ? value : null));
        }
        return new(now, poll, period, 0, result.ToArray());
    }
}
