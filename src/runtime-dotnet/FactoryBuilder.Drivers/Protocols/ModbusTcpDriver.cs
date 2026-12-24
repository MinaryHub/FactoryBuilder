using System.Buffers.Binary;
using System.Net.Sockets;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.Drivers.Protocols;

/// <summary>
/// Standard Modbus Application Protocol v1.1b over TCP/IP (MBAP 7-byte header + PDU).
/// </summary>
public static class ModbusTcpCodec
{
    public static byte[] BuildWriteMultipleCoilsFrame(ushort txId, byte unitId, ushort startAddress, ushort bitCount, ulong coilMask)
    {
        var byteCount = (byte)((bitCount + 7) / 8);
        var pduLen = 6 + byteCount; // FC(1) + StartAddr(2) + Qty(2) + ByteCount(1) + Data(N)
        var frame = new byte[6 + 1 + pduLen];

        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0x0000); // Protocol ID = 0
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)(1 + pduLen));
        frame[6] = unitId;
        frame[7] = 0x0F; // FC 15: Write Multiple Coils
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(8, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10, 2), bitCount);
        frame[12] = byteCount;

        for (var i = 0; i < byteCount; i++)
        {
            frame[13 + i] = (byte)((coilMask >> (i * 8)) & 0xFF);
        }
        return frame;
    }

    public static byte[] BuildReadDiscreteInputsFrame(ushort txId, byte unitId, ushort startAddress, ushort inputCount)
    {
        var frame = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0x0000);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), 6);
        frame[6] = unitId;
        frame[7] = 0x02; // FC 02: Read Discrete Inputs
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(8, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10, 2), inputCount);
        return frame;
    }

    public static byte[] SimulateSlaveResponse(ReadOnlySpan<byte> request, ulong simulatedDiMask)
    {
        var txId = BinaryPrimitives.ReadUInt16BigEndian(request[..2]);
        var unitId = request[6];
        var fc = request[7];

        if (fc == 0x0F)
        {
            // Echo startAddress(2) + quantity(2)
            var resp = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), txId);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), 6);
            resp[6] = unitId;
            resp[7] = 0x0F;
            request.Slice(8, 4).CopyTo(resp.AsSpan(8, 4));
            return resp;
        }

        if (fc == 0x02)
        {
            var qty = BinaryPrimitives.ReadUInt16BigEndian(request.Slice(10, 2));
            var byteCount = (byte)((qty + 7) / 8);
            var resp = new byte[9 + byteCount];
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), txId);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), (ushort)(3 + byteCount));
            resp[6] = unitId;
            resp[7] = 0x02;
            resp[8] = byteCount;
            for (var i = 0; i < byteCount; i++)
            {
                resp[9 + i] = (byte)((simulatedDiMask >> (i * 8)) & 0xFF);
            }
            return resp;
        }

        return [];
    }

    public static bool TryParseDiscreteInputsResponse(ReadOnlySpan<byte> response, out ulong mask)
    {
        mask = 0;
        if (response.Length < 9 || response[7] != 0x02) return false;
        var byteCount = response[8];
        if (response.Length < 9 + byteCount) return false;
        for (var i = 0; i < byteCount && i < 8; i++)
        {
            mask |= (ulong)response[9 + i] << (i * 8);
        }
        return true;
    }
}

public sealed class ModbusTcpFieldDriver : IFieldDriverPlugin, IRealIoDriver, IRealRegisterAccess
{
    private ModbusTcpIoClient? _io;

    private ushort _txSeq;
    private long _txFrames;
    private long _rxFrames;
    private long _errors;
    private string _status = "Ready";
    private string _lastHex = "";
    private string _lastActivity = "Initialized";

    public FieldDriverSpec Spec { get; }

    public ModbusTcpFieldDriver(FieldDriverSpec spec)
    {
        Spec = spec;
        _status = spec.Enabled ? (spec.UseLoopbackSimulation ? "LoopbackActive" : "Standby") : "Disabled";
    }

