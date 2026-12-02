using System.Buffers.Binary;
using System.Text;

internal static class ParserChecks
{
    public static void Run()
    {
        var now = DateTimeOffset.UtcNow;
        byte[] Fixture(bool modern = false)
        {
            int sensorSize = modern ? 392 : 264, readingSize = modern ? 460 : 316;
            int readingOffset = 48 + sensorSize;
            var bytes = new byte[readingOffset + readingSize];
            void Put(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
            Encoding.ASCII.GetBytes("HWiS").CopyTo(bytes, 0); Put(4, modern ? 2u : 1u); Put(8, 1);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(12), now.ToUnixTimeSeconds());
            Put(20, 48); Put(24, (uint)sensorSize); Put(28, 1); Put(32, (uint)readingOffset); Put(36, (uint)readingSize); Put(40, 1); Put(44, 2000);
            Put(48, 1234); Put(readingOffset, 1); Put(readingOffset + 8, 99);
            Encoding.ASCII.GetBytes("CPU [#0]: Fixture: DTS").CopyTo(bytes, 56);
            Encoding.ASCII.GetBytes("CPU Package").CopyTo(bytes, readingOffset + 12);
            Encoding.Latin1.GetBytes("°C").CopyTo(bytes, readingOffset + 268);
            BitConverter.GetBytes(57d).CopyTo(bytes, readingOffset + 284);
            return bytes;
        }
        var valid = HwInfo.Parse(Fixture(), now);
        if (valid.Readings.Single() is not { Value: 57, Label: "CPU Package", SensorId: 1234, ReadingId: 99 })
            throw new Exception("Failed to decode the reference fixture.");
        var modern = Fixture(true);
        if (HwInfo.Parse(modern, now).Readings.Single().Value != 57 || HwInfo.PayloadLength(modern, 22532096) != modern.Length)
            throw new Exception("Failed to read a version 2 payload within a larger reserved mapping.");
        Reject(Fixture()[..30], now);
        var damaged = Fixture(); damaged[0] = 0; Reject(damaged, now);
        damaged = Fixture(); BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(40), uint.MaxValue); Reject(damaged, now);
        damaged = Fixture(); BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(316), 3); Reject(damaged, now);
        damaged = Fixture(); BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(36), 4); Reject(damaged, now);
        damaged = Fixture(); BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(32), 48); Reject(damaged, now);
        damaged = Fixture(); BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(4), 3); Reject(damaged, now);
        damaged = Fixture(); BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(44), 0); Reject(damaged, now);
        Reject(Fixture(), now.AddMinutes(1));
        var offset = Analysis.Calculate([(40, 50), (50, 60), (60, 70)], false);
        if (offset.Correlation != 1 || offset.Bias != -10 || offset.WithinTolerancePercent != 0)
            throw new Exception("A correlated sensor with the wrong offset must not pass accuracy checks.");
        var fans = Analysis.Calculate([(2000, 2050), (3000, 3100)], true);
        if (fans.WithinTolerancePercent != 100) throw new Exception("Fan tolerance comparison is incorrect.");
        Console.WriteLine("PASS: HWiNFO reference decoding, truncation, signature, bounds, invalid indices and stale-data rejection");
        Console.WriteLine("PASS: agreement analysis distinguishes correlation from accuracy");
    }
    static void Reject(byte[] bytes, DateTimeOffset now)
    {
        try { HwInfo.Parse(bytes, now); }
        catch (InvalidDataException) { return; }
        throw new Exception("Malformed or stale sensor data was accepted.");
    }
}
