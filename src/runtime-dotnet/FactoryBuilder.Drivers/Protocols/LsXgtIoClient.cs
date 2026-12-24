using System.Buffers.Binary;
using System.Text;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Drivers.Protocols;

/// <summary>
/// LS ELECTRIC XGK/XGB/XGI 실통신 클라이언트 (FEnet 전용 프로토콜, TCP 2004번 포트).
/// 읽기·쓰기 모두 바이트 연속 명령(%MB, %DB …)만 쓴다. 비트 단위 명령은 기종마다 비트 번호 표기(10진/16진)가 달라 엉뚱한 비트를 쓸 수 있다.
///
/// 그 대신 규칙이 하나 있다: 출력(DO)이 들어 있는 워드는 PC 전용이어야 한다. PC가 그 워드 16비트를 통째로 쓰므로,
/// 같은 워드의 남는 비트는 0이 된다. (DI를 같은 워드에 두면 검증에서 오류로 막는다.)
/// </summary>
public sealed class LsXgtIoClient : PolledPlcIoClient
{
    private const ushort ReadRequest = 0x0054, ReadResponse = 0x0055, WriteRequest = 0x0058, WriteResponse = 0x0059, ContinuousByte = 0x0014;

    private ushort _invokeId;

    public LsXgtIoClient(string endpoint, PlcIoMap map, int pollMs = 20, int ioTimeoutMs = 500)
        : this(ParseEndpoint(endpoint, 2004), map, pollMs, ioTimeoutMs) { }

    private LsXgtIoClient((string Host, int Port, int[] Extra) ep, PlcIoMap map, int pollMs, int ioTimeoutMs)
        : base(ep.Host, ep.Port, map, pollMs, ioTimeoutMs) => StartPolling();

    protected override bool BigEndian => false;
    protected override int MaxReadBytes => 1400; // 연속 읽기 한 번의 최대 바이트

    protected override byte[] ReadBytes(string area, int start, int count)
    {
        var name = Encoding.ASCII.GetBytes($"%{area}B{start}");
        var body = new byte[10 + name.Length + 2];
        WriteBodyHead(body, ReadRequest, name);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(10 + name.Length), (ushort)count);
        var reply = Exchange(body, ReadResponse, $"{area} {start}번 바이트부터 {count}바이트 읽기");
        if (reply.Length < 12) throw new InvalidDataException("XGT 읽기 응답이 너무 짧습니다.");
        var length = BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(10));
        if (length < count || reply.Length < 12 + count) throw new InvalidDataException("XGT 읽기 응답 길이가 맞지 않습니다.");
        return reply[12..(12 + count)];
    }

    protected override void WriteBytes(string area, int start, ReadOnlySpan<byte> data)
    {
        var name = Encoding.ASCII.GetBytes($"%{area}B{start}");
        var body = new byte[10 + name.Length + 2 + data.Length];
        WriteBodyHead(body, WriteRequest, name);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(10 + name.Length), (ushort)data.Length);
        data.CopyTo(body.AsSpan(12 + name.Length));
        Exchange(body, WriteResponse, $"{area} {start}번 바이트 쓰기");
    }

    protected override void WriteBits(IReadOnlyList<PlcBitBinding> changed, DigitalBankSnapshot desired)
    {
        // 바뀐 비트가 있는 워드만, 그 워드에 매핑된 모든 출력을 모아서 쓴다
        var words = changed.Select(b => (b.Address.Area, Start: b.Address.Byte & ~1, Length: 2)).Distinct();
        foreach (var (area, start, count) in MergeRanges(words, maxBytes: 128, gapBytes: 0))
        {
            var data = new byte[count];
            foreach (var b in BitOutputs)
            {
                var i = b.Address.Byte - start;
                if (b.Address.Area == area && i >= 0 && i < count && desired.GetBit(b.Channel)) data[i] |= (byte)(1 << b.Address.Bit);
            }
            WriteBytes(area, start, data);
        }
    }

    private static void WriteBodyHead(Span<byte> body, ushort command, byte[] name)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(body, command);
        BinaryPrimitives.WriteUInt16LittleEndian(body[2..], ContinuousByte);
        BinaryPrimitives.WriteUInt16LittleEndian(body[6..], 1); // 블록 수
        BinaryPrimitives.WriteUInt16LittleEndian(body[8..], (ushort)name.Length);
        name.CopyTo(body[10..]);
    }

    private byte[] Exchange(byte[] body, ushort expectedCommand, string what)
    {
        var id = ++_invokeId;
        var frame = new byte[20 + body.Length];
        "LSIS-XGT"u8.CopyTo(frame);
        frame[12] = 0xA0;
        frame[13] = 0x33; // PC → PLC
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(14), id);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(16), (ushort)body.Length);
        var sum = 0;
        for (var i = 0; i < 19; i++) sum += frame[i];
        frame[19] = (byte)sum;
        body.CopyTo(frame, 20);
        Send(frame);

        var header = ReadExactly(20);
        if (!header.AsSpan(0, 4).SequenceEqual("LSIS"u8) || header[13] != 0x11) throw new InvalidDataException("XGT 응답 머리가 올바르지 않습니다.");
        var length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(16));
        if (length is < 10 or > 4096) throw new InvalidDataException($"XGT 응답 길이 {length}가 올바르지 않습니다.");
        var reply = ReadExactly(length);
        CountReceived();
        if (BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14)) != id) throw new InvalidDataException("XGT 응답 번호가 요청과 다릅니다.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(reply) != expectedCommand) throw new InvalidDataException("XGT 응답 명령이 요청과 다릅니다.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(6)) != 0)
            throw new InvalidDataException($"{what} 거부: PLC 오류 코드 0x{BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(8)):X4} (주소 범위를 확인하세요)");
        return reply;
    }
}