    public void SyncCycle(EquipmentRuntimeContext ctx)
    {
        if (!Spec.Enabled) return;

        var doMask = ctx.Bus.ReadDoMask();
        var txFrame = ModbusTcpCodec.BuildWriteMultipleCoilsFrame(++_txSeq, 1, 0, 16, doMask);
        _txFrames++;
        _lastHex = Convert.ToHexString(txFrame);

        if (Spec.UseLoopbackSimulation)
        {
            var rxFrame = ModbusTcpCodec.SimulateSlaveResponse(txFrame, ctx.Bus.ReadDiMask());
            if (rxFrame.Length >= 12 && rxFrame[7] == 0x0F)
            {
                _rxFrames++;
                _status = "LoopbackActive";
                _lastActivity = $"FC0F Coils[0..15]=0x{doMask & 0xFFFF:X4} synced";
            }
            return;
        }

        // 실장비 모드: 통신은 ModbusTcpIoClient 전용 스레드가 한다. 제어 스캔에서는 네트워크를 기다리지 않는다.
        // (예전에는 매 주기 TCP 연결을 새로 열고 최대 80ms를 기다렸다.)
        if (_io is null)
        {
            _status = "NotMapped";
            _lastActivity = "실장비 모드가 아니거나 이 드라이버에 매핑된 I/O가 없습니다.";
            return;
        }
        _txFrames = _io.TxFrames;
        _rxFrames = _io.RxFrames;
        _errors = _io.Errors;
        _status = _io.Status;
        _lastActivity = _io.Status == "Connected"
            ? $"입력 {_io.InputBindings.Count}점 읽기 · 출력 쓰기 정상"
            : $"통신 끊김: {_io.LastError}";
    }

    // ---- IRealIoDriver ----
    public string DriverId => Spec.Id;

    public IReadOnlyList<string> ConfigureRealIo(EquipmentProject project)
    {
        StopRealIo();
        var problems = new List<string>();
        if (!Spec.Enabled || Spec.UseLoopbackSimulation) return problems;
        var points = project.IoPoints;

        var bindings = new List<ModbusIoBinding>();
        var analogs = new List<ModbusAnalogBinding>();
        foreach (var p in points.Where(p => string.Equals(p.DriverId, Spec.Id, StringComparison.OrdinalIgnoreCase)))
        {
            if (p.Direction is "DI" or "DO")
            {
                if (!ModbusAddress.TryParse(p.Address, out var addr))
                {
                    problems.Add($"{p.Id}: Modbus 주소 '{p.Address}'를 읽을 수 없습니다 (예: DI:0, COIL:0).");
                    continue;
                }
                var isInput = p.Direction == "DI";
                if (!isInput && addr.Area != ModbusArea.Coil)
                {
                    problems.Add($"{p.Id}: 출력(DO)은 COIL 주소만 쓸 수 있습니다.");
                    continue;
                }
                bindings.Add(new ModbusIoBinding(p.Channel, isInput, addr));
            }
            else if (p.Direction is "AI" or "AO")
            {
                if (!ModbusRegisterAddress.TryParse(p.Address, out var regAddr))
                {
                    problems.Add($"{p.Id}: 아날로그 Modbus 주소 '{p.Address}'를 읽을 수 없습니다 (예: IR:0, HR:10).");
                    continue;
                }
                var isInput = p.Direction == "AI";
                if (!isInput && regAddr.Area != ModbusRegisterArea.Holding)
                {
                    problems.Add($"{p.Id}: 아날로그 출력(AO)은 보유 레지스터(HR) 주소만 쓸 수 있습니다.");
                    continue;
                }
                analogs.Add(new ModbusAnalogBinding(p.Channel, isInput, regAddr, p.Scale, p.Offset));
            }
        }
        // PLC 위치결정 축의 목표·현재 위치 레지스터
        var registers = new List<ModbusRegisterBinding>();
        foreach (var ax in project.Axes.Where(a => a.Motion is not null && string.Equals(a.Motion.DriverId, Spec.Id, StringComparison.OrdinalIgnoreCase)))
        {
            var m = ax.Motion!;
            var lowFirst = !string.Equals(m.WordOrder, "HighLow", StringComparison.OrdinalIgnoreCase);
            if (ModbusRegisterAddress.TryParse(m.TargetPosRegister, out var tgt) && tgt.Area == ModbusRegisterArea.Holding)
                registers.Add(new ModbusRegisterBinding($"axis:{ax.Id}:target", tgt, IsWrite: true, lowFirst));
            else problems.Add($"{ax.Id}: 목표 위치 레지스터 '{m.TargetPosRegister}'가 올바르지 않습니다 (보유 레지스터 HR:번호).");
            if (!string.IsNullOrWhiteSpace(m.TargetVelRegister))
            {
                if (ModbusRegisterAddress.TryParse(m.TargetVelRegister, out var vel) && vel.Area == ModbusRegisterArea.Holding)
                    registers.Add(new ModbusRegisterBinding($"axis:{ax.Id}:vel", vel, IsWrite: true, lowFirst));
                else problems.Add($"{ax.Id}: 목표 속도 레지스터 '{m.TargetVelRegister}'가 올바르지 않습니다 (보유 레지스터 HR:번호).");
            }
            if (ModbusRegisterAddress.TryParse(m.ActualPosRegister, out var act))
                registers.Add(new ModbusRegisterBinding($"axis:{ax.Id}:actual", act, IsWrite: false, lowFirst));
            else problems.Add($"{ax.Id}: 현재 위치 레지스터 '{m.ActualPosRegister}'가 올바르지 않습니다 (HR:번호 또는 IR:번호).");
        }

        if (bindings.Count > 0 || analogs.Count > 0 || registers.Count > 0)
        {
            _io = new ModbusTcpIoClient(Spec.Endpoint, bindings, Spec.PollIntervalMs, registers: registers, analogBindings: analogs);
            _status = "Connecting";
        }
        return problems;
    }

