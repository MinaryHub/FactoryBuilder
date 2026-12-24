using System.Buffers.Binary;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Drivers.Protocols;

/// <summary>
/// 지멘스 S7-300/400/1200/1500 실통신 클라이언트 (ISO-on-TCP 102번 포트, S7comm PUT/GET).
/// - 접속 주소: "host:102/랙/슬롯". 랙·슬롯을 생략하면 0/1 (S7-1200/1500). S7-300은 보통 0/2.
/// - S7-1200/1500은 TIA Portal에서 [PUT/GET 통신 허용]을 켜고, 쓰는 DB는 [최적화된 블록 액세스]를 꺼야 한다.
/// - 비트 출력은 비트 단위로 쓰므로 같은 바이트의 다른 비트를 건드리지 않는다.
/// </summary>
public sealed class SiemensS7IoClient : PolledPlcIoClient
{
    private const int RequestedPdu = 480;
    private const int MaxItemsPerWrite = 20;

    private readonly int _rack, _slot;
    private ushort _pduRef;
    private int _pduSize = 240;

    public SiemensS7IoClient(string endpoint, PlcIoMap map, int pollMs = 20, int ioTimeoutMs = 500)
        : this(ParseEndpoint(endpoint, 102), map, pollMs, ioTimeoutMs) { }

    private SiemensS7IoClient((string Host, int Port, int[] Extra) ep, PlcIoMap map, int pollMs, int ioTimeoutMs)
        : base(ep.Host, ep.Port, map, pollMs, ioTimeoutMs)
    {
        _rack = ep.Extra.Length > 0 && ep.Extra[0] is >= 0 and <= 7 ? ep.Extra[0] : 0;
        _slot = ep.Extra.Length > 1 && ep.Extra[1] is >= 0 and <= 31 ? ep.Extra[1] : 1;
        StartPolling();
    }

    protected override bool BigEndian => true;
    // 응답: S7 헤더 12 + 파라미터 2 + 항목 머리 4
    protected override int MaxReadBytes => _pduSize - 18;

