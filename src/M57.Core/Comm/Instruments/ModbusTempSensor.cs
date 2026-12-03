using System.IO.Ports;

namespace M57.Core.Comm.Instruments;

/// <summary>一次双路温箱/机柜串口温度读数（单位：℃，缺测或通信失败为 null）。</summary>
public sealed record TempSensorReading(double? ChamberTempC, double? CabinetTempC);

/// <summary>
/// RS485 Modbus RTU 温度变送器读取器（默认 COM31 @ 9600 8N1，FC03 读单寄存器 0x0001，比例 0.1 ℃）：
/// <list type="bullet">
/// <item>Slave 2 → 温箱温度（Chamber Temp.）</item>
/// <item>Slave 1 → 机柜/环境温度（Cabinet / Ambient Temp.）</item>
/// </list>
/// 每次轮询使用短串口会话，读取完毕立即释放句柄，避免长时间锁死串口。
/// </summary>
public static class ModbusTempSensor
{
    private static readonly object SerialGate = new();

    /// <summary>计算 Modbus RTU CRC16（多项式 0xA001，低字节在前）。</summary>
    public static ushort ComputeCrc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        for (var i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
        }
        return crc;
    }

    /// <summary>构造 Modbus RTU 读单个保持寄存器（FC=0x03, count=1）的 8 字节请求帧。</summary>
    public static byte[] BuildReadHoldingRegisterFrame(byte slaveId, ushort registerAddress)
    {
        var frame = new byte[8];
        frame[0] = slaveId;
        frame[1] = 0x03;
        frame[2] = (byte)(registerAddress >> 8);
        frame[3] = (byte)(registerAddress & 0xFF);
        frame[4] = 0x00;
        frame[5] = 0x01;
        var crc = ComputeCrc16(frame.AsSpan(0, 6));
        frame[6] = (byte)(crc & 0xFF);
        frame[7] = (byte)(crc >> 8);
        return frame;
    }

    /// <summary>解析 7 字节单寄存器响应帧，校验从站号、功能码 0x03、字节数 2 与 CRC16，返回有符号 16 位原始值。</summary>
    public static bool TryParseSingleRegisterResponse(ReadOnlySpan<byte> frame, byte expectedSlaveId, out short rawValue)
    {
        rawValue = 0;
        if (frame.Length < 7) return false;
        if (frame[0] != expectedSlaveId || frame[1] != 0x03 || frame[2] != 0x02) return false;
        var expectedCrc = ComputeCrc16(frame.Slice(0, 5));
        var actualCrc = (ushort)(frame[5] | (frame[6] << 8));
        if (expectedCrc != actualCrc) return false;
        rawValue = (short)((frame[3] << 8) | frame[4]);
        return true;
    }

    /// <summary>按 0.1 ℃ 比例换算寄存器有符号值并叠加校准偏移，过滤明显越界的脏数据。</summary>
    public static double? ConvertToTemperatureC(short rawValue, double offsetC = 0.0)
    {
        var value = Math.Round(rawValue / 10.0 + offsetC, 1);
        return value is >= -100.0 and <= 250.0 ? value : null;
    }

    /// <summary>读取温箱（Chamber）与机柜（Cabinet）两路实时温度；端口不存在、被占用或超时返回 null。</summary>
    public static TempSensorReading ReadDualTemperatures(
        string? portName,
        int chamberSlaveId = 2,
        int cabinetSlaveId = 1,
        ushort registerAddress = 1,
        double offsetC = 0.0,
        int baudRate = 9600,
        int timeoutMs = 250)
    {
        if (string.IsNullOrWhiteSpace(portName))
            return new TempSensorReading(null, null);

        var port = portName.Trim();
        lock (SerialGate)
        {
            try
            {
                using var serial = new SerialPort(port, baudRate > 0 ? baudRate : 9600, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout = timeoutMs,
                    WriteTimeout = timeoutMs,
                };
                serial.Open();

                double? chamber = chamberSlaveId is >= 1 and <= 247
                    ? ReadSingleTemperature(serial, (byte)chamberSlaveId, registerAddress, offsetC, timeoutMs)
                    : null;
                double? cabinet = cabinetSlaveId is >= 1 and <= 247
                    ? ReadSingleTemperature(serial, (byte)cabinetSlaveId, registerAddress, offsetC, timeoutMs)
                    : null;

                return new TempSensorReading(chamber, cabinet);
            }
            catch
            {
                return new TempSensorReading(null, null);
            }
        }
    }

    private static double? ReadSingleTemperature(SerialPort serial, byte slaveId, ushort registerAddress, double offsetC, int timeoutMs)
    {
        try
        {
            var req = BuildReadHoldingRegisterFrame(slaveId, registerAddress);
            serial.DiscardInBuffer();
            serial.Write(req, 0, req.Length);

            var buf = new byte[16];
            var total = 0;
            var deadline = Environment.TickCount64 + Math.Max(100, timeoutMs);
            while (total < 7 && Environment.TickCount64 < deadline)
            {
                var avail = serial.BytesToRead;
                if (avail > 0)
                {
                    var toRead = Math.Min(avail, buf.Length - total);
                    var n = serial.Read(buf, total, toRead);
                    if (n > 0) total += n;
                }
                else
                {
                    Thread.Sleep(15);
                }
            }
            if (total < 7) return null;
            return TryParseSingleRegisterResponse(buf.AsSpan(0, total), slaveId, out var raw)
                ? ConvertToTemperatureC(raw, offsetC)
                : null;
        }
        catch
        {
            return null;
        }
    }
}