    public bool OutputsSent => _io?.OutputsSent ?? true;

    public bool TryGetRegister(string key, out int value)
    {
        value = 0;
        return _io is not null && _io.TryGetRegister(key, out value);
    }

    public void SetRegister(string key, int value) => _io?.SetRegister(key, value);

    public void StopRealIo()
    {
        _io?.Dispose();
        _io = null;
    }

    public RealIoInputs ReadInputs()
    {
        if (_io is null) return new RealIoInputs(false, Core.Hal.DigitalBankSnapshot.Empty, Core.Hal.DigitalBankSnapshot.Empty, TimeSpan.MaxValue, "매핑 없음");
        var bound = Core.Hal.DigitalBankSnapshot.Empty;
        foreach (var b in _io.InputBindings) bound = bound.WithBit(b.Channel, true);
        var boundAi = _io.AnalogInputBindings.Select(a => a.Channel).ToList();
        var ok = _io.TryGetInputBanks(out var banks, out var aiVals, out var age);
        return new RealIoInputs(
            ok,
            banks,
            bound,
            age,
            ok ? "" : (_io.LastError.Length > 0 ? _io.LastError : "아직 한 번도 응답이 없습니다"),
            aiVals,
            boundAi);
    }

    public void PublishOutputs(Core.Hal.DigitalBankSnapshot doBanks, IReadOnlyDictionary<int, double>? analogOutputs = null) =>
        _io?.SetDesiredOutputs(doBanks, analogOutputs);

    public DriverTelemetrySnapshot GetSnapshot() => new(
        Spec.Id,
        Spec.Name,
        Spec.Protocol,
        Spec.Endpoint,
        Spec.Enabled,
        Spec.UseLoopbackSimulation,
        _status,
        _txFrames,
        _rxFrames,
        _errors,
        _lastHex,
        _lastActivity);

    public void Dispose() => StopRealIo();
}