    protected override void Handshake()
    {
        // COTP 접속 요청: 상대 TSAP = 0x01(PG) + 랙×32 + 슬롯
        SendTpkt([0x11, 0xE0, 0x00, 0x00, 0x00, 0x01, 0x00, 0xC0, 0x01, 0x0A, 0xC1, 0x02, 0x01, 0x00, 0xC2, 0x02, 0x01, (byte)(_rack * 32 + _slot)]);
        var confirm = ReceiveTpkt();
        if (confirm.Length < 2 || confirm[1] != 0xD0) throw new InvalidDataException($"S7 접속이 거부됐습니다 (랙 {_rack}, 슬롯 {_slot}을 확인하세요).");

        var param = new byte[] { 0xF0, 0x00, 0x00, 0x01, 0x00, 0x01, RequestedPdu >> 8, RequestedPdu & 0xFF };
        var (reply, _) = Exchange(param, []);
        if (reply.Length < 8 || reply[0] != 0xF0) throw new InvalidDataException("S7 통신 설정(PDU 협상) 응답이 올바르지 않습니다.");
        _pduSize = Math.Clamp((int)BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(6)), 112, RequestedPdu);
    }

    protected override byte[] ReadBytes(string area, int start, int count)
    {
        var param = new byte[14];
        param[0] = 0x04; // Read Var
        param[1] = 1;
        WriteItem(param.AsSpan(2), area, start * 8, count, isBit: false);
        var (_, data) = Exchange(param, []);
        if (data.Length < 4) throw new InvalidDataException("S7 읽기 응답이 너무 짧습니다.");
        if (data[0] != 0xFF) throw new InvalidDataException($"{area} {start}번 바이트부터 {count}바이트 읽기 거부: {ItemError(data[0])}");
        var length = (int)BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2));
        if (data[1] is 0x03 or 0x04 or 0x05) length = (length + 7) / 8; // 길이가 비트 단위로 온다
        if (length < count || data.Length < 4 + count) throw new InvalidDataException("S7 읽기 응답 길이가 맞지 않습니다.");
        return data[4..(4 + count)];
    }

    protected override void WriteBytes(string area, int start, ReadOnlySpan<byte> bytes)
    {
        var param = new byte[14];
        param[0] = 0x05; // Write Var
        param[1] = 1;
        WriteItem(param.AsSpan(2), area, start * 8, bytes.Length, isBit: false);
        var data = new byte[4 + bytes.Length];
        data[1] = 0x04;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), (ushort)(bytes.Length * 8));
        bytes.CopyTo(data.AsSpan(4));
        var (_, reply) = Exchange(param, data);
        if (reply.Length < 1 || reply[0] != 0xFF) throw new InvalidDataException($"{area} {start}번 바이트 쓰기 거부: {ItemError(reply.Length > 0 ? reply[0] : (byte)0)}");
    }

    protected override void WriteBits(IReadOnlyList<PlcBitBinding> changed, DigitalBankSnapshot desired)
    {
        // 항목 하나 = 파라미터 12 + 데이터 6(채움 포함), 헤더 10 + 파라미터 머리 2
        var perRequest = Math.Clamp((_pduSize - 12) / 18, 1, MaxItemsPerWrite);
        foreach (var chunk in changed.Chunk(perRequest))
        {
            var param = new byte[2 + 12 * chunk.Length];
            param[0] = 0x05;
            param[1] = (byte)chunk.Length;
            var data = new byte[6 * chunk.Length - 1]; // 마지막 항목은 채움 바이트가 없다
            for (var i = 0; i < chunk.Length; i++)
            {
                var a = chunk[i].Address;
                WriteItem(param.AsSpan(2 + 12 * i), a.Area, a.Byte * 8 + a.Bit, 1, isBit: true);
                data[6 * i + 1] = 0x03; // BIT
                data[6 * i + 3] = 1;    // 1비트
                data[6 * i + 4] = desired.GetBit(chunk[i].Channel) ? (byte)1 : (byte)0;
            }
            var (_, reply) = Exchange(param, data);
            for (var i = 0; i < chunk.Length; i++)
            {
                if (i >= reply.Length || reply[i] != 0xFF)
                    throw new InvalidDataException($"출력 {chunk[i].Address} 쓰기 거부: {ItemError(i < reply.Length ? reply[i] : (byte)0)}");
            }
        }
    }

    private static void WriteItem(Span<byte> item, string area, int bitAddress, int count, bool isBit)
    {
        item[0] = 0x12;
        item[1] = 0x0A;
        item[2] = 0x10; // S7ANY
        item[3] = isBit ? (byte)0x01 : (byte)0x02;
        BinaryPrimitives.WriteUInt16BigEndian(item[4..], (ushort)count);
        var db = area.StartsWith("DB", StringComparison.Ordinal) ? int.Parse(area.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture) : 0;
        BinaryPrimitives.WriteUInt16BigEndian(item[6..], (ushort)db);
        item[8] = area switch { "I" => 0x81, "Q" => 0x82, "M" => 0x83, _ => 0x84 };
        item[9] = (byte)(bitAddress >> 16);
        item[10] = (byte)(bitAddress >> 8);
        item[11] = (byte)bitAddress;
    }

    /// <summary>S7 작업 요청을 보내고 응답의 파라미터·데이터 부분을 돌려준다.</summary>
    private (byte[] Param, byte[] Data) Exchange(byte[] param, byte[] data)
    {
        var id = ++_pduRef;
        var body = new byte[3 + 10 + param.Length + data.Length];
        body[0] = 0x02; body[1] = 0xF0; body[2] = 0x80; // COTP DT + EOT
        body[3] = SiemensS7Codec.S7ProtocolId;
        body[4] = SiemensS7Codec.RosctrJob;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(7), id);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(9), (ushort)param.Length);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(11), (ushort)data.Length);
        param.CopyTo(body, 13);
        data.CopyTo(body, 13 + param.Length);
        SendTpkt(body);

        var reply = ReceiveTpkt();
        CountReceived();
        if (reply.Length < 15 || reply[1] != 0xF0 || reply[3] != SiemensS7Codec.S7ProtocolId || reply[4] != SiemensS7Codec.RosctrAckData)
            throw new InvalidDataException("S7 응답 형식이 올바르지 않습니다.");
        if (BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(7)) != id) throw new InvalidDataException("S7 응답 번호가 요청과 다릅니다.");
        if (reply[13] != 0 || reply[14] != 0)
        {
            throw new InvalidDataException($"S7 오류 0x{reply[13]:X2}{reply[14]:X2}" +
                (reply[13] == 0x81 ? " — PLC가 접근을 막았습니다. PUT/GET 통신 허용 설정을 확인하세요." : ""));
        }
        var paramLength = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(9));
        var dataLength = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(11));
        if (reply.Length < 15 + paramLength + dataLength) throw new InvalidDataException("S7 응답 길이가 맞지 않습니다.");
        return (reply[15..(15 + paramLength)], reply[(15 + paramLength)..(15 + paramLength + dataLength)]);
    }

    private void SendTpkt(byte[] body)
    {
        var frame = new byte[4 + body.Length];
        frame[0] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)frame.Length);
        body.CopyTo(frame, 4);
        Send(frame);
    }

    private byte[] ReceiveTpkt()
    {
        var header = ReadExactly(4);
        var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        if (header[0] != 0x03 || length is < 7 or > 8192) throw new InvalidDataException("S7 응답 머리(TPKT)가 올바르지 않습니다.");
        return ReadExactly(length - 4);
    }

    private static string ItemError(byte code) => code switch
    {
        0x01 => "하드웨어 오류",
        0x03 => "접근 권한 없음 (PUT/GET 허용, DB 보호를 확인하세요)",
        0x05 => "주소가 범위를 벗어났습니다 (DB 크기를 확인하세요)",
        0x06 => "지원하지 않는 자료형",
        0x07 => "자료형이 맞지 않습니다",
        0x0A => "DB가 없거나 최적화된 블록이라 접근할 수 없습니다",
        _ => $"코드 0x{code:X2}"
    };
}
